using System.Runtime.CompilerServices;
using HPD.Agent.Channels;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Channels;

/// <summary>Closing a channel, what happens to its turns, faults that end it, and runtime disposal.</summary>
public sealed class ChannelLifetimeTests
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);
    // A released turn has to finish within it, also on a busy machine; the one that is not released takes all of it.
    private static readonly TimeSpan Drain = TimeSpan.FromSeconds(5);
    private static readonly ChannelKey Call = new("call", "c-1");
    private static readonly ChannelParticipant Ada = new("U1", "Ada");

    // ── Closing ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task CloseWithoutCancel_EndsReadersAndCompletes_AndTheTurnRunsOnIntoHistory()
    {
        var client = new StepClient();
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Call, new ChannelOptions());
        var reading = ReadAllAsync(channel.ReadOutputAsync(ThreadSetReadStart.Live));
        await SendAsync(channel, "long");
        var turn = Assert.Single(channel.Runs);
        await client.WaitForCallsAsync(1);

        await channel.CloseAsync("bot restarting");

        await reading.WaitAsync(Wait);
        Assert.True(channel.Completion.IsCompletedSuccessfully);
        Assert.False(turn.IsCompleted);
        client.Release();
        Assert.IsType<AgentInputResult.Completed>(await turn.WaitAsync(Wait));
        var replay = await ReplayAsync(runtime);
        Assert.Contains("part", Texts(replay));
        Assert.Equal(ThreadExecutionOutcome.Succeeded, Assert.IsType<ChannelOutput.TurnFinished>(replay[^1]).Outcome);
    }

    [Fact]
    public async Task CloseWithZero_CancelsTheRunningTurn_AndWritesItToHistory()
    {
        var client = new StepClient();
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Call, new ChannelOptions());
        await SendAsync(channel, "long");
        var turn = Assert.Single(channel.Runs);
        await client.WaitForCallsAsync(1);

        await channel.CloseAsync("call ended", TimeSpan.Zero);

        Assert.True(turn.IsCompleted);
        Assert.True(channel.Completion.IsCompletedSuccessfully);
        Assert.Empty(channel.Runs);
        var replay = await ReplayAsync(runtime);
        Assert.Equal(ThreadExecutionOutcome.Cancelled, Assert.IsType<ChannelOutput.TurnFinished>(replay[^1]).Outcome);
        var events = await runtime.SessionStore.CollectThreadEventsAsync((await MainAsync(runtime, channel))) ?? [];
        // When the turn records its cancellation, the close reason is on it.
        Assert.All(events.OfType<MessageTurnErrorEvent>(), error => Assert.Equal("call ended", error.Cancellation?.Reason));
    }

    [Fact]
    public async Task CloseWithADrainTime_LetsAShortTurnFinish_AndCancelsALongOne()
    {
        var client = new StepClient();
        await using var runtime = await BuildAsync(client);
        var channel = await runtime.Channels.GetOrOpenAsync(Call, new ChannelOptions
        {
            Route = context => ValueTask.FromResult<ChannelBinding>(
                new ChannelBinding.Agent("first", context.Input?.Text ?? "main"))
        });
        await SendAsync(channel, "short");
        await SendAsync(channel, "long");
        var runs = channel.Runs;
        await client.WaitForCallsAsync(2);

        var closing = channel.CloseAsync("call ended", Drain).AsTask();
        await Task.Delay(100);
        Assert.False(closing.IsCompleted);
        client.ReleaseShort();
        await closing.WaitAsync(Wait);

        var outcomes = await Task.WhenAll(
            OutcomeAsync(runtime, new ThreadKey(channel.Scope.SessionId, "short")),
            OutcomeAsync(runtime, new ThreadKey(channel.Scope.SessionId, "long")));
        Assert.Equal([ThreadExecutionOutcome.Succeeded, ThreadExecutionOutcome.Cancelled], outcomes);
        Assert.All(runs, run => Assert.True(run.IsCompleted));
    }

    [Fact]
    public async Task AClosedChannel_RefusesUse_WithTheReason()
    {
        await using var runtime = await BuildAsync(new StepClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Call, new ChannelOptions());

        await channel.CloseAsync("caller hung up");

        var send = await Assert.ThrowsAsync<ObjectDisposedException>(async () =>
            await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" }));
        var read = Assert.Throws<ObjectDisposedException>(() => channel.ReadOutputAsync(ThreadSetReadStart.Live));
        Assert.Contains("caller hung up", send.Message);
        Assert.Contains("caller hung up", read.Message);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await (await runtime.Channels.GetOrOpenAsync(Call, new ChannelOptions())).CloseAsync("x", TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public async Task DisposingTheRuntime_ClosesItsChannels_DrainingTheirTurns()
    {
        var client = new StepClient();
        var runtime = await BuildAsync(client, drain: Drain);
        var shortCall = await runtime.Channels.GetOrOpenAsync(new ChannelKey("call", "short"), new ChannelOptions
        {
            Binding = new ChannelBinding.Agent("first", "short")
        });
        var longCall = await runtime.Channels.GetOrOpenAsync(Call, new ChannelOptions
        {
            Binding = new ChannelBinding.Agent("first", "long")
        });
        await SendAsync(shortCall, "short");
        await SendAsync(longCall, "long");
        var shortTurn = Assert.Single(shortCall.Runs);
        var longTurn = Assert.Single(longCall.Runs);
        await client.WaitForCallsAsync(2);

        var disposing = runtime.DisposeAsync().AsTask();
        await Task.Delay(100);
        client.ReleaseShort();
        await disposing.WaitAsync(Wait);

        Assert.IsType<AgentInputResult.Completed>(await shortTurn);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => longTurn.WaitAsync(TimeSpan.Zero));
        Assert.True(shortCall.Completion.IsCompletedSuccessfully);
        Assert.True(longCall.Completion.IsCompletedSuccessfully);
        Assert.Empty(runtime.Channels.Open);
    }

    [Fact]
    public async Task Closing_ReleasesInputHeldForTheOpenedHook_WithTheReason()
    {
        var hook = new OpenedHook();
        await using var runtime = await BuildAsync(new StepClient(), middleware: hook, openedTimeout: TimeSpan.FromSeconds(30));
        var channel = await runtime.Channels.GetOrOpenAsync(Call, new ChannelOptions());
        await hook.Started.WaitAsync(Wait);
        var sending = channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" }).AsTask();
        await Task.Delay(100);
        Assert.False(sending.IsCompleted);

        await channel.CloseAsync("caller hung up");

        var error = await Assert.ThrowsAsync<ObjectDisposedException>(() => sending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Contains("caller hung up", error.Message);
        hook.Release();
    }

    [Fact]
    public async Task DisposingTheRuntime_WaitsForARunningOpenedHook()
    {
        var hook = new OpenedHook();
        var runtime = await BuildAsync(new StepClient(), middleware: hook, drain: TimeSpan.FromSeconds(5));
        await runtime.Channels.GetOrOpenAsync(Call, new ChannelOptions());
        await hook.Started.WaitAsync(Wait);

        var disposing = runtime.DisposeAsync().AsTask();
        await Task.Delay(100);
        Assert.False(disposing.IsCompleted);
        hook.Release();
        await disposing.WaitAsync(Wait);

        Assert.True(hook.Ended.IsCompletedSuccessfully);
        Assert.False(hook.Cancelled);
    }

    // ── Faults ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task AFaultInABindingHandler_EndsTheChannel_ReadersThrowIt_AndANewOpenWorks()
    {
        var handler = new FaultingHandler();
        await using var runtime = await BuildAsync(new StepClient(), handler);
        var options = new ChannelOptions { Binding = new FlowBinding() };
        var channel = await runtime.Channels.GetOrOpenAsync(Call, options);
        var reading = ReadAllAsync(channel.ReadOutputAsync(ThreadSetReadStart.Live));
        await Task.Delay(100);

        var sent = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" }));

        Assert.Same(handler.Fault, sent);
        Assert.Same(handler.Fault, await Assert.ThrowsAsync<InvalidOperationException>(() => reading.WaitAsync(Wait)));
        Assert.Same(handler.Fault, await Assert.ThrowsAsync<InvalidOperationException>(() => channel.Completion));
        Assert.Empty(runtime.Channels.Open);
        var closed = Assert.Throws<ObjectDisposedException>(() => channel.ReadOutputAsync(ThreadSetReadStart.Live));
        Assert.Contains("boom", closed.Message);
        var reopened = await runtime.Channels.GetOrOpenAsync(Call, options);
        Assert.NotSame(channel, reopened);
        Assert.Equal(channel.Scope, reopened.Scope);
    }

    [Fact]
    public async Task AFailedTurn_IsOutputNotAFault_AndTheChannelStaysOpen()
    {
        // Nothing is queued, so the model call fails.
        await using var runtime = await BuildAsync(new FakeChatClient());
        var channel = await runtime.Channels.GetOrOpenAsync(Call, new ChannelOptions());
        var outputs = channel.ReadOutputAsync(ThreadSetReadStart.Beginning);

        await SendAsync(channel, "hi");
        var read = await ReadUntilAsync(outputs, output => output is ChannelOutput.TurnFinished or ChannelOutput.TurnFailed);
        using (var timeout = new CancellationTokenSource(Wait))
        {
            while (channel.Runs.Count > 0)
                await Task.Delay(10, timeout.Token);
        }

        Assert.IsType<ChannelOutput.TurnFailed>(read[^1]);
        Assert.False(channel.Completion.IsCompleted);
        Assert.Same(channel, Assert.Single(runtime.Channels.Open));
        await channel.CloseAsync("done");
        Assert.True(channel.Completion.IsCompletedSuccessfully);
    }

    // ── Persist ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task PersistFalse_OpenedThroughAnAlias_RemovesTheKeyItsAliasesAndCheckpointOnClose()
    {
        await using var runtime = await BuildAsync(new StepClient());
        var alias = new ChannelKey("call", "renamed");
        var first = await runtime.Channels.GetOrOpenAsync(Call, new ChannelOptions());
        await runtime.ChannelStore.AddAliasAsync(alias, Call);
        await runtime.ChannelStore.SetCheckpointAsync(Call, new ChannelCheckpoint(ThreadSetCursor.Start));
        await first.CloseAsync("done");

        var channel = await runtime.Channels.GetOrOpenAsync(alias, new ChannelOptions { Persist = false });
        Assert.Equal(first.Scope, channel.Scope);
        await channel.CloseAsync("call ended");

        Assert.Null(await runtime.ChannelStore.GetAsync(Call));
        Assert.Null(await runtime.ChannelStore.GetAsync(alias));
        Assert.Null(await runtime.ChannelStore.GetCheckpointAsync(Call));
        var next = await runtime.Channels.GetOrOpenAsync(Call, new ChannelOptions());
        Assert.NotEqual(first.Scope, next.Scope);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static async Task<AgentRuntime> BuildAsync(
        IChatClient client,
        IChannelBindingHandler? handler = null,
        TimeSpan? drain = null,
        IAgentMiddleware? middleware = null,
        TimeSpan? openedTimeout = null)
    {
        var config = new AgentConfig
        {
            Name = "first",
            Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() }
        };
        if (drain is { } graceful)
            config.Shutdown = new AgentShutdownOptions { GracefulDrainTimeout = graceful };
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("first", config, isDefault: true);
        if (handler is not null)
            builder.GetOrAddFeature(() => new BindingFeature(handler));
        if (middleware is not null)
            builder = builder.WithMiddleware(middleware);
        if (openedTimeout is { } limit)
            builder = builder.WithChannelOpenedTimeout(limit);
        return await builder.BuildAsync();
    }

    private static async Task<ThreadKey> MainAsync(AgentRuntime runtime, AgentChannel channel) =>
        new(channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!);

    private static async Task SendAsync(AgentChannel channel, string text) =>
        Assert.IsType<AgentAdmission.Started>(await channel.SendAsync(new ChannelInput { Sender = Ada, Text = text }));

    // The conversation as a reopened channel replays it.
    private static async Task<List<ChannelOutput>> ReplayAsync(AgentRuntime runtime)
    {
        var channel = await runtime.Channels.GetOrOpenAsync(Call, new ChannelOptions());
        return await ReadUntilAsync(
            channel.ReadOutputAsync(ThreadSetReadStart.Beginning),
            output => output is ChannelOutput.TurnFinished or ChannelOutput.TurnFailed);
    }

    private static async Task<ThreadExecutionOutcome> OutcomeAsync(AgentRuntime runtime, ThreadKey thread)
    {
        var events = await runtime.SessionStore.CollectThreadEventsAsync(thread) ?? [];
        return Assert.Single(events.OfType<ThreadExecutionFinishedEvent>()).Outcome;
    }

    private static IEnumerable<string> Texts(IEnumerable<ChannelOutput> read) =>
        read.OfType<ChannelOutput.TextCompleted>().Select(completed => completed.Text);

    private static async Task<List<ChannelOutput>> ReadAllAsync(IAsyncEnumerable<ChannelOutput> outputs)
    {
        var read = new List<ChannelOutput>();
        await foreach (var output in outputs)
            read.Add(output);
        return read;
    }

    private static async Task<List<ChannelOutput>> ReadUntilAsync(
        IAsyncEnumerable<ChannelOutput> outputs,
        Func<ChannelOutput, bool> done)
    {
        using var timeout = new CancellationTokenSource(Wait);
        var read = new List<ChannelOutput>();
        await foreach (var output in outputs.WithCancellation(timeout.Token))
        {
            read.Add(output);
            if (done(output))
                break;
        }
        return read;
    }

    /// <summary>A shared middleware whose <c>OnChannelOpenedAsync</c> waits for <see cref="Release"/>.</summary>
    private sealed class OpenedHook : IAgentMiddleware
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public Task Ended => _ended.Task;

        public bool Cancelled { get; private set; }

        public void Release() => _release.TrySetResult();

        public async Task OnChannelOpenedAsync(ChannelOpenedContext context, CancellationToken cancellationToken)
        {
            _started.TrySetResult();
            try
            {
                await _release.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }
            finally
            {
                _ended.TrySetResult();
            }
        }
    }

    private sealed record FlowBinding : ChannelBinding;

    private sealed class FaultingHandler : IChannelBindingHandler
    {
        public InvalidOperationException Fault { get; } = new("boom");

        public bool CanHandle(ChannelBinding binding) => binding is FlowBinding;

        public string GetThreadId(ChannelBinding binding) => "flow";

        public ValueTask<AgentAdmission> SendAsync(
            ChannelBinding binding,
            ChannelSendContext context,
            CancellationToken cancellationToken) =>
            ValueTask.FromException<AgentAdmission>(Fault);
    }

    private sealed class BindingFeature(IChannelBindingHandler handler) : IAgentRuntimeFeature
    {
        public ValueTask OnBuildingAsync(AgentRuntimeFeatureContext context, CancellationToken cancellationToken)
        {
            context.AddChannelBinding(handler);
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// Streams "par", then waits: a "short" input until <see cref="ReleaseShort"/>, any other until
    /// <see cref="Release"/> or cancellation; then streams "t".
    /// </summary>
    private sealed class StepClient : IChatClient
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _releaseShort = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public void Release() => _release.TrySetResult();

        public void ReleaseShort() => _releaseShort.TrySetResult();

        public async Task WaitForCallsAsync(int count)
        {
            using var timeout = new CancellationTokenSource(Wait);
            while (Volatile.Read(ref _calls) < count)
                await Task.Delay(10, timeout.Token);
        }

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _calls);
            await GateFor(messages).WaitAsync(cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "part"));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var gate = GateFor(messages);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "par");
            Interlocked.Increment(ref _calls);
            await gate.WaitAsync(cancellationToken);
            yield return new ChatResponseUpdate(ChatRole.Assistant, "t");
        }

        private Task GateFor(IEnumerable<ChatMessage> messages) =>
            messages.LastOrDefault(message => message.Role == ChatRole.User)?.Text == "short"
                ? _releaseShort.Task
                : _release.Task;

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("step", null, "test-model") : null;

        public void Dispose() { }
    }
}
