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
    public async Task HangingUp_AsTheCallerSpeaksOverTheReply_NeverWritesTheirWordsBeforeTheHeardText()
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
        // Said as the caller hung up: heard in time or not, but never written before the heard text.
        Assert.All(
            events.OfType<UserMessageEvent>().Skip(1), message => Assert.True(message.ThreadSequenceNumber > replaced));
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

    private static AIFunction Tool(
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

        public static async Task<Scene> StartAsync(
            StepClient chat,
            IEndOfTurnReducer? reducer = null,
            Action<AgentConfig>? configure = null,
            Action<VoiceOptions>? voice = null,
            IAgentMiddleware? middleware = null)
        {
            // No preemptive replies, so every model call is an answer to a turn.
            var agent = new AgentConfig { Name = AgentId }.WithChatClient(chat).WithVoice(static settings => settings with
            {
                Turn = settings.Turn with { Preemptive = settings.Turn.Preemptive with { Enabled = false } }
            });
            configure?.Invoke(agent);
            var builder = new AgentRuntimeBuilder().AddAgent(AgentId, agent, isDefault: true).WithPermissions().AddVoice(voice);
            if (middleware is not null)
                builder.WithMiddleware(middleware);
            var scene = new Scene { Runtime = await builder.BuildAsync(), Pipeline = new FakePipeline { Reducer = reducer } };
            scene.Runtime.GetFeature<VoiceFeature>().Pipeline = scene.Pipeline;
            scene.Runtime.Subscribe<CallEndedEvent>(scene._ended.Enqueue);
            scene.Thread = (await scene.Runtime.CreateSessionAsync()).Key;
            scene._answering = scene.Runtime.AnswerCallAsync(scene._call, scene.Thread);
            await WaitUntilAsync(() => !scene.Pipeline.Setups.IsEmpty, "the call is up");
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
            while (!condition(await HistoryAsync()))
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
    private sealed class StepClient(params string[] steps) : IChatClient
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public ConcurrentQueue<IReadOnlyList<ChatMessage>> Requests { get; } = new();

        /// <summary>Holds each answer until <see cref="Go"/>.</summary>
        public bool Hold { get; init; }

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

    // Holds the turn before its user message is saved.
    private sealed class HeldTurn : IAgentMiddleware
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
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
