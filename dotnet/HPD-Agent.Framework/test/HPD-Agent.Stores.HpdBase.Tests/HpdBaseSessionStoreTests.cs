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

    private static async Task WithFaultsAsync(
        Func<ISessionStore, FaultyRecordRuntime, Task> test, int maxPageSize = 500)
    {
        string database = TemporaryDatabase();
        try
        {
            FaultyRecordRuntime? faults = null;
            await using ServiceProvider provider = await CreateProviderAsync(
                database, runtime => FaultyRecordRuntime.Over(runtime, out faults), maxPageSize);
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
        /// <summary>Sees every call before the real runtime does, and fails it by throwing.</summary>
        internal Action<string, object?[]?>? BeforeCall { get; set; }

        internal static IBaseRecordRuntime Over(IBaseRecordRuntime inner, out FaultyRecordRuntime faults)
        {
            var proxy = Create<IBaseRecordRuntime, FaultyRecordRuntime>();
            faults = (FaultyRecordRuntime)(object)proxy;
            faults._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            BeforeCall?.Invoke(method!.Name, args);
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

    [Theory]
    [InlineData(120, 10)]      // More events than one append takes.
    [InlineData(12, 20_000)]   // More bytes than one append takes.
    public async Task ForkThread_CopiesAHistoryLargerThanOneAppend(int messages, int textLength)
    {
        string database = TemporaryDatabase();
        try
        {
            await using ServiceProvider provider = await CreateProviderAsync(database);
            await using AgentRuntime runtime = await ForkRuntimeAsync(provider);
            ThreadKey source = await LongThreadAsync(runtime, messages, textLength);

            ThreadForkResult fork = await runtime.ForkThreadAsync(source.SessionId, source.ThreadId, "fork");

            fork.Status.Should().Be(ThreadForkOperationStatus.Committed);
            await ShouldHaveTheSameMessagesAsync(runtime.SessionStore, source, fork.Target, messages);
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Fact]
    public async Task ForkThread_ThatFailsHalfway_LeavesNoTarget()
    {
        await WithFaultsAsync(async (store, faults) =>
        {
            await using AgentRuntime runtime = await ForkRuntimeAsync(store);
            ThreadKey source = await LongThreadAsync(runtime, 120, 10);
            var copies = 0;
            faults.BeforeCall = (name, args) =>
            {
                if (IsLargeBatch(name, args) && ++copies == 2)
                    throw new IOException("Test failure.");
            };

            Func<Task> forking = () => runtime.ForkThreadAsync(source.SessionId, source.ThreadId, "fork");
            await forking.Should().ThrowAsync<Exception>();

            copies.Should().Be(2, "the copy failed after its first part was saved");
            ThreadKey target = new(source.SessionId, "fork");
            (await store.GetThreadEventHeadAsync(target)).Should().BeNull();

            // Nothing is left behind, so the same thread ID can be forked again.
            await runtime.ForkThreadAsync(source.SessionId, source.ThreadId, "fork");
            await ShouldHaveTheSameMessagesAsync(store, source, target, 120);
        });
    }

    [Fact]
    public async Task ForkThread_InterruptedByACrash_StaysHiddenAndIsFinishedByARetry()
    {
        string database = TemporaryDatabase();
        try
        {
            ThreadKey source;
            var options = new ThreadForkOptions { ForkId = "fork-operation" };
            FaultyRecordRuntime? faults = null;
            await using (ServiceProvider first = await CreateProviderAsync(
                database, runtime => FaultyRecordRuntime.Over(runtime, out faults)))
            {
                await using AgentRuntime runtime = await ForkRuntimeAsync(first);
                source = await LongThreadAsync(runtime, 120, 10);
                var copies = 0;
                // From the second part on the process is gone: nothing it tries reaches the database.
                faults!.BeforeCall = (name, args) =>
                {
                    if (IsLargeBatch(name, args))
                        copies++;
                    if (copies >= 2)
                        throw new IOException("Test failure.");
                };
                Func<Task> forking = () => runtime.ForkThreadAsync(source.SessionId, source.ThreadId, "fork", options);
                await forking.Should().ThrowAsync<Exception>();
                faults.BeforeCall = null;
            }

            await using ServiceProvider restarted = await CreateProviderAsync(database);
            await using AgentRuntime again = await ForkRuntimeAsync(restarted);
            ThreadKey target = new(source.SessionId, "fork");
            (await again.SessionStore.GetThreadEventHeadAsync(target)).Should().NotBeNull("the first part was saved");
            (await again.SessionStore.GetThreadAsync(target)).Should().BeNull("a partial copy is not a thread yet");

            await again.ForkThreadAsync(source.SessionId, source.ThreadId, "fork", options);
            await ShouldHaveTheSameMessagesAsync(again.SessionStore, source, target, 120);
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    private static bool IsLargeBatch(string method, object?[]? args) =>
        method == nameof(IBaseRecordRuntime.BatchAsync) && ((BaseRecordBatchRequest)args![0]!).Operations.Length > 20;

    private static Task<AgentRuntime> ForkRuntimeAsync(ServiceProvider provider) =>
        ForkRuntimeAsync(provider.GetRequiredService<ISessionStore>());

    private static Task<AgentRuntime> ForkRuntimeAsync(ISessionStore store) => new AgentRuntimeBuilder()
        .WithEventComposition(EventComposition.Value)
        .WithSessionStore(store)
        .AddAgent("agent", new AgentConfig { Name = "agent" }, isDefault: true)
        .BuildAsync();

    private static async Task<ThreadKey> LongThreadAsync(AgentRuntime runtime, int messages, int textLength)
    {
        ThreadKey thread = (await runtime.CreateSessionAsync()).Key;
        // Three events and a message's own record each, of the 98 records an append takes.
        foreach (int[] some in Enumerable.Range(0, messages).Chunk(textLength > 1000 ? 1 : 24))
        {
            await runtime.SessionStore.AppendThreadEventsAsync(thread, some.SelectMany(index =>
            {
                string id = "m" + index;
                return new AgentEvent[]
                {
                    Started(thread, id), Delta(thread, id, index + new string('"', textLength)), End(thread, id),
                };
            }).ToArray());
        }
        return thread;
    }

    private static async Task ShouldHaveTheSameMessagesAsync(
        ISessionStore store, ThreadKey source, ThreadKey target, int count)
    {
        (await store.GetThreadAsync(target)).Should().NotBeNull();
        string[] expected = await TextsAsync(source);
        expected.Should().HaveCount(count);
        (await TextsAsync(target)).Should().Equal(expected);

        async Task<string[]> TextsAsync(ThreadKey thread) => (await store.ProjectThreadAsync(
                thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory))!
            .Messages.Select(static message => message.Text).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamedText_LostInACrash_IsRecovered(bool byTheNextExecution)
    {
        string database = TemporaryDatabase();
        try
        {
            ThreadKey thread;
            await using (ServiceProvider first = await CreateProviderAsync(database))
            {
                await using AgentRuntime runtime = await ForkRuntimeAsync(first);
                thread = (await runtime.CreateSessionAsync()).Key;
                await StartAsync(runtime.SessionStore, thread, "run-1", "agent", DateTimeOffset.UtcNow);
                await runtime.SessionStore.AppendThreadEventsAsync(thread, [Started(thread, "m1")]);
                var deltas = (IThreadDeltaStore)runtime.SessionStore;
                await deltas.StageThreadDeltaAsync(thread, Delta(thread, "m1", "half an "));
                await deltas.StageThreadDeltaAsync(thread, Delta(thread, "m1", "answer"));
            }

            await using ServiceProvider restarted = await CreateProviderAsync(database);
            await using AgentRuntime again = await ForkRuntimeAsync(restarted);
            if (byTheNextExecution)
            {
                Agent agent = await again.GetAgentAsync();
                (await ThreadExecutionControllerRegistry.For(again.SessionStore).TryAcquireAsync(
                    new ThreadExecutionStartRequest(thread, "run-2", agent))).Acquired.Should().BeTrue();
            }
            else
            {
                await again.Executions.GetStateAsync(thread);
            }

            List<AgentEvent> events = await ReadAllAsync(again.SessionStore.ReadThreadEventsAsync(
                thread, new ThreadEventReadRequest(ThreadJournalCursor.Start)));
            TextDeltaEvent recovered = events.OfType<TextDeltaEvent>().Should().ContainSingle().Subject;
            recovered.Text.Should().Be("half an answer");
            events.OfType<TextMessageEndEvent>().Should().ContainSingle();
            AgentEvent next = byTheNextExecution
                ? events.OfType<ThreadExecutionStartedEvent>().Last()
                : events.OfType<ThreadExecutionFinishedEvent>().Single();
            recovered.ThreadSequenceNumber.Should().BeLessThan(next.ThreadSequenceNumber);
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Fact]
    public async Task StreamedText_OfALiveExecution_IsNotCutOffByAReader()
    {
        string database = TemporaryDatabase();
        try
        {
            await using ServiceProvider provider = await CreateProviderAsync(database);
            await using AgentRuntime runtime = await ForkRuntimeAsync(provider);
            ISessionStore store = runtime.SessionStore;
            ThreadKey thread = (await runtime.CreateSessionAsync()).Key;
            await StartAsync(store, thread, "lost-run", "agent", DateTimeOffset.UtcNow);
            Agent agent = await runtime.GetAgentAsync();
            await ThreadExecutionControllerRegistry.For(store).TryAcquireAsync(
                new ThreadExecutionStartRequest(thread, "live-run", agent));
            await store.AppendThreadEventsAsync(thread, [Started(thread, "m1")]);
            await ((IThreadDeltaStore)store).StageThreadDeltaAsync(thread, Delta(thread, "m1", "still "));

            // The same process settles the lost run, and another one reads the thread, while the live run streams.
            await runtime.Executions.GetStateAsync(thread);
            await using (ServiceProvider other = await CreateProviderAsync(database))
            {
                await other.GetRequiredService<ISessionStore>().ProjectThreadAsync(
                    thread.SessionId, thread.ThreadId, ThreadProjectionPurpose.ThreadHistory);
            }

            await ((IThreadDeltaStore)store).StageThreadDeltaAsync(thread, Delta(thread, "m1", "streaming"));
            ThreadEventAppendResult finished = await ((IThreadDeltaStore)store).FinalizeThreadDeltasAsync(thread, End(thread, "m1"));
            finished.CommittedEvents.OfType<TextDeltaEvent>().Single().Text.Should().Be("still streaming");
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionStore_DeletingAThread_RemovesItsStagedDeltas(bool wholeSession)
    {
        string database = TemporaryDatabase();
        ThreadKey thread = new("session-deleted", "main");
        ThreadKey other = new("session-deleted-not", "main");
        try
        {
            await using ServiceProvider provider = await CreateProviderAsync(database);
            ISessionStore store = provider.GetRequiredService<ISessionStore>();
            var deltas = (IThreadDeltaStore)store;
            foreach (ThreadKey key in new[] { thread, other })
            {
                await store.AppendThreadEventsAsync(key, [Created(key)]);
                await deltas.StageThreadDeltaAsync(key, Delta(key, "m1", "text"));
            }

            if (wholeSession)
                await store.DeleteSessionAsync(thread.SessionId);
            else
                await store.DeleteThreadAsync(thread.SessionId, thread.ThreadId);

            // A new thread with the old ID does not get the old thread's text.
            foreach (ThreadKey key in new[] { thread, other })
            {
                if (key == thread)
                    await store.AppendThreadEventsAsync(key, [Created(key)]);
                await deltas.RecoverThreadDeltasAsync(key);
            }
            (await store.GetThreadEventHeadAsync(thread))!.ThreadSequenceNumber.Should().Be(1);
            (await store.GetThreadEventHeadAsync(other))!.ThreadSequenceNumber.Should().Be(3);
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Theory]
    [InlineData(5)]
    [InlineData(40)]
    public async Task SessionStore_AnAppend_CostsTheSameHoweverLongTheThreadIs(int appends)
    {
        await WithFaultsAsync(async (store, faults) =>
        {
            ThreadKey thread = await JournalAsync(store, appends);
            List<string> calls = Record(faults);

            await store.AppendThreadEventsAsync(thread, [Started(thread, "next")]);

            // The thread's record, whether the message is new, and the save.
            calls.Should().Equal(
                nameof(IBaseRecordRuntime.GetAsync), nameof(IBaseRecordRuntime.GetAsync), nameof(IBaseRecordRuntime.BatchAsync));
        });
    }

    [Theory]
    [InlineData(5)]
    [InlineData(40)]
    public async Task SessionStore_ReadingTheNewestEvents_DoesNotReadTheOlderOnes(int appends)
    {
        await WithFaultsAsync(async (store, faults) =>
        {
            ThreadKey thread = await JournalAsync(store, appends);
            long head = (await store.GetThreadEventHeadAsync(thread))!.ThreadSequenceNumber;
            List<string> calls = Record(faults);

            // The last append had three events. A reader that follows the thread continues where an append ended.
            (await ReadAllAsync(store.ReadThreadEventsAsync(thread, new ThreadEventReadRequest(new(head - 3)))))
                .Select(static evt => evt.ThreadSequenceNumber).Should().Equal(head - 2, head - 1, head);
            calls.Should().Equal(nameof(IBaseRecordRuntime.GetAsync), nameof(IBaseRecordRuntime.GetAsync));

            // One that stopped inside an append needs one query to find it.
            calls.Clear();
            (await ReadAllAsync(store.ReadThreadEventsAsync(thread, new ThreadEventReadRequest(new(head - 1)))))
                .Select(static evt => evt.ThreadSequenceNumber).Should().Equal(head);
            calls.Should().HaveCountLessThanOrEqualTo(3);
        });
    }

    [Fact]
    public async Task SessionStore_ReadsEveryRangeOfAJournal()
    {
        await WithFaultsAsync(async (store, _) =>
        {
            ThreadKey thread = await JournalAsync(store, 3);
            // Its neighbour's blocks are never this thread's.
            await JournalAsync(store, 4, "other");
            string[] ids = (await ReadAllAsync(store.ReadThreadEventsAsync(
                thread, new ThreadEventReadRequest(ThreadJournalCursor.Start)))).Select(static evt => evt.EventId).ToArray();
            ids.Should().HaveCount(10);

            for (var after = 0; after <= ids.Length; after++)
                for (var through = after; through <= ids.Length; through++)
                    foreach (int batch in new[] { 1, 2, 100 })
                    {
                        var read = new List<string>();
                        await foreach (ThreadEventBatch events in store.ReadThreadEventsAsync(
                            thread, new ThreadEventReadRequest(new(after), through, batch)))
                        {
                            events.Events.Count.Should().BeLessThanOrEqualTo(batch);
                            read.AddRange(events.Events.Select(static evt => evt.EventId));
                        }
                        read.Should().Equal(ids[after..through], "after {0} through {1}", after, through);
                    }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SessionStore_AnEventIdAlreadyInTheThread_IsRefused(bool expectsTheHead)
    {
        await WithFaultsAsync(async (store, _) =>
        {
            ThreadKey thread = await JournalAsync(store, 3);
            ThreadEventHead head = (await store.GetThreadEventHeadAsync(thread))!;
            AgentEvent old = (await ReadAllAsync(store.ReadThreadEventsAsync(
                thread, new ThreadEventReadRequest(ThreadJournalCursor.Start))))[4];
            ThreadAppendCondition condition = expectsTheHead ? new(head.Cursor) : default;

            Func<Task> again = async () => await store.AppendThreadEventsAsync(
                thread, [Started(thread, "new"), Started(thread, "again") with { EventId = old.EventId }], condition);

            (await again.Should().ThrowExactlyAsync<InvalidOperationException>())
                .WithMessage($"*'{old.EventId}' is already committed*");
            (await store.GetThreadEventHeadAsync(thread))!.Cursor.Should().Be(head.Cursor);

            // The ID is taken in its own thread only.
            ThreadKey other = await JournalAsync(store, 1, "other");
            await store.AppendThreadEventsAsync(other, [Started(other, "again") with { EventId = old.EventId }]);
        });
    }

    [Fact]
    public async Task SessionStore_TwoWritersOfOneThread_LoseNothing()
    {
        string database = TemporaryDatabase();
        try
        {
            await using ServiceProvider first = await CreateProviderAsync(database);
            FaultyRecordRuntime? faults = null;
            await using ServiceProvider second = await CreateProviderAsync(
                database, runtime => FaultyRecordRuntime.Over(runtime, out faults));
            ISessionStore a = first.GetRequiredService<ISessionStore>();
            ISessionStore b = second.GetRequiredService<ISessionStore>();
            ThreadKey thread = await JournalAsync(a, 1);
            ThreadJournalCursor head = (await a.GetThreadEventHeadAsync(thread))!.Cursor;

            // Writer A commits after B has read the head and before B commits.
            OvertakenBy("a1");
            await b.AppendThreadEventsAsync(thread, [Started(thread, "b1")]);
            OvertakenBy("a2");
            ThreadJournalCursor expected = (await b.GetThreadEventHeadAsync(thread))!.Cursor;
            Func<Task> conditional = async () => await b.AppendThreadEventsAsync(
                thread, [Started(thread, "b2")], new ThreadAppendCondition(expected));
            ThreadAppendConflictException conflict =
                (await conditional.Should().ThrowAsync<ThreadAppendConflictException>()).Which;
            conflict.ActualCursor.SequenceNumber.Should().Be(expected.SequenceNumber + 1);

            (await ReadAllAsync(b.ReadThreadEventsAsync(thread, new ThreadEventReadRequest(head))))
                .Cast<TextMessageStartEvent>().Select(static evt => evt.MessageId).Should().Equal("a1", "b1", "a2");

            void OvertakenBy(string messageId) => faults!.BeforeCall = (name, _) =>
            {
                if (name != nameof(IBaseRecordRuntime.BatchAsync))
                    return;
                faults.BeforeCall = null;
                Task.Run(async () => await a.AppendThreadEventsAsync(thread, [Started(thread, messageId)])).GetAwaiter().GetResult();
            };
        }
        finally
        {
            ClearDatabase(database);
        }
    }

    [Fact]
    public async Task SessionStore_AMessageOfManyDeltas_IsSavedWhole()
    {
        await WithFaultsAsync(async (store, _) =>
        {
            ThreadKey thread = await JournalAsync(store, 1);
            var deltas = (IThreadDeltaStore)store;
            string[] words = Enumerable.Range(0, 70).Select(static index => index + " ").ToArray();
            foreach (string word in words)
                await deltas.StageThreadDeltaAsync(thread, Delta(thread, "long", word));

            ThreadEventAppendResult finished = await deltas.FinalizeThreadDeltasAsync(thread, End(thread, "long"));

            string.Concat(finished.CommittedEvents.OfType<TextDeltaEvent>().Select(static evt => evt.Text))
                .Should().Be(string.Concat(words));
        }, maxPageSize: 20);
    }

    [Fact]
    public async Task SessionStore_AThreadOfManyAppends_IsReadWhole()
    {
        await WithFaultsAsync(async (store, _) =>
        {
            // Pages without a cursor, which SQLite gives only to a host that configured token protection.
            ThreadKey thread = await JournalAsync(store, 65);

            (await ReadAllAsync(store.ReadThreadEventsAsync(thread, new ThreadEventReadRequest(ThreadJournalCursor.Start))))
                .Select(static evt => evt.ThreadSequenceNumber).Should().Equal(Enumerable.Range(1, 196).Select(static n => (long)n));

            await store.DeleteThreadAsync(thread.SessionId, thread.ThreadId);
            (await store.GetThreadEventHeadAsync(thread)).Should().BeNull();
        }, maxPageSize: 20);
    }

    /// <summary>A thread whose journal is its created event and then three events in each append.</summary>
    private static async Task<ThreadKey> JournalAsync(ISessionStore store, int appends, string threadId = "main")
    {
        ThreadKey thread = new("session-journal", threadId);
        await store.AppendThreadEventsAsync(thread, [Created(thread)]);
        for (var index = 0; index < appends; index++)
        {
            string id = $"{threadId}-m{index}";
            await store.AppendThreadEventsAsync(
                thread, [Started(thread, id), Delta(thread, id, "text " + index), End(thread, id)]);
        }
        return thread;
    }

    private static List<string> Record(FaultyRecordRuntime faults)
    {
        var calls = new List<string>();
        faults.BeforeCall = (name, _) => calls.Add(name);
        return calls;
    }

    [Fact]
    public async Task SaveSession_KeepsALargeSession()
    {
        await WithFaultsAsync(async (store, _) =>
        {
            foreach (char filling in "ab")
            {
                var session = new Session("large");
                session.MiddlewareState["state"] = new string(filling, 15 * 1_048_576);

                await store.SaveSessionAsync(session);

                string state = (await store.LoadSessionAsync("large"))!.MiddlewareState["state"];
                state.Equals(session.MiddlewareState["state"], StringComparison.Ordinal).Should().BeTrue();
            }
        });
    }

    [Fact]
    public async Task Append_StoresAMessageOfSeveralMegabytes()
    {
        await WithFaultsAsync(async (store, _) =>
        {
            ThreadKey thread = await JournalAsync(store, 0);
            // JSON is escaped at every level it is stored in, so it takes far more room than it has characters.
            string text = string.Concat(Enumerable.Repeat("{\"name\":\"value\"},", 180_000));

            await store.AppendThreadEventsAsync(thread, [Delta(thread, "message-1", text)]);

            var stored = new List<AgentEvent>();
            await foreach (ThreadEventBatch batch in store.ReadThreadEventsAsync(thread, new ThreadEventReadRequest(new ThreadJournalCursor(0))))
                stored.AddRange(batch.Events);
            stored.OfType<TextDeltaEvent>().Should().ContainSingle().Which.Text.Should().Be(text);
        });
    }

    [Fact]
    public async Task Append_OfMoreRecordsThanABatchTakes_NamesTheMethodThatDividesThem()
    {
        await WithFaultsAsync(async (store, _) =>
        {
            ThreadKey thread = await JournalAsync(store, 0);
            int before = (await store.GetThreadAsync(thread))!.MessageCount;
            // A message is two records: the event's and its own.
            AgentEvent[] events = Enumerable.Range(0, 50).Select(index => (AgentEvent)Started(thread, $"message-{index}")).ToArray();

            Func<Task> whole = async () => await store.AppendThreadEventsAsync(thread, events);
            (await whole.Should().ThrowAsync<ArgumentException>()).WithMessage("*PartitionForAppend*");
            (await store.GetThreadAsync(thread))!.MessageCount.Should().Be(before);

            IReadOnlyList<IReadOnlyList<AgentEvent>> parts = store.PartitionForAppend(thread, events);
            parts.Should().HaveCount(2);
            foreach (IReadOnlyList<AgentEvent> part in parts)
                await store.AppendThreadEventsAsync(thread, part);
            (await store.GetThreadAsync(thread))!.MessageCount.Should().Be(before + events.Length);
        });
    }

    [Fact]
    public async Task Append_CountsAMessageOnce_InALongThread()
    {
        await WithFaultsAsync(async (store, _) =>
        {
            ThreadKey thread = await JournalAsync(store, 0);
            int before = (await store.GetThreadAsync(thread))!.MessageCount;
            // The IDs alone are more than one mebibyte.
            string[] ids = Enumerable.Range(0, 1470).Select(static index => $"message-{index}-" + new string('x', 900)).ToArray();
            foreach (string[] part in ids.Chunk(49))
                await store.AppendThreadEventsAsync(thread, part.Select(id => (AgentEvent)Started(thread, id)).ToArray());
            await store.AppendThreadEventsAsync(
                thread, [Started(thread, ids[0]) with { EventId = "again-1" }, Started(thread, "last"), Started(thread, "last") with { EventId = "again-2" }]);

            (await store.GetThreadAsync(thread))!.MessageCount.Should().Be(before + ids.Length + 1);

            await store.DeleteThreadAsync(thread.SessionId, thread.ThreadId);
            await store.AppendThreadEventsAsync(thread, [Created(thread), Started(thread, ids[0])]);
            (await store.GetThreadAsync(thread))!.MessageCount.Should().Be(1);
        });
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
        string database, Func<IBaseRecordRuntime, IBaseRecordRuntime>? decorate = null, int maxPageSize = 500)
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
                options.Limits.MaxPageSize = maxPageSize;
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
