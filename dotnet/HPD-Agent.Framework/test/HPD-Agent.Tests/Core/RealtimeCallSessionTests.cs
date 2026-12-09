using System.Runtime.CompilerServices;
using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

#pragma warning disable MEAI001

/// <summary>A live call's realtime session: streamed audio, committed turns, one provider session per call.</summary>
public sealed class RealtimeCallSessionTests
{
    [Fact]
    public async Task AudioBeforeTheFirstTurn_IsHeld_ThenSentInOrderWithTheCommit_BeforeTheResponseRequest()
    {
        var client = new RecordingRealtimeClient();
        await using var call = new RealtimeCallSession();
        await call.AppendAudioAsync(new byte[] { 1, 1 });
        await call.AppendAudioAsync(new byte[] { 2, 2 });
        await call.AppendAudioAsync(new byte[] { 3, 3 });
        await call.CommitTurnAsync("turn-1");
        Assert.False(call.IsOpen);
        Assert.Empty(client.Sessions);

        client.Script(ResponseDone("resp-1"));
        var executor = new RealtimeProviderProtocolParticipantV1();
        _ = await ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-1")));

        var session = Assert.Single(client.Sessions);
        Assert.True(call.IsOpen);
        Assert.Collection(
            session.Sent,
            message => Assert.Equal([1, 1], Appended(message)),
            message => Assert.Equal([2, 2], Appended(message)),
            message => Assert.Equal([3, 3], Appended(message)),
            message => Assert.IsType<InputAudioBufferCommitRealtimeClientMessage>(message),
            message => Assert.Null(Assert.IsType<CreateResponseRealtimeClientMessage>(message).Items));

        // The provider's turn detection is off and the audio is PCM at the call's rate both ways.
        Assert.False(session.Options!.VoiceActivityDetection!.Enabled);
        Assert.Equal("audio/pcm", session.Options.InputAudioFormat!.MediaType);
        Assert.Equal(24000, session.Options.InputAudioFormat.SampleRate);
        Assert.Equal(24000, session.Options.OutputAudioFormat!.SampleRate);

        // Once open, audio goes straight to the provider, in order.
        await call.AppendAudioAsync(new byte[] { 4, 4 });
        await call.AppendAudioAsync(new byte[] { 5, 5 });
        Assert.Equal([4, 4], Appended(session.Sent[^2]));
        Assert.Equal([5, 5], Appended(session.Sent[^1]));
    }

    [Fact]
    public async Task EachCall_HasItsOwnProviderSession_ClosedWithTheCall_NotWithTheAgent()
    {
        var client = new RecordingRealtimeClient();
        var executor = new RealtimeProviderProtocolParticipantV1();
        var first = new RealtimeCallSession();
        var second = new RealtimeCallSession();
        await first.CommitTurnAsync("a");
        await second.CommitTurnAsync("b");

        client.Script(ResponseDone("resp-a"));
        _ = await ReadAsync(executor.RunAsync(CallTurn(client, first, "a")));
        client.ScriptNextSession(ResponseDone("resp-b"));
        _ = await ReadAsync(executor.RunAsync(CallTurn(client, second, "b")));
        client.Sessions[0].ServerMessages.Enqueue(ResponseDone("resp-a2"));
        await first.CommitTurnAsync("a2");
        _ = await ReadAsync(executor.RunAsync(CallTurn(client, first, "a2")));

        Assert.Equal(2, client.Sessions.Count);
        Assert.Equal(0, executor.Snapshot.SubmittedUserMessageCount);

        await executor.DisposeAsync();
        Assert.All(client.Sessions, session => Assert.False(session.Disposed));

        await first.DisposeAsync();
        Assert.True(client.Sessions[0].Disposed);
        Assert.False(client.Sessions[1].Disposed);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => first.AppendAudioAsync(new byte[] { 1, 1 }).AsTask());

        await second.DisposeAsync();
        Assert.True(client.Sessions[1].Disposed);
    }

    [Fact]
    public async Task OutputAudio_OfACallTurn_CarriesTheCallsMediaType()
    {
        var client = new RecordingRealtimeClient();
        await using var call = new RealtimeCallSession();
        await call.CommitTurnAsync("turn-1");
        client.Script(
            new OutputTextAudioRealtimeServerMessage(RealtimeServerMessageType.OutputAudioDelta)
            {
                ResponseId = "resp-1",
                Audio = Convert.ToBase64String([9, 8, 7, 6])
            },
            ResponseDone("resp-1"));

        var updates = await ReadAsync(new RealtimeProviderProtocolParticipantV1().RunAsync(CallTurn(client, call, "turn-1")));

        var audio = Assert.Single(updates.OfType<AgentAudioDeltaUpdate>());
        Assert.Equal([9, 8, 7, 6], audio.Audio.ToArray());
        Assert.Equal("audio/pcm;rate=24000", audio.MediaType);
    }

    [Fact]
    public async Task AResponseLeftRunningByACancelledTurn_IsReadToItsEnd_BeforeTheNextTurnAsksForAnother()
    {
        var client = new RecordingRealtimeClient();
        await using var call = new RealtimeCallSession();
        var executor = new RealtimeProviderProtocolParticipantV1();
        await call.CommitTurnAsync("turn-1");
        client.Script(TextDelta("resp-1", "Once upon"));

        using var cancel = new CancellationTokenSource();
        var first = new List<AgentModelUpdate>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var update in executor.RunAsync(CallTurn(client, call, "turn-1"), cancel.Token))
            {
                first.Add(update);
                cancel.Cancel();
            }
        });
        Assert.Single(first);

        // The rest of the abandoned response, then the next turn's.
        await call.CommitTurnAsync("turn-2");
        client.Script(
            TextDelta("resp-1", " a time"),
            ResponseDone("resp-1"),
            TextDelta("resp-2", "Yes?"),
            ResponseDone("resp-2"));
        var second = await ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-2")));

        var text = Assert.Single(second.OfType<AgentTextDeltaUpdate>());
        Assert.Equal("Yes?", text.Text);
        Assert.Equal("resp-2", Assert.Single(second.OfType<AgentResponseLifecycleUpdate>()).ResponseId);
        Assert.Equal(2, client.Sessions[0].Sent.OfType<CreateResponseRealtimeClientMessage>().Count());
    }

    [Fact]
    public async Task AnAbandonedResponseThatDoesNotEnd_FailsTheNextTurn_AndStaysAbandoned()
    {
        var client = new RecordingRealtimeClient();
        await using var call = new RealtimeCallSession();
        var executor = new RealtimeProviderProtocolParticipantV1();
        await call.CommitTurnAsync("turn-1");
        client.Script(TextDelta("resp-1", "Once upon"));
        using var cancel = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (var _ in executor.RunAsync(CallTurn(client, call, "turn-1"), cancel.Token))
                cancel.Cancel();
        });

        // The abandoned response says nothing more: the next turn does not pretend it ended.
        await call.CommitTurnAsync("turn-2");
        await Assert.ThrowsAsync<RealtimeResponseStillRunningException>(
            () => ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-2"))));
        Assert.Single(client.Sessions[0].Sent.OfType<CreateResponseRealtimeClientMessage>());
        Assert.True(call.State.ResponseAbandoned);

        // Once it ends, the turn after reads it to its end and asks for its own response.
        client.Script(ResponseDone("resp-1"), TextDelta("resp-2", "Yes?"), ResponseDone("resp-2"));
        var third = await ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-2")));
        Assert.Equal("Yes?", Assert.Single(third.OfType<AgentTextDeltaUpdate>()).Text);
        Assert.Equal(2, client.Sessions[0].Sent.OfType<CreateResponseRealtimeClientMessage>().Count());
    }

    [Fact]
    public async Task ASessionThatFailsWhileTheHeldAudioIsSent_IsClosed_AndTheNextTurnOpensAnotherWithAllOfIt()
    {
        var client = new RecordingRealtimeClient { FailingSessions = 1 };
        await using var call = new RealtimeCallSession();
        await call.AppendAudioAsync(new byte[] { 1, 1 });
        await call.AppendAudioAsync(new byte[] { 2, 2 });
        await call.CommitTurnAsync("turn-1");
        var executor = new RealtimeProviderProtocolParticipantV1();

        await Assert.ThrowsAsync<IOException>(() => ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-1"))));
        Assert.False(call.IsOpen);
        Assert.True(client.Sessions[0].Disposed);

        client.ScriptNextSession(ResponseDone("resp-1"));
        _ = await ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-1")));

        Assert.True(call.IsOpen);
        Assert.Collection(
            client.Sessions[1].Sent,
            message => Assert.Equal([1, 1], Appended(message)),
            message => Assert.Equal([2, 2], Appended(message)),
            message => Assert.IsType<InputAudioBufferCommitRealtimeClientMessage>(message),
            message => Assert.IsType<CreateResponseRealtimeClientMessage>(message));
    }

    [Fact]
    public async Task InputTranscripts_BelongToTheMessageWhoseCommitCreatedTheirItem()
    {
        var client = new RecordingRealtimeClient();
        await using var call = new RealtimeCallSession();
        var executor = new RealtimeProviderProtocolParticipantV1();
        await call.CommitTurnAsync("turn-1");
        client.Script(ResponseDone("resp-1"));
        _ = await ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-1")));
        var session = client.Sessions[0];

        // Two more commits; the provider rejects the first as empty, so only the second creates an item.
        await call.CommitTurnAsync("turn-2");
        var emptyCommit = session.Sent.OfType<InputAudioBufferCommitRealtimeClientMessage>().Last().MessageId;
        await call.CommitTurnAsync("turn-3");
        client.Script(
            UserItem("item-1"),
            new ErrorRealtimeServerMessage { OriginatingMessageId = emptyCommit, Error = new ErrorContent("empty") },
            UserItem("item-3"),
            UserItem("item-3"), // the same item again (added, then done)
            Transcript("item-3", "third"),
            Transcript("item-1", "first"),
            ResponseDone("resp-3"));
        var updates = await ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-3")));

        Assert.Equal("turn-1", call.GetItemMessageId("item-1"));
        Assert.Equal("turn-3", call.GetItemMessageId("item-3"));
        Assert.Null(call.GetItemMessageId("item-unknown"));
        // A rejected commit is not a failed response.
        Assert.DoesNotContain(updates.OfType<AgentResponseLifecycleUpdate>(), update => update.State == AgentModelResponseState.Failed);
        Assert.Equal(["third", "first"], updates.OfType<AgentInputTranscriptUpdate>().Select(update => update.Text));
    }

    [Fact]
    public async Task ACallsSession_TranscribesTheCaller_EvenWithNoTranscriptionConfigured()
    {
        // The committed audio is the user message: its transcript is the message's text, so a call always asks for one.
        // With no model configured the provider's default is used (an empty ModelId).
        var client = new RecordingRealtimeClient();
        await using var call = new RealtimeCallSession();
        await call.CommitTurnAsync("turn-1");
        client.Script(UserItem("item-1"), Transcript("item-1", "hello"), ResponseDone("resp-1"));
        var updates = await ReadAsync(new RealtimeProviderProtocolParticipantV1().RunAsync(CallTurn(client, call, "turn-1")));

        var transcription = client.Sessions.Single().Options!.TranscriptionOptions;
        Assert.NotNull(transcription);
        Assert.Null(transcription.ModelId);
        Assert.Equal("hello", Assert.Single(updates.OfType<AgentInputTranscriptUpdate>()).Text);
    }

    [Fact]
    public async Task AudioWhileTheProviderSessionOpens_IsHeld_NotHeldUp_AndSentInOrder()
    {
        // Connecting takes a second or more; the caller's audio keeps streaming meanwhile, or the call's inbound audio
        // falls behind and loses frames.
        var inner = new RecordingRealtimeClient();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var client = new SlowToConnectClient(inner, connected.Task);
        await using var call = new RealtimeCallSession();
        await call.AppendAudioAsync(new byte[] { 1, 1 });
        await call.CommitTurnAsync("turn-1");
        inner.ScriptNextSession(UserItem("item-1"), Transcript("item-1", "hi"), ResponseDone("resp-1"));

        var reading = ReadAsync(new RealtimeProviderProtocolParticipantV1().RunAsync(CallTurn(client, call, "turn-1")));
        await client.Connecting.WaitAsync(TimeSpan.FromSeconds(5));
        await call.AppendAudioAsync(new byte[] { 2, 2 }).AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        await call.AppendAudioAsync(new byte[] { 3, 3 }).AsTask().WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(call.IsOpen);

        connected.SetResult();
        await reading.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(call.IsOpen);
        await call.AppendAudioAsync(new byte[] { 4, 4 });
        Assert.Collection(
            inner.Sessions.Single().Sent,
            message => Assert.Equal([1, 1], Appended(message)),
            message => Assert.IsType<InputAudioBufferCommitRealtimeClientMessage>(message),
            message => Assert.Equal([2, 2], Appended(message)),
            message => Assert.Equal([3, 3], Appended(message)),
            message => Assert.IsType<CreateResponseRealtimeClientMessage>(message),
            message => Assert.Equal([4, 4], Appended(message)));
    }

    /// <summary>Connects only once <paramref name="connected"/> completes.</summary>
    private sealed class SlowToConnectClient(IRealtimeClient inner, Task connected) : IRealtimeClient
    {
        private readonly TaskCompletionSource _connecting = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Connecting => _connecting.Task;

        public async Task<IRealtimeClientSession> CreateSessionAsync(
            RealtimeSessionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            _connecting.TrySetResult();
            await connected.WaitAsync(cancellationToken);
            return await inner.CreateSessionAsync(options, cancellationToken);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => inner.GetService(serviceType, serviceKey);

        public void Dispose()
        {
        }
    }

    private static ResponseOutputItemRealtimeServerMessage UserItem(string itemId) =>
        new(RealtimeServerMessageType.ConversationItemAdded)
        {
            Item = new RealtimeConversationItem([], itemId, ChatRole.User)
        };

    private static InputAudioTranscriptionRealtimeServerMessage Transcript(string itemId, string text) =>
        new(RealtimeServerMessageType.InputAudioTranscriptionCompleted) { ItemId = itemId, Transcription = text };

    private static AgentModelTurnRequest CallTurn(IRealtimeClient client, RealtimeCallSession call, string messageId)
    {
        List<ChatMessage> messages = [new(ChatRole.User, "") { MessageId = messageId }];
        return new AgentModelTurnRequest
        {
            Transport = AgentModelTransport.Realtime,
            RealtimeModel = client,
            Messages = messages,
            Options = new ChatOptions { Instructions = "Be brief." },
            State = AgentLoopState.InitialSafe(messages, "run-call", "conversation-call", "CallAgent"),
            Iteration = 0,
            CallSession = call
        };
    }

    private static byte[] Appended(RealtimeClientMessage message) =>
        Assert.IsType<InputAudioBufferAppendRealtimeClientMessage>(message).Content.Data.ToArray();

    private static ResponseCreatedRealtimeServerMessage ResponseDone(string responseId) =>
        new(RealtimeServerMessageType.ResponseDone) { ResponseId = responseId, Status = RealtimeResponseStatus.Completed };

    private static OutputTextAudioRealtimeServerMessage TextDelta(string responseId, string text) =>
        new(RealtimeServerMessageType.OutputTextDelta) { ResponseId = responseId, Text = text };

    private static async Task<List<AgentModelUpdate>> ReadAsync(IAsyncEnumerable<AgentModelUpdate> updates)
    {
        var result = new List<AgentModelUpdate>();
        await foreach (var update in updates)
            result.Add(update);
        return result;
    }

    /// <summary>Creates a new recording session per call; scripted server messages go to the newest session.</summary>
    private sealed class RecordingRealtimeClient : IRealtimeClient
    {
        private readonly Queue<RealtimeServerMessage> _pending = new();

        /// <summary>How many of the first sessions fail every send.</summary>
        public int FailingSessions { get; set; }

        public List<RecordingRealtimeSession> Sessions { get; } = [];

        public void Script(params RealtimeServerMessage[] messages)
        {
            foreach (var message in messages)
            {
                if (Sessions.Count == 0)
                    _pending.Enqueue(message);
                else
                    Sessions[^1].ServerMessages.Enqueue(message);
            }
        }

        /// <summary>Scripts the session the client creates next.</summary>
        public void ScriptNextSession(params RealtimeServerMessage[] messages)
        {
            foreach (var message in messages)
                _pending.Enqueue(message);
        }

        public Task<IRealtimeClientSession> CreateSessionAsync(
            RealtimeSessionOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            var session = new RecordingRealtimeSession { Options = options, FailSends = Sessions.Count < FailingSessions };
            while (_pending.TryDequeue(out var message))
                session.ServerMessages.Enqueue(message);
            Sessions.Add(session);
            return Task.FromResult<IRealtimeClientSession>(session);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }

    private sealed class RecordingRealtimeSession : IRealtimeClientSession
    {
        public RealtimeSessionOptions? Options { get; init; }

        public List<RealtimeClientMessage> Sent { get; } = [];

        public Queue<RealtimeServerMessage> ServerMessages { get; } = new();

        public bool Disposed { get; private set; }

        public bool FailSends { get; init; }

        public Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            if (FailSends)
                throw new IOException("connection lost");
            Sent.Add(message);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // Like a provider: waits for the next message until the reader stops.
            while (true)
            {
                if (!ServerMessages.TryDequeue(out var message))
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                    continue;
                }

                yield return message;
                await Task.Yield();
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType.IsInstanceOfType(this) ? this : null;

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}

#pragma warning restore MEAI001
