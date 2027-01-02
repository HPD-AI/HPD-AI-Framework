// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using HPD.Agent;
using HPD.Agent.Serialization;
using HPD.Agent.Stores.HpdBase;
using HPD.Base;
using HPD.Base.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using System.Reflection;
using System.Text.Json;

namespace HPD.Agent.Stores.HpdBase.Tests;

public sealed class HpdBaseSessionStoreTests
{
    [Fact]
    public async Task SessionStore_RoundTripsMetadataAndPreparedSessionCollision()
    {
        string database = TemporaryDatabase();
        try
        {
            await using ServiceProvider provider = await CreateProviderAsync(database);
            ISessionStore store = provider.GetRequiredService<ISessionStore>();
            var session = new Session("session-a");
            session.AddMetadata("project", "alpha");
            session.MiddlewareState["mode"] = "test";

            (await store.TryCreateSessionAsync(session)).Should().BeTrue();
            (await store.TryCreateSessionAsync(new Session("session-a"))).Should().BeFalse();
            (await store.ListSessionIdsAsync()).Should().Equal("session-a");

            Session loaded = (await store.LoadSessionAsync("session-a"))!;
            loaded.Metadata["project"].Should().BeOfType<JsonElement>()
                .Which.GetString().Should().Be("alpha");
            loaded.MiddlewareState["mode"].Should().Be("test");

            await store.DeleteSessionAsync("session-a");
            (await store.LoadSessionAsync("session-a")).Should().BeNull();
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Fact]
    public async Task SessionStore_AppendsReadsAndSurvivesRestart()
    {
        string database = TemporaryDatabase();
        ThreadKey thread = new("session-durable", "main");
        try
        {
            await using (ServiceProvider first = await CreateProviderAsync(database))
            {
                ISessionStore store = first.GetRequiredService<ISessionStore>();
                await store.SaveSessionAsync(new Session("session-durable"));

                ThreadEventAppendResult firstAppend = await store.AppendThreadEventsAsync(
                    thread,
                    [Created(thread)]);
                firstAppend.CurrentCursor.Should().Be(new ThreadJournalCursor(1));
                (await store.GetThreadEventHeadAsync(thread))
                    .Should().BeEquivalentTo(new ThreadEventHead(1, firstAppend.CommittedEvents[0].Timestamp));

                await Assert.ThrowsAsync<ThreadAppendConflictException>(async () =>
                    await store.AppendThreadEventsAsync(
                        thread,
                        [Started(thread, "message-1")],
                        new ThreadAppendCondition(ThreadJournalCursor.Start)));

                ThreadEventAppendResult secondAppend = await store.AppendThreadEventsAsync(
                    thread,
                    [Started(thread, "message-1")],
                    new ThreadAppendCondition(firstAppend.CurrentCursor));
                secondAppend.CurrentCursor.Should().Be(new ThreadJournalCursor(2));
                (await store.GetThreadAsync(thread))!.MessageCount.Should().Be(1);
            }

            await using ServiceProvider restarted = await CreateProviderAsync(database);
            ISessionStore restartedStore = restarted.GetRequiredService<ISessionStore>();
            var events = await ReadAllAsync(
                restartedStore.ReadThreadEventsAsync(
                    thread,
                    new ThreadEventReadRequest(ThreadJournalCursor.Start)));
            events.Select(static value => value.ThreadSequenceNumber)
                .Should().Equal(1, 2);
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Fact]
    public async Task SessionStore_RemembersInputReceiptsWithinRetentionAcrossRestart()
    {
        string database = TemporaryDatabase();
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var retention = new InputReceiptRetention(TimeSpan.FromHours(1), 2);
        try
        {
            await using (ServiceProvider first = await CreateProviderAsync(database))
            {
                ISessionStore store = first.GetRequiredService<ISessionStore>();
                (await store.RecordInputReceiptAsync("s", new InputReceipt("k1", t0, "Accepted"), retention)).Recorded.Should().BeTrue();
                InputReceiptRecording repeat = await store.RecordInputReceiptAsync("s", new InputReceipt("k1", t0.AddMinutes(1)), retention);
                repeat.Recorded.Should().BeFalse();
                repeat.Receipt.ReceivedAt.Should().Be(t0);
                repeat.Receipt.Result.Should().Be("Accepted");
                (await store.RecordInputReceiptAsync("other", new InputReceipt("k1", t0), retention)).Recorded.Should().BeTrue();
            }

            await using ServiceProvider restarted = await CreateProviderAsync(database);
            ISessionStore reopened = restarted.GetRequiredService<ISessionStore>();
            InputReceiptRecording afterRestart = await reopened.RecordInputReceiptAsync("s", new InputReceipt("k1", t0.AddMinutes(2)), retention);
            afterRestart.Recorded.Should().BeFalse();
            afterRestart.Receipt.Result.Should().Be("Accepted");

            // Outside the window the key is new again.
            (await reopened.RecordInputReceiptAsync("s", new InputReceipt("k1", t0.AddHours(2)), retention)).Recorded.Should().BeTrue();

            // Past the cap the oldest goes first.
            await reopened.RecordInputReceiptAsync("s", new InputReceipt("a", t0.AddHours(2).AddMinutes(1)), retention);
            await reopened.RecordInputReceiptAsync("s", new InputReceipt("b", t0.AddHours(2).AddMinutes(2)), retention);
            (await reopened.RecordInputReceiptAsync("s", new InputReceipt("k1", t0.AddHours(2).AddMinutes(3)), retention)).Recorded.Should().BeTrue();

            await reopened.DeleteSessionAsync("other");
            (await reopened.RecordInputReceiptAsync("other", new InputReceipt("k1", t0.AddMinutes(3)), retention)).Recorded.Should().BeTrue();
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionStore_AReceiptThatCouldNotBeWritten_IsNotADuplicate(bool replacesAnExpiredOne)
    {
        await WithFaultsAsync(async (store, faults) =>
        {
            if (replacesAnExpiredOne)
                await store.RecordInputReceiptAsync("s", new InputReceipt("k", ReceivedAt.AddDays(-1)), ReceiptRetention);

            faults.Writes = static async write =>
            {
                await Task.Yield();
                return Failed(BaseMutationErrorCodes.TransactionConflict, ErrorCategory.Conflict, OperationStatus.Conflict);
            };
            Func<Task> record = async () => await store.RecordInputReceiptAsync("s", new InputReceipt("k", ReceivedAt), ReceiptRetention);
            (await record.Should().ThrowAsync<BaseOperationException>()).Which.Error.Code.Should().Be(BaseMutationErrorCodes.TransactionConflict);

            faults.Writes = null;
            (await store.RecordInputReceiptAsync("s", new InputReceipt("k", ReceivedAt.AddMinutes(1)), ReceiptRetention)).Recorded.Should().BeTrue();
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task SessionStore_AReceiptWithAnUnknownOutcome_IsRecorded(bool replacesAnExpiredOne, bool committed)
    {
        await WithFaultsAsync(async (store, faults) =>
        {
            if (replacesAnExpiredOne)
                await store.RecordInputReceiptAsync("s", new InputReceipt("k", ReceivedAt.AddDays(-1)), ReceiptRetention);

            faults.ReplacesOnly = replacesAnExpiredOne;
            faults.Writes = async write =>
            {
                faults.Writes = null;
                if (committed)
                    (await write()).IsSuccess().Should().BeTrue();
                return Failed(BaseMutationErrorCodes.BatchIndeterminate, ErrorCategory.Store, OperationStatus.StoreError);
            };
            (await store.RecordInputReceiptAsync("s", new InputReceipt("k", ReceivedAt, "first"), ReceiptRetention)).Recorded.Should().BeTrue();

            var repeat = await store.RecordInputReceiptAsync("s", new InputReceipt("k", ReceivedAt.AddTicks(1), "second"), ReceiptRetention);
            repeat.Recorded.Should().BeFalse();
            repeat.Receipt.Result.Should().Be("first");
        });
    }

    [Fact]
    public async Task SessionStore_AReceiptWhoseOutcomeStaysUnknown_SaysThatARetryMayBeADuplicate()
    {
        await WithFaultsAsync(async (store, faults) =>
        {
            faults.Writes = _ => ValueTask.FromResult(Failed(BaseMutationErrorCodes.BatchIndeterminate, ErrorCategory.Store, OperationStatus.StoreError));
            Func<Task> record = async () => await store.RecordInputReceiptAsync("s", new InputReceipt("k", ReceivedAt), ReceiptRetention);
            var error = (await record.Should().ThrowAsync<InvalidOperationException>().WithMessage("*'k'*duplicate*")).Which;
            error.InnerException.Should().BeOfType<BaseOperationException>();
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionStore_AReceiptAnotherWriterRecordedFirst_IsADuplicate(bool outcomeUnknown)
    {
        await WithFaultsAsync(async (store, faults) =>
        {
            faults.Writes = async write =>
            {
                faults.Writes = null;
                (await store.RecordInputReceiptAsync("s", new InputReceipt("k", ReceivedAt.AddTicks(-1), "winner"), ReceiptRetention)).Recorded.Should().BeTrue();
                return outcomeUnknown
                    ? Failed(BaseMutationErrorCodes.BatchIndeterminate, ErrorCategory.Store, OperationStatus.StoreError)
                    : await write();
            };
            var recording = await store.RecordInputReceiptAsync("s", new InputReceipt("k", ReceivedAt, "loser"), ReceiptRetention);
            recording.Recorded.Should().BeFalse();
            recording.Receipt.Result.Should().Be("winner");
        });
    }

    [Fact]
    public async Task SessionStore_AFailedCleanUpOfOldReceipts_DoesNotFailTheNewOne()
    {
        await WithFaultsAsync(async (store, faults) =>
        {
            faults.FailLists = true;
            (await store.RecordInputReceiptAsync("s", new InputReceipt("k", ReceivedAt), ReceiptRetention)).Recorded.Should().BeTrue();
        });
    }

    private static readonly DateTimeOffset ReceivedAt = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly InputReceiptRetention ReceiptRetention = new(TimeSpan.FromHours(1), 100);

    private static async Task WithFaultsAsync(Func<ISessionStore, FaultyRecordRuntime, Task> test)
    {
        string database = TemporaryDatabase();
        try
        {
            FaultyRecordRuntime? faults = null;
            await using ServiceProvider provider = await CreateProviderAsync(
                database, runtime => FaultyRecordRuntime.Over(runtime, out faults));
            ISessionStore store = provider.GetRequiredService<ISessionStore>();
            await test(store, faults!);
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    private static OperationResult<RecordEnvelope> Failed(string code, ErrorCategory category, OperationStatus status) => new()
    {
        Status = status,
        Error = new BaseError { Code = code, Message = "Test failure.", Category = category },
    };

    /// <summary>Passes everything on, except the record writes and lists a test takes over.</summary>
    public class FaultyRecordRuntime : DispatchProxy
    {
        private IBaseRecordRuntime _inner = null!;

        /// <summary>Answers creates and replaces instead of the real runtime, which its argument calls.</summary>
        internal Func<Func<ValueTask<OperationResult<RecordEnvelope>>>, ValueTask<OperationResult<RecordEnvelope>>>? Writes { get; set; }
        internal bool ReplacesOnly { get; set; }
        internal bool FailLists { get; set; }

        internal static IBaseRecordRuntime Over(IBaseRecordRuntime inner, out FaultyRecordRuntime faults)
        {
            var proxy = Create<IBaseRecordRuntime, FaultyRecordRuntime>();
            faults = (FaultyRecordRuntime)(object)proxy;
            faults._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            object? Real() => method!.Invoke(_inner, args);
            if (Writes is { } writes && (method!.Name == nameof(IBaseRecordRuntime.ReplaceAsync) ||
                method.Name == nameof(IBaseRecordRuntime.CreateAsync) && !ReplacesOnly))
                return writes(() => (ValueTask<OperationResult<RecordEnvelope>>)Real()!);
            if (method!.Name == nameof(IBaseRecordRuntime.ListAsync) && FailLists)
                return ValueTask.FromResult(new OperationResult<RecordPage>
                {
                    Status = OperationStatus.StoreError,
                    Error = new BaseError { Code = "test.list", Message = "Test failure.", Category = ErrorCategory.Store },
                });
            return Real();
        }
    }

    [Fact]
    public async Task SessionStore_ListsOneAgentsExecutionStartsAndFollowsDeletion()
    {
        string database = TemporaryDatabase();
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        ThreadKey a = new("session-a", "main");
        ThreadKey b = new("session-a", "side");
        ThreadKey c = new("session-b", "main");
        try
        {
            await using (ServiceProvider first = await CreateProviderAsync(database))
            {
                ISessionStore store = first.GetRequiredService<ISessionStore>();
                await store.SaveSessionAsync(new Session("session-a"));
                await store.SaveSessionAsync(new Session("session-b"));
                await StartAsync(store, a, "run-1", "writer", t0);
                await StartAsync(store, a, "run-2", "reviewer", t0.AddMinutes(1));
                await StartAsync(store, b, "run-3", "writer", t0.AddMinutes(2));
                await StartAsync(store, c, "run-4", "writer", t0.AddMinutes(3));
            }

            await using ServiceProvider restarted = await CreateProviderAsync(database);
            ISessionStore reopened = restarted.GetRequiredService<ISessionStore>();
            (await ExecutionIdsAsync(reopened, new ThreadExecutionQuery("writer")))
                .Should().Equal("run-4", "run-3", "run-1");
            (await ExecutionIdsAsync(reopened, new ThreadExecutionQuery("writer", "session-a")))
                .Should().Equal("run-3", "run-1");
            (await ExecutionIdsAsync(reopened, new ThreadExecutionQuery("writer", MaxCount: 2)))
                .Should().Equal("run-4", "run-3");
            (await ExecutionIdsAsync(reopened, new ThreadExecutionQuery("reviewer")))
                .Should().Equal("run-2");
            (await StartsAsync(reopened, new ThreadExecutionQuery("writer", "session-b")))
                .Should().Equal(new ThreadExecutionStart("run-4", "writer", c, t0.AddMinutes(3)));

            await reopened.DeleteThreadAsync(b.SessionId, b.ThreadId);
            (await ExecutionIdsAsync(reopened, new ThreadExecutionQuery("writer")))
                .Should().Equal("run-4", "run-1");
            await reopened.DeleteSessionAsync("session-b");
            (await ExecutionIdsAsync(reopened, new ThreadExecutionQuery("writer")))
                .Should().Equal("run-1");
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Fact]
    public async Task SessionStore_KeepsTheModelsOfAnExecutionAcrossARestart()
    {
        string database = TemporaryDatabase();
        var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        ThreadKey thread = new("session-models", "main");
        try
        {
            await using (ServiceProvider first = await CreateProviderAsync(database))
            {
                ISessionStore store = first.GetRequiredService<ISessionStore>();
                await store.SaveSessionAsync(new Session(thread.SessionId));
                await StartAsync(store, thread, "run-1", "writer", t0);
                await store.AppendThreadEventsAsync(thread,
                [
                    ModelCall("openai", "gpt-a"),
                    ModelCall("anthropic", "claude"),
                    ModelCall("openai", "gpt-a"),
                    new ThreadExecutionFinishedEvent("run-1", "writer", ThreadExecutionOutcome.Succeeded, t0.AddMinutes(1))
                        { SessionId = thread.SessionId, ThreadId = thread.ThreadId }
                ]);
            }

            await using ServiceProvider restarted = await CreateProviderAsync(database);
            await using AgentRuntime runtime = await new AgentRuntimeBuilder()
                .WithEventComposition(EventComposition.Value)
                .WithSessionStore(restarted.GetRequiredService<ISessionStore>())
                .BuildAsync();
            IReadOnlyList<ThreadExecution> executions = (await runtime.Executions.ListAsync(thread))!;

            executions.Should().ContainSingle().Which.Models.Should().Equal(
                new ThreadExecutionModel("openai", "gpt-a"), new ThreadExecutionModel("anthropic", "claude"));
        }
        finally
        {
            ClearDatabase(database);
        }

        AgentEvent ModelCall(string provider, string model) => new AgentTurnFinishedEvent(
            "turn-1", 0, Guid.NewGuid().ToString("N"), null, 1, HPD.Agent.Providers.ProviderClientFamily.Chat,
            ProviderOperationOutcome.Succeeded, null, provider, model, null, ProviderAttemptKind.Initial, null)
        {
            SessionId = thread.SessionId,
            ThreadId = thread.ThreadId,
            ThreadExecutionId = "run-1"
        };
    }

    [Fact]
    public async Task AppendedUserMessage_IsKeptAcrossARestart_AndWrittenOnce()
    {
        string database = TemporaryDatabase();
        try
        {
            ThreadKey thread;
            await using (ServiceProvider first = await CreateProviderAsync(database))
            {
                await using AgentRuntime runtime = await RuntimeAsync(first);
                thread = (await runtime.CreateSessionAsync()).Key;
                await runtime.AppendUserMessageAsync(thread, Said());
            }

            await using ServiceProvider restarted = await CreateProviderAsync(database);
            await using AgentRuntime again = await RuntimeAsync(restarted);
            await again.AppendUserMessageAsync(thread, Said());
            HPD.Agent.Thread kept = (await again.SessionStore.ProjectThreadAsync(
                thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory))!;
            kept.Messages.Should().ContainSingle().Which.Text.Should().Be("last words");
        }
        finally
        {
            ClearDatabase(database);
        }

        static Microsoft.Extensions.AI.ChatMessage Said() =>
            new(Microsoft.Extensions.AI.ChatRole.User, "last words") { MessageId = "m1" };

        static Task<AgentRuntime> RuntimeAsync(ServiceProvider provider) => new AgentRuntimeBuilder()
            .WithEventComposition(EventComposition.Value)
            .WithSessionStore(provider.GetRequiredService<ISessionStore>())
            .AddAgent("agent", new AgentConfig { Name = "agent" }, isDefault: true)
            .BuildAsync();
    }

    private static async Task StartAsync(
        ISessionStore store, ThreadKey thread, string executionId, string agentId, DateTimeOffset startedAt)
    {
        if (await store.GetThreadAsync(thread) is null)
            await store.AppendThreadEventsAsync(thread, [Created(thread)]);
        await store.AppendThreadEventsAsync(
            thread,
            [new ThreadExecutionStartedEvent(executionId, agentId, startedAt)
                { SessionId = thread.SessionId, ThreadId = thread.ThreadId }]);
    }

    private static async Task<string[]> ExecutionIdsAsync(ISessionStore store, ThreadExecutionQuery query)
        => (await StartsAsync(store, query)).Select(static start => start.ThreadExecutionId).ToArray();

    private static async Task<List<ThreadExecutionStart>> StartsAsync(ISessionStore store, ThreadExecutionQuery query)
    {
        var starts = new List<ThreadExecutionStart>();
        await foreach (ThreadExecutionStart start in store.ListExecutionStartsAsync(query))
            starts.Add(start);
        return starts;
    }

    [Fact]
    public async Task SessionStore_ObservesFutureEventsAndThreadDeletion()
    {
        string database = TemporaryDatabase();
        ThreadKey thread = new("session-observe", "main");
        try
        {
            await using ServiceProvider provider = await CreateProviderAsync(database);
            ISessionStore store = provider.GetRequiredService<ISessionStore>();
            await store.SaveSessionAsync(new Session("session-observe"));
            ThreadEventAppendResult initial = await store.AppendThreadEventsAsync(
                thread,
                [Created(thread)]);

            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var observed = new List<ThreadEventBatch>();
            Task reader = Task.Run(async () =>
            {
                await foreach (ThreadEventBatch batch in store.ObserveThreadEventsAsync(
                                   thread,
                                   initial.CurrentCursor,
                                   new ThreadObservationOptions(8),
                                   cancellation.Token))
                {
                    observed.Add(batch);
                    if (observed.Sum(static value => value.Events.Count) >= 1)
                        return;
                }
            });

            await Task.Delay(100);
            await store.AppendThreadEventsAsync(thread, [Started(thread, "future")]);
            await reader.WaitAsync(TimeSpan.FromSeconds(5));
            observed.Should().ContainSingle();
            observed[0].Events.Should().ContainSingle()
                .Which.Should().BeOfType<TextMessageStartEvent>();

            await store.DeleteThreadAsync(thread.SessionId, thread.ThreadId);
            (await store.GetThreadAsync(thread)).Should().BeNull();
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Fact]
    public async Task SessionStore_StagesFinalizesAndRecoversStreamingDeltas()
    {
        string database = TemporaryDatabase();
        ThreadKey thread = new("session-deltas", "main");
        try
        {
            await using ServiceProvider provider = await CreateProviderAsync(database);
            IThreadDeltaStore store =
                (IThreadDeltaStore)provider.GetRequiredService<ISessionStore>();
            await provider.GetRequiredService<ISessionStore>()
                .AppendThreadEventsAsync(thread, [Created(thread)]);

            await store.StageThreadDeltaAsync(thread, Delta(thread, "message-1", "hello "));
            await store.StageThreadDeltaAsync(thread, Delta(thread, "message-1", "world"));
            ThreadEventAppendResult finalized =
                await store.FinalizeThreadDeltasAsync(
                    thread,
                    End(thread, "message-1"));
            finalized.CommittedEvents.Should().HaveCount(2);
            finalized.CommittedEvents[0].Should().BeOfType<TextDeltaEvent>()
                .Which.Text.Should().Be("hello world");
            finalized.CommittedEvents[1].Should().BeOfType<TextMessageEndEvent>();

            await store.StageThreadDeltaAsync(thread, Delta(thread, "message-2", "recover "));
            await store.StageThreadDeltaAsync(thread, Delta(thread, "message-2", "me"));
            await store.RecoverThreadDeltasAsync(thread);
            ThreadEventHead afterRecovery =
                (await ((ISessionStore)store).GetThreadEventHeadAsync(thread))!;
            afterRecovery.ThreadSequenceNumber.Should().Be(5);

            await store.RecoverThreadDeltasAsync(thread);
            (await ((ISessionStore)store).GetThreadEventHeadAsync(thread))!
                .ThreadSequenceNumber.Should().Be(5);
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    /// <summary>More than one page of the database, which gives no cursor as long as no key for cursors was set up.</summary>
    [Fact]
    public async Task SessionStore_ReadsALongThread_AndEverySession()
    {
        string database = TemporaryDatabase();
        try
        {
            await using ServiceProvider provider = await CreateProviderAsync(database);
            ISessionStore store = provider.GetRequiredService<ISessionStore>();
            ThreadKey thread = new("session-000", "main");
            for (int i = 0; i < 300; i++)
                await store.SaveSessionAsync(new Session($"session-{i:000}"));
            await store.AppendThreadEventsAsync(thread, [Created(thread)]);
            for (int i = 0; i < 300; i++)
                await store.AppendThreadEventsAsync(thread, [Started(thread, $"message-{i:000}")]);

            (await store.ListSessionIdsAsync()).Should().HaveCount(300).And.OnlyHaveUniqueItems();
            (await ReadAllAsync(store.ReadThreadEventsAsync(thread, new ThreadEventReadRequest(ThreadJournalCursor.Start))))
                .Select(static evt => evt.ThreadSequenceNumber).Should().Equal(Enumerable.Range(1, 301).Select(static i => (long)i));
            await Assert.ThrowsAsync<InvalidOperationException>(
                async () => await store.AppendThreadEventsAsync(thread, [Started(thread, "message-299")]));
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    private static ThreadCreatedEvent Created(ThreadKey thread) => new(
        "Main",
        "Session store test",
        ["test"],
        new Dictionary<string, object> { ["owner"] = "tests" },
        DateTime.UtcNow)
    {
        EventId = "created-" + thread.ThreadId,
        SessionId = thread.SessionId,
        ThreadId = thread.ThreadId,
        Timestamp = DateTimeOffset.UtcNow,
    };

    private static TextMessageStartEvent Started(ThreadKey thread, string messageId) => new(
        messageId,
        "assistant")
    {
        EventId = "started-" + messageId,
        SessionId = thread.SessionId,
        ThreadId = thread.ThreadId,
        Timestamp = DateTimeOffset.UtcNow,
    };

    private static TextDeltaEvent Delta(
        ThreadKey thread,
        string messageId,
        string text) => new(text, messageId)
    {
        EventId = "delta-" + messageId + "-" + text.GetHashCode(),
        SessionId = thread.SessionId,
        ThreadId = thread.ThreadId,
        Timestamp = DateTimeOffset.UtcNow,
    };

    private static TextMessageEndEvent End(
        ThreadKey thread,
        string messageId) => new(messageId)
    {
        EventId = "end-" + messageId,
        SessionId = thread.SessionId,
        ThreadId = thread.ThreadId,
        Timestamp = DateTimeOffset.UtcNow,
    };

    private static async Task<List<AgentEvent>> ReadAllAsync(
        IAsyncEnumerable<ThreadEventBatch> batches)
    {
        var events = new List<AgentEvent>();
        await foreach (ThreadEventBatch batch in batches)
            events.AddRange(batch.Events);
        return events;
    }

    private static AgentEventCodec CreateCodec() => EventComposition.Value.Codec;

    /// <summary>One event composition for every store of the tests, so a runtime can run over any of them.</summary>
    private static readonly Lazy<AgentEventComposition> EventComposition = new(static () =>
        AgentEventCompositionHost.TryComposeRegisteredModules(out AgentEventComposition composition)
            ? composition
            : throw new InvalidOperationException("The HPD Agent generated event modules were not registered."));

    private static async Task<ServiceProvider> CreateProviderAsync(
        string database, Func<IBaseRecordRuntime, IBaseRecordRuntime>? decorate = null)
    {
        var services = new ServiceCollection().AddLogging();
        services.AddHPDBase(builder => builder
            .AddHpdAgentStores()
            .ConfigureSchema(options =>
                options.PlanProtectionKey = Enumerable.Repeat((byte)0x73, 32).ToArray())
            .AddPolicyAuthority(
                new BasePolicyAuthorityDefinition
                {
                    Id = "hpd.agent.session.stores.tests.policy",
                    Version = 1,
                    OwningModuleId = "hpd.agent.stores",
                    EvaluatorContractId = "hpd.agent.session.stores.tests.policy-evaluator",
                    EvaluatorContractVersion = 1,
                    CompositionOrder = 0,
                },
                new AllowPolicyEvaluator())
            // The build machine's disk can stall for longer than the default five seconds: a commit then takes that long to
            // finish, and the other writers wait that long for their turn.
            .ConfigureRuntime(options =>
            {
                options.Mutations.CommitCompletionTimeout = TimeSpan.FromSeconds(60);
                options.Mutations.StoreAcquisitionTimeout = TimeSpan.FromSeconds(30);
            })
            .UseStore(SqliteStore.Configure(options =>
            {
                options.StoreId = "sqlite";
                options.DataSource = database;
                options.BusyTimeout = TimeSpan.FromSeconds(30);
            })));
        if (decorate is not null)
        {
            ServiceDescriptor runtime = services.Single(service => service.ServiceType == typeof(IBaseRecordRuntime));
            services.Remove(runtime);
            services.AddSingleton(provider => decorate(
                (IBaseRecordRuntime)ActivatorUtilities.CreateInstance(provider, runtime.ImplementationType!)));
        }
        services.AddHpdBaseAgentStore();
        services.AddHpdBaseSessionStore(CreateCodec());

        ServiceProvider provider = services.BuildServiceProvider();
        IBaseSchemaManager schemas = provider.GetRequiredService<IBaseSchemaManager>();
        OperationResult<BaseSchemaPlan> planned = await schemas.PlanAsync(
            new BaseSchemaPlanRequest { StoreId = "sqlite" });
        planned.IsSuccess().Should().BeTrue(planned.Error?.Code + ":" + planned.Error?.Message);
        OperationResult<BaseSchemaApplyResult> applied = await schemas.ApplyAsync(
            new BaseSchemaApplyRequest
            {
                ProtectedArtifact = planned.Value!.ProtectedArtifact,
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
            "hpd-agent-base-session-store-" + Guid.NewGuid().ToString("N") + ".db");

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
