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

    [Fact]
    public async Task WorkflowStore_LeavesNoPartOfARun_WhenItIsDeletedAndAppendedToAtOnce()
    {
        string database = TemporaryDatabase();
        try
        {
            await using ServiceProvider services = await CreateProviderAsync(database);
            var store = (IGraphJournalStore)services.GetRequiredService<IGraphDefinitionStore>();
            const int steps = 210;
            for (var round = 0; round < 3; round++)
            {
                await store.AppendAsync("r", 0, [Started()]);
                for (var step = 1; step <= steps; step++)
                    await store.AppendAsync("r", step, [Settled(step, "x")]);
                var appending = Task.Run(async () =>
                {
                    try
                    {
                        for (var step = steps + 1; step < steps + 40; step++)
                            await store.AppendAsync("r", step, [Settled(step, "x")]);
                    }
                    catch (GraphJournalConflictException) { }
                });
                await Task.WhenAll([appending, .. Enumerable.Range(0, 3).Select(_ => Task.Run(() => store.DeleteAsync("r")))]);
                (await store.ReadAsync("r")).Should().BeEmpty();
                (await CountRunRecordsAsync(services)).Should().Be(0);
            }
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    // Every write the deletion makes can be the last one before the process stops.
    [Fact]
    public async Task WorkflowStore_FinishesADeletionThatStoppedAtAnyWrite_WhenTheRunStartsAnew()
    {
        await WithStoppingAsync(async (services, stopping, store) =>
        {
            for (var stop = 0; ; stop++)
            {
                await AppendAsync(store, 220);
                stopping.StopAfterWrites(stop);
                var stopped = await Record.ExceptionAsync(() => store.DeleteAsync("r")) is not null;
                stopping.StopAfterWrites(null);
                if (!stopped)
                {
                    stop.Should().BeGreaterThan(3, "the deletion takes several writes");
                    (await CountRunRecordsAsync(services)).Should().Be(0);
                    return;
                }

                var left = (await store.ReadAsync("r")).Count;
                if (stop == 0)
                {
                    left.Should().Be(221, "nothing was written, not even the mark");
                    await store.DeleteAsync("r");
                    continue;
                }

                left.Should().Be(0);
                (await store.ListUnfinishedAsync("s")).Should().BeEmpty();
                await Assert.ThrowsAsync<GraphJournalConflictException>(() => store.AppendAsync("r", 221, [Settled(221, "late")]));
                await store.AppendAsync("r", 0, [Started()]);
                (await store.ReadAsync("r")).Should().HaveCount(1);
                (await CountRunRecordsAsync(services)).Should().Be(2);
                await store.DeleteAsync("r");
            }
        });
    }

    // Between the read that finds the marked run and the next one, another worker finishes the deletion and starts anew.
    [Theory]
    [InlineData("late")]
    [InlineData("start")]
    [InlineData("claim")]
    public async Task WorkflowStore_FinishingAnOldDeletion_LeavesTheRunThatWasStartedSince(string caller)
    {
        await WithStoppingAsync(async (services, stopping, store) =>
        {
            await AppendAsync(store, 150);
            stopping.StopAfterWrites(2);
            await Assert.ThrowsAnyAsync<Exception>(() => store.DeleteAsync("r"));
            stopping.StopAfterWrites(null);

            GraphJournalClaim? claim = null;
            stopping.BeforeRead(2, async () =>
            {
                claim = await store.ClaimAsync("r", "one", TimeSpan.FromMinutes(5));
                await AppendAsync(store, 3);
            });
            if (caller == "claim")
                (await store.ClaimAsync("r", "two", TimeSpan.FromMinutes(5))).Should().BeNull();
            else
                await Assert.ThrowsAsync<GraphJournalConflictException>(() => caller == "late"
                    ? store.AppendAsync("r", 151, [Settled(151, "late")])
                    : store.AppendAsync("r", 0, [Started()]));

            (await store.ReadAsync("r")).Should().HaveCount(4);
            (await store.RenewAsync(claim!, TimeSpan.FromMinutes(5))).Should().NotBeNull();
            (await CountRunRecordsAsync(services)).Should().Be(5);
        });
    }

    [Fact]
    public async Task WorkflowStore_AReaderSeesOneRun_WhenItIsDeletedAndStartedAnewMeanwhile()
    {
        await WithStoppingAsync(async (_, stopping, store) =>
        {
            await AppendAsync(store, 3, "old");
            stopping.BeforeRead(3, async () =>
            {
                await store.DeleteAsync("r");
                await AppendAsync(store, 5, "new");
            });

            var read = await store.ReadAsync("r");

            read.Should().HaveCount(6);
            read.OfType<NodeSettledEntry>().Should().OnlyContain(static entry => entry.Commit.SharedData["text"].ToJson().GetString() == "new");
        });
    }

    [Fact]
    public async Task WorkflowStore_DeletesLongRuns_OnAHostThatAllowsFewerOperations()
    {
        await WithStoppingAsync(async (services, _, store) =>
        {
            await AppendAsync(store, 120);
            await store.DeleteAsync("r");
            (await CountRunRecordsAsync(services)).Should().Be(0);
        }, maxOperations: 50);
    }

    private static async Task WithStoppingAsync(Func<IServiceProvider, StoppingRuntime, IGraphJournalStore, Task> test, int maxOperations = 100)
    {
        string database = TemporaryDatabase();
        try
        {
            await using ServiceProvider services = await CreateProviderAsync(database, maxOperations);
            await test(services, (StoppingRuntime)(object)services.GetRequiredService<IBaseRecordRuntime>(),
                (IGraphJournalStore)services.GetRequiredService<IGraphDefinitionStore>());
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    private static async Task AppendAsync(IGraphJournalStore store, int steps, string text = "x")
    {
        await store.AppendAsync("r", 0, [Started()]);
        for (var step = 1; step <= steps; step++)
            await store.AppendAsync("r", step, [Settled(step, text)]);
    }

    /// <summary>The Base runtime, which stops writing, or lets another process act, where a test says so.</summary>
    public class StoppingRuntime : System.Reflection.DispatchProxy
    {
        private IBaseRecordRuntime _inner = null!;
        private int? _writes;
        private int _reads;
        private Func<Task>? _action;

        internal static void Install(IServiceCollection services)
        {
            var runtime = services.Single(static service => service.ServiceType == typeof(IBaseRecordRuntime));
            services.Remove(runtime);
            services.AddSingleton(provider =>
            {
                var proxy = Create<IBaseRecordRuntime, StoppingRuntime>();
                ((StoppingRuntime)(object)proxy)._inner =
                    (IBaseRecordRuntime)ActivatorUtilities.CreateInstance(provider, runtime.ImplementationType!);
                return proxy;
            });
        }

        internal void StopAfterWrites(int? count) => _writes = count;

        /// <summary>Runs something another process does, whole, just before the given one of the next reads.</summary>
        internal void BeforeRead(int read, Func<Task> action) => (_reads, _action) = (read, action);

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IBaseRecordRuntime.GetAsync) && _action is { } action && --_reads == 0)
            {
                _action = null;
                Task.Run(action).GetAwaiter().GetResult();
            }

            if (_writes is not null && method.Name is not (nameof(IBaseRecordRuntime.GetAsync) or nameof(IBaseRecordRuntime.ListAsync)) &&
                _writes-- <= 0)
                throw new IOException("The process stopped.");
            return method.Invoke(_inner, args);
        }
    }

    private static BaseSession Records(IServiceProvider services) => services.GetRequiredService<IBaseSessionFactory>().For(new PrincipalContext
    {
        AuthenticationState = PrincipalAuthenticationState.System, SubjectKind = AccessSubjectKind.System, SubjectId = "tests"
    });

    private static async Task<int> CountRunRecordsAsync(IServiceProvider services)
    {
        var count = 0;
        await foreach (var _ in Records(services).Collection(HpdBaseWorkflowRun.Collection).Query().StreamAsync(int.MaxValue))
            count++;
        await foreach (var _ in Records(services).Collection(HpdBaseWorkflowRunBlock.Collection).Query().StreamAsync(int.MaxValue))
            count++;
        return count;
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

    private static async Task<ServiceProvider> CreateProviderAsync(string database, int maxOperations = 100)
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
                options.Mutations.MaxOperations = maxOperations;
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
        StoppingRuntime.Install(services);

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
