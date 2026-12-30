using HPD.Agent.Stores.HpdBase;
using HPD.Agent.Workflows.HpdBase;
using HPD.Base;
using HPD.Base.Sqlite;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Abstractions.Serialization;
using HPD.Graph.Abstractions.Storage;
using HPD.Serialization;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Workflows.HpdBase.Tests;

public sealed class HpdBaseWorkflowStoreTests
{
    [Fact]
    public async Task WorkflowStore_CreatesOnce_SavesOnlyUnchanged_AndSurvivesRestart()
    {
        string database = TemporaryDatabase();
        try
        {
            await using (ServiceProvider first = await CreateProviderAsync(database))
            {
                var store = first.GetRequiredService<IGraphDefinitionStore>();
                (await store.CreateAsync(Graph("v1"))).Should().BeTrue();
                (await store.CreateAsync(Graph("other"))).Should().BeFalse();
                (await store.SaveIfUnchangedAsync(Graph("v2"), "stale")).Should().BeFalse();
                (await store.SaveIfUnchangedAsync(Graph("v2"), "v1")).Should().BeTrue();
            }

            await using ServiceProvider restarted = await CreateProviderAsync(database);
            var again = restarted.GetRequiredService<IGraphDefinitionStore>();

            again.PersistenceCapability.Should().Be(GraphStorePersistenceCapability.RestartDurable);
            StoredGraph loaded = (await again.LoadAsync("post"))!;
            loaded.GraphVersion.Should().Be("v2");
            loaded.Config.Nodes.Keys.Should().Equal("write");
            (await again.ListAsync()).Select(graph => graph.GraphId).Should().Equal("post");

            await again.DeleteAsync("post");
            await again.DeleteAsync("post");
            (await again.LoadAsync("post")).Should().BeNull();
            (await again.SaveIfUnchangedAsync(Graph("v3"), "v2")).Should().BeFalse();
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Fact]
    public async Task WorkflowStore_KeepsRunJournals_ByOwner_AndOneClaimAtATime()
    {
        string database = TemporaryDatabase();
        try
        {
            await using ServiceProvider services = await CreateProviderAsync(database);
            var store = (IGraphJournalStore)services.GetRequiredService<IGraphDefinitionStore>();
            // Far more than a small record holds.
            var large = new string('x', 300_000);
            await store.AppendAsync("r", 0,
            [
                new ExecutionStartedEntry
                {
                    Sequence = 0, At = DateTimeOffset.UtcNow, GraphId = "post", GraphVersion = "1", GraphChecksum = "c",
                    OwnerKey = "s"
                },
                new NodeSettledEntry
                {
                    Sequence = 1, At = DateTimeOffset.UtcNow, NodePath = "write", Outcome = GraphNodeOutcome.Succeeded,
                    Commit = new GraphNodeCommit
                    {
                        SharedData = new Dictionary<string, GraphJournalValue> { ["text"] = GraphJournalValue.Of(large) }
                    }
                }
            ]);
            var stale = () => store.AppendAsync(
                "r", 1, [new ExecutionEndedEntry { Sequence = 1, At = DateTimeOffset.UtcNow, Status = GraphExecutionStatus.Succeeded }]);
            await stale.Should().ThrowAsync<GraphJournalConflictException>();

            (await store.ListUnfinishedAsync("s")).Select(run => run.ExecutionId).Should().Equal("r");
            (await store.ListUnfinishedAsync("other")).Should().BeEmpty();
            var settled = (await store.ReadAsync("r", 1)).Should().ContainSingle().Which.Should().BeOfType<NodeSettledEntry>().Which;
            settled.Commit.SharedData["text"].ToJson().GetString().Should().Be(large);

            var claim = (await store.ClaimAsync("r", "one", TimeSpan.FromMinutes(1)))!;
            (await store.ClaimAsync("r", "two", TimeSpan.FromMinutes(1))).Should().BeNull();
            (await store.RenewAsync(claim, TimeSpan.FromMinutes(1))).Should().NotBeNull();
            await store.ReleaseAsync(claim);
            (await store.ClaimAsync("r", "two", TimeSpan.FromMinutes(1))).Should().NotBeNull();

            await store.AppendAsync(
                "r", 2, [new ExecutionEndedEntry { Sequence = 2, At = DateTimeOffset.UtcNow, Status = GraphExecutionStatus.Succeeded }]);
            (await store.ListUnfinishedAsync()).Should().BeEmpty();
            await store.DeleteOwnedAsync("s");
            (await store.ReadAsync("r")).Should().BeEmpty();
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Fact]
    public async Task WorkflowStore_AppendsToALongRun_AndRemovesAllOfIt()
    {
        string database = TemporaryDatabase();
        try
        {
            await using ServiceProvider services = await CreateProviderAsync(database);
            var store = (IGraphJournalStore)services.GetRequiredService<IGraphDefinitionStore>();
            await store.AppendAsync("r", 0, [Started()]);
            // More than one save may hold, and more steps than one delete removes.
            var text = new string('x', 100_000);
            for (var step = 1; step <= 200; step++)
                await store.AppendAsync("r", step, [Settled(step, text)]);

            var journal = await store.ReadAsync("r");
            journal.Select(static entry => entry.Sequence).Should().Equal(Enumerable.Range(0, 201).Select(static step => (long)step));
            ((NodeSettledEntry)journal[^1]).Commit.SharedData["text"].ToJson().GetString().Should().Be(text);
            (await store.ReadAsync("r", 199)).Select(static entry => entry.Sequence).Should().Equal(199, 200);
            (await store.ListUnfinishedAsync("s")).Should().ContainSingle().Which.Length.Should().Be(201);

            await store.DeleteAsync("r");
            (await store.ReadAsync("r")).Should().BeEmpty();
            var records = services.GetRequiredService<IBaseSessionFactory>().For(new PrincipalContext
            {
                AuthenticationState = PrincipalAuthenticationState.System, SubjectKind = AccessSubjectKind.System, SubjectId = "tests"
            });
            var left = 0;
            await foreach (var _ in records.Collection(HpdBaseWorkflowRunBlock.Collection).Query().StreamAsync(int.MaxValue))
                left++;
            left.Should().Be(0);
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Fact]
    public async Task WorkflowStore_AppendsOnceWhenManyAppendTheSameStep_WhileAClaimIsRenewed()
    {
        string database = TemporaryDatabase();
        try
        {
            await using ServiceProvider services = await CreateProviderAsync(database);
            var store = (IGraphJournalStore)services.GetRequiredService<IGraphDefinitionStore>();
            await store.AppendAsync("r", 0, [Started()]);
            var claim = (await store.ClaimAsync("r", "one", TimeSpan.FromMinutes(1)))!;
            for (var step = 1; step <= 5; step++)
            {
                var at = step;
                var renewing = Task.Run(async () => (await store.RenewAsync(claim, TimeSpan.FromMinutes(1))).Should().NotBeNull());
                var appended = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
                {
                    try { await store.AppendAsync("r", at, [Settled(at, "x")]); return true; }
                    catch (GraphJournalConflictException) { return false; }
                })));
                await renewing;
                appended.Count(static one => one).Should().Be(1);
            }

            (await store.ReadAsync("r")).Should().HaveCount(6);
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    private static ExecutionStartedEntry Started() => new()
    {
        Sequence = 0, At = DateTimeOffset.UtcNow, GraphId = "post", GraphVersion = "1", GraphChecksum = "c", OwnerKey = "s"
    };

    private static NodeSettledEntry Settled(long sequence, string text) => new()
    {
        Sequence = sequence, At = DateTimeOffset.UtcNow, NodePath = "write" + sequence, Outcome = GraphNodeOutcome.Succeeded,
        Commit = new GraphNodeCommit
        {
            SharedData = new Dictionary<string, GraphJournalValue> { ["text"] = GraphJournalValue.Of(text) }
        }
    };

    private sealed class Runner(Func<QueuedWorkflowRun, CancellationToken, Task> run) : IWorkflowJobRunner
    {
        public Task RunAsync(QueuedWorkflowRun job, CancellationToken cancellationToken) => run(job, cancellationToken);
    }

    [Fact]
    public async Task WorkflowQueue_GivesADueJobToOneWorker_HonoursKeys_AndCancels()
    {
        string database = TemporaryDatabase();
        try
        {
            await using ServiceProvider services = await CreateProviderAsync(database);
            HpdBaseWorkflowQueue Queue() => new(services.GetRequiredService<IBaseSessionFactory>())
                { PollInterval = TimeSpan.FromMilliseconds(50) };
            var queue = Queue();
            static QueuedWorkflowRun Job(string id, string? key = null, string hash = "h", DateTimeOffset? due = null) =>
                new()
                {
                    RunId = id, WorkflowId = "post", SessionId = "s", RootThreadId = "t",
                    IdempotencyKey = key, RequestHash = hash, DueAt = due
                };

            (await queue.EnqueueAsync(Job("a", "k"))).RunId.Should().Be("a");
            (await queue.EnqueueAsync(Job("b", "k"))).RunId.Should().Be("a");
            (await queue.FindAsync("k", "h"))!.RunId.Should().Be("a");
            await Assert.ThrowsAsync<WorkflowIdempotencyConflictException>(() => queue.FindAsync("k", "other"));
            await queue.EnqueueAsync(Job("later", due: DateTimeOffset.UtcNow.AddHours(1)));
            await queue.EnqueueAsync(Job("long"));
            (await queue.CancelAsync("later")).Should().BeTrue();
            (await queue.CancelAsync("later")).Should().BeFalse();

            var ran = new System.Collections.Concurrent.ConcurrentQueue<string>();
            var started = new TaskCompletionSource();
            var cancelled = new TaskCompletionSource();
            var runner = new Runner(async (job, token) =>
            {
                ran.Enqueue(job.RunId);
                if (job.RunId != "long")
                    return;
                started.TrySetResult();
                try { await Task.Delay(Timeout.Infinite, token); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
            });
            // Two workers stand for two processes.
            await using IAsyncDisposable first = await queue.StartAsync(runner);
            await using IAsyncDisposable second = await Queue().StartAsync(runner);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            (await queue.CancelAsync("long")).Should().BeTrue();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await Task.Delay(500);

            ran.Order().Should().Equal("a", "long");
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Fact]
    public async Task WorkflowStore_ListsMoreWorkflowsAndRunsThanOnePage()
    {
        string database = TemporaryDatabase();
        try
        {
            await using ServiceProvider services = await CreateProviderAsync(database);
            var graphs = services.GetRequiredService<IGraphDefinitionStore>();
            var journals = (IGraphJournalStore)graphs;
            string[] ids = Enumerable.Range(0, 45).Select(static index => $"id-{index:D3}").ToArray();
            foreach (string id in ids)
            {
                (await graphs.CreateAsync(Graph("v1") with { GraphId = id })).Should().BeTrue();
                await journals.AppendAsync(id, 0,
                [
                    new ExecutionStartedEntry
                    {
                        Sequence = 0, At = DateTimeOffset.UtcNow, GraphId = "post", GraphVersion = "1", GraphChecksum = "c",
                        OwnerKey = "s"
                    }
                ]);
            }

            (await graphs.ListAsync()).Select(static graph => graph.GraphId).Should().Equal(ids);
            (await journals.ListUnfinishedAsync("s")).Select(static run => run.ExecutionId).Should().BeEquivalentTo(ids);
            await journals.DeleteOwnedAsync("s");
            (await journals.ListUnfinishedAsync()).Should().BeEmpty();
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Fact]
    public async Task WorkflowQueue_RunsMoreJobsThanOnePage()
    {
        string database = TemporaryDatabase();
        try
        {
            await using ServiceProvider services = await CreateProviderAsync(database);
            var queue = new HpdBaseWorkflowQueue(services.GetRequiredService<IBaseSessionFactory>())
                { PollInterval = TimeSpan.FromMilliseconds(50) };
            string[] ids = Enumerable.Range(0, 45).Select(static index => $"run-{index}").ToArray();
            foreach (string id in ids)
                await queue.EnqueueAsync(new QueuedWorkflowRun
                {
                    RunId = id, WorkflowId = "post", SessionId = "s", RootThreadId = "t", RequestHash = "h"
                });

            // No job ends, so none makes room on the first page for the others.
            var started = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>();
            var all = new TaskCompletionSource();
            var end = new TaskCompletionSource();
            var runner = new Runner(async (job, _) =>
            {
                started[job.RunId] = true;
                if (started.Count == ids.Length)
                    all.TrySetResult();
                await end.Task;
            });
            await using IAsyncDisposable worker = await queue.StartAsync(runner);
            try
            {
                await Task.WhenAny(all.Task, Task.Delay(TimeSpan.FromSeconds(30)));
                started.Keys.Should().BeEquivalentTo(ids);
            }
            finally
            {
                end.SetResult();
            }
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    private static StoredGraph Graph(string version) => new()
    {
        GraphId = "post",
        Name = "post",
        GraphVersion = version,
        Config = GraphConfigSerializer.DeserializeConfig(
            """
            graphId: post
            name: post
            start: [write]
            nodes:
              write: { handler: agent, with: { agentId: writer } }
            """,
            HpdConfigFormat.Yaml)!,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    private static async Task<ServiceProvider> CreateProviderAsync(string database)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddHPDBase(builder => builder
            .AddHpdAgentStores()
            .AddHpdWorkflowStore()
            .ConfigureSchema(options =>
                options.PlanProtectionKey = Enumerable.Repeat((byte)0x71, 32).ToArray())
            .AddPolicyAuthority(
                new BasePolicyAuthorityDefinition
                {
                    Id = "hpd.agent.workflows.tests.policy",
                    Version = 1,
                    OwningModuleId = "hpd.agent.stores",
                    EvaluatorContractId = "hpd.agent.workflows.tests.policy-evaluator",
                    EvaluatorContractVersion = 1,
                    CompositionOrder = 0,
                },
                new AllowPolicyEvaluator())
            // The build machine's disk can stall for longer than the default five seconds: a commit then takes that long to
            // finish, and the other writers wait that long for their turn.
            .ConfigureRuntime(options =>
            {
                // Small, so that a test needs few records for more than one page.
                options.Limits.MaxPageSize = 20;
                options.Mutations.CommitCompletionTimeout = TimeSpan.FromSeconds(60);
                options.Mutations.StoreAcquisitionTimeout = TimeSpan.FromSeconds(30);
            })
            .UseStore(SqliteStore.Configure(options =>
            {
                options.StoreId = "sqlite";
                options.DataSource = database;
                options.BusyTimeout = TimeSpan.FromSeconds(30);
            })));
        services.AddHpdBaseWorkflowStore();

        ServiceProvider provider = services.BuildServiceProvider();
        IBaseSchemaManager schemas = provider.GetRequiredService<IBaseSchemaManager>();
        OperationResult<BaseSchemaPlan> planned = await schemas.PlanAsync(
            new BaseSchemaPlanRequest { StoreId = "sqlite" });
        planned.IsSuccess().Should().BeTrue(planned.Error?.Code + ":" + planned.Error?.Message);
        BaseSchemaPlan plan = planned.Value!;

        OperationResult<BaseSchemaApplyResult> applied = await schemas.ApplyAsync(
            new BaseSchemaApplyRequest
            {
                ProtectedArtifact = plan.ProtectedArtifact,
            });
        applied.IsSuccess().Should().BeTrue(applied.Error?.Code + ":" + applied.Error?.Message);

        OperationResult<BaseApplicationReadiness> initialized =
            await provider.GetRequiredService<IHPDBaseApplication>().InitializeAsync();
        initialized.IsSuccess().Should().BeTrue(
            initialized.Error?.Code + ":" + initialized.Error?.Message);
        return provider;
    }

    private static string TemporaryDatabase() =>
        Path.Combine(
            Path.GetTempPath(),
            "hpd-agent-base-workflows-" + Guid.NewGuid().ToString("N") + ".db");

    private static void ClearDatabase(string database)
    {
        SqliteConnection.ClearAllPools();
        foreach (string candidate in new[]
                 {
                     database,
                     database + "-wal",
                     database + "-shm",
                 })
        {
            if (File.Exists(candidate))
                File.Delete(candidate);
        }
    }

    private sealed class AllowPolicyEvaluator : IPolicyEvaluator
    {
        public ValueTask<PolicyDecision> EvaluateAsync(
            PolicyEvaluationRequest request,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new PolicyDecision
            {
                Effect = PolicyEffect.Allow,
                Outcome = PolicyOutcome.Allowed,
            });
        }
    }

}
