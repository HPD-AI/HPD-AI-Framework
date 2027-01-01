using Xunit;
using HPD.Events.Core;

namespace HPD.Agent.Tests.Session;

public sealed class ThreadJournalStoreContractTests
{
    [Fact]
    public async Task Publisher_CommitsBeforePublishingTheExactCanonicalValue()
    {
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        using var coordinator = new EventCoordinator();
        await using var inbox = coordinator.CreateInbox<AgentEvent>();
        var publisher = new AgentEventPublisher(store, coordinator);
        var key = new ThreadKey("session-1", "main");
        var proposed = new TextDeltaEvent("hello", "message-1");

        var committed = await publisher.CommitAndPublishAsync(key, proposed);
        var live = await inbox.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(0, proposed.ThreadSequenceNumber);
        Assert.Same(committed, live);
        Assert.Equal(1, committed.ThreadSequenceNumber);
        Assert.False(string.IsNullOrWhiteSpace(committed.EventId));
        Assert.Equal(key.SessionId, committed.SessionId);
        Assert.Equal(key.ThreadId, committed.ThreadId);

        var replay = await store.CollectThreadEventsAsync(key);
        Assert.Equal(committed, Assert.Single(replay!));
    }

    [Fact]
    public async Task Publisher_DoesNotPublishWhenCanonicalAppendFails()
    {
        var store = new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
        using var coordinator = new EventCoordinator();
        await using var inbox = coordinator.CreateInbox<AgentEvent>();
        var publisher = new AgentEventPublisher(store, coordinator);
        var key = new ThreadKey("session-1", "main");

        await Assert.ThrowsAsync<ThreadAppendConflictException>(async () =>
            await publisher.CommitAndPublishAsync(
                key,
                [new TextDeltaEvent("never-live", "message-1")],
                new ThreadAppendCondition(new ThreadJournalCursor(1))));

        Assert.False(inbox.Reader.TryRead(out _));
        Assert.Null(await store.GetThreadEventHeadAsync(key));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeltaPublisher_StreamsEveryChunkButCommitsOneCompactDelta(bool fileStore)
    {
        await WithStoreAsync(fileStore, async store =>
        {
            var deltaStore = Assert.IsAssignableFrom<IThreadDeltaStore>(store);
            using var coordinator = new EventCoordinator();
            await using var inbox = coordinator.CreateInbox<AgentEvent>();
            var publisher = new AgentEventPublisher(store, coordinator);
            var key = new ThreadKey("session-1", "main");

            var first = await publisher.StageAndPublishDeltaAsync(
                key, Scoped(key, new TextDeltaEvent("Hel", "message-1")));
            var second = await publisher.StageAndPublishDeltaAsync(
                key, Scoped(key, new TextDeltaEvent("lo", "message-1")));

            Assert.Equal(0, first.ThreadSequenceNumber);
            Assert.Equal(0, second.ThreadSequenceNumber);
            Assert.Equal("Hel", Assert.IsType<TextDeltaEvent>(await inbox.Reader.ReadAsync()).Text);
            Assert.Equal("lo", Assert.IsType<TextDeltaEvent>(await inbox.Reader.ReadAsync()).Text);

            var finalized = await publisher.FinalizeAndPublishDeltasAsync(
                key, Scoped(key, new TextMessageEndEvent("message-1")));
            Assert.Equal(2, finalized.CommittedEvents.Count);
            Assert.Equal("Hello", Assert.IsType<TextDeltaEvent>(finalized.CommittedEvents[0]).Text);
            Assert.IsType<TextMessageEndEvent>(finalized.CommittedEvents[1]);
            Assert.IsType<TextMessageEndEvent>(await inbox.Reader.ReadAsync());
            Assert.False(inbox.Reader.TryRead(out _));

            var replay = await store.CollectThreadEventsAsync(key);
            Assert.Equal(2, replay!.Count);
            Assert.Equal("Hello", Assert.IsType<TextDeltaEvent>(replay[0]).Text);
            _ = deltaStore;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReasoningFinalization_PreservesProtectedDataBoundaries(bool fileStore)
    {
        await WithStoreAsync(fileStore, async store =>
        {
            var deltaStore = Assert.IsAssignableFrom<IThreadDeltaStore>(store);
            var key = new ThreadKey("session-1", "main");
            await deltaStore.StageThreadDeltaAsync(key, Scoped(key, new ReasoningDeltaEvent("a", "r1", "p1")));
            await deltaStore.StageThreadDeltaAsync(key, Scoped(key, new ReasoningDeltaEvent("b", "r1", "p1")));
            await deltaStore.StageThreadDeltaAsync(key, Scoped(key, new ReasoningDeltaEvent("c", "r1", "p2")));

            var result = await deltaStore.FinalizeThreadDeltasAsync(
                key, Scoped(key, new ReasoningMessageEndEvent("r1")));

            var reasoning = result.CommittedEvents.OfType<ReasoningDeltaEvent>().ToArray();
            Assert.Equal(2, reasoning.Length);
            Assert.Equal(("ab", "p1"), (reasoning[0].Text, reasoning[0].ProtectedData));
            Assert.Equal(("c", "p2"), (reasoning[1].Text, reasoning[1].ProtectedData));
        });
    }

    [Fact]
    public async Task FileStore_AFailedFirstLoad_IsTriedAgain()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-file-journal-{Guid.NewGuid():N}");
        try
        {
            var key = new ThreadKey("session-1", "main");
            var first = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            await first.AppendThreadEventsAsync(key,
                [Scoped(key, new TextMessageStartEvent("m1", "assistant")), Scoped(key, new TextMessageEndEvent("m1"))]);
            var index = Directory.GetFiles(directory, "journal.index", SearchOption.AllDirectories).Single();
            var content = await File.ReadAllTextAsync(index);

            // The load fails after it has read the descriptor.
            var reopened = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            await File.WriteAllTextAsync(index, "unreadable\n");
            await Assert.ThrowsAsync<InvalidDataException>(async () => await reopened.GetThreadEventHeadAsync(key));
            await Assert.ThrowsAsync<InvalidDataException>(async () => await reopened.GetThreadEventHeadAsync(key));

            await File.WriteAllTextAsync(index, content);
            Assert.Equal(2, (await reopened.GetThreadEventHeadAsync(key))!.ThreadSequenceNumber);
            await reopened.AppendThreadEventsAsync(key, [Scoped(key, new TextMessageStartEvent("m2", "assistant"))]);
            Assert.Equal(3, (await reopened.CollectThreadEventsAsync(key))!.Count);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task FileStore_AFailedFirstReadOfTheDescriptor_DoesNotMakeTheThreadEmpty()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-file-journal-{Guid.NewGuid():N}");
        try
        {
            var key = new ThreadKey("session-1", "main");
            var first = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            await first.AppendThreadEventsAsync(key, [Scoped(key, new TextMessageStartEvent("m1", "assistant"))]);
            var descriptor = Directory.GetFiles(directory, "thread.descriptor.json", SearchOption.AllDirectories).Single();

            var reopened = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            await using (new FileStream(descriptor, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                await Assert.ThrowsAsync<IOException>(async () => await reopened.GetThreadEventHeadAsync(key));

            Assert.Equal(1, (await reopened.GetThreadEventHeadAsync(key))!.ThreadSequenceNumber);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task FileStore_ReopenRecoversAnUnfinishedPendingDeltaExactlyOnce()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-file-journal-{Guid.NewGuid():N}");
        try
        {
            var key = new ThreadKey("session-1", "main");
            var first = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            await first.AppendThreadEventsAsync(key, [Scoped(key, new TextMessageStartEvent("message-1", "assistant"))]);
            await first.StageThreadDeltaAsync(key, Scoped(key, new TextDeltaEvent("partial", "message-1")));

            var reopened = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            Assert.Equal(3, (await reopened.GetThreadEventHeadAsync(key))!.ThreadSequenceNumber);
            var replay = await reopened.CollectThreadEventsAsync(key);
            Assert.Equal("partial", Assert.IsType<TextDeltaEvent>(replay![1]).Text);
            Assert.IsType<TextMessageEndEvent>(replay[2]);

            var reopenedAgain = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            Assert.Equal(3, (await reopenedAgain.GetThreadEventHeadAsync(key))!.ThreadSequenceNumber);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Append_ReturnsImmutableCommittedValues_AndRangeReadsAreBounded(bool fileStore)
    {
        await WithStoreAsync(fileStore, async store =>
        {
            var key = new ThreadKey("session-1", "main");
            var proposed = Enumerable.Range(0, 5)
                .Select(index => Scoped(key, new TextDeltaEvent(index.ToString(), "message-1")))
                .ToArray();

            var result = await store.AppendThreadEventsAsync(key, proposed);

            Assert.All(proposed, evt => Assert.Equal(0, evt.ThreadSequenceNumber));
            Assert.Equal([1L, 2, 3, 4, 5], result.CommittedEvents.Select(evt => evt.ThreadSequenceNumber));
            Assert.Equal(new ThreadJournalCursor(0), result.PreviousCursor);
            Assert.Equal(new ThreadJournalCursor(5), result.CurrentCursor);

            var batches = new List<ThreadEventBatch>();
            await foreach (var batch in store.ReadThreadEventsAsync(
                key,
                new ThreadEventReadRequest(new ThreadJournalCursor(1), Through: 4, MaxBatchEventCount: 2)))
                batches.Add(batch);

            Assert.Equal(2, batches.Count);
            Assert.All(batches, batch => Assert.InRange(batch.Events.Count, 1, 2));
            Assert.Equal([2L, 3, 4], batches.SelectMany(batch => batch.Events).Select(evt => evt.ThreadSequenceNumber));
            Assert.Equal(5, (await store.GetThreadEventHeadAsync(key))!.ThreadSequenceNumber);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Observe_CapturesWaiterWithoutLostCommitGap(bool fileStore)
    {
        await WithStoreAsync(fileStore, async store =>
        {
            var key = new ThreadKey("session-1", "main");
            await store.AppendThreadEventsAsync(key, [Scoped(key, new TextDeltaEvent("one", "message-1"))]);

            await using var observer = store.ObserveThreadEventsAsync(
                key,
                new ThreadJournalCursor(1),
                new ThreadObservationOptions(MaxBatchEventCount: 4)).GetAsyncEnumerator();

            var pending = observer.MoveNextAsync().AsTask();
            await store.AppendThreadEventsAsync(key, [Scoped(key, new TextDeltaEvent("two", "message-1"))]);

            Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(5)));
            var evt = Assert.Single(observer.Current.Events);
            Assert.Equal(2, evt.ThreadSequenceNumber);
            Assert.Equal("two", Assert.IsType<TextDeltaEvent>(evt).Text);
        });
    }

    [Fact]
    public async Task FileStore_IdleObserver_PerformsNoJournalReadsOrDecodes()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-file-journal-{Guid.NewGuid():N}");
        try
        {
            var key = new ThreadKey("session-1", "main");
            var store = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            await store.AppendThreadEventsAsync(key, [Scoped(key, new TextDeltaEvent("one", "message-1"))]);

            using var cancellation = new CancellationTokenSource();
            await using var observer = store.ObserveThreadEventsAsync(
                key,
                new ThreadJournalCursor(1),
                new ThreadObservationOptions(),
                cancellation.Token).GetAsyncEnumerator();
            var pending = observer.MoveNextAsync().AsTask();

            await WaitUntilAsync(
                () => store.GetDiagnostics().ObservationWaitCount == 1,
                TimeSpan.FromSeconds(5));
            var before = store.GetDiagnostics();
            await Task.Delay(100);
            var after = store.GetDiagnostics();

            Assert.False(pending.IsCompleted);
            Assert.Equal(before.SegmentReadCount, after.SegmentReadCount);
            Assert.Equal(before.SegmentBytesRead, after.SegmentBytesRead);
            Assert.Equal(before.EventDecodeCount, after.EventDecodeCount);
            Assert.Equal(before.ObservationWaitCount, after.ObservationWaitCount);

            cancellation.Cancel();
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Store_RejectsDuplicateIdentityAndImpossibleCursor(bool fileStore)
    {
        await WithStoreAsync(fileStore, async store =>
        {
            var key = new ThreadKey("session-1", "main");
            var evt = Scoped(key, new TextDeltaEvent("one", "message-1"));
            await store.AppendThreadEventsAsync(key, [evt]);

            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await store.AppendThreadEventsAsync(key, [evt]));

            await Assert.ThrowsAsync<ThreadCursorConflictException>(async () =>
            {
                await foreach (var _ in store.ReadThreadEventsAsync(
                    key,
                    new ThreadEventReadRequest(new ThreadJournalCursor(2))))
                {
                }
            });
        });
    }

    [Fact]
    public async Task FileStore_ReopensNewSegmentedFormatWithoutLegacyMaterialization()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-file-journal-{Guid.NewGuid():N}");
        try
        {
            var key = new ThreadKey("session-1", "main");
            var first = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec, new FileSessionStoreOptions(SegmentEventCapacity: 2));
            await first.AppendThreadEventsAsync(key,
            [
                Scoped(key, new TextDeltaEvent("one", "message-1")),
                Scoped(key, new TextDeltaEvent("two", "message-1"))
            ]);
            await first.AppendThreadEventsAsync(key, [Scoped(key, new TextDeltaEvent("three", "message-1"))]);

            var reopened = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec, new FileSessionStoreOptions(SegmentEventCapacity: 2));
            var events = new List<AgentEvent>();
            await foreach (var batch in reopened.ReadThreadEventsAsync(
                key,
                new ThreadEventReadRequest(new ThreadJournalCursor(2))))
                events.AddRange(batch.Events);

            Assert.Equal("three", Assert.IsType<TextDeltaEvent>(Assert.Single(events)).Text);
            Assert.Equal(3, (await reopened.GetThreadEventHeadAsync(key))!.ThreadSequenceNumber);
            Assert.False(File.Exists(Path.Combine(directory, "session-1", "threads", "main", "thread.events.jsonl")));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task FileStore_ReadsCommittedEventsWhileSegmentIsOpenForAppend()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-file-journal-{Guid.NewGuid():N}");
        try
        {
            var key = new ThreadKey("session-1", "main");
            var store = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            await store.AppendThreadEventsAsync(key, [Scoped(key, new TextDeltaEvent("committed", "message-1"))]);

            var segment = Assert.Single(Directory.GetFiles(directory, "segment-*.events", SearchOption.AllDirectories));
            await using var writer = new FileStream(segment, FileMode.Append, FileAccess.Write, FileShare.Read);

            var events = await store.CollectThreadEventsAsync(key);
            Assert.Equal("committed", Assert.IsType<TextDeltaEvent>(Assert.Single(events!)).Text);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task FileStore_ReopenTruncatesOnlyAnIncompleteFinalAppendFrame()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-file-journal-{Guid.NewGuid():N}");
        try
        {
            var key = new ThreadKey("session-1", "main");
            var store = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            await store.AppendThreadEventsAsync(key, [Scoped(key, new TextDeltaEvent("committed", "message-1"))]);

            var segment = Assert.Single(Directory.GetFiles(
                Path.Combine(directory, "sessions", "session-1", "threads", "main", "journal"),
                "segment-*.events"));
            await File.AppendAllTextAsync(segment, "[{\"type\":\"TEXT_DELTA\"");

            var reopened = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            Assert.Equal(1, (await reopened.GetThreadEventHeadAsync(key))!.ThreadSequenceNumber);
            Assert.EndsWith("\n", await File.ReadAllTextAsync(segment), StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecutionStarts_ListOneAgentsStartsNewestFirstAndFollowDeletion(bool fileStore)
    {
        await WithStoreAsync(fileStore, async store =>
        {
            var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var a = new ThreadKey("session-a", "main");
            var b = new ThreadKey("session-a", "side");
            var c = new ThreadKey("session-b", "main");
            await StartAsync(store, a, "run-1", "writer", t0);
            await StartAsync(store, a, "run-2", "reviewer", t0.AddMinutes(1));
            await StartAsync(store, b, "run-3", "writer", t0.AddMinutes(2));
            await StartAsync(store, c, "run-4", "writer", t0.AddMinutes(3));
            await store.AppendThreadEventsAsync(c, [Scoped(c, new TextDeltaEvent("text", "message-1"))]);

            Assert.Equal(["run-4", "run-3", "run-1"], await ListAsync(store, new ThreadExecutionQuery("writer")));
            Assert.Equal(["run-3", "run-1"], await ListAsync(store, new ThreadExecutionQuery("writer", "session-a")));
            Assert.Equal(["run-4", "run-3"], await ListAsync(store, new ThreadExecutionQuery("writer", MaxCount: 2)));
            Assert.Equal(["run-2"], await ListAsync(store, new ThreadExecutionQuery("reviewer")));
            Assert.Empty(await ListAsync(store, new ThreadExecutionQuery("missing")));

            await foreach (var start in store.ListExecutionStartsAsync(new ThreadExecutionQuery("writer", "session-b")))
                Assert.Equal(new ThreadExecutionStart("run-4", "writer", c, t0.AddMinutes(3)), start);

            await store.DeleteThreadAsync(b.SessionId, b.ThreadId);
            Assert.Equal(["run-4", "run-1"], await ListAsync(store, new ThreadExecutionQuery("writer")));

            await store.DeleteSessionAsync("session-b");
            Assert.Equal(["run-1"], await ListAsync(store, new ThreadExecutionQuery("writer")));
        });
    }

    [Fact]
    public async Task FileStore_KeepsAndRebuildsExecutionStartsAcrossRestarts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-file-journal-{Guid.NewGuid():N}");
        try
        {
            var key = new ThreadKey("session-1", "main");
            var startedAt = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            await StartAsync(
                new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec),
                key, "run-1", "writer", startedAt);

            var reopened = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            Assert.Equal(["run-1"], await ListAsync(reopened, new ThreadExecutionQuery("writer")));

            var descriptorPath = Path.Combine(
                directory, "sessions", key.SessionId, "threads", key.ThreadId, "thread.descriptor.json");
            var descriptor = await File.ReadAllTextAsync(descriptorPath);
            Assert.Contains("run-1", descriptor);
            await File.WriteAllTextAsync(descriptorPath, descriptor.Replace("\"version\": 3", "\"version\": 2"));

            var rebuilt = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            Assert.Equal(["run-1"], await ListAsync(rebuilt, new ThreadExecutionQuery("writer")));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecutionModels_RoundTripThroughTheStore_InFirstUseOrder(bool fileStore)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-file-journal-{Guid.NewGuid():N}");
        try
        {
            var key = new ThreadKey("session-1", "main");
            var at = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            ISessionStore store = fileStore
                ? new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec)
                : new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec);
            await store.AppendThreadEventsAsync(key,
            [
                Scoped(key, new ThreadExecutionStartedEvent("run-1", "writer", at)),
                Scoped(key, ModelCall("openai", "gpt-a")),
                Scoped(key, new ProviderOperationUsageEvent(
                    "turn-1", "embed-1", null, 1, ProviderOperationKind.Embeddings, HPD.Agent.Providers.ProviderClientFamily.Embeddings,
                    ProviderOperationOutcome.Succeeded, null, "openai", "text-embedding", null) { ThreadExecutionId = "run-1" }),
                Scoped(key, ModelCall("anthropic", "claude")),
                Scoped(key, ModelCall("openai", "gpt-a")),
                Scoped(key, new ThreadExecutionFinishedEvent("run-1", "writer", ThreadExecutionOutcome.Succeeded, at.AddMinutes(1)))
            ]);

            // The file store is read back from disk by a new instance; the in-memory store from the same instance.
            var reader = fileStore ? new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec) : store;
            var events = await ThreadExecutionJournal.For(reader).ReadAsync(key, CancellationToken.None);
            var execution = Assert.Single(ThreadExecutionProjector.Project("writer", key.SessionId, key.ThreadId, events!));

            Assert.Equal(
                [new ThreadExecutionModel("openai", "gpt-a"), new ThreadExecutionModel("openai", "text-embedding"), new ThreadExecutionModel("anthropic", "claude")],
                execution.Models);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }

        static AgentEvent ModelCall(string provider, string model) => new AgentTurnFinishedEvent(
            "turn-1", 0, Guid.NewGuid().ToString("N"), null, 1, HPD.Agent.Providers.ProviderClientFamily.Chat,
            ProviderOperationOutcome.Succeeded, null, provider, model, null, ProviderAttemptKind.Initial, null) { ThreadExecutionId = "run-1" };
    }

    private static async Task StartAsync(ISessionStore store, ThreadKey key, string executionId, string agentId, DateTimeOffset at)
        => await store.AppendThreadEventsAsync(key, [Scoped(key, new ThreadExecutionStartedEvent(executionId, agentId, at))]);

    private static async Task<string[]> ListAsync(ISessionStore store, ThreadExecutionQuery query)
    {
        var ids = new List<string>();
        await foreach (var start in store.ListExecutionStartsAsync(query))
            ids.Add(start.ThreadExecutionId);
        return [.. ids];
    }

    [Fact]
    public async Task FileStore_RebuildsAnIncompatibleDerivedDescriptorFromTheJournal()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-file-journal-{Guid.NewGuid():N}");
        try
        {
            var key = new ThreadKey("session-1", "main");
            var store = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            await store.AppendThreadEventsAsync(
                key,
                [Scoped(key, new TextDeltaEvent("committed", "message-1"))]);

            var descriptorPath = Path.Combine(
                directory, "sessions", key.SessionId, "threads", key.ThreadId, "thread.descriptor.json");
            var descriptor = await File.ReadAllTextAsync(descriptorPath);
            await File.WriteAllTextAsync(descriptorPath, descriptor.Replace("\"version\": 3", "\"version\": 1"));

            var reopened = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            var recovered = await reopened.GetThreadEventHeadAsync(key);

            Assert.Equal(new ThreadJournalCursor(1), recovered!.Cursor);
            Assert.Contains("\"version\": 3", await File.ReadAllTextAsync(descriptorPath));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    private static AgentEvent Scoped(ThreadKey key, AgentEvent evt)
        => evt with { SessionId = key.SessionId, ThreadId = key.ThreadId };

    private static async Task WaitUntilAsync(Func<bool> predicate, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (!predicate())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Condition was not reached before the timeout.");
            await Task.Delay(10);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InputReceipts_ReturnTheFirstReceiptForARepeatedKeyAndFollowDeletion(bool fileStore)
    {
        await WithStoreAsync(fileStore, async store =>
        {
            var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var retention = new InputReceiptRetention(TimeSpan.FromHours(1), 100);

            var first = await store.RecordInputReceiptAsync("session-a", new InputReceipt("k1", t0, "Accepted"), retention);
            var repeat = await store.RecordInputReceiptAsync("session-a", new InputReceipt("k1", t0.AddMinutes(5), "NoActiveExecution"), retention);
            var otherSession = await store.RecordInputReceiptAsync("session-b", new InputReceipt("k1", t0.AddMinutes(5)), retention);

            Assert.True(first.Recorded);
            Assert.False(repeat.Recorded);
            Assert.Equal(t0, repeat.Receipt.ReceivedAt);
            Assert.Equal("Accepted", repeat.Receipt.Result);
            Assert.True(otherSession.Recorded);

            await store.DeleteSessionAsync("session-a");
            Assert.True((await store.RecordInputReceiptAsync("session-a", new InputReceipt("k1", t0.AddMinutes(6)), retention)).Recorded);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InputReceipts_ForgetKeysOutsideTheWindowAndPastTheCap(bool fileStore)
    {
        await WithStoreAsync(fileStore, async store =>
        {
            var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var retention = new InputReceiptRetention(TimeSpan.FromHours(1), 2);

            await store.RecordInputReceiptAsync("s", new InputReceipt("old", t0), retention);
            Assert.True((await store.RecordInputReceiptAsync("s", new InputReceipt("old", t0.AddHours(2)), retention)).Recorded);

            await store.RecordInputReceiptAsync("s", new InputReceipt("a", t0.AddHours(2).AddMinutes(1)), retention);
            await store.RecordInputReceiptAsync("s", new InputReceipt("b", t0.AddHours(2).AddMinutes(2)), retention);
            Assert.True((await store.RecordInputReceiptAsync("s", new InputReceipt("old", t0.AddHours(2).AddMinutes(3)), retention)).Recorded);
            Assert.False((await store.RecordInputReceiptAsync("s", new InputReceipt("b", t0.AddHours(2).AddMinutes(4)), retention)).Recorded);
        });
    }

    [Fact]
    public async Task FileStore_KeepsInputReceiptsAcrossRestarts()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-file-receipts-{Guid.NewGuid():N}");
        try
        {
            var t0 = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
            var first = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            await first.RecordInputReceiptAsync("s", new InputReceipt("k1", t0, "Accepted"), InputReceiptRetention.Default);

            var reopened = new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec);
            var repeat = await reopened.RecordInputReceiptAsync("s", new InputReceipt("k1", t0.AddMinutes(1)), InputReceiptRetention.Default);

            Assert.False(repeat.Recorded);
            Assert.Equal(t0, repeat.Receipt.ReceivedAt);
            Assert.Equal("Accepted", repeat.Receipt.Result);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    private static async Task WithStoreAsync(bool fileStore, Func<ISessionStore, Task> test)
    {
        if (!fileStore)
        {
            await test(new InMemorySessionStore(HPD.Agent.Tests.TestEventApplication.Codec));
            return;
        }

        var directory = Path.Combine(Path.GetTempPath(), $"hpd-file-journal-{Guid.NewGuid():N}");
        try
        {
            await test(new FileSessionStore(directory, HPD.Agent.Tests.TestEventApplication.Codec));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }
}
