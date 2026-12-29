using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using HPD.Agent.Channels;
using HPD.Agent.Middleware;
using HPD.Agent.Permissions;
using HPD.Agent.Voice.Pipeline;
using HPD.Calls;
using Microsoft.Extensions.AI;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;

namespace HPD.Agent.Voice.Tests;

/// <summary>
/// What a caller says last is in the saved conversation, once and in order, whenever they hang up after it; nobody answers
/// it, and another client's turn on the thread goes on.
/// </summary>
public sealed class LastWordsTests
{
    private const string Words = "please cancel my order";

    // Well under the 5 s a hang-up waits at most.
    private static readonly TimeSpan Prompt = TimeSpan.FromSeconds(4);

    [Fact]
    public async Task HangingUp_BeforeTheTurnSavedItsMessage_SavesItOnce_AndCancelsTheTurnAtOnce()
    {
        var turn = new HeldTurn();
        var chat = new StepClient("Hello");
        await using var scene = await Scene.StartAsync(chat, middleware: turn);
        scene.Pipeline.Say(Words);
        await turn.Entered.Task.WaitAsync(Wait);

        Assert.True(await scene.HangUpAsync() < Prompt);

        Assert.Equal(["user:" + Words], await scene.HistoryAsync());
        Assert.Equal(0, chat.Calls);
        Assert.Equal(1, scene.CallerTurns);
    }

    [Fact]
    public async Task ASecondTurnBeforeTheFirstIsSaved_KeepsBoth_AndTheAgentAnswersThemTogether()
    {
        var turn = new HeldTurn { FirstOnly = true };
        var chat = new StepClient("Hello");
        await using var scene = await Scene.StartAsync(chat, middleware: turn);
        scene.Pipeline.Say("please cancel");
        await turn.Entered.Task.WaitAsync(Wait);
        scene.Pipeline.Say("my order");
        await Task.Delay(200);
        turn.Release.SetResult();

        await scene.UntilAsync(static history => history.Count == 3, "the agent answers");

        Assert.Equal(["user:please cancel", "user:my order", "assistant:Hello"], await scene.HistoryAsync());
        Assert.Equal(1, chat.Calls);
    }

    [Fact]
    public async Task HangingUp_WhileTheModelAnswers_KeepsTheMessageOnce()
    {
        var chat = new StepClient("Hello") { Hold = true };
        await using var scene = await Scene.StartAsync(chat);
        scene.Pipeline.Say(Words);
        await chat.Entered.Task.WaitAsync(Wait);

        Assert.True(await scene.HangUpAsync() < Prompt);

        Assert.Equal(["user:" + Words], await scene.HistoryAsync());
        Assert.Equal(1, scene.CallerTurns);
    }

    [Fact]
    public async Task HangingUp_BeforeTheEndOfTheTurnIsDecided_SavesTheWordsAlreadyFinal_WithTheirTranscript()
    {
        var chat = new StepClient("Hello");
        var undecided = new Decides(0);
        await using var scene = await Scene.StartAsync(chat, undecided);
        scene.Pipeline.Say("please cancel");
        scene.Pipeline.Say("my order");
        await undecided.HeardAsync(2);

        Assert.True(await scene.HangUpAsync() < Prompt);

        Assert.Equal(["user:" + Words], await scene.HistoryAsync());
        Assert.Equal(0, chat.Calls);
        Assert.Equal(1, scene.CallerTurns);
        var events = await scene.EventsAsync();
        var message = Assert.Single(events.OfType<UserMessageEvent>());
        var transcript = Assert.Single(events.OfType<UserAudioTranscriptCompletedEvent>(), sent => sent.MessageId == message.MessageId);
        Assert.Equal(Words, transcript.Text);
        Assert.Equal("+15550001111", Assert.Single(await scene.MessagesAsync()).GetAuthorId());
    }

    [Fact]
    public async Task WordsAfterATurnWasSent_AreTheirOwnMessage_AfterIt()
    {
        var turn = new HeldTurn();
        var decides = new Decides(1);
        await using var scene = await Scene.StartAsync(new StepClient("Hello"), decides, middleware: turn);
        scene.Pipeline.Say("first");
        await turn.Entered.Task.WaitAsync(Wait);
        scene.Pipeline.Say("second");
        await decides.HeardAsync(2);

        await scene.HangUpAsync();

        Assert.Equal(["user:first", "user:second"], await scene.HistoryAsync());
        Assert.Equal(2, scene.CallerTurns);
    }

    [Fact]
    public async Task HangingUp_AsTheCallerSpeaksOverTheReply_SavesTheirWordsAfterTheHeardText_AndOnce()
    {
        await using var scene = await Scene.StartAsync(new StepClient("Hello, I am the agent"));
        scene.Pipeline.Say("hi");
        await scene.UntilAsync(history => history.Count == 2, "the first reply is saved");
        var reply = (await scene.MessagesAsync())[1].MessageId!;
        scene.Pipeline.Outbound.Cut = new SpeechCut(reply, "Hello", TimeSpan.FromSeconds(1));
        scene.Pipeline.Outbound.Speaking = true;

        await scene.HangUpAsync(() => scene.Pipeline.Say(Words));

        Assert.Equal("user:hi", (await scene.HistoryAsync())[0]);
        Assert.Equal("assistant:Hello", (await scene.HistoryAsync())[1]);
        var events = await scene.EventsAsync();
        var replaced = Assert.Single(events.OfType<ThreadMessageReplacedEvent>()).ThreadSequenceNumber;
        // Said as the caller hung up: not heard in time, or sent as a turn just before, or saved by the hang-up, which never
        // writes them before the heard text.
        var turns = events.OfType<MessageTurnStartedEvent>().Select(static turn => turn.ThreadExecutionId).ToHashSet();
        Assert.All(
            events.OfType<UserMessageEvent>().Where(message => !turns.Contains(message.ThreadExecutionId)),
            message => Assert.True(message.ThreadSequenceNumber > replaced));
        Assert.True((await scene.HistoryAsync()).Count(static line => line == "user:" + Words) <= 1);
    }

    [Fact]
    public async Task HangingUp_WithACutReply_StoresTheHeardText_BeforeTheLastWords()
    {
        var decides = new Decides(1);
        await using var scene = await Scene.StartAsync(new StepClient("Hello, I am the agent"), decides);
        scene.Pipeline.Say("hi");
        await scene.UntilAsync(history => history.Count == 2, "the first reply is saved");
        scene.Pipeline.Outbound.Cut = new SpeechCut((await scene.MessagesAsync())[1].MessageId!, "Hello", TimeSpan.FromSeconds(1));
        scene.Pipeline.Outbound.Speaking = true;
        scene.Pipeline.Say(Words);
        await decides.HeardAsync(2);

        Assert.True(await scene.HangUpAsync() < Prompt);

        Assert.Equal(["user:hi", "assistant:Hello", "user:" + Words], await scene.HistoryAsync());
        var events = await scene.EventsAsync();
        Assert.True(Assert.Single(events.OfType<ThreadMessageReplacedEvent>()).ThreadSequenceNumber <
                    events.OfType<UserMessageEvent>().Last().ThreadSequenceNumber);
    }

    [Fact]
    public async Task WordsSaidWhileAPermissionRequestWaits_AreNotSaved_AndApproveNothing()
    {
        var erased = 0;
        var decides = new Decides(1);
        await using var scene = await Scene.StartAsync(
            new StepClient("call:Erase", "done"), decides,
            agent => agent.Functions.Add(Tool("Erase", (_, _) =>
            {
                Interlocked.Increment(ref erased);
                return Task.FromResult<object?>("erased");
            }, permission: true)));
        scene.Pipeline.Say("please erase it");
        await WaitUntilAsync(() => scene.Runtime.GetPendingRequests(scene.Thread, AgentEventHierarchy.ThreadAndDescendants).Count == 1, "it asks");
        scene.Pipeline.Say("yes");
        await decides.HeardAsync(2);

        Assert.True(await scene.HangUpAsync() < Prompt);

        Assert.DoesNotContain("user:yes", await scene.HistoryAsync());
        Assert.Equal("user:please erase it", (await scene.HistoryAsync())[0]);
        Assert.Empty((await scene.EventsAsync()).OfType<PermissionResponseEvent>());
        Assert.Equal(0, erased);
    }

    [Fact]
    public async Task HesitationAtTheEnd_IsNotSaved()
    {
        var undecided = new Decides(0);
        await using var scene = await Scene.StartAsync(new StepClient("Hello"), undecided);
        scene.Pipeline.Say("um");
        await undecided.HeardAsync(1);

        await scene.HangUpAsync();

        Assert.Empty(await scene.HistoryAsync());
        Assert.Equal(0, scene.CallerTurns);
    }

    [Fact]
    public async Task HangingUp_WhileAToolRuns_CancelsIt_AndNoOtherToolRuns()
    {
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = 0;
        var chat = new StepClient("call:Slow", "call:Second", "done");
        await using var scene = await Scene.StartAsync(chat, configure: agent =>
        {
            agent.Functions.Add(Tool("Slow", async (_, token) =>
            {
                running.TrySetResult();
                await Task.Delay(Timeout.Infinite, token);
                return null;
            }));
            agent.Functions.Add(Tool("Second", (_, _) =>
            {
                Interlocked.Increment(ref second);
                return Task.FromResult<object?>("x");
            }));
        });
        scene.Pipeline.Say(Words);
        await running.Task.WaitAsync(Wait);

        Assert.True(await scene.HangUpAsync() < Prompt);

        Assert.Equal("user:" + Words, (await scene.HistoryAsync())[0]);
        Assert.Single((await scene.HistoryAsync()), static line => line.StartsWith("user:", StringComparison.Ordinal));
        Assert.Equal((1, 0), (chat.Calls, second));
    }

    [Fact]
    public async Task HangingUp_WhileAToolDialsABridge_HangsTheDialUpAtOnce()
    {
        var dialer = new RingingDialer();
        await using var scene = await Scene.StartAsync(
            new StepClient("call:Bridge", "done"),
            configure: agent => agent.Functions.Add(Tool("Bridge", async (context, token) =>
            {
                await context.Channel!.GetCapability<ICallControl>()!.BridgeAsync("+15559990000", token);
                return "bridged";
            })),
            voice: options => options.Dialer = dialer);
        scene.Pipeline.Say("put me through");
        await dialer.Ringing.Task.WaitAsync(Wait);

        Assert.True(await scene.HangUpAsync() < Prompt);
        await dialer.Stopped.Task.WaitAsync(Prompt);
        Assert.Equal("user:put me through", (await scene.HistoryAsync())[0]);
    }

    [Fact]
    public async Task AnotherClientsTurnOnTheThread_GoesOn_AndTheWordsFollowItEvenAfterTheCallStoppedWaiting()
    {
        var chat = new StepClient("for the text client") { Hold = true };
        var undecided = new Decides(0);
        await using var scene = await Scene.StartAsync(chat, undecided);
        var typed = scene.Runtime.RunAsync("typed", scene.Thread.SessionId, scene.Thread.ThreadId);
        await chat.Entered.Task.WaitAsync(Wait);
        scene.Pipeline.Say(Words);
        await undecided.HeardAsync(1);

        // Waits its 5 s for the thread, and no longer.
        Assert.InRange(await scene.HangUpAsync(), Prompt, TimeSpan.FromSeconds(20));
        Assert.DoesNotContain("user:" + Words, await scene.HistoryAsync());
        Assert.False(typed.IsCompleted);

        chat.Go.SetResult();
        Assert.Equal("for the text client", (await typed.WaitAsync(Wait)).Text);
        await scene.UntilAsync(static history => history.Count == 3, "the words are saved");
        Assert.Equal(["user:typed", "assistant:for the text client", "user:" + Words], await scene.HistoryAsync());
        Assert.Equal(1, chat.Calls);
    }

    [Fact]
    public async Task CallingBackAtOnce_TheNextCallKnowsTheLastWords()
    {
        var chat = new StepClient("Hello");
        var decides = new Decides(0);
        await using var scene = await Scene.StartAsync(chat, decides);
        scene.Pipeline.Say(Words);
        await decides.HeardAsync(1);
        await scene.HangUpAsync();

        decides.Turns = int.MaxValue;
        var again = new FakeCall("+15550001111");
        var answering = scene.Runtime.AnswerCallAsync(again, scene.Thread);
        await WaitUntilAsync(() => scene.Pipeline.Setups.Count == 2, "the second call is up");
        scene.Pipeline.Say("did you get that");
        await WaitUntilAsync(() => chat.Calls == 1, "the agent is asked");
        await scene.UntilAsync(static history => history.Count == 3, "it answers");
        await again.HangUpAsync();
        await answering.WaitAsync(Wait);

        Assert.Equal(["user:" + Words, "user:did you get that", "assistant:Hello"], await scene.HistoryAsync());
        Assert.Contains(chat.Requests.Single(), static message => message.Text == Words);
    }

    [Fact]
    public async Task ATurnThePrivateDataFilterBlocked_IsNotSavedAtTheHangUp_AndTheThreadStaysUsable()
    {
        var chat = new StepClient("Hello");
        await using var scene = await Scene.StartAsync(chat, middleware: new PIIMiddleware());
        scene.Pipeline.Say("my card is 4111 1111 1111 1111");
        await scene.TurnEndedAsync(ThreadExecutionOutcome.Failed);

        await scene.HangUpAsync();

        Assert.Empty(await scene.HistoryAsync());
        Assert.Equal(0, chat.Calls);
        Assert.Equal("Hello", (await scene.Runtime.RunAsync("hi", scene.Thread.SessionId, scene.Thread.ThreadId).WaitAsync(Wait)).Text);
    }

    [Theory]
    [InlineData("mail me at ada@example.com", "user:mail me at [EMAIL_REDACTED]")]
    [InlineData("my card is 4111 1111 1111 1111", null)]
    public async Task UndecidedWords_GoThroughThePrivateDataFilter_AsThoseOfATurnDo(string said, string? saved)
    {
        var decides = new Decides(1);
        await using var scene = await Scene.StartAsync(new StepClient("Hello"), decides, middleware: new PIIMiddleware());
        scene.Pipeline.Say("write to ada@example.com");
        await scene.UntilAsync(static history => history.Count == 2, "the turn is saved");
        scene.Pipeline.Say(said);
        await decides.HeardAsync(2);

        await scene.HangUpAsync();

        string[] expected = ["user:write to [EMAIL_REDACTED]", "assistant:Hello"];
        Assert.Equal(saved is null ? expected : [.. expected, saved], await scene.HistoryAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATurnAHookRefuses_IsNotSaved_BeforeTheHangUpOrWhileItEnds(bool duringTheHangUp)
    {
        var refuses = new RefusesTurns(duringTheHangUp);
        var chat = new StepClient("Hello");
        await using var scene = await Scene.StartAsync(chat, middleware: refuses);
        scene.Pipeline.Say(Words);
        await refuses.Entered.Task.WaitAsync(Wait);
        if (!duringTheHangUp)
            await scene.TurnEndedAsync(ThreadExecutionOutcome.Failed);

        Assert.True(await scene.HangUpAsync() < Prompt);

        Assert.Empty(await scene.HistoryAsync());
        Assert.Equal(0, chat.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATurnAnInputHookRefusedOrRewrote_DoesNotComeBackRaw(bool hangUpDuringTheAnswer)
    {
        var chat = new StepClient("Hello") { Hold = hangUpDuringTheAnswer };
        await using var scene = await Scene.StartAsync(chat, middleware: new InputFilter());
        scene.Pipeline.Say("drop 4242");
        await scene.TurnEndedAsync(ThreadExecutionOutcome.Succeeded);
        scene.Pipeline.Say("my card is 4242");
        await chat.Entered.Task.WaitAsync(Wait);
        if (!hangUpDuringTheAnswer)
            await scene.UntilAsync(static history => history.Count == 2, "it is answered");

        await scene.HangUpAsync();

        string[] saved = hangUpDuringTheAnswer ? ["user:my card is ****"] : ["user:my card is ****", "assistant:Hello"];
        Assert.Equal(saved, await scene.HistoryAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ATurnThatWaited_WithAFilterAheadOfEveryOther_IsNotWrittenTwice_NorAnsweredLate(bool hangUpBeforeItStarts)
    {
        var chat = new StepClient("typed answer", "Hello") { Hold = true };
        var commits = new Commits();
        await using var scene = await Scene.StartAsync(
            chat, commits, voice: static options => options.WhenBusy = AgentBusyBehavior.Queue, first: new InputFilter());
        var typed = scene.Runtime.RunAsync("typed", scene.Thread.SessionId, scene.Thread.ThreadId);
        await chat.Entered.Task.WaitAsync(Wait);
        scene.Pipeline.Say("my card is 4242");
        await commits.SentAsync(1);
        if (hangUpBeforeItStarts)
        {
            await scene.HangUpAsync();
            chat.Go.SetResult();
            await typed.WaitAsync(Wait);
            await scene.UntilAsync(static history => history.Count == 3, "the words are saved");
            await scene.Runtime.SayAsync(scene.Thread, "after").AsTask().WaitAsync(Wait);
            // This filter handles turns only, not messages nobody answers, so it does not see these words. One of them, no answer.
            Assert.Equal(["user:typed", "assistant:typed answer", "user:my card is 4242", "assistant:after"], await scene.HistoryAsync());
            Assert.Equal(1, chat.Calls);
            return;
        }

        chat.Go.SetResult();
        await typed.WaitAsync(Wait);
        await scene.UntilAsync(static history => history.Count == 4, "it is answered");
        await scene.HangUpAsync();
        Assert.Equal(
            ["user:typed", "assistant:typed answer", "user:my card is ****", "assistant:Hello"], await scene.HistoryAsync());
    }

    [Theory]
    [InlineData("drop this")]
    [InlineData("refuse this")]
    public async Task ATurnThatWaited_RefusedByAFilterAheadOfEveryOther_DoesNotComeBackRaw(string said)
    {
        var chat = new StepClient("typed answer") { Hold = true };
        var commits = new Commits();
        await using var scene = await Scene.StartAsync(
            chat, commits, voice: static options => options.WhenBusy = AgentBusyBehavior.Queue, first: new InputFilter());
        var typed = scene.Runtime.RunAsync("typed", scene.Thread.SessionId, scene.Thread.ThreadId);
        await chat.Entered.Task.WaitAsync(Wait);
        scene.Pipeline.Say(said);
        await commits.SentAsync(1);
        chat.Go.SetResult();
        await typed.WaitAsync(Wait);
        // Behind the refused turn.
        await scene.Runtime.SayAsync(scene.Thread, "after").AsTask().WaitAsync(Wait);

        await scene.HangUpAsync();

        Assert.Equal(["user:typed", "assistant:typed answer", "assistant:after"], await scene.HistoryAsync());
    }

    [Theory]
    [InlineData("mail ada@example.com", "user:mail [EMAIL_REDACTED]")]
    [InlineData("my card is 4111 1111 1111 1111", null)]
    public async Task HangingUp_WhileThePrivateDataFilterReadsATurn_StoresNothingRaw_AndTheThreadStaysUsable(string said, string? saved)
    {
        var reading = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var filter = new PIIMiddleware
        {
            // An outside detector that takes its time over the turn.
            ExternalDetector = async (_, token) =>
            {
                if (reading.TrySetResult())
                    await Task.Delay(Timeout.Infinite, token);
                return [];
            }
        };
        await using var scene = await Scene.StartAsync(new StepClient("Hello"), middleware: filter);
        scene.Pipeline.Say(said);
        await reading.Task.WaitAsync(Wait);

        Assert.True(await scene.HangUpAsync() < Prompt);

        Assert.Equal(saved is null ? [] : [saved], await scene.HistoryAsync());
        Assert.Equal("Hello", (await scene.Runtime.RunAsync("hi", scene.Thread.SessionId, scene.Thread.ThreadId).WaitAsync(Wait)).Text);
    }

    [Fact]
    public async Task ATurnThatWaitedForAnotherClients_EndsWithTheCall_AndStartsNoOtherTool()
    {
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = 0;
        var chat = new StepClient("typed answer", "call:Slow", "call:Second", "done") { Hold = true };
        var decides = new Decides(1);
        await using var scene = await Scene.StartAsync(
            chat, decides,
            agent =>
            {
                agent.Functions.Add(Tool("Slow", async (_, token) =>
                {
                    running.TrySetResult();
                    await Task.Delay(300, CancellationToken.None);
                    return "slow";
                }));
                agent.Functions.Add(Tool("Second", (_, _) =>
                {
                    Interlocked.Increment(ref second);
                    return Task.FromResult<object?>("x");
                }));
            },
            static options => options.WhenBusy = AgentBusyBehavior.Queue);
        var typed = scene.Runtime.RunAsync("typed", scene.Thread.SessionId, scene.Thread.ThreadId);
        await chat.Entered.Task.WaitAsync(Wait);
        scene.Pipeline.Say("first");
        await decides.HeardAsync(1);
        await Task.Delay(100);
        chat.Go.SetResult();
        await typed.WaitAsync(Wait);
        await running.Task.WaitAsync(Wait);
        scene.Pipeline.Say("and more");
        await decides.HeardAsync(2);

        Assert.True(await scene.HangUpAsync() < Prompt);

        Assert.Equal((0, 2), (second, chat.Calls));
        var history = await scene.HistoryAsync();
        Assert.Equal(["user:typed", "user:first", "user:and more"], history.Where(static line => line.StartsWith("user:", StringComparison.Ordinal)));
        Assert.Equal("user:and more", history[^1]);
    }

    [Fact]
    public async Task SeveralLastMessages_KeepTheirOrder_WhenTheThreadIsBusyLongerThanTheCallWaits()
    {
        var chat = new StepClient("Hello, I am the agent", "for the text client");
        var decides = new Decides(2);
        await using var scene = await Scene.StartAsync(chat, decides, voice: static options => options.WhenBusy = AgentBusyBehavior.Queue);
        scene.Pipeline.Say("hi");
        await scene.UntilAsync(static history => history.Count == 2, "the first reply is saved");
        chat.Hold = true;
        var typed = scene.Runtime.RunAsync("typed", scene.Thread.SessionId, scene.Thread.ThreadId);
        await WaitUntilAsync(() => chat.Calls == 2, "the typed turn runs");
        scene.Pipeline.Say("one");
        await decides.HeardAsync(2);
        scene.Pipeline.Say("two");
        await decides.HeardAsync(3);
        scene.Pipeline.Outbound.Cut = new SpeechCut((await scene.MessagesAsync())[1].MessageId!, "Hello", TimeSpan.FromSeconds(1));
        scene.Pipeline.Outbound.Speaking = true;

        Assert.InRange(await scene.HangUpAsync(), Prompt, TimeSpan.FromSeconds(20));
        chat.Go.SetResult();
        await typed.WaitAsync(Wait);
        await scene.UntilAsync(static history => history.Count == 6, "both are saved");

        Assert.Equal(
            ["user:hi", "assistant:Hello", "user:typed", "assistant:for the text client", "user:one", "user:two"],
            await scene.HistoryAsync());
        Assert.Equal(2, chat.Calls);
    }

    [Fact]
    public async Task ASlowLookAtTheThread_DoesNotCostTheLastWordsTheirTranscript()
    {
        var undecided = new Decides(0);
        var (store, slow) = SlowStore.Create();
        await using var scene = await Scene.StartAsync(new StepClient("Hello"), undecided, store: store);
        scene.Pipeline.Say(Words);
        await undecided.HeardAsync(1);
        slow.EventsTime = TimeSpan.FromSeconds(30);

        await scene.HangUpAsync();
        slow.EventsTime = TimeSpan.Zero;

        Assert.Equal(Words, Assert.Single((await scene.EventsAsync()).OfType<UserAudioTranscriptCompletedEvent>()).Text);
    }

    [Fact]
    public async Task ASlowStore_DoesNotMakeTheCallWaitLonger_AndTheWordsAreSavedLater_Once()
    {
        var chat = new StepClient("for the text client");
        var commits = new Commits();
        var (store, slow) = SlowStore.Create();
        await using var scene = await Scene.StartAsync(
            chat, commits, voice: static options => options.WhenBusy = AgentBusyBehavior.Queue, store: store);
        chat.Hold = true;
        var typed = scene.Runtime.RunAsync("typed", scene.Thread.SessionId, scene.Thread.ThreadId);
        await chat.Entered.Task.WaitAsync(Wait);
        scene.Pipeline.Say(Words);
        await commits.SentAsync(1);
        // Replaces a message of the typed turn's thread, so it waits for that turn.
        scene.Pipeline.Outbound.Cut = new SpeechCut("none", "Hello", TimeSpan.FromSeconds(1));
        scene.Pipeline.Outbound.Speaking = true;
        slow.ReadTime = TimeSpan.FromSeconds(2);

        Assert.InRange(await scene.HangUpAsync(), Prompt, TimeSpan.FromSeconds(6.5));
        chat.Go.SetResult();
        await typed.WaitAsync(Wait);
        slow.ReadTime = TimeSpan.Zero;
        await scene.UntilAsync(static history => history.Count == 3, "the words are saved");
        await scene.Runtime.SayAsync(scene.Thread, "after").AsTask().WaitAsync(Wait);

        Assert.Equal(["user:typed", "assistant:for the text client", "user:" + Words, "assistant:after"], await scene.HistoryAsync());
        Assert.Equal(1, chat.Calls);
    }

    // The caller's own channel, on a thread its binding names: a message for it makes the thread when it is missing.
    [Fact]
    public async Task AConversationDeletedDuringTheCall_DoesNotComeBack()
    {
        await using var scene = await Scene.StartAsync(new StepClient("Hello"), ownThread: "support");
        // The call has not read yet that its turn has ended, so it does not know the message was saved.
        scene.Pipeline.Outbound.Stuck = true;
        scene.Pipeline.Say(Words);
        await scene.TurnEndedAsync(ThreadExecutionOutcome.Succeeded);
        await scene.Runtime.SessionStore.DeleteThreadAsync(scene.Thread.SessionId, scene.Thread.ThreadId);

        await scene.HangUpAsync();

        Assert.DoesNotContain(await scene.EventsAsync(), static evt => evt is UserMessageEvent);
    }

    [Fact]
    public async Task AFirstCallersFirstWords_AreSaved_WhenNoTurnWasSentYet()
    {
        var undecided = new Decides(0);
        await using var scene = await Scene.StartAsync(new StepClient("Hello"), undecided, ownThread: "support");
        scene.Pipeline.Say(Words);
        await undecided.HeardAsync(1);

        await scene.HangUpAsync();

        Assert.Equal(["user:" + Words], await scene.HistoryAsync());
    }

    // The words were said before the application deleted the conversation, or after it, and no turn was sent with them.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndecidedWords_DoNotBringADeletedConversationBack(bool conversationBeforeTheCall)
    {
        var decides = new Decides(conversationBeforeTheCall ? 0 : 1);
        await using var scene = await Scene.StartAsync(
            new StepClient("Hello"), decides, ownThread: "support", threadBefore: conversationBeforeTheCall);
        if (!conversationBeforeTheCall)
        {
            scene.Pipeline.Say("first");
            await scene.UntilAsync(static history => history.Count == 2, "the turn is answered");
            await scene.TurnEndedAsync(ThreadExecutionOutcome.Succeeded);
        }
        scene.Pipeline.Say(Words);
        await decides.HeardAsync(conversationBeforeTheCall ? 1 : 2);
        await scene.Runtime.SessionStore.DeleteThreadAsync(scene.Thread.SessionId, scene.Thread.ThreadId);

        await scene.HangUpAsync();

        // What is left is the call's own record of its end.
        Assert.Empty(await scene.HistoryAsync());
        Assert.All(await scene.EventsAsync(), static evt => Assert.IsAssignableFrom<AgentCallEvent>(evt));
    }

    [Fact]
    public async Task UndecidedWords_AreSaved_WhenTheCallerWentOnAfterTheDeletion()
    {
        var decides = new Decides(2);
        await using var scene = await Scene.StartAsync(new StepClient("Hello"), decides, ownThread: "support");
        scene.Pipeline.Say("first");
        await scene.UntilAsync(static history => history.Count == 2, "the turn is answered");
        await scene.TurnEndedAsync(ThreadExecutionOutcome.Succeeded);
        await scene.Runtime.SessionStore.DeleteThreadAsync(scene.Thread.SessionId, scene.Thread.ThreadId);
        scene.Pipeline.Say("second");
        await scene.TurnEndedAsync(ThreadExecutionOutcome.Succeeded);
        scene.Pipeline.Say(Words);
        await decides.HeardAsync(3);

        await scene.HangUpAsync();

        Assert.Equal(["user:second", "assistant:Hello", "user:" + Words], await scene.HistoryAsync());
    }

    [Fact]
    public async Task AMessageRemovedDuringTheCall_DoesNotComeBack()
    {
        await using var scene = await Scene.StartAsync(new StepClient("Hello"));
        scene.Pipeline.Say(Words);
        await scene.TurnEndedAsync(ThreadExecutionOutcome.Succeeded);
        var store = scene.Runtime.SessionStore;
        await store.DeleteThreadAsync(scene.Thread.SessionId, scene.Thread.ThreadId);
        await scene.Runtime.CreateThreadAsync(scene.Thread.SessionId, scene.Thread.ThreadId);

        await scene.HangUpAsync();

        Assert.Empty(await scene.HistoryAsync());
    }

    [Theory]
    [InlineData(AgentBusyBehavior.Interrupt)]
    [InlineData(AgentBusyBehavior.Queue)]
    [InlineData(AgentBusyBehavior.Join)]
    [InlineData(AgentBusyBehavior.Reject)]
    public async Task HangingUp_WithASecondTurnSent_AsksTheModelNothingMore_WhateverWhenBusySays(AgentBusyBehavior whenBusy)
    {
        var chat = new StepClient("Hello") { Hold = true };
        var commits = new Commits();
        await using var scene = await Scene.StartAsync(chat, commits, voice: options => options.WhenBusy = whenBusy);
        scene.Pipeline.Say("first");
        await chat.Entered.Task.WaitAsync(Wait);
        scene.Pipeline.Say("second");
        if (whenBusy == AgentBusyBehavior.Interrupt)
            await WaitUntilAsync(() => chat.Calls == 2, "the second turn runs");
        await commits.SentAsync(2);
        var asked = chat.Calls;

        Assert.True(await scene.HangUpAsync() < Prompt);
        chat.Go.TrySetResult();
        // Behind everything the call left on the thread.
        await scene.Runtime.SayAsync(scene.Thread, "after").AsTask().WaitAsync(Wait);
        await scene.Runtime.SayAsync(scene.Thread, "after").AsTask().WaitAsync(Wait);

        // A turn that was refused because the thread was busy is not saved: the application chose that.
        string[] said = whenBusy == AgentBusyBehavior.Reject ? ["user:first"] : ["user:first", "user:second"];
        Assert.Equal([.. said, "assistant:after", "assistant:after"], await scene.HistoryAsync());
        Assert.Equal(asked, chat.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WordsThatJoinedAnotherClientsTurn_AreNotAnsweredAfterTheHangUp_WhenThatTurnEndsWithoutReadingThem(bool filterAhead)
    {
        var chat = new StepClient("Hello") { Hold = true };
        var commits = new Commits();
        await using var scene = await Scene.StartAsync(chat, commits, voice: static options => options.WhenBusy = AgentBusyBehavior.Join,
            first: filterAhead ? new InputFilter() : null);
        var typed = scene.Runtime.RunAsync("typed", scene.Thread.SessionId, scene.Thread.ThreadId);
        await chat.Entered.Task.WaitAsync(Wait);
        scene.Pipeline.Say(Words);
        await commits.SentAsync(1);
        await scene.HangUpAsync();

        var running = (await scene.Runtime.Executions.GetActiveAsync(scene.Thread)).ThreadExecutionId!;
        await scene.Runtime.RunAsync(new CancelInputEvent
        {
            SessionId = scene.Thread.SessionId, ThreadId = scene.Thread.ThreadId, ThreadExecutionId = running
        });
        await scene.UntilAsync(static history => history.Count == 2, "the words are saved");
        await scene.Runtime.SayAsync(scene.Thread, "after").AsTask().WaitAsync(Wait);
        await scene.Runtime.SayAsync(scene.Thread, "after").AsTask().WaitAsync(Wait);

        Assert.Equal(["user:typed", "user:" + Words, "assistant:after", "assistant:after"], await scene.HistoryAsync());
        Assert.Equal(1, chat.Calls);
        await Record.ExceptionAsync(() => typed.WaitAsync(Wait));
    }

    internal static AIFunction Tool(
        string name, Func<FunctionExecutionContext, CancellationToken, Task<object?>> run, bool permission = false) =>
        HPDAIFunctionFactory.Create(
            (_, context, token) => run(context, token),
            new HPDAIFunctionFactoryOptions
            {
                Name = name,
                Description = name,
                FunctionPermission = permission ? AIFunctionPermissionDeclaration.Required(name) : null
            });

    /// <summary>One call on a thread of its own.</summary>
    private sealed class Scene : IAsyncDisposable
    {
        private readonly FakeCall _call = new("+15550001111");
        private readonly ConcurrentQueue<CallEndedEvent> _ended = new();
        private Task _answering = Task.CompletedTask;

        public required AgentRuntime Runtime { get; init; }

        public required FakePipeline Pipeline { get; init; }

        public ThreadKey Thread { get; private set; }

        public int CallerTurns => _ended.Single().CallerTurns;

        /// <summary>Waits until the first turn has ended.</summary>
        public async Task TurnEndedAsync(ThreadExecutionOutcome outcome)
        {
            var since = Stopwatch.GetTimestamp();
            while ((await EventsAsync()).OfType<ThreadExecutionFinishedEvent>().FirstOrDefault()?.Outcome is not { } ended || ended != outcome)
            {
                Assert.True(Stopwatch.GetElapsedTime(since) < Wait, "Timed out waiting until the turn has ended.");
                await Task.Delay(10);
            }
        }

        public static async Task<Scene> StartAsync(
            StepClient chat,
            IEndOfTurnReducer? reducer = null,
            Action<AgentConfig>? configure = null,
            Action<VoiceOptions>? voice = null,
            IAgentMiddleware? middleware = null,
            IAgentMiddleware? first = null,
            ISessionStore? store = null,
            string? ownThread = null,
            bool threadBefore = false)
        {
            // No preemptive replies, so every model call is an answer to a turn.
            var agent = new AgentConfig { Name = AgentId }.WithChatClient(chat).WithVoice(static settings => settings with
            {
                Turn = settings.Turn with { Preemptive = settings.Turn.Preemptive with { Enabled = false } }
            });
            configure?.Invoke(agent);
            var builder = new AgentRuntimeBuilder().AddAgent(AgentId, agent, isDefault: true).WithPermissions().AddVoice(options =>
            {
                voice?.Invoke(options);
                if (ownThread is not null)
                    options.Binding = new ChannelBinding.Agent(AgentId, ownThread);
            });
            if (store is not null)
                builder.WithSessionStore(store);
            if (middleware is not null)
                builder.WithMiddleware(middleware);
            if (first is not null)
                builder.InsertMiddlewareBefore<IAgentMiddleware>(first);
            var scene = new Scene { Runtime = await builder.BuildAsync(), Pipeline = new FakePipeline { Reducer = reducer } };
            scene.Runtime.GetFeature<VoiceFeature>().Pipeline = scene.Pipeline;
            scene.Runtime.Subscribe<CallEndedEvent>(scene._ended.Enqueue);
            if (threadBefore)
            {
                var channel = await scene.Runtime.Channels.GetOrOpenAsync(
                    new ChannelKey("call", "+15550001111"), new ChannelOptions { Binding = new ChannelBinding.Agent(AgentId, ownThread) });
                await channel.AppendUserMessageAsync(new ChannelInput { Sender = new ChannelParticipant("+15550001111"), Text = "before" });
            }
            if (ownThread is null)
                scene.Thread = (await scene.Runtime.CreateSessionAsync()).Key;
            scene._answering = ownThread is null
                ? scene.Runtime.AnswerCallAsync(scene._call, scene.Thread)
                : scene.Runtime.AnswerCallAsync(scene._call);
            await WaitUntilAsync(() => !scene.Pipeline.Setups.IsEmpty, "the call is up");
            if (ownThread is not null)
                scene.Thread = (await OpenChannel(scene.Runtime, "+15550001111").ResolveAsync(null)).Thread;
            return scene;
        }

        /// <summary>Hangs up; returns how long the call took to end.</summary>
        public async Task<TimeSpan> HangUpAsync(Action? justBefore = null)
        {
            var since = Stopwatch.GetTimestamp();
            justBefore?.Invoke();
            await _call.HangUpAsync();
            await _answering.WaitAsync(Wait);
            var took = Stopwatch.GetElapsedTime(since);
            await WaitUntilAsync(() => !_ended.IsEmpty, "the call has ended");
            return took;
        }

        public async Task<IReadOnlyList<ChatMessage>> MessagesAsync() =>
            [.. (await Runtime.SessionStore.ProjectThreadAsync(
                Thread.SessionId, Thread.ThreadId, ThreadProjectionPurpose.ThreadHistory, CancellationToken.None))!.Messages];

        public async Task<List<string>> HistoryAsync() =>
            [.. (await MessagesAsync()).Select(static message => $"{message.Role.Value}:{message.Text}")];

        public async Task<IReadOnlyList<AgentEvent>> EventsAsync() =>
            [.. await Runtime.SessionStore.CollectThreadEventsAsync(Thread) ?? []];

        public async Task UntilAsync(Func<List<string>, bool> condition, string because)
        {
            var since = Stopwatch.GetTimestamp();
            // An answer is in the history from its start on, before it has any text.
            while (await HistoryAsync() is var history && (history.Contains("assistant:") || !condition(history)))
            {
                Assert.True(Stopwatch.GetElapsedTime(since) < Wait, $"Timed out waiting until {because}.");
                await Task.Delay(10);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _call.HangUpAsync();
            await _answering.WaitAsync(Wait);
            await Runtime.DisposeAsync();
        }
    }

    /// <summary>Answers with its steps in turn, the last one again and again: text, or <c>call:Name</c> for a tool call.</summary>
    internal sealed class StepClient(params string[] steps) : IChatClient
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ConcurrentQueue<IReadOnlyList<ChatMessage>> Requests { get; } = new();

        /// <summary>Holds each answer until <see cref="Go"/>.</summary>
        public bool Hold { get; set; }

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Go { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            await GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Requests.Enqueue([.. messages]);
            var call = Interlocked.Increment(ref _calls);
            Entered.TrySetResult();
            if (Hold)
                await Go.Task.WaitAsync(cancellationToken);
            await Task.Yield();
            var step = steps[Math.Min(call, steps.Length) - 1];
            yield return step.StartsWith("call:", StringComparison.Ordinal)
                ? new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent($"call-{call}", step[5..], new Dictionary<string, object?>())])
                : new ChatResponseUpdate(ChatRole.Assistant, step);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("steps", null, "steps") : null;

        public void Dispose() { }
    }

    /// <summary>A store that takes <see cref="ReadTime"/> longer to read a thread's messages.</summary>
    public class SlowStore : System.Reflection.DispatchProxy
    {
        private readonly InMemorySessionStore _inner = new(VoiceEventTests.Composition.Codec);

        public TimeSpan ReadTime { get; set; }

        /// <summary>How much longer it takes to read a thread's events.</summary>
        public TimeSpan EventsTime { get; set; }

        public static (ISessionStore Store, SlowStore Control) Create()
        {
            var store = Create<ISessionStore, SlowStore>();
            return (store, (SlowStore)(object)store);
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? arguments)
        {
            // The last thing read when a thread's messages are read.
            if (ReadTime > TimeSpan.Zero && method!.Name == nameof(ISessionStore.LoadSessionAsync))
                return LaterAsync((string)arguments![0]!, (CancellationToken)arguments[1]!);
            if (EventsTime > TimeSpan.Zero && method!.Name == nameof(ISessionStore.ReadThreadEventsAsync))
                return EventsLaterAsync((ThreadKey)arguments![0]!, (ThreadEventReadRequest)arguments[1]!, (CancellationToken)arguments[2]!);
            try
            {
                return method!.Invoke(_inner, arguments);
            }
            catch (System.Reflection.TargetInvocationException exception)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException!).Throw();
                throw;
            }
        }

        private async IAsyncEnumerable<ThreadEventBatch> EventsLaterAsync(
            ThreadKey thread, ThreadEventReadRequest request, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            await Task.Delay(EventsTime, cancellationToken);
            await foreach (var batch in _inner.ReadThreadEventsAsync(thread, request, cancellationToken))
                yield return batch;
        }

        private async Task<Session?> LaterAsync(string sessionId, CancellationToken cancellationToken)
        {
            await Task.Delay(ReadTime, cancellationToken);
            return await _inner.LoadSessionAsync(sessionId, cancellationToken);
        }
    }

    // Holds the turn before its user message is saved.
    private sealed class HeldTurn : IAgentMiddleware
    {
        private int _turns;

        public bool FirstOnly { get; init; }

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            if (Interlocked.Increment(ref _turns) == 1 || !FirstOnly)
                await Release.Task.WaitAsync(cancellationToken);
        }
    }

    // Refuses every turn, as an application's own filter does: at once, or while the turn is cancelled.
    private sealed class RefusesTurns(bool whenCancelled) : IAgentMiddleware
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            if (whenCancelled)
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            throw new InvalidOperationException("refused");
        }
    }

    // An application's filter over turns: drops some, and writes others anew without their ID.
    private sealed class InputFilter : IAgentMiddleware
    {
        public Task BeforeInputAsync(BeforeInputContext context, CancellationToken cancellationToken)
        {
            if (context.Input is not UserMessagesInputEvent { Messages: [{ Text: var text }] } input)
                return Task.CompletedTask;
            if (text.StartsWith("drop", StringComparison.Ordinal))
                context.CancelInput("private");
            else if (text.StartsWith("refuse", StringComparison.Ordinal))
                throw new InvalidOperationException("private");
            else
                context.ReplaceInput(input with { Messages = [new ChatMessage(ChatRole.User, text.Replace("4242", "****"))] });
            return Task.CompletedTask;
        }
    }

    // Ends the caller's turn on each of the first final transcripts, and never after them.
    private sealed class Decides(int turns) : IEndOfTurnReducer
    {
        private int _heard;

        public int Turns { get; set; } = turns;

        public Task HeardAsync(int finals) => WaitUntilAsync(() => Volatile.Read(ref _heard) >= finals, "the words are heard");

        public EndOfTurnDecision Reduce(TurnEvidence evidence)
        {
            if (evidence is not TurnEvidence.Transcript { Text.IsFinal: true })
                return EndOfTurnDecision.Wait;
            return Interlocked.Increment(ref _heard) <= Turns ? EndOfTurnDecision.Commit : EndOfTurnDecision.Wait;
        }

        public void Reset() { }
    }

    // Ends the caller's turn on each final transcript, and tells when the channel has taken it.
    private sealed class Commits : IEndOfTurnReducer
    {
        private int _committed;
        private int _sent;

        public Task SentAsync(int turns) => WaitUntilAsync(() => Volatile.Read(ref _sent) >= turns, "the turns are sent");

        public EndOfTurnDecision Reduce(TurnEvidence evidence)
        {
            if (evidence is not TurnEvidence.Transcript { Text.IsFinal: true })
                return EndOfTurnDecision.Wait;
            _committed++;
            return EndOfTurnDecision.Commit;
        }

        // The turn loop starts over once a turn is sent.
        public void Reset() => Volatile.Write(ref _sent, _committed);
    }

    // The other party's phone rings and is never answered.
    private sealed class RingingDialer : ICallDialer
    {
        public TaskCompletionSource Ringing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IReadOnlyList<string> Routes => ["test"];

        public CallMediaKinds Media => CallMediaKinds.Audio;

        public async ValueTask<Call> DialAsync(CallDialRequest request, CancellationToken cancellationToken = default)
        {
            Ringing.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                Stopped.TrySetResult();
            }
            throw new UnreachableException();
        }
    }
}
