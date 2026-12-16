using System.Runtime.CompilerServices;
using HPD.Agent.Channels;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Tests.SubAgents;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Channels;

/// <summary>A channel's output: its scope's events projected into turns, text and requests.</summary>
public sealed class ChannelOutputTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly ChannelKey Slack = new("slack", "T1/C1/1712.55");
    private static readonly ChannelParticipant Ada = new("U1", "Ada");
    private readonly string _directory = Directory.CreateTempSubdirectory("hpd-channel-output-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // ── A turn ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task ATurnReadLive_StartsStreamsItsTextOnceCompletesAndFinishes()
    {
        var client = new FakeChatClient();
        client.EnqueueStreamingResponse("Hel", "lo ", "there");
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        // Live follows from the call, so the whole turn arrives live however fast it runs.
        var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Live);

        await SendAsync(channel, "hi");
        var read = await ReadUntilAsync(outputs, TurnEnded);

        AssertTurn(read, "Hello there");
        Assert.Equal(["Hel", "lo ", "there"], read.OfType<ChannelOutput.TextDelta>().Select(delta => delta.Text));
        Assert.All(read, output => Assert.True(output.IsLive));
    }

    [Fact]
    public async Task ATurnReadFromTheBeginningAfterItEnded_IsReplayed()
    {
        var client = new FakeChatClient();
        client.EnqueueStreamingResponse("Hel", "lo ", "there");
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        await SendAndFinishAsync(channel, "hi");

        var read = await ReadUntilAsync(channel.ReadOutputAsync(ThreadSetReadStart.Beginning), TurnEnded);

        AssertTurn(read, "Hello there");
        Assert.Equal("Hello there", Assert.Single(read.OfType<ChannelOutput.TextDelta>()).Text);
        Assert.All(read, output => Assert.False(output.IsLive));
    }

    [Fact]
    public async Task ATurnReadAfterARestart_StillNamesItsSender()
    {
        var sessions = Path.Combine(_directory, "sessions");
        var channels = Path.Combine(_directory, "channels");
        var client = new FakeChatClient();
        client.EnqueueStreamingResponse("Hel", "lo ", "there");
        await using (var runtime = await BuildAsync(client, builder => builder
                         .WithSessionStore(new FileSessionStore(sessions, TestEventApplication.Codec))
                         .WithChannelStore(channels)))
        {
            await SendAndFinishAsync(await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions()), "hi");
        }

        await using var restarted = await BuildAsync(client, builder => builder
            .WithSessionStore(new FileSessionStore(sessions, TestEventApplication.Codec))
            .WithChannelStore(channels));
        var channel = await restarted.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var read = await ReadUntilAsync(channel.ReadOutputAsync(ThreadSetReadStart.Beginning), TurnEnded);

        AssertTurn(read, "Hello there");
        Assert.All(read, output => Assert.False(output.IsLive));
    }

    // ── Cursors ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task ReadingAfterAnOutputsCursor_ReadsWhatFollows_AndAMessageOnlyWhole()
    {
        var client = new FakeChatClient();
        client.EnqueueStreamingResponse("one ", "two");
        client.EnqueueStreamingResponse("three ", "four");
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Beginning);
        await SendAndFinishAsync(channel, "first");
        await SendAndFinishAsync(channel, "second");
        var live = await ReadUntilAsync(outputs, read => read.Count(TurnEnded) == 2);
        var replayed = await ReadUntilAsync(
            channel.ReadOutputAsync(ThreadSetReadStart.Beginning),
            read => read.Count(TurnEnded) == 2);

        // Live and replayed outputs are read again the same way; live text was in chunks, replayed text is whole.
        foreach (var read in new[] { live, replayed })
        {
            for (var index = 0; index < read.Count; index++)
            {
                // Inside a message, the cursor is before the message: the message is read again from its start.
                var next = MessageStartAt(read, index) ?? index + 1;
                var expected = Comparable(read.Skip(next)).ToList();
                if (expected.Count == 0)
                    continue;

                var resumed = await ReadUntilAsync(
                    channel.ReadOutputAsync(ThreadSetReadStart.After(read[index].Cursor)),
                    seen => Comparable(seen).Count() >= expected.Count);

                Assert.Equal(expected, Comparable(resumed));
                Assert.All(Texts(resumed), text => Assert.Contains(text, new[] { "one two", "three four" }));
                foreach (var completed in resumed.OfType<ChannelOutput.TextCompleted>())
                {
                    Assert.Equal(completed.Text, string.Concat(resumed.OfType<ChannelOutput.TextDelta>()
                        .Where(delta => delta.MessageId == completed.MessageId).Select(delta => delta.Text)));
                }
            }
        }
    }

    [Fact]
    public async Task ReadingLive_SkipsHistory()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("before");
        client.EnqueueTextResponse("after");
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        await SendAndFinishAsync(channel, "first");

        var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Live);
        await SendAndFinishAsync(channel, "second", "input-2");
        var read = await ReadUntilAsync(outputs, TurnEnded);

        var started = Assert.Single(read.OfType<ChannelOutput.TurnStarted>());
        Assert.Equal("input-2", Assert.Single(started.Inputs).ClientInputId);
        Assert.Equal("after", Assert.Single(read.OfType<ChannelOutput.TextCompleted>()).Text);
        Assert.All(read, output => Assert.True(output.IsLive));
    }

    [Fact]
    public async Task AReaderThatFallsBehind_EndsAlone_AndResumesFromItsCursorWithTheMessageWhole()
    {
        var client = new FakeChatClient { ChunkDelay = TimeSpan.Zero };
        var chunks = Enumerable.Range(0, 5000).Select(index => $"{index % 10}").ToArray();
        client.EnqueueTextResponse("short");
        client.EnqueueStreamingResponse(chunks);
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        await using var slow = channel.ReadOutputAsync(ThreadSetReadStart.Beginning).GetAsyncEnumerator();

        // The reader is live: it has read the first turn. It stops reading while a long reply streams.
        await SendAndFinishAsync(channel, "hi");
        while (await slow.MoveNextAsync().AsTask().WaitAsync(Wait) && !TurnEnded(slow.Current))
        {
        }
        await SendAndFinishAsync(channel, "talk a lot");

        var behind = await Assert.ThrowsAsync<ThreadSetObservationFellBehindException>(async () =>
        {
            while (await slow.MoveNextAsync())
            {
            }
        });

        Assert.False(channel.Completion.IsCompleted);
        var resumed = await ReadUntilAsync(channel.ReadOutputAsync(ThreadSetReadStart.After(behind.Cursor)), TurnEnded);
        Assert.Single(resumed.OfType<ChannelOutput.TextStarted>());
        Assert.Equal(string.Concat(chunks), Assert.Single(resumed.OfType<ChannelOutput.TextCompleted>()).Text);
        Assert.Equal(string.Concat(chunks), string.Concat(resumed.OfType<ChannelOutput.TextDelta>().Select(delta => delta.Text)));
    }

    // ── How a turn ends ──────────────────────────────────────────────────────

    [Fact]
    public async Task AFailedTurn_IsTurnFailedWithTheErrorsType()
    {
        // Nothing is queued, so the model call fails.
        await using var runtime = await BuildAsync(new FakeChatClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Beginning);

        await SendAsync(channel, "hi");
        var read = await ReadUntilAsync(outputs, TurnEnded);

        var failed = Assert.IsType<ChannelOutput.TurnFailed>(read[^1]);
        var finished = Assert.IsType<ThreadExecutionFinishedEvent>(failed.Source.Event);
        Assert.False(string.IsNullOrEmpty(failed.SafeCode));
        Assert.Equal(finished.Error!.Type, failed.SafeCode);
    }

    [Fact]
    public async Task ACancelledTurn_IsTurnFinishedCancelled()
    {
        var client = new HeldChatClient();
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Beginning);

        var started = Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" }));
        await client.Called.WaitAsync(Wait);
        Assert.True((await ThreadExecutionControllerRegistry.For(runtime.SessionStore)
            .CancelAsync((await MainAsync(runtime, channel)), started.ThreadExecutionId, "test")).Accepted);
        var read = await ReadUntilAsync(outputs, TurnEnded);

        Assert.Equal(ThreadExecutionOutcome.Cancelled, Assert.IsType<ChannelOutput.TurnFinished>(read[^1]).Outcome);
    }

    // ── Which turns are the conversation ─────────────────────────────────────

    [Fact]
    public async Task TheChannelsSayAndReplace_AreConversationText_AndAnOutsideSayIsOther()
    {
        await using var runtime = await BuildAsync(new FakeChatClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Beginning);

        await channel.SayAsync("Hello, how can I help?");
        await runtime.SayAsync((await MainAsync(runtime, channel)), "Said from outside.");
        var history = await runtime.SessionStore.ProjectThreadAsync(
            channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!, ThreadProjectionPurpose.ThreadHistory);
        var greeting = history!.Messages.First().MessageId!;
        await channel.ReplaceMessageAsync(greeting, "Hello", "heard");
        var read = await ReadUntilAsync(outputs, seen => seen.Count(TurnEnded) == 2);

        Assert.Equal("Hello, how can I help?", Assert.Single(read.OfType<ChannelOutput.TextCompleted>()).Text);
        Assert.Equal(greeting, Assert.Single(read.OfType<ChannelOutput.TextStarted>()).MessageId);
        var replaced = Assert.Single(read.OfType<ChannelOutput.TextReplaced>());
        Assert.Equal((greeting, "Hello"), (replaced.MessageId, replaced.Text));
        Assert.Equal(2, read.OfType<ChannelOutput.TurnStarted>().Count());
        Assert.Contains(read, output => output is ChannelOutput.Other { Source.Event: TextDeltaEvent { Text: "Said from outside." } });
        Assert.Contains(read, output => output is ChannelOutput.Other { Source.Event: ThreadExecutionStartedEvent });
        Assert.DoesNotContain(read, output => output is ChannelOutput.TextDelta { Text: "Said from outside." });
    }

    [Fact]
    public async Task ASubAgentsTurnAndText_AreOther()
    {
        var client = new FakeChatClient();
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
        client.EnqueueTextWithToolCall("child is on it", "Parent", "report-1", new Dictionary<string, object?>
        {
            ["request"] = new Dictionary<string, object?> { ["action"] = "complete", ["report"] = "child handled it" }
        });
        client.EnqueueTextResponse("parent saw the report");
        await using var runtime = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithHostAutoApproval()
            .AddAgent("parent", new AgentConfig
            {
                Name = "Support Parent",
                MaxAgenticIterations = 5,
                Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
            }.WithToolHarness<CatalogTestHarness>(), isDefault: true)
            .BuildAsync();
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        await SendAndFinishAsync(channel, "Escalate.");

        var read = await ReadUntilAsync(
            channel.ReadOutputAsync(ThreadSetReadStart.Beginning),
            seen => seen.Count(output => output.Source.Event is ThreadExecutionFinishedEvent) == 2);

        // The parent's text before its tool call is empty.
        Assert.Equal(["", "parent saw the report"], read.OfType<ChannelOutput.TextCompleted>().Select(completed => completed.Text));
        Assert.Single(read.OfType<ChannelOutput.TurnStarted>());
        Assert.All(
            read.Where(output => output is not ChannelOutput.Other and not ChannelOutput.Request and not ChannelOutput.RequestClosed),
            output => Assert.Single(output.Source.Route.Path));
        Assert.Contains(read, output => output is ChannelOutput.Other
        {
            Source: { Event: ThreadExecutionStartedEvent, Route.Path.Count: 2 }
        });
        Assert.Contains(read, output => output is ChannelOutput.Other
        {
            Source: { Event: TextDeltaEvent { Text: "child is on it" }, Route.Path.Count: 2 }
        });
    }

    [Fact]
    public async Task InThreadScope_TheAttachedThreadIsTheConversation_ADescendantIsOther_AndOtherThreadsAreNotRead()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("on the app thread");
        client.EnqueueTextResponse("on a sibling");
        client.EnqueueTextResponse("on a child");
        await using var runtime = await BuildAsync(client);
        var session = (await runtime.CreateSessionAsync()).SessionId;
        var app = new ThreadKey(session, (await runtime.CreateThreadAsync(session, "app")).ThreadId);
        var sibling = new ThreadKey(session, (await runtime.CreateThreadAsync(session, "sibling")).ThreadId);
        var child = new ThreadKey(session, (await runtime.CreateThreadAsync(session, "child", parent: app)).ThreadId);
        var channel = await runtime.Channels.AttachAsync(Slack, app, new ChannelOptions());
        var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Beginning);

        await SendAndFinishAsync(channel, "hi");
        await runtime.RunAsync(Message(sibling, "hi")).Completion.WaitAsync(Wait);
        await runtime.RunAsync(Message(child, "hi")).Completion.WaitAsync(Wait);
        var read = await ReadUntilAsync(outputs, seen => seen.Count(output =>
            output.Source.Event is ThreadExecutionFinishedEvent) == 2);

        Assert.DoesNotContain(read, output => output.Source.Route.Origin == sibling);
        Assert.Equal("on the app thread", Assert.Single(read.OfType<ChannelOutput.TextCompleted>()).Text);
        Assert.All(
            read.Where(output => output.Source.Route.Origin == child),
            output => Assert.IsType<ChannelOutput.Other>(output));
        Assert.Contains(read, output => output.Source is { Event: TextDeltaEvent { Text: "on a child" } } &&
                                        output.Source.Route.Origin == child);
    }

    // ── Requests ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task APermissionRequest_IsARequest_AndAnsweringItElsewhereClosesIt()
    {
        var client = new FakeChatClient();
        client.EnqueueToolCall("Erase", "call-1", new Dictionary<string, object?>());
        client.EnqueueTextResponse("done");
        await using var runtime = await BuildAsync(client, builder => builder.WithPermissions(), config =>
        {
            config = config with { Functions = config.Functions.Add(HPDAIFunctionFactory.Create(
                async (_, _, _) => "erased",
                new HPDAIFunctionFactoryOptions
                {
                    Name = "Erase",
                    Description = "Erases a value",
                    FunctionPermission = AIFunctionPermissionDeclaration.Required("Erase")
                })) };
            return config;
        });
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        await using var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Beginning).GetAsyncEnumerator();

        await SendAsync(channel, "erase it");
        var request = Assert.IsType<ChannelOutput.Request>(await NextAsync(outputs, output => output is ChannelOutput.Request));
        var permission = Assert.IsType<PermissionRequestEvent>(request.Source.Event);
        Assert.Equal(permission.RequestId, request.RequestId);
        var answer = await runtime.RunAsync(new RespondInputEvent
        {
            Response = new PermissionResponseEvent(permission.RequestId, permission.SourceName, "allow_once")
            {
                SessionId = permission.SessionId,
                ThreadId = permission.ThreadId,
                ThreadExecutionId = permission.ThreadExecutionId
            }
        }).Completion.WaitAsync(Wait);
        Assert.True(Assert.IsType<AgentInputResult.Responded>(answer).Result.Accepted);

        var closed = Assert.IsType<ChannelOutput.RequestClosed>(
            await NextAsync(outputs, output => output is ChannelOutput.RequestClosed));
        Assert.Equal(request.RequestId, closed.RequestId);
        Assert.Equal(RequestClosedReason.Answered, closed.Reason);
        Assert.IsType<ChannelOutput.TurnFinished>(await NextAsync(outputs, TurnEnded));
    }

    // ── Readers and closing ──────────────────────────────────────────────────

    [Fact]
    public async Task TwoReaders_EachGetEverything_AndClosingEndsBoth()
    {
        var client = new FakeChatClient();
        client.EnqueueStreamingResponse("Hel", "lo ", "there");
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var first = ReadAllAsync(channel.ReadOutputAsync(ThreadSetReadStart.Beginning));
        var second = ReadAllAsync(channel.ReadOutputAsync(ThreadSetReadStart.Live));

        await SendAndFinishAsync(channel, "hi");
        await Task.Delay(200);
        await channel.CloseAsync("done");
        var firstRead = await first.WaitAsync(Wait);
        var secondRead = await second.WaitAsync(Wait);

        AssertTurn(firstRead, "Hello there");
        // The live reader starts at the first event published after it opened: the turn's start.
        Assert.Equal(
            firstRead.SkipWhile(output => output is not ChannelOutput.TurnStarted).Select(Signature),
            secondRead.Select(Signature));
        Assert.True(channel.Completion.IsCompleted);
        Assert.Throws<ObjectDisposedException>(() => channel.ReadOutputAsync(ThreadSetReadStart.Beginning));
    }

    [Fact]
    public async Task ClosingTheChannel_EndsAReadWaitingForLiveEvents()
    {
        await using var runtime = await BuildAsync(new FakeChatClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var reading = ReadAllAsync(channel.ReadOutputAsync(ThreadSetReadStart.Live));
        var never = channel.ReadOutputAsync(ThreadSetReadStart.Beginning);

        await Task.Delay(100);
        Assert.False(reading.IsCompleted);
        await channel.CloseAsync("done");

        Assert.Empty(await reading.WaitAsync(Wait));
        Assert.Empty(await ReadAllAsync(never).WaitAsync(Wait));
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static Task<AgentRuntime> BuildAsync(
        IChatClient client,
        Func<AgentRuntimeBuilder, AgentRuntimeBuilder>? configure = null,
        Func<AgentConfig, AgentConfig>? configureAgent = null)
    {
        var config = new AgentConfig
        {
            Name = "first",
            Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
        };
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition);
        builder = configure?.Invoke(builder) ?? builder;
        return builder.AddAgent("first", configureAgent?.Invoke(config) ?? config, isDefault: true).BuildAsync();
    }

    private static async Task<ThreadKey> MainAsync(AgentRuntime runtime, AgentChannel channel) =>
        new(channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!);

    private static UserMessagesInputEvent Message(ThreadKey thread, string text) => new()
    {
        Messages = [new ChatMessage(ChatRole.User, text)],
        SessionId = thread.SessionId,
        ThreadId = thread.ThreadId
    };

    private static async Task SendAsync(AgentChannel channel, string text, string? clientInputId = null) =>
        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(
            new ChannelInput { Sender = Ada, Text = text, ClientInputId = clientInputId }));

    private static async Task SendAndFinishAsync(AgentChannel channel, string text, string? clientInputId = null)
    {
        await SendAsync(channel, text, clientInputId);
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);
    }

    private static bool TurnEnded(ChannelOutput output) =>
        output is ChannelOutput.TurnFinished or ChannelOutput.TurnFailed;

    /// <summary>Asserts the conversation outputs of one turn that answered Ada with <paramref name="text"/>.</summary>
    private static void AssertTurn(IReadOnlyList<ChannelOutput> read, string text)
    {
        var conversation = read.Where(output => output is not ChannelOutput.Other).ToList();
        var started = Assert.IsType<ChannelOutput.TurnStarted>(conversation[0]);
        Assert.Equal("first", started.AgentId);
        var input = Assert.Single(started.Inputs);
        Assert.Equal(("U1", "Ada"), (input.AuthorId, input.AuthorName));
        var textStarted = Assert.IsType<ChannelOutput.TextStarted>(conversation[1]);
        Assert.Equal("first", textStarted.AgentId);
        var deltas = conversation.Skip(2).TakeWhile(output => output is ChannelOutput.TextDelta)
            .Cast<ChannelOutput.TextDelta>().ToList();
        Assert.All(deltas, delta => Assert.Equal(textStarted.MessageId, delta.MessageId));
        Assert.Equal(text, string.Concat(deltas.Select(delta => delta.Text)));
        var completed = Assert.IsType<ChannelOutput.TextCompleted>(conversation[2 + deltas.Count]);
        Assert.Equal((textStarted.MessageId, text), (completed.MessageId, completed.Text));
        Assert.Equal(
            ThreadExecutionOutcome.Succeeded,
            Assert.IsType<ChannelOutput.TurnFinished>(Assert.Single(conversation.Skip(3 + deltas.Count))).Outcome);
    }

    /// <summary>The index of the start of the message <paramref name="index"/> is inside; null when it is in none.</summary>
    private static int? MessageStartAt(IReadOnlyList<ChannelOutput> read, int index)
    {
        for (var at = index; at >= 0; at--)
        {
            switch (read[at])
            {
                case ChannelOutput.TextCompleted:
                    return null;
                case ChannelOutput.TextStarted:
                    return at;
            }
        }
        return null;
    }

    /// <summary>
    /// What a resumed read must repeat exactly: every output but text chunks, which differ between live and replay,
    /// and uncommitted events, which only a live read sees.
    /// </summary>
    private static IEnumerable<string> Comparable(IEnumerable<ChannelOutput> read) => read
        .Where(output => output is not ChannelOutput.TextDelta &&
                         (output is not ChannelOutput.Other || output.Source.Event.ThreadSequenceNumber > 0))
        .Select(Signature);

    private static IEnumerable<string> Texts(IEnumerable<ChannelOutput> read) =>
        read.OfType<ChannelOutput.TextCompleted>().Select(completed => completed.Text);

    private static string Signature(ChannelOutput output) => output switch
    {
        ChannelOutput.TurnStarted started => $"TurnStarted {started.Source.Event.ThreadExecutionId}",
        ChannelOutput.TextStarted started => $"TextStarted {started.MessageId}",
        ChannelOutput.TextDelta delta => $"TextDelta {delta.MessageId} {delta.Text}",
        ChannelOutput.TextCompleted completed => $"TextCompleted {completed.MessageId} {completed.Text}",
        ChannelOutput.TurnFinished finished => $"TurnFinished {finished.Outcome}",
        _ => $"{output.GetType().Name} {output.Source.Event.GetType().Name} {output.Source.Event.ThreadSequenceNumber}"
    };

    private static async Task<List<ChannelOutput>> ReadUntilAsync(
        IAsyncEnumerable<ChannelOutput> outputs,
        Func<IReadOnlyList<ChannelOutput>, bool> done)
    {
        using var timeout = new CancellationTokenSource(Wait);
        var read = new List<ChannelOutput>();
        await foreach (var output in outputs.WithCancellation(timeout.Token))
        {
            read.Add(output);
            if (done(read))
                break;
        }
        return read;
    }

    private static Task<List<ChannelOutput>> ReadUntilAsync(
        IAsyncEnumerable<ChannelOutput> outputs,
        Func<ChannelOutput, bool> last) => ReadUntilAsync(outputs, read => last(read[^1]));

    private static async Task<ChannelOutput> NextAsync(
        IAsyncEnumerator<ChannelOutput> outputs,
        Func<ChannelOutput, bool> match)
    {
        while (await outputs.MoveNextAsync().AsTask().WaitAsync(Wait))
        {
            if (match(outputs.Current))
                return outputs.Current;
        }
        throw new InvalidOperationException("The read ended before the output arrived.");
    }

    private static async Task<List<ChannelOutput>> ReadAllAsync(IAsyncEnumerable<ChannelOutput> outputs)
    {
        var read = new List<ChannelOutput>();
        await foreach (var output in outputs)
            read.Add(output);
        return read;
    }

    /// <summary>Holds every model call until it is cancelled.</summary>
    private sealed class HeldChatClient : IChatClient
    {
        private readonly TaskCompletionSource _called = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Called => _called.Task;

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            _called.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("Unreachable.");
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            _called.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            yield break;
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("held", null, "test-model") : null;

        public void Dispose() { }
    }
}
