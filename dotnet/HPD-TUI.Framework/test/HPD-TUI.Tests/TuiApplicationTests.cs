using HPD.TUI.Components;
using HPD.TUI.Core;
using HPD.TUI.Rendering;
using HPD.TUI.Terminal;
using HPD.TUI.Views;

namespace HPD.TUI.Tests;

public sealed class TuiApplicationTests
{
    [Fact]
    public void SetFocus_UpdatesFocusableState()
    {
        using var terminal = new TestTerminal();
        using var app = new TuiApplication(terminal);
        var prompt = PromptView.Create();

        app.SetFocus(prompt);

        Assert.True(prompt.IsFocused);
        Assert.Same(prompt, app.Focused);
    }

    [Fact]
    public void HandleInput_ForwardsToFocusedComponent()
    {
        using var terminal = new TestTerminal();
        using var app = new TuiApplication(terminal);
        var prompt = PromptView.Create();

        app.SetFocus(prompt);
        app.HandleInput(new KeyEvent(KeyCode.Character, new Rune('x')));

        Assert.Equal("x", prompt.Model.Value);
    }

    [Fact]
    public async Task RunAsync_PollsTerminalInputAndRenders()
    {
        using var terminal = new TestTerminal();
        using var app = new TuiApplication(terminal);
        var prompt = PromptView.Create();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        terminal.Wrote = () =>
        {
            if (prompt.Model.Value == "z")
                _ = cts.CancelAsync();
        };

        terminal.Enqueue(new KeyEvent(KeyCode.Character, new Rune('z')));
        app.SetRoot(prompt);
        app.SetFocus(prompt);
        await app.RunAsync(cancellationToken: cts.Token);

        Assert.Equal("z", prompt.Model.Value);
        Assert.True(terminal.WriteCount > 0);
        Assert.True(terminal.CursorHidden);
        Assert.True(terminal.CursorShown);
        Assert.Contains("\x1b[?1049h", terminal.Output);
        Assert.Contains("\x1b[?1049l", terminal.Output);
    }

    [Fact]
    public async Task Started_RaisedOnDispatcherAndStopEndsRunFromAnotherThread()
    {
        using var terminal = new TestTerminal();
        using var app = new TuiApplication(terminal);
        var router = new HPD.TUI.Controllers.CommandRouter(new HPD.TUI.Models.CommandModel(), ready: false);
        var onDispatcher = false;
        app.Started += () => onDispatcher = app.CheckAccess();
        app.Started += router.MarkReady;
        app.Started += () => _ = Task.Run(app.Stop);
        app.SetRoot(new Text("hello"));

        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.True(onDispatcher);
        Assert.True(router.IsReady);
        Assert.Contains("\x1b[?1049l", terminal.Output);
        app.Stop();
    }

    [Fact]
    public async Task Post_BeforeRun_RunsInOrderAfterStarted()
    {
        using var terminal = new TestTerminal();
        using var app = new TuiApplication(terminal);
        var sequence = new List<string>();
        app.Post(() => sequence.Add($"first:{app.CheckAccess()}"));
        var invoked = app.InvokeAsync(() => sequence.Add("second"));
        app.Started += () => sequence.Add("started");
        app.Started += () => app.Post(() => _ = Task.Run(app.Stop));
        app.SetRoot(new Text("hello"));

        await app.RunAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await invoked.AsTask().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(["started", "first:True", "second"], sequence);
    }

    [Fact]
    public async Task RunAsync_CtrlEscapeStopsLoop()
    {
        using var terminal = new TestTerminal();
        using var app = new TuiApplication(terminal);

        terminal.Enqueue(new KeyEvent(KeyCode.Escape, default, KeyModifiers.Ctrl));
        app.SetRoot(new Text("hello"));
        await app.RunAsync();

        Assert.True(terminal.CursorShown);
        Assert.Contains("\x1b[?1049l", terminal.Output);
    }

    [Fact]
    public async Task Dispatcher_SerializesAsyncAndNestedCallbacksOnOneLogicalLoop()
    {
        using var terminal = new TestTerminal();
        using var app = new TuiApplication(terminal);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var sequence = new List<int>();
        app.SetRoot(new Text("hello"));
        var run = app.RunAsync(cancellationToken: cts.Token);

        await app.InvokeAsync(async () =>
        {
            sequence.Add(1);
            await Task.Yield();
            await app.InvokeAsync(() => sequence.Add(2));
            sequence.Add(3);
        });
        await cts.CancelAsync();
        await run;

        Assert.Equal([1, 2, 3], sequence);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Dispatcher_WorkThatGoesOnAfterItsTurnEnded_NoLongerHasAccess(bool managed)
    {
        using var terminal = new TestTerminal();
        using var plain = managed ? null : new TuiApplication(terminal);
        using var native = managed ? new ManagedTerminalTuiApplication(terminal) : null;
        ITuiDispatcher app = managed ? native! : plain!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        plain?.SetRoot(new Text("hello"));
        native?.SetRoot(new Text("hello"));
        var run = managed ? native!.RunAsync(cancellationToken: cts.Token) : plain!.RunAsync(cancellationToken: cts.Token);
        var turnEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<(bool Before, bool After, bool Invoked)>? work = null;

        app.Post(() => work = StartAsync()); // as a key handler starts a command
        app.Post(turnEnded.SetResult);

        async Task<(bool, bool, bool)> StartAsync()
        {
            var before = app.CheckAccess();
            await turnEnded.Task;
            var after = app.CheckAccess();
            var invoked = false;
            await app.InvokeAsync(() => invoked = app.CheckAccess());
            return (before, after, invoked);
        }

        await turnEnded.Task;
        Assert.Equal((true, false, true), await work!);
        await cts.CancelAsync();
        await run;
    }

    [Fact]
    public async Task Dispatcher_CancellationReleasesInvocationWaitingBehindBlockedCallback()
    {
        using var terminal = new TestTerminal();
        using var app = new TuiApplication(terminal);
        using var runCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var invocationCancellation = new CancellationTokenSource();
        var callbackStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        app.SetRoot(new Text("hello"));
        var run = app.RunAsync(cancellationToken: runCancellation.Token);

        async ValueTask BlockEventLoopAsync()
        {
            callbackStarted.TrySetResult();
            await releaseCallback.Task.ConfigureAwait(false);
        }

        var blockingInvocation = app.InvokeAsync(BlockEventLoopAsync).AsTask();
        await callbackStarted.Task;
        var waitingInvocationSource = new TaskCompletionSource<Task>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var invokingThread = new Thread(() => waitingInvocationSource.TrySetResult(
            app.InvokeAsync(() => ValueTask.CompletedTask, invocationCancellation.Token).AsTask()));
        invokingThread.Start();
        invokingThread.Join();
        var waitingInvocation = await waitingInvocationSource.Task;

        await invocationCancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingInvocation);

        releaseCallback.TrySetResult();
        await blockingInvocation;
        await runCancellation.CancelAsync();
        await run;
    }

    [Fact]
    public async Task RunAsync_RoutesControlsAndFramesThroughOneBackpressureAwareTransport()
    {
        using var terminal = new TestTerminal();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        // The app goes on for a moment, in which a frame too many would show.
        var transport = new FrameBackpressureTransport { FrameWritten = () => cts.CancelAfter(20) };
        using var app = new TuiApplication(terminal, transport);
        app.SetRoot(new Text("latest"));

        await app.RunAsync(cancellationToken: cts.Token);

        Assert.True(transport.WaitCount >= 1);
        Assert.Equal(4, transport.Attempts.Count);
        Assert.Contains("\x1b[?1049h", transport.Attempts[0]);
        Assert.Contains("latest", transport.Attempts[2]);
        Assert.Contains("\x1b[?1049l", transport.Attempts[3]);
        Assert.Equal(string.Empty, terminal.Output);
    }

    private sealed class FrameBackpressureTransport : ITerminalOutputTransport
    {
        public List<string> Attempts { get; } = [];
        public int WaitCount { get; private set; }
        public Action? FrameWritten { get; init; }
        public ValueTask<TerminalWriteResult> TryWriteFrameAsync(TerminalFrameLease frame, CancellationToken cancellationToken = default)
        {
            Attempts.Add(frame.Payload.ToString());
            if (Attempts.Count == 3)
                FrameWritten?.Invoke();
            return ValueTask.FromResult(Attempts.Count == 2
                ? TerminalWriteResult.Backpressured
                : TerminalWriteResult.Written);
        }
        public ValueTask WaitUntilWritableAsync(CancellationToken cancellationToken = default)
        {
            WaitCount++;
            return ValueTask.CompletedTask;
        }
    }

    private sealed class TestTerminal : ITerminal, ITerminalInput
    {
        private readonly Queue<KeyEvent> _keys = new();
        private readonly StringBuilder _output = new();

        public int WriteCount { get; private set; }

        public Action? Wrote { get; set; }

        public string Output => _output.ToString();

        public bool CursorHidden { get; private set; }

        public bool CursorShown { get; private set; }

        public ITerminalInput Input => this;

        public void Enqueue(KeyEvent key) => _keys.Enqueue(key);

        public TerminalSize GetSize() => new(10, 2);

        public void Write(ReadOnlySpan<char> text)
        {
            WriteCount++;
            _output.Append(text);
            Wrote?.Invoke();
        }

        public void Flush()
        {
        }

        public ValueTask<TerminalInputEvent> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (_keys.TryDequeue(out var key))
            {
                return ValueTask.FromResult(TerminalInputEvent.FromKey(key));
            }

            return WaitAsync(cancellationToken);
        }

        public void HideCursor()
        {
            CursorHidden = true;
        }

        public void ShowCursor()
        {
            CursorShown = true;
        }

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static async ValueTask<TerminalInputEvent> WaitAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false);
            return TerminalInputEvent.Stop;
        }
    }
}
