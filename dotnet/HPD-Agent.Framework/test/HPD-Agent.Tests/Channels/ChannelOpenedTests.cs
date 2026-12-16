using HPD.Agent.Channels;
using HPD.Agent.Middleware;
using HPD.Agent.Tests.Infrastructure;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Tests.Channels;

/// <summary>The shared middleware's <c>OnChannelOpenedAsync</c>: once per stored key, before any input.</summary>
public sealed class ChannelOpenedTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly ChannelKey Slack = new("slack", "T1/C1/1712.55");
    private static readonly ChannelParticipant Ada = new("U1", "Ada");
    private readonly string _directory = Directory.CreateTempSubdirectory("hpd-channel-opened-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    // ── Once per key ─────────────────────────────────────────────────────────

    [Fact]
    public async Task FiresOnTheFirstOpen_WithTheChannel_AndNotWhenAStoredKeyReopens()
    {
        var probe = new OpenedProbe();
        var client = new FakeChatClient();
        await using var runtime = await BuildAsync(client, builder => builder.WithMiddleware(probe));

        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        var opened = await probe.NextAsync();
        await channel.CloseAsync("done");
        var reopened = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        await SendAndFinishAsync(client, reopened, "hi");

        Assert.Equal(1, probe.Calls);
        Assert.Equal(Slack, opened.Channel.Key);
        Assert.Equal(channel.Scope, opened.Channel.Scope);
        Assert.Null(opened.Channel.Sender);
        Assert.NotNull(opened.Services);
    }

    [Fact]
    public async Task DoesNotFireAfterARestart_OverAFileChannelStore()
    {
        var sessions = Path.Combine(_directory, "sessions");
        var channels = Path.Combine(_directory, "channels");
        var first = new OpenedProbe();
        await using (var runtime = await BuildAsync(new FakeChatClient(), builder => builder
                         .WithSessionStore(new FileSessionStore(sessions, TestEventApplication.Codec))
                         .WithChannelStore(channels)
                         .WithMiddleware(first)))
        {
            await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
            await first.NextAsync();
        }

        var second = new OpenedProbe();
        var client = new FakeChatClient();
        await using var restarted = await BuildAsync(client, builder => builder
            .WithSessionStore(new FileSessionStore(sessions, TestEventApplication.Codec))
            .WithChannelStore(channels)
            .WithMiddleware(second));
        await SendAndFinishAsync(client, await restarted.Channels.GetOrOpenAsync(Slack, new ChannelOptions()), "hi");

        Assert.Equal(1, first.Calls);
        Assert.Equal(0, second.Calls);
    }

    [Fact]
    public async Task FiresAgain_AfterANonPersistedClose()
    {
        var probe = new OpenedProbe();
        await using var runtime = await BuildAsync(new FakeChatClient(), builder => builder.WithMiddleware(probe));
        var options = new ChannelOptions { Persist = false };

        var channel = await runtime.Channels.GetOrOpenAsync(Slack, options);
        var first = await probe.NextAsync();
        await channel.CloseAsync("call ended");
        var next = await runtime.Channels.GetOrOpenAsync(Slack, options);
        var second = await probe.NextAsync();

        Assert.Equal(2, probe.Calls);
        Assert.Equal(channel.Scope, first.Channel.Scope);
        Assert.Equal(next.Scope, second.Channel.Scope);
        Assert.NotEqual(first.Channel.Scope, second.Channel.Scope);
    }

    [Fact]
    public async Task ConcurrentFirstOpens_FireItOnce()
    {
        var probe = new OpenedProbe();
        var client = new FakeChatClient();
        await using var runtime = await BuildAsync(client, builder => builder.WithMiddleware(probe));
        var options = new ChannelOptions
        {
            Session = async _ =>
            {
                await Task.Delay(50);
                return null;
            }
        };

        var channels = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => runtime.Channels.GetOrOpenAsync(Slack, options).AsTask())));
        await SendAndFinishAsync(client, channels[0], "hi");

        Assert.All(channels, channel => Assert.Same(channels[0], channel));
        Assert.Equal(1, probe.Calls);
    }

    // ── Saying ───────────────────────────────────────────────────────────────

    [Fact]
    public async Task ItsGreeting_LandsOnTheConversationThread_AsConversationText()
    {
        var probe = new OpenedProbe { OnOpened = (context, ct) => context.SayAsync("Welcome!", ct).AsTask() };
        await using var runtime = await BuildAsync(new FakeChatClient(), builder => builder.WithMiddleware(probe));

        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        await probe.NextAsync();
        var read = await ReadUntilAsync(
            channel.ReadOutputAsync(ThreadSetReadStart.Beginning),
            output => output is ChannelOutput.TurnFinished or ChannelOutput.TurnFailed);

        Assert.Equal("Welcome!", Assert.Single(read.OfType<ChannelOutput.TextCompleted>()).Text);
        var history = await runtime.SessionStore.ProjectThreadAsync(
            channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!, ThreadProjectionPurpose.ThreadHistory);
        var said = Assert.Single(history!.Messages);
        Assert.Equal((ChatRole.Assistant, "Welcome!"), (said.Role, said.Text));
    }

    // ── Held input ───────────────────────────────────────────────────────────

    [Fact]
    public async Task InputSentWhileItRuns_WaitsForIt()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new OpenedProbe
        {
            OnOpened = async (context, ct) =>
            {
                await gate.Task.WaitAsync(ct);
                await context.SayAsync("Welcome!", ct);
            }
        };
        var client = new FakeChatClient();
        await using var runtime = await BuildAsync(client, builder => builder.WithMiddleware(probe));
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        client.EnqueueTextResponse("ok");

        var send = channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" }).AsTask();
        await Task.Delay(200);
        Assert.False(send.IsCompleted);
        gate.SetResult();
        Assert.IsType<AgentAdmission.Started>(await send.WaitAsync(Wait));
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);

        var history = await runtime.SessionStore.ProjectThreadAsync(
            channel.Scope.SessionId, (await runtime.SessionStore.LoadSessionAsync(channel.Scope.SessionId))!.FirstThreadId!, ThreadProjectionPurpose.ThreadHistory);
        Assert.Equal(
            [(ChatRole.Assistant, "Welcome!"), (ChatRole.User, "hi"), (ChatRole.Assistant, "ok")],
            history!.Messages.Select(message => (message.Role, message.Text)));
    }

    [Fact]
    public async Task AHookSlowerThanTheLimit_HoldsInputOnlyUntilTheLimit_AndKeepsRunning()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var probe = new OpenedProbe { OnOpened = (_, ct) => gate.Task.WaitAsync(ct) };
        var client = new FakeChatClient();
        var logs = new WarningLog();
        await using var runtime = await BuildAsync(client, builder => builder
            .WithLogging(logs)
            .WithMiddleware(probe)
            .WithChannelOpenedTimeout(TimeSpan.FromMilliseconds(200)));
        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        client.EnqueueTextResponse("ok");

        Assert.IsType<AgentAdmission.Started>(
            await channel.SendAsync(new ChannelInput { Sender = Ada, Text = "hi" }).AsTask().WaitAsync(Wait));
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);

        Assert.Equal(1, probe.Calls);
        Assert.False(probe.Returned.IsCompleted);
        var warning = await logs.First.WaitAsync(Wait);
        Assert.Contains("slack:T1/C1/1712.55", warning);
        Assert.Contains("WithChannelOpenedTimeout", warning);
        gate.SetResult();
        await probe.Returned.WaitAsync(Wait);
    }

    [Fact]
    public async Task AHookWithinTheLimit_LogsNoWarning()
    {
        var probe = new OpenedProbe();
        var client = new FakeChatClient();
        var logs = new WarningLog();
        await using var runtime = await BuildAsync(client, builder => builder.WithLogging(logs).WithMiddleware(probe));

        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        await probe.NextAsync();
        await SendAndFinishAsync(client, channel, "hi");

        Assert.Empty(logs.Warnings);
    }

    [Fact]
    public void TheTimeLimit_IsRefusedWhenNegative()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new AgentRuntimeBuilder().WithChannelOpenedTimeout(TimeSpan.FromSeconds(-1)));
    }

    // ── Failures ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task AThrowingHook_ReachesOnErrorWithTheChannelSource_AndTheChannelWorks()
    {
        var failure = new InvalidOperationException("CRM lookup failed");
        var throwing = new OpenedProbe { OnOpened = (_, _) => throw failure };
        var next = new OpenedProbe();
        var client = new FakeChatClient();
        await using var runtime = await BuildAsync(client, builder => builder.WithMiddleware(throwing).WithMiddleware(next));

        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        await SendAndFinishAsync(client, channel, "hi");

        var error = Assert.Single(throwing.Errors);
        Assert.Equal(ErrorSource.Channel, error.Source);
        Assert.Same(failure, error.Error);
        Assert.True(error.IsChannelError);
        Assert.Equal(1, next.Calls);
        Assert.Same(channel, Assert.Single(runtime.Channels.Open));
    }

    // ── Who runs it ──────────────────────────────────────────────────────────

    [Fact]
    public async Task AnAgentsOwnMiddleware_DoesNotGetIt()
    {
        var shared = new OpenedProbe();
        var client = new FakeChatClient();
        await using var runtime = await BuildAsync(
            client,
            builder => builder.WithMiddleware(shared),
            config =>
            {
                config = config with { Middlewares = ["ChannelOpenedAgentOnly"] };
                return config;
            });

        var channel = await runtime.Channels.GetOrOpenAsync(Slack, new ChannelOptions());
        await SendAndFinishAsync(client, channel, "hi");

        Assert.Equal(1, shared.Calls);
        Assert.True(ChannelOpenedAgentOnly.Turns > 0);
        Assert.Equal(0, ChannelOpenedAgentOnly.Opened);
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

    private static async Task SendAndFinishAsync(FakeChatClient client, AgentChannel channel, string text)
    {
        client.EnqueueTextResponse("ok");
        Assert.IsType<AgentAdmission.Started>(
            await channel.SendAsync(new ChannelInput { Sender = Ada, Text = text }).AsTask().WaitAsync(Wait));
        await Task.WhenAll(channel.Runs).WaitAsync(Wait);
    }

    private static async Task<List<ChannelOutput>> ReadUntilAsync(
        IAsyncEnumerable<ChannelOutput> outputs,
        Func<ChannelOutput, bool> last)
    {
        using var timeout = new CancellationTokenSource(Wait);
        var read = new List<ChannelOutput>();
        await foreach (var output in outputs.WithCancellation(timeout.Token))
        {
            read.Add(output);
            if (last(output))
                break;
        }
        return read;
    }

    /// <summary>Records the warnings the channels log about <c>OnChannelOpenedAsync</c>.</summary>
    private sealed class WarningLog : ILoggerFactory, ILogger
    {
        private readonly TaskCompletionSource<string> _first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<string> _warnings = [];

        /// <summary>The first warning's message.</summary>
        public Task<string> First => _first.Task;

        public IReadOnlyList<string> Warnings
        {
            get
            {
                lock (_warnings)
                    return _warnings.ToArray();
            }
        }

        public ILogger CreateLogger(string categoryName) => this;

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            if (logLevel != LogLevel.Warning || !message.Contains("OnChannelOpenedAsync", StringComparison.Ordinal))
                return;
            lock (_warnings)
                _warnings.Add(message);
            _first.TrySetResult(message);
        }
    }

    /// <summary>Records each <c>OnChannelOpenedAsync</c> and error, and runs <see cref="OnOpened"/>.</summary>
    private sealed class OpenedProbe : IAgentMiddleware
    {
        private readonly System.Threading.Channels.Channel<ChannelOpenedContext> _opened =
            System.Threading.Channels.Channel.CreateUnbounded<ChannelOpenedContext>();
        private readonly TaskCompletionSource _returned = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public Func<ChannelOpenedContext, CancellationToken, Task>? OnOpened { get; init; }

        public int Calls => Volatile.Read(ref _calls);

        /// <summary>Completes when a call to the hook returns or throws.</summary>
        public Task Returned => _returned.Task;

        public List<ErrorContext> Errors { get; } = [];

        public async Task OnChannelOpenedAsync(ChannelOpenedContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            _opened.Writer.TryWrite(context);
            try
            {
                if (OnOpened is { } onOpened)
                    await onOpened(context, cancellationToken);
            }
            finally
            {
                _returned.TrySetResult();
            }
        }

        public Task OnErrorAsync(ErrorContext context, CancellationToken cancellationToken)
        {
            lock (Errors)
                Errors.Add(context);
            return Task.CompletedTask;
        }

        /// <summary>The next call's context, once that call has returned.</summary>
        public async Task<ChannelOpenedContext> NextAsync()
        {
            var context = await _opened.Reader.ReadAsync().AsTask().WaitAsync(Wait);
            await Returned.WaitAsync(Wait);
            return context;
        }
    }
}

/// <summary>An agent's own middleware, from its definition: it runs turn hooks, never channel hooks.</summary>
[Middleware("ChannelOpenedAgentOnly")]
public sealed class ChannelOpenedAgentOnly : IAgentMiddleware
{
    private static int _turns;
    private static int _opened;

    public static int Turns => Volatile.Read(ref _turns);

    public static int Opened => Volatile.Read(ref _opened);

    public Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _turns);
        return Task.CompletedTask;
    }

    public Task OnChannelOpenedAsync(ChannelOpenedContext context, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _opened);
        return Task.CompletedTask;
    }
}
