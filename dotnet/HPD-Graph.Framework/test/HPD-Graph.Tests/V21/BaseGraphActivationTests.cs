using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using HPD.Base;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Execution;
using HPD.Graph.Abstractions.Handlers;
using HPD.Graph.Abstractions.Journal;
using HPD.Graph.Base;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Config;
using HPD.Graph.Core.Context;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Graph.Tests.V21;

public sealed class BaseGraphActivationTests
{
    [Fact]
    public void Registration_binds_the_exact_graph_version_and_codecs()
    {
        GraphConfig graph = Graph("graph-one", "1.0.0", "first");

        BaseGraphActivationDefinition registration =
            BaseGraphActivationRegistration.Create(graph, 1, Grants(), Limits(), []);
        BaseGraphActivationDefinition changed =
            BaseGraphActivationRegistration.Create(graph with { Description = "changed" }, 1, Grants(), Limits(), []);

        registration.Registration.Definition.Id.Should().Be("hpd.graph.execute.graph-one");
        registration.ResumeRegistration.Definition.Id.Should().Be("hpd.graph.resume.graph-one");
        registration.PollingResumeRegistration.Definition.Id.Should().Be("hpd.graph.polling-resume.graph-one");
        registration.OperatorResumeRegistration.Definition.Id.Should().Be("hpd.graph.operator-resume.graph-one");
        registration.Registration.Definition.ExecutionClass.Should().Be(BaseActivationExecutionClass.AtLeastOnceWorker);
        registration.Registration.Definition.Handler.Should().NotBeNull();
        registration.Registration.Identity.Input.Type.Should().Be(typeof(BaseGraphActivationInput));
        registration.Registration.Identity.Result.Type.Should().Be(typeof(BaseGraphActivationResult));
        registration.Registration.Definition.Checksum.Should().NotEqual(changed.Registration.Definition.Checksum);
    }

    [Fact]
    public void Registration_checksum_is_independent_of_dictionary_insertion_order()
    {
        GraphConfig left = Graph("graph-order", "2.0.0", "ordered") with
        {
            Metadata = new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" },
        };
        GraphConfig right = left with
        {
            Metadata = new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" },
        };

        BaseGraphActivationDefinition first =
            BaseGraphActivationRegistration.Create(left, 2, Grants(), Limits(), []);
        BaseGraphActivationDefinition second =
            BaseGraphActivationRegistration.Create(right, 2, Grants(), Limits(), []);

        first.Registration.Definition.Checksum.Should().Equal(second.Registration.Definition.Checksum);
    }

    [Fact]
    public async Task Installed_builder_owns_the_graph_activation_registration()
    {
        BaseGraphActivationDefinition definition = BaseGraphActivationRegistration.Create(
            Graph("graph-installed", "3.0.0", "installed"), 3, Grants(), Limits(), []);
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddHPDBase(builder => builder
            .AddGraphPersistence()
            .AddGraphActivation(definition));

        await using ServiceProvider provider = services.BuildServiceProvider();
        BaseSession session = provider.GetRequiredService<IBaseSessionFactory>().For(new PrincipalContext
        {
            AuthenticationState = PrincipalAuthenticationState.System,
            SubjectId = "graph-test",
        });
        session.Activations.Get(definition.Registration.Identity).Should().NotBeNull();
        session.Activations.Get(definition.ResumeRegistration.Identity).Should().NotBeNull();
        session.Activations.Get(definition.PollingResumeRegistration.Identity).Should().NotBeNull();
        session.Activations.Get(definition.OperatorResumeRegistration.Identity).Should().NotBeNull();
        session.ModuleMutations.Get(BaseGraphContinuationMutation.Identity).Should().NotBeNull();
    }

    [Fact]
    public void Graph_schedule_maps_to_one_sealed_base_schedule()
    {
        BaseGraphActivationDefinition definition = BaseGraphActivationRegistration.Create(
            Graph("graph-scheduled", "4.0.0", "scheduled"), 4, Grants(), Limits(), []);
        BaseGeneratedScheduleRegistration registration = definition.CreateSchedule(new GraphScheduleConfig
        {
            CronExpression = "0 */5 * * * *",
            TimeZoneId = "UTC",
            MisfirePolicy = ScheduleMisfirePolicyConfig.RunAllMissed,
            ConcurrencyPolicy = ScheduleConcurrencyPolicyConfig.CancelPrevious,
        }, "graph-scheduled.timer", 1, "graph.schedule.manage", "graph.schedule.materialize");

        BaseScheduleDefinition schedule = registration.Definition;
        schedule.Activation.Id.Should().Be(definition.Registration.Definition.Id);
        schedule.MisfirePolicy.Should().Be(BaseScheduleMisfirePolicy.RunAll);
        schedule.ActivationOverlapPolicy.Should().Be(BaseScheduleOverlapPolicy.CancelPrevious);
        schedule.Checksum.Should().HaveCount(32);
    }

    [Fact]
    public async Task Scheduled_graph_activation_finalizes_all_production_targets_and_schedule()
    {
        BaseGraphActivationDefinition definition = BaseGraphActivationRegistration.Create(
            Graph("graph-scheduled-installed", "4.1.0", "scheduled-installed"), 4, Grants(), Limits(), []);
        BaseGeneratedScheduleRegistration schedule = definition.CreateSchedule(new GraphScheduleConfig
        {
            CronExpression = "0 */5 * * * *",
            TimeZoneId = "UTC",
            MisfirePolicy = ScheduleMisfirePolicyConfig.RunOnce,
            ConcurrencyPolicy = ScheduleConcurrencyPolicyConfig.SkipIfRunning,
        }, "graph-scheduled-installed.timer", 1, "graph.schedule.manage", "graph.schedule.materialize");
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddHPDBase(builder => builder
            .AddGraphPersistence()
            .AddScheduledGraphActivation(definition, schedule));

        await using ServiceProvider provider = services.BuildServiceProvider();
        BaseSession session = provider.GetRequiredService<IBaseSessionFactory>().For(new PrincipalContext
        {
            AuthenticationState = PrincipalAuthenticationState.System,
            SubjectId = "graph-test",
        });

        session.Activations.Get(definition.Registration.Identity).Should().NotBeNull();
        session.Activations.Get(definition.ResumeRegistration.Identity).Should().NotBeNull();
        session.Activations.Get(definition.PollingResumeRegistration.Identity).Should().NotBeNull();
        session.Activations.Get(definition.OperatorResumeRegistration.Identity).Should().NotBeNull();
        session.Activations.GetSchedule(schedule.Identity).Should().NotBeNull();
    }

    // A graph of two steps; what each step does on each call is given by the test.
    private static GraphConfig Steps(string id) => new GraphConfigExporter().Export(new GraphBuilder()
        .WithId(id).WithName(id)
        .AddHandlerNode("a", "a", "a")
        .AddHandlerNode("b", "b", "b")
        .AddEdge("START", "a").AddEdge("a", "b").AddEdge("b", "END")
        .Build());

    private sealed class Step(string name, ConcurrentDictionary<string, int> runs, Func<int, NodeExecutionResult> body)
        : IGraphNodeHandler<GraphContext>
    {
        public string HandlerName => name;

        public Task<NodeExecutionResult> ExecuteAsync(GraphContext context, HandlerInputs inputs, CancellationToken cancellationToken = default) =>
            Task.FromResult(body(runs.AddOrUpdate(name, 1, (_, count) => count + 1)));
    }

    private static NodeExecutionResult Done() => NodeExecutionResult.Success.Single(
        new Dictionary<string, object> { ["output"] = "done" }, TimeSpan.Zero, new NodeExecutionMetadata());

    private static Action<IServiceCollection> Handlers(
        ConcurrentDictionary<string, int> runs, Func<int, NodeExecutionResult>? a = null, Func<int, NodeExecutionResult>? b = null) =>
        services =>
        {
            services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("a", runs, a ?? (_ => Done())));
            services.AddSingleton<IGraphNodeHandler<GraphContext>>(new Step("b", runs, b ?? (_ => Done())));
        };

    private static BaseMutationRequestIdentity Request(string name) => BaseMutationRequestIdentity.Create(
        "graph-test", "enqueue", name, BaseMutationRequestFingerprint.Create(SHA256.HashData(Encoding.UTF8.GetBytes(name))));

    private static async Task<BaseActivationDispatchResult> RunAsync(
        BaseSession session,
        BaseActivationHandlerRegistration<BaseGraphActivationInput, BaseGraphActivationResult> registration,
        BaseGraphActivationInput input,
        string request)
    {
        OperationResult<BaseActivationEnqueueResult> enqueued =
            await session.Activations.Get(registration.Identity).EnqueueAsync(input, Request(request));
        enqueued.IsSuccess().Should().BeTrue(enqueued.Error?.Code + ":" + enqueued.Error?.Message);
        OperationResult<BaseActivationDispatchResult> dispatched =
            await session.Activations.GetWorker(registration.Identity).RunOneAsync();
        dispatched.IsSuccess().Should().BeTrue(dispatched.Error?.Code + ":" + dispatched.Error?.Message);
        dispatched.Value!.Empty.Should().BeFalse();
        return dispatched.Value;
    }

    private static readonly byte[] EmptyInput = "{}"u8.ToArray();

    [Fact(Timeout = 60_000)]
    public async Task An_activation_journals_its_execution_in_HPD_Base_as_it_runs()
    {
        var runs = new ConcurrentDictionary<string, int>();
        BaseGraphActivationDefinition definition = BaseGraphActivationRegistration.Create(
            Steps("graph-journal"), 1, Grants(), Limits(), []);
        await using ServiceProvider provider = await BaseGraphTestHost.CreateAsync(
            Handlers(runs), builder => builder.AddGraphActivation(definition));
        BaseSession session = BaseGraphTestHost.Session(provider);

        BaseActivationDispatchResult dispatched = await RunAsync(
            session, definition.Registration, definition.CreateInput("exec-1", EmptyInput), "start");

        dispatched.State.Should().Be(BaseActivationState.Succeeded);
        var store = new BaseGraphJournalStore(provider.GetRequiredService<IBaseSessionFactory>());
        IReadOnlyList<GraphJournalEntry> journal = await store.ReadAsync("exec-1");
        journal[0].Should().BeOfType<ExecutionStartedEntry>().Which.GraphId.Should().Be("graph-journal");
        journal.OfType<NodeSettledEntry>().Select(entry => entry.NodePath).Should().Equal("a", "b");
        journal[^1].Should().BeOfType<ExecutionEndedEntry>().Which.Status.Should().Be(GraphExecutionStatus.Succeeded);
        (await store.ListUnfinishedAsync()).Should().BeEmpty();
    }

    [Fact(Timeout = 60_000)]
    public async Task An_execution_that_stopped_after_some_entries_resumes_through_an_activation()
    {
        var runs = new ConcurrentDictionary<string, int>();
        BaseGraphActivationDefinition definition = BaseGraphActivationRegistration.Create(
            Steps("graph-crash"), 1, Grants(), Limits(), []);
        // The first run of b ends the activation mid-body, as a worker that died would: b is journaled as started,
        // and the journal does not end.
        await using ServiceProvider provider = await BaseGraphTestHost.CreateAsync(
            Handlers(runs, b: call => call == 1 ? throw new OperationCanceledException("worker lost") : Done()),
            builder => builder.AddGraphActivation(definition));
        BaseSession session = BaseGraphTestHost.Session(provider);
        var store = new BaseGraphJournalStore(provider.GetRequiredService<IBaseSessionFactory>());

        BaseActivationDispatchResult first = await RunAsync(
            session, definition.Registration, definition.CreateInput("exec-crash", EmptyInput), "start");

        first.State.Should().Be(BaseActivationState.RetryPending, "an interrupted execution is retried");
        IReadOnlyList<GraphJournalEntry> abandoned = await store.ReadAsync("exec-crash");
        abandoned.Select(entry => entry.GetType().Name).Should().Equal(
            nameof(ExecutionStartedEntry), nameof(NodeStartedEntry), nameof(NodeSettledEntry), nameof(NodeStartedEntry));
        (await store.ListUnfinishedAsync()).Should().ContainSingle().Which.ExecutionId.Should().Be("exec-crash");

        BaseActivationDispatchResult resumed = await RunAsync(
            session, definition.OperatorResumeRegistration,
            definition.CreateInput("exec-crash", EmptyInput, journalLength: abandoned.Count), "resume");

        resumed.State.Should().Be(BaseActivationState.Succeeded);
        runs["a"].Should().Be(1, "a settled before the execution stopped");
        runs["b"].Should().Be(2, "b was running, and a handler node runs again");
        IReadOnlyList<GraphJournalEntry> journal = await store.ReadAsync("exec-crash");
        journal.Take(abandoned.Count).Select(entry => entry.Sequence).Should().Equal(
            abandoned.Select(entry => entry.Sequence), "resume appends to the journal it read");
        journal[^1].Should().BeOfType<ExecutionEndedEntry>().Which.Status.Should().Be(GraphExecutionStatus.Succeeded);
        (await store.ListUnfinishedAsync()).Should().BeEmpty();
    }

    [Fact(Timeout = 60_000)]
    public async Task A_continuation_that_names_more_entries_than_the_journal_holds_is_refused()
    {
        var runs = new ConcurrentDictionary<string, int>();
        BaseGraphActivationDefinition definition = BaseGraphActivationRegistration.Create(
            Steps("graph-missing"), 1, Grants(), Limits(), []);
        await using ServiceProvider provider = await BaseGraphTestHost.CreateAsync(
            Handlers(runs), builder => builder.AddGraphActivation(definition));

        BaseActivationDispatchResult dispatched = await RunAsync(
            BaseGraphTestHost.Session(provider), definition.ResumeRegistration,
            definition.CreateInput("exec-missing", EmptyInput, journalLength: 3), "resume");

        dispatched.State.Should().Be(BaseActivationState.Exhausted);
        runs.Should().BeEmpty();
    }

    [Fact(Timeout = 60_000)]
    public async Task A_second_activation_cannot_claim_an_execution_whose_lease_is_live()
    {
        var runs = new ConcurrentDictionary<string, int>();
        BaseGraphActivationDefinition definition = BaseGraphActivationRegistration.Create(
            Steps("graph-claimed"), 1, Grants(), Limits(), []);
        await using ServiceProvider provider = await BaseGraphTestHost.CreateAsync(
            Handlers(runs), builder => builder.AddGraphActivation(definition));
        var store = new BaseGraphJournalStore(provider.GetRequiredService<IBaseSessionFactory>());
        GraphJournalClaim? held = await store.ClaimAsync(
            "exec-claimed", "hpd.base.activation:another:1", TimeSpan.FromMinutes(5));
        held.Should().NotBeNull();

        BaseActivationDispatchResult dispatched = await RunAsync(
            BaseGraphTestHost.Session(provider), definition.Registration,
            definition.CreateInput("exec-claimed", EmptyInput), "start");

        dispatched.State.Should().Be(BaseActivationState.RetryPending, "it is retried once the lease lapses");
        runs.Should().BeEmpty();
        (await store.ReadAsync("exec-claimed")).Should().BeEmpty();
        (await store.RenewAsync(held!, TimeSpan.FromMinutes(5))).Should().NotBeNull("the holder keeps its claim");
    }

    [Fact(Timeout = 60_000)]
    public async Task Deleting_an_owner_deletes_the_executions_its_activations_journaled()
    {
        var runs = new ConcurrentDictionary<string, int>();
        BaseGraphActivationDefinition definition = BaseGraphActivationRegistration.Create(
            Steps("graph-owned"), 1, Grants(), Limits(), []);
        await using ServiceProvider provider = await BaseGraphTestHost.CreateAsync(
            Handlers(runs, b: call => call == 3 ? throw new OperationCanceledException("worker lost") : Done()),
            builder => builder.AddGraphActivation(definition));
        BaseSession session = BaseGraphTestHost.Session(provider);
        var store = new BaseGraphJournalStore(provider.GetRequiredService<IBaseSessionFactory>());

        // The third is interrupted, and left unfinished. It runs last so that its retry cannot be the activation a
        // later dispatch picks up.
        await RunAsync(session, definition.Registration, definition.CreateInput("exec-s1-b", EmptyInput, ownerKey: "s1"), "b");
        await RunAsync(session, definition.Registration, definition.CreateInput("exec-s2", EmptyInput, ownerKey: "s2"), "c");
        await RunAsync(session, definition.Registration, definition.CreateInput("exec-s1-a", EmptyInput, ownerKey: "s1"), "a");

        (await store.ListUnfinishedAsync("s1")).Select(execution => execution.ExecutionId).Should().Equal("exec-s1-a");
        await store.DeleteOwnedAsync("s1");

        (await store.ReadAsync("exec-s1-a")).Should().BeEmpty("unfinished executions are deleted too");
        (await store.ReadAsync("exec-s1-b")).Should().BeEmpty();
        (await store.ReadAsync("exec-s2")).Should().NotBeEmpty();
        (await store.ReadAsync("exec-s2"))[0].Should().BeOfType<ExecutionStartedEntry>().Which.OwnerKey.Should().Be("s2");
    }

    [Fact(Timeout = 60_000)]
    public async Task A_suspended_execution_schedules_its_continuation_which_resumes_it_from_the_journal()
    {
        var runs = new ConcurrentDictionary<string, int>();
        var time = new ManualTime();
        BaseGraphActivationDefinition definition = BaseGraphActivationRegistration.Create(
            Steps("graph-suspend"), 1, Grants(), Limits(), []);
        await using ServiceProvider provider = await BaseGraphTestHost.CreateAsync(
            Handlers(runs, b: call => call == 1 ? NodeExecutionResult.Suspended.ForExternalTask("wait", message: "waiting") : Done()),
            builder => builder.AddGraphActivation(definition),
            time);
        BaseSession session = BaseGraphTestHost.Session(provider);
        var store = new BaseGraphJournalStore(provider.GetRequiredService<IBaseSessionFactory>());

        BaseActivationDispatchResult suspended = await RunAsync(
            session, definition.Registration, definition.CreateInput("exec-wait", EmptyInput), "start");

        suspended.State.Should().Be(BaseActivationState.Succeeded);
        (await store.ReadAsync("exec-wait")).OfType<NodeSuspendedEntry>().Should().ContainSingle()
            .Which.Token.Should().Be("wait");

        time.Advance(TimeSpan.FromMinutes(2));
        OperationResult<BaseActivationDispatchResult> continued =
            await session.Activations.GetWorker(definition.ResumeRegistration.Identity).RunOneAsync();

        continued.IsSuccess().Should().BeTrue(continued.Error?.Code);
        continued.Value!.Empty.Should().BeFalse("the continuation was scheduled with the suspension");
        continued.Value.State.Should().Be(BaseActivationState.Succeeded);
        runs["a"].Should().Be(1);
        runs["b"].Should().Be(2);
        (await store.ReadAsync("exec-wait"))[^1].Should().BeOfType<ExecutionEndedEntry>()
            .Which.Status.Should().Be(GraphExecutionStatus.Succeeded);
    }

    private sealed class ManualTime : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now += by;
    }

    private static GraphConfig Graph(string id, string version, string description) => new()
    {
        GraphId = id,
        GraphVersion = version,
        Name = id,
        Description = description,
        Nodes = new Dictionary<string, NodeConfig>(StringComparer.Ordinal),
        Edges = [],
    };

    private static BaseActivationGrantSet Grants() => new()
    {
        Enqueue = "graph.enqueue", Observe = "graph.observe", Claim = "graph.claim",
        Execute = "graph.execute", Renew = "graph.renew", Complete = "graph.complete",
        Fail = "graph.fail", Yield = "graph.yield", Cancel = "graph.cancel", Inspect = "graph.inspect",
        Replay = "graph.replay", Migrate = "graph.migrate", Reconcile = "graph.reconcile",
        Retry = "graph.retry", Dispose = "graph.dispose", Remove = "graph.remove", Repair = "graph.repair",
    };

    private static BaseActivationLimits Limits() => new()
    {
        MaximumInputBytes = 1_048_576,
        MaximumResultBytes = 65_536,
        MaximumAttempts = 3, MaximumYields = 0,
        MaximumRenewalsPerSlice = 128,
        MaximumChildrenPerSlice = 128,
        MaximumLineageDepth = 32,
        LeaseDuration = TimeSpan.FromMinutes(1),
        HandlerTimeout = TimeSpan.FromMinutes(30),
        Provider = new BaseActivationExecutionLimits
        {
            MaximumCandidates = 64, MaximumInputBytes = 1_048_576, MaximumResultBytes = 65_536,
            MaximumEvidenceBytes = 1_048_576, MaximumTransientBytes = 4_194_304,
            MaximumReadIntervals = 64, MaximumIndexOperations = 512,
            AcquisitionTimeout = TimeSpan.FromSeconds(5), TransactionTimeout = TimeSpan.FromSeconds(30),
            CommitObservationTimeout = TimeSpan.FromSeconds(30), ReceiptResolutionTimeout = TimeSpan.FromSeconds(30),
        },
        AtomicCreation = new BaseAtomicMutationExecutionLimits
        {
            MaximumItems = 256, MaximumQueryNodes = 2_048, MaximumQueryDepth = 64,
            MaximumLiteralValues = 2_048, MaximumSelectedRecords = 256, MaximumProducedMutations = 256,
            MaximumQueryExecutions = 1, MaximumPreviousStateRequirements = 256,
            MaximumSelectedBytes = 1_048_576, MaximumEvidenceBytes = 1_048_576,
            MaximumTransientBytes = 4_194_304, MaximumReadIntervals = 256, MaximumSubjectValidations = 256,
            MaximumAuthorityReads = 512, MaximumRequestBytes = 1_048_576, MaximumResultBytes = 1_048_576,
            MaximumReceiptBytes = 1_048_576, MaximumWrittenBytes = 4_194_304, MaximumFactBytes = 4_194_304,
            MaximumJournalBytes = 4_194_304, MaximumGenerationBytes = 1_048_576,
            MaximumRelationChecks = 256, MaximumUniqueConstraintChecks = 256,
            MaximumGenerationReads = 256, MaximumGenerationComparisons = 256, MaximumGenerationIncrements = 256,
            MaximumGuardNodes = 2_048, MaximumGuardDepth = 64, MaximumStatements = 512,
            MaximumBranches = 64, MaximumExpressionNodes = 2_048,
            MaximumRecordCaptures = 256, MaximumRelationTargetCaptures = 256,
            MaximumRetirementProjections = 256, MaximumRetirementBarrierReads = 256,
            MaximumRetirementAcknowledgementReads = 256, MaximumRetirementPublications = 256,
            MaximumRetirementEvidenceBytes = 1_048_576, MaximumRetirementPublicationBytes = 1_048_576,
            Deadlines = new BaseAtomicMutationDeadlines
            {
                AcquisitionTimeout = TimeSpan.FromSeconds(5), TransactionTimeout = TimeSpan.FromSeconds(30),
                CommitObservationTimeout = TimeSpan.FromSeconds(30), ReceiptResolutionTimeout = TimeSpan.FromSeconds(30),
            },
        },
    };
}
