using System.Collections.Concurrent;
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
        Assert.Equal(0, executor.Snapshot.SeenMessageCount);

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

    // ── Spoken answers to permission requests ─────────────────────────────────

    [Fact]
    public async Task AnAnswer_IsCommittedWithNoResponseRequest_AndItsTranscriptGoesToTheAnswer_NeverToATurn()
    {
        var (client, call, executor) = await OpenAsync();
        var session = client.Sessions[0];

        var answer = await call.CommitAnswerAsync("answer-1");
        Assert.IsType<InputAudioBufferCommitRealtimeClientMessage>(session.Sent[^1]);
        client.Script(UserItem("item-a"), InputDelta("item-a", "ye"), InputDelta("item-a", "s"), Transcript("item-a", "Yes."));
        var heard = await ReadAllAsync(answer.ReadTranscriptAsync());

        Assert.Equal(
            [("ye", false), ("yes", false), ("Yes.", true)],
            heard.Select(transcript => (transcript.Text, transcript.IsFinal)));
        Assert.Equal("item-a", answer.ItemId);
        Assert.Null(call.GetItemMessageId("item-a"));
        Assert.False(call.IsCommittedTurn("answer-1"));
        // The model is not asked to reply to an answer.
        Assert.Single(session.Sent.OfType<CreateResponseRealtimeClientMessage>());

        // The next turn reads none of the answer's events.
        await call.CommitTurnAsync("turn-2");
        client.Script(ResponseDone("resp-2"));
        var updates = await ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-2")));
        Assert.Empty(updates.OfType<AgentInputTranscriptUpdate>());
        Assert.Equal("resp-2", Assert.Single(updates.OfType<AgentResponseLifecycleUpdate>()).ResponseId);
    }

    [Fact]
    public async Task DeletingAnAnswer_SendsTheDeleteWithItsItem_AndNeitherItsAcknowledgementNorAnErrorAboutItReachesATurn()
    {
        var (client, call, executor) = await OpenAsync();
        var session = client.Sessions[0];
        var answer = await call.CommitAnswerAsync("answer-1");
        client.Script(UserItem("item-a"), Transcript("item-a", "no"));
        _ = await ReadAllAsync(answer.ReadTranscriptAsync());

        Assert.True(await answer.DeleteAsync());
        var delete = Assert.IsType<DeleteConversationItemRealtimeClientMessage>(session.Sent[^1]);
        Assert.Equal("item-a", delete.ItemId);
        Assert.False(string.IsNullOrEmpty(delete.MessageId));
        // Asked again, it is not sent again.
        Assert.False(await answer.DeleteAsync());
        Assert.Single(session.Sent.OfType<DeleteConversationItemRealtimeClientMessage>());

        // The acknowledgement, and a provider refusing a delete, are nothing a turn reads.
        await call.CommitTurnAsync("turn-2");
        client.Script(
            new ConversationItemDeletedRealtimeServerMessage("item-a"),
            new ErrorRealtimeServerMessage { OriginatingMessageId = delete.MessageId, Error = new ErrorContent("no such item") },
            ResponseDone("resp-2"));
        var updates = await ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-2")));
        var lifecycle = Assert.IsType<AgentResponseLifecycleUpdate>(Assert.Single(updates));
        Assert.Equal(AgentModelResponseState.Completed, lifecycle.State);
    }

    [Fact]
    public async Task AProviderThatIgnoresTheDelete_DoesNotHoldUpTheCall()
    {
        var (client, call, executor) = await OpenAsync();
        var answer = await call.CommitAnswerAsync("answer-1");
        client.Script(UserItem("item-a"), Transcript("item-a", "yes"));
        _ = await ReadAllAsync(answer.ReadTranscriptAsync());
        Assert.True(await answer.DeleteAsync());

        // No acknowledgement ever comes; the next turn runs as usual.
        await call.CommitTurnAsync("turn-2");
        client.Script(UserItem("item-2"), Transcript("item-2", "and then?"), ResponseDone("resp-2"));
        var updates = await ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-2")));
        Assert.Equal("and then?", Assert.Single(updates.OfType<AgentInputTranscriptUpdate>()).Text);
        Assert.Equal("turn-2", call.GetItemMessageId("item-2"));
    }

    [Fact]
    public async Task ADeleteAskedForBeforeTheProviderNamesTheItem_IsSentOnceItDoes()
    {
        var (client, call, _) = await OpenAsync();
        var session = client.Sessions[0];
        var answer = await call.CommitAnswerAsync("answer-1");

        // No transcript yet (the caller's answer is unclear): the item is deleted all the same, once named.
        Assert.False(await answer.DeleteAsync());
        client.Script(UserItem("item-late"));
        await WaitUntilAsync(() => session.Sent.OfType<DeleteConversationItemRealtimeClientMessage>().Any());
        Assert.Equal("item-late", session.Sent.OfType<DeleteConversationItemRealtimeClientMessage>().Single().ItemId);
    }

    [Fact]
    public async Task AnAnswerCommitTheProviderRejects_EndsWithNoTranscript_AndNoTurnSeesTheError()
    {
        var (client, call, executor) = await OpenAsync();
        var session = client.Sessions[0];
        var answer = await call.CommitAnswerAsync("answer-1");
        var commit = session.Sent.OfType<InputAudioBufferCommitRealtimeClientMessage>().Last().MessageId;

        client.Script(new ErrorRealtimeServerMessage { OriginatingMessageId = commit, Error = new ErrorContent("buffer empty") });
        Assert.Empty(await ReadAllAsync(answer.ReadTranscriptAsync()));

        await call.CommitTurnAsync("turn-2");
        client.Script(UserItem("item-2"), ResponseDone("resp-2"));
        var updates = await ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-2")));
        Assert.Equal(AgentModelResponseState.Completed, Assert.Single(updates.OfType<AgentResponseLifecycleUpdate>()).State);
        // The rejected answer commit takes no item: the next one is the turn's.
        Assert.Equal("turn-2", call.GetItemMessageId("item-2"));
    }

    [Fact]
    public async Task AnAnswerThatBecomesATurn_KeepsItsItem_AndItsTranscriptBecomesTheTurnsMessage()
    {
        var (client, call, executor) = await OpenAsync();
        var session = client.Sessions[0];
        var answer = await call.CommitAnswerAsync("late-1");
        client.Script(UserItem("item-a"), Transcript("item-a", "no"));
        _ = await ReadAllAsync(answer.ReadTranscriptAsync());

        // The request closed elsewhere first: the speech is a turn.
        answer.ContinueAsTurn();
        Assert.True(call.IsCommittedTurn("late-1"));
        Assert.Equal("late-1", call.GetItemMessageId("item-a"));
        Assert.False(await answer.DeleteAsync());

        client.Script(ResponseDone("resp-2"));
        var updates = await ReadAsync(executor.RunAsync(CallTurn(client, call, "late-1")));
        var transcript = Assert.Single(updates.OfType<AgentInputTranscriptUpdate>());
        Assert.Equal(("no", "item-a"), (transcript.Text, transcript.ItemId));
        Assert.Equal(2, session.Sent.OfType<CreateResponseRealtimeClientMessage>().Count());
        Assert.Empty(session.Sent.OfType<DeleteConversationItemRealtimeClientMessage>());
    }

    [Fact]
    public async Task TheReadLoop_KeepsEventsBetweenTurns_IsTheOnlyReader_AndEndsWithTheCall()
    {
        var (client, call, executor) = await OpenAsync();
        var session = client.Sessions[0];

        // Events while no turn reads are queued for the next turn, not lost.
        await call.CommitTurnAsync("turn-2");
        client.Script(UserItem("item-1"), Transcript("item-1", "between turns"));
        await WaitUntilAsync(() => session.ServerMessages.IsEmpty);
        await Task.Delay(50);
        client.Script(ResponseDone("resp-2"));
        var updates = await ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-2")));
        Assert.Equal("between turns", Assert.Single(updates.OfType<AgentInputTranscriptUpdate>()).Text);

        // One reader for the whole call, however many turns ran.
        Assert.Equal(1, session.Readers);
        Assert.Equal(1, session.ReadingNow);

        // The call ends: the loop stops reading, an answer still listening ends, and turns read nothing more.
        var answer = await call.CommitAnswerAsync("answer-1");
        await call.DisposeAsync();
        Assert.Equal(0, session.ReadingNow);
        Assert.Empty(await ReadAllAsync(answer.ReadTranscriptAsync()));
        Assert.Empty(await ReadAllAsync(call.ReadTurnEventsAsync(CancellationToken.None)));
    }

    [Fact]
    public async Task TranscriptsBeforeTheirItem_WaitForIt_AndGoOnlyWhereTheItemGoes()
    {
        // A provider can transcribe the caller while the audio streams, before the commit names the item.
        var (client, call, executor) = await OpenAsync();
        client.Script(InputDelta("item-a", "Ye"), InputDelta("item-a", "s, my"));
        await WaitUntilAsync(() => client.Sessions[0].ServerMessages.IsEmpty);

        var answer = await call.CommitAnswerAsync("answer-1");
        client.Script(UserItem("item-a"), InputDelta("item-a", " name"), Transcript("item-a", "Yes, my name"));
        var heard = await ReadAllAsync(answer.ReadTranscriptAsync());
        Assert.Equal(["Ye", "Yes, my", "Yes, my name", "Yes, my name"], heard.Select(transcript => transcript.Text));

        // None of it reached the next turn.
        await call.CommitTurnAsync("turn-2");
        client.Script(UserItem("item-2"), Transcript("item-2", "hours?"), ResponseDone("resp-2"));
        var updates = await ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-2")));
        Assert.Equal(["hours?"], updates.OfType<AgentInputTranscriptUpdate>().Select(update => update.Text));
    }

    [Fact]
    public async Task ATurnsTranscript_IsPublishedAsItArrives_UnderItsMessage_EvenWhileNoTurnReads()
    {
        var (client, call, executor) = await OpenAsync(publishesCallerTranscripts: true);
        var published = new List<RealtimeCallerTranscript>();
        using var stop = new CancellationTokenSource();
        var reading = Task.Run(async () =>
        {
            await foreach (var transcript in call.ReadCallerTranscriptsAsync(stop.Token))
                lock (published)
                    published.Add(transcript);
        });

        // No turn reads: the transcript still streams under the turn's message.
        await call.CommitTurnAsync("turn-2");
        client.Script(InputDelta("item-2", "Hi"), UserItem("item-2"), InputDelta("item-2", " there"), Transcript("item-2", "Hi there"));
        await WaitUntilAsync(() => { lock (published) return published.Count == 3; });
        lock (published)
        {
            Assert.Equal(
                [("turn-2", "Hi", false), ("turn-2", "Hi there", false), ("turn-2", "Hi there", true)],
                published.Select(transcript => (transcript.MessageId, transcript.Text, transcript.IsFinal)));
        }
        Assert.True(call.PublishesTranscriptOf("item-2"));
        Assert.False(call.PublishesTranscriptOf("item-unknown"));

        // The turn still reads it, for its message's text.
        client.Script(ResponseDone("resp-2"));
        var updates = await ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-2")));
        Assert.Equal("Hi there", updates.OfType<AgentInputTranscriptUpdate>().Last().Text);

        await call.DisposeAsync();
        await reading.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task AContinuedCall_GivesTheNewSessionTheConversationSoFar_BeforeTheCallersTurn_AndNeverAgain()
    {
        // A call continuing a thread: the earlier call's turns are text now, under the framework's 36-character IDs.
        var client = new RecordingRealtimeClient();
        await using var call = new RealtimeCallSession();
        var executor = new RealtimeProviderProtocolParticipantV1();
        var earlierId = "msg-" + Guid.NewGuid().ToString("N");
        var replyId = Guid.NewGuid().ToString();
        var toolCallId = Guid.NewGuid().ToString();
        var toolResultId = Guid.NewGuid().ToString("N");
        var thanksId = Guid.NewGuid().ToString();
        Assert.Equal(36, earlierId.Length);
        await call.AppendAudioAsync(new byte[] { 1, 0 });
        await call.CommitTurnAsync("turn-now");
        List<ChatMessage> messages =
        [
            new(ChatRole.Assistant, "Hi, this is Sam.") { MessageId = "greeting" },
            new(ChatRole.User, "Do you take walk-ins?") { MessageId = earlierId },
            new(ChatRole.Assistant, [new FunctionCallContent("call_1", "Hours", new Dictionary<string, object?>())]) { MessageId = toolCallId },
            new(ChatRole.Tool, [new FunctionResultContent("call_1", "9 to 5")]) { MessageId = toolResultId },
            new(ChatRole.Assistant, "We do, 9 to 5.") { MessageId = replyId },
            new(ChatRole.User, "Thanks.") { MessageId = thanksId },
            new(ChatRole.User, "") { MessageId = "turn-now" }
        ];
        // The provider echoes the sent user items as user items, then the turn's committed audio.
        var earlierItem = RealtimeProviderProtocolParticipantV1.ToProviderItemId(earlierId)!;
        var thanksItem = RealtimeProviderProtocolParticipantV1.ToProviderItemId(thanksId)!;
        client.Script(UserItem(earlierItem), UserItem(thanksItem), UserItem("item-now"), Transcript("item-now", "Are you open Saturday?"), ResponseDone("resp-1"));

        var turn = CallTurn(client, call, messages) with { ReplyMessageId = "reply-now" };
        var updates = await ReadAsync(executor.RunAsync(turn));

        // The conversation so far, every role in order, then the caller's held audio and commit, then a response request
        // with no input of its own, so the model answers the whole conversation, the caller's new question last.
        var sent = client.Sessions[0].Sent;
        var items = sent.TakeWhile(message => message is CreateConversationItemRealtimeClientMessage)
            .Select(message => ((CreateConversationItemRealtimeClientMessage)message).Item!)
            .ToList();
        Assert.Collection(
            items,
            item => Assert.Equal((ChatRole.Assistant, "Hi, this is Sam.", "greeting"), (item.Role!.Value, item.Contents.OfType<TextContent>().Single().Text, item.Id)),
            item => Assert.Equal((ChatRole.User, "Do you take walk-ins?", earlierItem), (item.Role!.Value, item.Contents.OfType<TextContent>().Single().Text, item.Id)),
            item => Assert.Equal("call_1", Assert.IsType<FunctionCallContent>(Assert.Single(item.Contents)).CallId),
            item => Assert.Equal("call_1", Assert.IsType<FunctionResultContent>(Assert.Single(item.Contents)).CallId),
            item => Assert.Equal((ChatRole.Assistant, "We do, 9 to 5."), (item.Role!.Value, item.Contents.OfType<TextContent>().Single().Text)),
            item => Assert.Equal((ChatRole.User, "Thanks.", thanksItem), (item.Role!.Value, item.Contents.OfType<TextContent>().Single().Text, item.Id)));
        Assert.All(items.Where(item => item.Id is not null), item =>
        {
            Assert.InRange(item.Id!.Length, 1, 32);
            Assert.Matches("^[A-Za-z0-9_-]+$", item.Id);
        });
        Assert.Collection(
            sent.Skip(items.Count),
            message => Assert.IsType<InputAudioBufferAppendRealtimeClientMessage>(message),
            message => Assert.IsType<InputAudioBufferCommitRealtimeClientMessage>(message),
            message => Assert.Null(Assert.IsType<CreateResponseRealtimeClientMessage>(message).Items));

        // The echoes of the sent user items are the call's own, not turns: the committed audio's item is the turn's.
        Assert.Null(call.GetItemMessageId(earlierItem));
        Assert.Equal("turn-now", call.GetItemMessageId("item-now"));
        Assert.Equal("Are you open Saturday?", Assert.Single(updates.OfType<AgentInputTranscriptUpdate>()).Text);

        // Short IDs: deterministic, distinct, and a short safe ID as it is.
        Assert.Equal(earlierItem, RealtimeProviderProtocolParticipantV1.ToProviderItemId(earlierId));
        Assert.NotEqual(earlierItem, thanksItem);
        Assert.Equal("short_id-1", RealtimeProviderProtocolParticipantV1.ToProviderItemId("short_id-1"));
        Assert.Null(RealtimeProviderProtocolParticipantV1.ToProviderItemId(null));

        // The next turn: the turn's message now holds its transcript, and the reply is stored. Nothing is sent again.
        var before = sent.Count;
        await call.CommitTurnAsync("turn-next");
        client.Script(UserItem("item-next"), Transcript("item-next", "And Sunday?"), ResponseDone("resp-2"));
        List<ChatMessage> next =
        [
            .. messages.SkipLast(1),
            new(ChatRole.User, "Are you open Saturday?") { MessageId = "turn-now" },
            new(ChatRole.Assistant, "Yes, 10 to 2.") { MessageId = "reply-now" },
            new(ChatRole.User, "") { MessageId = "turn-next" }
        ];
        _ = await ReadAsync(executor.RunAsync(CallTurn(client, call, next) with { ReplyMessageId = "reply-next" }));
        Assert.Collection(
            client.Sessions[0].Sent.Skip(before),
            message => Assert.IsType<InputAudioBufferCommitRealtimeClientMessage>(message),
            message => Assert.Null(Assert.IsType<CreateResponseRealtimeClientMessage>(message).Items));
    }

    private static async Task<(RecordingRealtimeClient Client, RealtimeCallSession Call, RealtimeProviderProtocolParticipantV1 Executor)> OpenAsync(
        bool publishesCallerTranscripts = false)
    {
        var client = new RecordingRealtimeClient();
        var call = new RealtimeCallSession { PublishesCallerTranscripts = publishesCallerTranscripts };
        var executor = new RealtimeProviderProtocolParticipantV1();
        await call.CommitTurnAsync("turn-1");
        client.Script(UserItem("item-0"), ResponseDone("resp-1"));
        _ = await ReadAsync(executor.RunAsync(CallTurn(client, call, "turn-1")));
        return (client, call, executor);
    }

    private static InputAudioTranscriptionRealtimeServerMessage InputDelta(string itemId, string text) =>
        new(RealtimeServerMessageType.InputAudioTranscriptionDelta) { ItemId = itemId, Transcription = text };

    private static async Task<List<T>> ReadAllAsync<T>(IAsyncEnumerable<T> items)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var result = new List<T>();
        await foreach (var item in items.WithCancellation(timeout.Token))
            result.Add(item);
        return result;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, timeout.Token);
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

    private static AgentModelTurnRequest CallTurn(IRealtimeClient client, RealtimeCallSession call, string messageId) =>
        CallTurn(client, call, [new(ChatRole.User, "") { MessageId = messageId }]);

    private static AgentModelTurnRequest CallTurn(IRealtimeClient client, RealtimeCallSession call, List<ChatMessage> messages)
    {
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

        private readonly List<RealtimeClientMessage> _sent = [];

        public List<RealtimeClientMessage> Sent
        {
            get
            {
                lock (_sent)
                    return [.. _sent];
            }
        }

        /// <summary>Scripted messages; a call's read loop reads them as they are added.</summary>
        public ConcurrentQueue<RealtimeServerMessage> ServerMessages { get; } = new();

        /// <summary>How many readers ever read this session's messages, and how many read now.</summary>
        public int Readers => Volatile.Read(ref _readers);

        public int ReadingNow => Volatile.Read(ref _readingNow);

        private int _readers;
        private int _readingNow;

        public bool Disposed { get; private set; }

        public bool FailSends { get; init; }

        public Task SendAsync(RealtimeClientMessage message, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(Disposed, this);
            if (FailSends)
                throw new IOException("connection lost");
            lock (_sent)
                _sent.Add(message);
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<RealtimeServerMessage> GetStreamingResponseAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // Like a provider: waits for the next message until the reader stops.
            Interlocked.Increment(ref _readers);
            Interlocked.Increment(ref _readingNow);
            try
            {
                while (!Disposed)
                {
                    if (!ServerMessages.TryDequeue(out var message))
                    {
                        await Task.Delay(5, cancellationToken);
                        continue;
                    }

                    yield return message;
                    await Task.Yield();
                }
            }
            finally
            {
                Interlocked.Decrement(ref _readingNow);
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
