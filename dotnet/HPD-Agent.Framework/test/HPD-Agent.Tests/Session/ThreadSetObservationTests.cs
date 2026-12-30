using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Tests.SubAgents;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Session;

/// <summary>One observation of a session or thread hierarchy replays its threads, then follows them live.</summary>
public sealed class ThreadSetObservationTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private readonly string _directory = Directory.CreateTempSubdirectory("hpd-thread-set-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    private static Task<AgentRuntime> BuildAsync(FakeChatClient client, ISessionStore store) =>
        new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithSessionStore(store)
            .WithHostAutoApproval()
            .AddAgent("parent", new AgentConfig
            {
                Name = "Support Parent",
                MaxAgenticIterations = 5,
                Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() }
            }.WithToolHarness<CatalogTestHarness>())
            .BuildAsync();

    private FileSessionStore OpenStore() => new(_directory, TestEventApplication.Codec);

    /// <summary>The parent calls its subagent, the subagent reports, and the parent answers.</summary>
    private static void EnqueueSubAgentTurn(FakeChatClient client)
    {
        client.EnqueueToolCall("SubAgents", "call-subagent", new Dictionary<string, object?>
        {
            ["arguments"] = new Dictionary<string, object?>
            {
                ["request"] = new Dictionary<string, object?>
                {
                    ["action"] = "support_escalation",
                    ["input"] = "help with this order"
                }
            }
        });
        client.EnqueueToolCall("Parent", "report-1", new Dictionary<string, object?>
        {
            ["request"] = new Dictionary<string, object?> { ["action"] = "complete", ["report"] = "child handled it" }
        });
        client.EnqueueTextResponse("parent saw the report");
    }

    private static UserMessagesInputEvent Say(ThreadKey thread, string text) => new()
    {
        Messages = [new ChatMessage(ChatRole.User, text)],
        SessionId = thread.SessionId,
        ThreadId = thread.ThreadId,
        RunConfig = new AgentRunConfig
        {
            Security = new AgentSecuritySettings { Approval = AgentApprovalPolicy.AutoApprove }
        }
    };

    /// <summary>Reads one observation in the background of a test, step by step.</summary>
    private sealed class Watch : IAsyncDisposable
    {
        private readonly ThreadSetObservation _observation;
        private readonly CancellationTokenSource _stop = new();
        private readonly IAsyncEnumerator<ThreadSetDelivery> _deliveries;
        private Task<bool>? _next;

        public Watch(ThreadSetObservation observation, ThreadSetCursor? after = null)
        {
            _observation = observation;
            _deliveries = observation.ReadAsync(after is null ? null : ThreadSetReadStart.After(after), _stop.Token).GetAsyncEnumerator(_stop.Token);
        }

        public List<ThreadSetDelivery> Seen { get; } = [];

        /// <summary>Reads until <paramref name="done"/> holds, calling <paramref name="onEach"/> after each delivery.</summary>
        public async Task UntilAsync(
            Func<IReadOnlyList<ThreadSetDelivery>, Task<bool>> done,
            Func<ThreadSetDelivery, Task>? onEach = null)
        {
            using var timeout = new CancellationTokenSource(Wait);
            while (!await done(Seen))
            {
                if (!await NextAsync(TimeSpan.FromMilliseconds(50), timeout.Token))
                    continue;
                if (onEach is not null)
                    await onEach(Seen[^1]);
            }
        }

        /// <summary>Reads until nothing arrives for a while.</summary>
        public async Task UntilQuietAsync()
        {
            using var timeout = new CancellationTokenSource(Wait);
            while (await NextAsync(TimeSpan.FromMilliseconds(500), timeout.Token))
            {
            }
        }

        private async Task<bool> NextAsync(TimeSpan patience, CancellationToken timeout)
        {
            _next ??= _deliveries.MoveNextAsync().AsTask();
            if (await Task.WhenAny(_next, Task.Delay(patience, timeout)) != _next)
            {
                timeout.ThrowIfCancellationRequested();
                return false;
            }
            Assert.True(await _next);
            _next = null;
            Seen.Add(_deliveries.Current);
            return true;
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            if (_next is not null)
            {
                try
                {
                    await _next;
                }
                catch (OperationCanceledException)
                {
                }
            }
            await _deliveries.DisposeAsync();
            await _observation.DisposeAsync();
            _stop.Dispose();
        }
    }

    /// <summary>Whether every thread of the session has been read to its journal head.</summary>
    private static async Task<bool> AtHeadsAsync(ISessionStore store, string sessionId, ThreadSetCursor cursor)
    {
        await foreach (var thread in store.ListThreadsAsync(sessionId, new ThreadListRequest()))
        {
            if ((await store.GetThreadEventHeadAsync(thread.Key))!.ThreadSequenceNumber != cursor[thread.Key].SequenceNumber)
                return false;
        }
        return true;
    }

    private static bool Finished(IReadOnlyList<ThreadSetDelivery> seen, ThreadKey thread, int turns = 1) =>
        seen.Count(item => item.Delivery.Route.Origin == thread && item.Delivery.Event is ThreadExecutionFinishedEvent) >= turns;

    /// <summary>
    /// Each thread's committed events were read once each, in order, from its first event to its head, except a stored
    /// delta whose message was already read live in chunks.
    /// </summary>
    private static async Task AssertEveryThreadReadOnceAsync(ISessionStore store, string sessionId, IEnumerable<ThreadSetDelivery> seen)
    {
        var all = seen.ToList();
        var committed = all.Where(item => item.Delivery.Event.ThreadSequenceNumber > 0).ToList();
        await foreach (var thread in store.ListThreadsAsync(sessionId, new ThreadListRequest()))
        {
            var streamed = all
                .Where(item => item.Delivery.Route.Origin == thread.Key && item.Delivery.Event.ThreadSequenceNumber == 0)
                .Select(item => DeltaMessageId(item.Delivery.Event))
                .OfType<string>()
                .ToHashSet();
            var expected = new List<long>();
            await foreach (var batch in store.ReadThreadEventsAsync(thread.Key, new ThreadEventReadRequest(ThreadJournalCursor.Start)))
            {
                expected.AddRange(batch.Events
                    .Where(evt => DeltaMessageId(evt) is not { } messageId || !streamed.Contains(messageId))
                    .Select(evt => evt.ThreadSequenceNumber));
            }
            Assert.Equal(
                expected,
                committed.Where(item => item.Delivery.Route.Origin == thread.Key)
                    .Select(item => item.Delivery.Event.ThreadSequenceNumber));
        }
    }

    private static string? DeltaMessageId(AgentEvent evt) => evt switch
    {
        TextDeltaEvent text => text.MessageId,
        ReasoningDeltaEvent reasoning => reasoning.MessageId,
        _ => null
    };

    private static string Text<T>(IEnumerable<ThreadSetDelivery> seen) where T : AgentEvent =>
        string.Concat(seen.Select(item => item.Delivery.Event switch
        {
            TextDeltaEvent text when typeof(T) == typeof(TextDeltaEvent) => text.Text,
            ReasoningDeltaEvent reasoning when typeof(T) == typeof(ReasoningDeltaEvent) => reasoning.Text,
            _ => ""
        }));

    [Fact]
    public async Task AReaderThatFallsBehind_DoesNotStallTheTurn_AndResumesFromItsCursor()
    {
        var client = new FakeChatClient { ChunkDelay = TimeSpan.Zero };
        var chunks = Enumerable.Range(0, 5000).Select(index => $"{index % 10}").ToArray();
        await using var runtime = await BuildAsync(client, new InMemorySessionStore(TestEventApplication.Codec));
        var main = (await runtime.CreateSessionAsync()).Key;
        var sessionId = main.SessionId;
        await using var slow = runtime.Observe(ThreadSetScope.Session(sessionId));
        await using var reader = slow.ReadAsync().GetAsyncEnumerator();

        // The reader is live: it has read the first turn.
        client.EnqueueTextResponse("short");
        await runtime.RunAsync(Say(main, "hi")).Completion.WaitAsync(Wait);
        while (await reader.MoveNextAsync().AsTask().WaitAsync(Wait) && reader.Current.Delivery.Event is not ThreadExecutionFinishedEvent)
        {
        }

        // It stops reading while a long reply streams; the turn still finishes.
        client.EnqueueStreamingResponse(chunks);
        await runtime.RunAsync(Say(main, "talk a lot")).Completion.WaitAsync(Wait);

        var fellBehind = await Assert.ThrowsAsync<ThreadSetObservationFellBehindException>(async () =>
        {
            while (await reader.MoveNextAsync())
            {
            }
        });

        await using var resumed = new Watch(runtime.Observe(ThreadSetScope.Session(sessionId)), fellBehind.Cursor);
        await resumed.UntilAsync(seen => Task.FromResult(Finished(seen, main)));
        Assert.Equal(string.Concat(chunks), Text<TextDeltaEvent>(resumed.Seen));
        Assert.DoesNotContain(resumed.Seen, item => item.Delivery.Event is TextDeltaEvent { Text: "short" });
    }

    [Fact]
    public async Task ReadingLive_SkipsHistory_AndReadsLaterEventsOnceWithCursorsToResumeFrom()
    {
        var client = new FakeChatClient();
        await using var runtime = await BuildAsync(client, OpenStore());
        var main = (await runtime.CreateSessionAsync()).Key;
        var sessionId = main.SessionId;
        client.EnqueueTextResponse("before");
        await runtime.RunAsync(Say(main, "first")).Completion.WaitAsync(Wait);

        await using var observation = runtime.Observe(ThreadSetScope.Session(sessionId));
        client.EnqueueStreamingResponse("af", "ter");
        await runtime.RunAsync(Say(main, "second")).Completion.WaitAsync(Wait);
        await observation.DisposeAsync();
        var seen = new List<ThreadSetDelivery>();
        await foreach (var item in observation.ReadAsync(ThreadSetReadStart.Live))
            seen.Add(item);

        Assert.Equal("after", Text<TextDeltaEvent>(seen));
        Assert.All(seen, item => Assert.True(item.IsLive));
        Assert.Equal(1, seen.Count(item => item.Delivery.Event is ThreadExecutionFinishedEvent));
        var committed = seen.Where(item => item.Delivery.Event.ThreadSequenceNumber > 0)
            .Select(item => item.Delivery.Event.ThreadSequenceNumber).ToList();
        Assert.Equal(committed.Order().Distinct(), committed);
        Assert.Equal(committed[^1], seen[^1].Cursor[main].SequenceNumber);
    }

    [Fact]
    public async Task ALiveReader_ReadsEachMessagesTextOnce_AndAReplayReadsItOnceFromTheJournal()
    {
        var client = new FakeChatClient();
        string sessionId;
        ThreadKey main;
        await using (var runtime = await BuildAsync(client, OpenStore()))
        {
            main = (await runtime.CreateSessionAsync()).Key;
            sessionId = main.SessionId;
            await using var watch = new Watch(runtime.Observe(ThreadSetScope.Session(sessionId)));
            var reading = watch.UntilAsync(seen => Task.FromResult(Finished(seen, main, turns: 2)));

            client.EnqueueStreamingResponse("Hello ", "there, ", "friend.");
            await runtime.RunAsync(Say(main, "hi")).Completion.WaitAsync(Wait);
            client.EnqueueReasoningThenTextResponse("thinking it over", "Second answer.");
            await runtime.RunAsync(Say(main, "again")).Completion.WaitAsync(Wait);
            await reading;

            Assert.Equal("Hello there, friend.Second answer.", Text<TextDeltaEvent>(watch.Seen));
            Assert.Equal("thinking it over", Text<ReasoningDeltaEvent>(watch.Seen));
            Assert.All(watch.Seen.Where(item => DeltaMessageId(item.Delivery.Event) is not null),
                item => Assert.True(item.IsLive));
            await AssertEveryThreadReadOnceAsync(runtime.SessionStore, sessionId, watch.Seen);
        }

        await using (var restarted = await BuildAsync(client, OpenStore()))
        {
            await using var watch = new Watch(restarted.Observe(ThreadSetScope.Session(sessionId)));
            await watch.UntilAsync(seen => Task.FromResult(Finished(seen, main, turns: 2)));

            Assert.Equal("Hello there, friend.Second answer.", Text<TextDeltaEvent>(watch.Seen));
            Assert.Equal("thinking it over", Text<ReasoningDeltaEvent>(watch.Seen));
            Assert.All(watch.Seen, item => Assert.False(item.IsLive));
        }
    }

    [Fact]
    public async Task AReplayThatReadsAFinishedMessage_DropsItsStaleLiveChunks()
    {
        var client = new FakeChatClient { ChunkDelay = TimeSpan.Zero };
        await using var runtime = await BuildAsync(client, OpenStore());
        var main = (await runtime.CreateSessionAsync()).Key;
        // Opened first, so its inbox collects every live chunk; read only after the first turn has finished, so the
        // replay already holds the whole message and the chunks waiting in the inbox are stale.
        await using var watch = new Watch(runtime.Observe(ThreadSetScope.Session(main.SessionId)));

        client.EnqueueStreamingResponse("First ", "answer.");
        await runtime.RunAsync(Say(main, "one")).Completion.WaitAsync(Wait);
        client.EnqueueStreamingResponse("Second.");
        await runtime.RunAsync(Say(main, "two")).Completion.WaitAsync(Wait);
        await watch.UntilAsync(seen => Task.FromResult(Finished(seen, main, turns: 2)));
        await watch.UntilQuietAsync();

        Assert.Equal("First answer.Second.", Text<TextDeltaEvent>(watch.Seen));
    }

    [Fact]
    public async Task AReplayingReadOpenedMidMessage_ReadsTheMessagesWholeTextOnce()
    {
        var client = new FakeChatClient { ChunkDelay = TimeSpan.FromMilliseconds(100) };
        await using var runtime = await BuildAsync(client, OpenStore());
        var main = (await runtime.CreateSessionAsync()).Key;
        var sessionId = main.SessionId;
        await using var first = new Watch(runtime.Observe(ThreadSetScope.Session(sessionId)));
        var underWay = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstReading = first.UntilAsync(
            seen => Task.FromResult(Finished(seen, main)),
            read =>
            {
                if (read.Delivery.Event is TextDeltaEvent)
                    underWay.TrySetResult();
                return Task.CompletedTask;
            });

        client.EnqueueStreamingResponse("One, ", "two, ", "three, ", "four, ", "five.");
        var run = runtime.RunAsync(Say(main, "count"));
        await underWay.Task.WaitAsync(Wait);

        // Opened after the message started: its start is history, its early chunks are gone.
        await using var late = new Watch(runtime.Observe(ThreadSetScope.Session(sessionId)));
        await late.UntilAsync(seen => Task.FromResult(Finished(seen, main)));
        await run.Completion.WaitAsync(Wait);
        await firstReading;

        Assert.Equal("One, two, three, four, five.", Text<TextDeltaEvent>(first.Seen));
        Assert.Equal("One, two, three, four, five.", Text<TextDeltaEvent>(late.Seen));
    }

    [Fact]
    public async Task ASessionObservation_SeesEveryThread_LiveAndOnReplayAfterARestart_IncludingAThreadCreatedDuringReplay()
    {
        var client = new FakeChatClient();
        string sessionId;
        ThreadKey main, second, subAgent;
        await using (var runtime = await BuildAsync(client, OpenStore()))
        {
            main = (await runtime.CreateSessionAsync()).Key;
            sessionId = main.SessionId;
            second = new ThreadKey(sessionId, (await runtime.CreateThreadAsync(sessionId, "second")).ThreadId);
            await using var watch = new Watch(runtime.Observe(ThreadSetScope.Session(sessionId)));
            var reading = watch.UntilAsync(async seen =>
                Finished(seen, main) && Finished(seen, second) &&
                await AtHeadsAsync(runtime.SessionStore, sessionId, seen[^1].Cursor));

            EnqueueSubAgentTurn(client);
            await runtime.RunAsync(Say(main, "Please escalate this.")).Completion.WaitAsync(Wait);
            client.EnqueueTextResponse("the second thread's answer");
            await runtime.RunAsync(Say(second, "hello")).Completion.WaitAsync(Wait);
            await reading;
            var live = watch.Seen;

            subAgent = Assert.Single(live.Select(item => item.Delivery.Route.Origin).Distinct(),
                thread => thread != main && thread != second);
            Assert.Contains(live, item => item.IsLive && item.Delivery.Route.Origin == subAgent);
            Assert.All(live.Where(item => item.Delivery.Route.Origin == subAgent),
                item => Assert.Equal([main, subAgent], item.Delivery.Route.Path));
            await AssertEveryThreadReadOnceAsync(runtime.SessionStore, sessionId, live);
        }

        var store = OpenStore();
        await using (var restarted = await BuildAsync(client, store))
        {
            ThreadKey? late = null;
            await using var watch = new Watch(restarted.Observe(ThreadSetScope.Session(sessionId)));
            await watch.UntilAsync(
                async seen => late is not null && seen.Count > 0 && await AtHeadsAsync(store, sessionId, seen[^1].Cursor),
                async _ =>
                {
                    // Created while the replay is under way, and written to its journal without a live event.
                    if (late is null)
                    {
                        late = new ThreadKey(sessionId, (await restarted.CreateThreadAsync(sessionId, "late")).ThreadId);
                        await store.AppendThreadEventAsync(sessionId, "late", new TextDeltaEvent("late", "message-late"));
                    }
                });
            var replayed = watch.Seen;

            Assert.All(replayed, item => Assert.False(item.IsLive));
            Assert.Equal(
                new[] { main, second, subAgent, late!.Value }.ToHashSet(),
                replayed.Select(item => item.Delivery.Route.Origin).ToHashSet());
            Assert.All(replayed.Where(item => item.Delivery.Route.Origin == subAgent),
                item => Assert.Equal([main, subAgent], item.Delivery.Route.Path));
            await AssertEveryThreadReadOnceAsync(store, sessionId, replayed);
        }
    }

    [Fact]
    public async Task ResumingFromACursor_ReadsEveryLaterEventOnce()
    {
        var client = new FakeChatClient();
        var store = new InMemorySessionStore(TestEventApplication.Codec);
        await using var runtime = await BuildAsync(client, store);
        var main = (await runtime.CreateSessionAsync()).Key;
        var sessionId = main.SessionId;
        var second = new ThreadKey(sessionId, (await runtime.CreateThreadAsync(sessionId, "second")).ThreadId);
        EnqueueSubAgentTurn(client);
        await runtime.RunAsync(Say(main, "Please escalate this.")).Completion.WaitAsync(Wait);
        client.EnqueueTextResponse("first answer");
        await runtime.RunAsync(Say(second, "first")).Completion.WaitAsync(Wait);

        // Read part of the replay, and stop there.
        List<ThreadSetDelivery> first;
        await using (var watch = new Watch(runtime.Observe(ThreadSetScope.Session(sessionId))))
        {
            await watch.UntilAsync(seen => Task.FromResult(seen.Count == 12));
            first = watch.Seen;
        }

        // Events committed while nobody observes, then while the resumed observation replays and follows them.
        client.EnqueueTextResponse("second answer");
        await runtime.RunAsync(Say(second, "second")).Completion.WaitAsync(Wait);
        await using var resumed = new Watch(runtime.Observe(ThreadSetScope.Session(sessionId)), first[^1].Cursor);
        await resumed.UntilAsync(async seen => seen.Count > 0 && await AtHeadsAsync(store, sessionId, seen[^1].Cursor));
        client.EnqueueTextResponse("third answer");
        await runtime.RunAsync(Say(main, "third")).Completion.WaitAsync(Wait);
        await resumed.UntilAsync(async seen => await AtHeadsAsync(store, sessionId, seen[^1].Cursor));

        Assert.Contains(resumed.Seen, item => item.IsLive && item.Delivery.Event.ThreadSequenceNumber > 0);
        await AssertEveryThreadReadOnceAsync(store, sessionId, first.Concat(resumed.Seen));
        Assert.Equal(resumed.Seen[^1].Cursor, ThreadSetCursor.Parse(resumed.Seen[^1].Cursor.ToString()));
    }

    [Fact]
    public async Task AThreadObservation_ReplaysItsDescendants_AndNotItsSiblings()
    {
        var client = new FakeChatClient();
        var store = new InMemorySessionStore(TestEventApplication.Codec);
        await using var runtime = await BuildAsync(client, store);
        var main = (await runtime.CreateSessionAsync()).Key;
        var sessionId = main.SessionId;
        var sibling = new ThreadKey(sessionId, (await runtime.CreateThreadAsync(sessionId, "sibling")).ThreadId);
        var child = new ThreadKey(sessionId, (await runtime.CreateThreadAsync(sessionId, "child", parent: main)).ThreadId);
        var grandchild = new ThreadKey(sessionId, (await runtime.CreateThreadAsync(sessionId, "grandchild", parent: child)).ThreadId);
        foreach (var thread in new[] { main, sibling, child, grandchild })
        {
            client.EnqueueTextResponse($"answer on {thread.ThreadId}");
            await runtime.RunAsync(Say(thread, "hello")).Completion.WaitAsync(Wait);
        }

        async Task<HashSet<ThreadKey>> ReplayedAsync(AgentEventHierarchy hierarchy)
        {
            await using var watch = new Watch(runtime.Observe(ThreadSetScope.Thread(main, hierarchy)));
            await watch.UntilQuietAsync();
            Assert.All(watch.Seen, item => Assert.False(item.IsLive));
            return watch.Seen.Select(item => item.Delivery.Route.Origin).ToHashSet();
        }

        Assert.Equal(new[] { main, child, grandchild }.ToHashSet(), await ReplayedAsync(AgentEventHierarchy.ThreadAndDescendants));
        Assert.Equal(new[] { child }.ToHashSet(), await ReplayedAsync(AgentEventHierarchy.DirectChildren));
        Assert.Equal(new[] { main }.ToHashSet(), await ReplayedAsync(AgentEventHierarchy.ExactThread));
    }

    [Fact]
    public void ACursor_RoundTripsThroughItsToken()
    {
        var main = new ThreadKey("session", "main");
        var child = new ThreadKey("session", "sub/agent:1");
        var cursor = ThreadSetCursor.Start.With(main, new ThreadJournalCursor(12)).With(child, new ThreadJournalCursor(3));

        Assert.Equal(cursor, ThreadSetCursor.Parse(cursor.ToString()));
        Assert.Equal(string.Empty, ThreadSetCursor.Start.ToString());
        Assert.Same(ThreadSetCursor.Start, ThreadSetCursor.Parse(""));
        Assert.Equal(new ThreadJournalCursor(3), cursor[child]);
        Assert.Equal(ThreadJournalCursor.Start, cursor[new ThreadKey("session", "other")]);
        Assert.False(ThreadSetCursor.TryParse("not a cursor", out _));

        // Relative to an anchor, the anchor alone is its sequence number.
        var anchorOnly = ThreadSetCursor.Start.With(main, new ThreadJournalCursor(12));
        Assert.Equal("12", anchorOnly.ToString(main));
        Assert.True(ThreadSetCursor.TryParse("12", main, out var parsed));
        Assert.Equal(anchorOnly, parsed);
        Assert.Equal(cursor.ToString(), cursor.ToString(main));
        Assert.True(ThreadSetCursor.TryParse(cursor.ToString(main), main, out parsed));
        Assert.Equal(cursor, parsed);
    }
}
