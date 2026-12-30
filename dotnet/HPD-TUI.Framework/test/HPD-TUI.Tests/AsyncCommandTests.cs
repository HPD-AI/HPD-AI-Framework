using HPD.TUI.Components;
using HPD.TUI.Controllers;
using HPD.TUI.Core;
using HPD.TUI.Flows;
using HPD.TUI.Models;
using HPD.TUI.Rendering;
using HPD.TUI.Terminal;
using HPD.TUI.Views;

namespace HPD.TUI.Tests;

public sealed class AsyncCommandTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task ExecuteAsync_AwaitsAsyncCommandWithArguments()
    {
        var gate = new TaskCompletionSource();
        string? arguments = null;
        var model = new CommandModel().Register(new CommandDescriptor("open", async (context, ct) =>
        {
            arguments = context.Arguments.ToString();
            await gate.Task.WaitAsync(ct);
        }));
        var router = new CommandRouter(model);

        var task = router.ExecuteAsync("/open file.txt");
        Assert.False(task.IsCompleted);
        Assert.Equal("file.txt", arguments);

        gate.SetResult();
        Assert.True(await task.WaitAsync(Timeout));
    }

    [Fact]
    public async Task ExecuteAsync_RunsSyncCommands_AndReturnsFalseWhenNotFound()
    {
        var ran = false;
        var router = new CommandRouter(new CommandModel().Register(new CommandDescriptor("help", _ => ran = true)));

        Assert.True(await router.ExecuteAsync("help"));
        Assert.True(ran);
        Assert.False(await router.ExecuteAsync("/missing"));
        Assert.False(await router.ExecuteAsync("  "));
    }

    [Fact]
    public async Task ExecuteAsync_PropagatesFailures()
    {
        var router = new CommandRouter(new CommandModel().Register(new CommandDescriptor("boom", async (_, _) =>
        {
            await Task.Yield();
            throw new InvalidOperationException("boom");
        })));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => router.ExecuteAsync("/boom"));
        Assert.Equal("boom", error.Message);
    }

    [Fact]
    public async Task Descriptor_SyncCommandRunsThroughExecuteAsync_AndAsyncThroughExecute()
    {
        var syncRan = false;
        var sync = new CommandDescriptor("sync", _ => syncRan = true);
        await sync.ExecuteAsync(new CommandContext(sync, ReadOnlyMemory<char>.Empty));
        Assert.True(syncRan);

        var asyncRan = false;
        var async = new CommandDescriptor("async", (_, _) => { asyncRan = true; return ValueTask.CompletedTask; });
        async.Execute(new CommandContext(async, ReadOnlyMemory<char>.Empty));
        Assert.True(asyncRan);
    }

    [Fact]
    public async Task TryExecute_ReportsAsyncFailureThroughFailedEvent()
    {
        var router = new CommandRouter(new CommandModel().Register(new CommandDescriptor("boom", async (_, _) =>
        {
            await Task.Yield();
            throw new InvalidOperationException("late");
        })));
        var failed = new TaskCompletionSource<(CommandDescriptor, Exception)>();
        router.Failed += (command, exception) => failed.TrySetResult((command, exception));

        Assert.True(router.TryExecute("/boom"));

        var (command, error) = await failed.Task.WaitAsync(Timeout);
        Assert.Equal("boom", command.Name);
        Assert.Equal("late", error.Message);
    }

    [Fact]
    public void TryExecute_ReportsSynchronousAsyncFailureThroughFailedEvent()
    {
        var router = new CommandRouter(new CommandModel().Register(new CommandDescriptor("boom",
            (_, _) => throw new InvalidOperationException("early"))));
        Exception? reported = null;
        router.Failed += (_, exception) => reported = exception;

        Assert.True(router.TryExecute("boom"));
        Assert.Equal("early", reported?.Message);
    }

    [Fact]
    public void TryHandleKey_RunsAsyncCommand()
    {
        var ran = false;
        var model = new CommandModel()
            .Register(new CommandDescriptor("save", (_, _) => { ran = true; return ValueTask.CompletedTask; }))
            .Bind(new KeyGesture(KeyCode.Character, KeyModifiers.Ctrl), "save");

        Assert.True(new CommandRouter(model).TryHandleKey(new KeyEvent(KeyCode.Character, Modifiers: KeyModifiers.Ctrl)));
        Assert.True(ran);
    }

    [Fact]
    public async Task HeldRouter_QueuesUntilMarkReady_InOrder()
    {
        var ran = new List<string>();
        var model = new CommandModel()
            .Register(new CommandDescriptor("a", _ => ran.Add("a")))
            .Register(new CommandDescriptor("b", (context, _) => { ran.Add("b " + context.Arguments); return ValueTask.CompletedTask; }));
        var router = new CommandRouter(model, ready: false);
        Assert.False(router.IsReady);

        var first = router.ExecuteAsync("/a");
        var second = router.ExecuteAsync("/b two");
        var missing = router.ExecuteAsync("/missing");
        await Task.Delay(20);
        Assert.Empty(ran);
        Assert.False(first.IsCompleted);

        router.MarkReady();

        Assert.True(router.IsReady);
        Assert.True(await first.WaitAsync(Timeout));
        Assert.True(await second.WaitAsync(Timeout));
        Assert.False(await missing.WaitAsync(Timeout));
        Assert.Equal(["a", "b two"], ran);

        Assert.True(await router.ExecuteAsync("/a"));
        Assert.Equal(3, ran.Count);
    }

    [Fact]
    public async Task HeldRouter_CancellationWhileQueuedCancelsAndSkipsCommand()
    {
        var ran = false;
        var router = new CommandRouter(new CommandModel().Register(new CommandDescriptor("a", _ => ran = true)), ready: false);
        using var cts = new CancellationTokenSource();

        var task = router.ExecuteAsync("/a", cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Timeout));
        router.MarkReady();
        await Task.Delay(20);
        Assert.False(ran);
    }

    [Fact]
    public async Task HeldRouter_FailurePropagatesToQueuedTask()
    {
        var router = new CommandRouter(new CommandModel().Register(new CommandDescriptor("boom",
            (_, _) => ValueTask.FromException(new InvalidOperationException("queued")))), ready: false);

        var task = router.ExecuteAsync("/boom");
        router.MarkReady();

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => task.WaitAsync(Timeout));
        Assert.Equal("queued", error.Message);
    }

    [Fact]
    public async Task HeldRouter_RunsQueuedCommandsOneAfterAnother()
    {
        var firstGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new List<string>();
        var model = new CommandModel()
            .Register(new CommandDescriptor("slow", async (_, _) => { ran.Add("slow start"); await firstGate.Task; ran.Add("slow end"); }))
            .Register(new CommandDescriptor("fast", _ => ran.Add("fast")));
        var router = new CommandRouter(model, ready: false);

        var slow = router.ExecuteAsync("/slow");
        var fast = router.ExecuteAsync("/fast");
        router.MarkReady();
        await Task.Delay(20);

        Assert.Equal(["slow start"], ran);
        Assert.False(fast.IsCompleted);

        firstGate.SetResult();
        Assert.True(await slow.WaitAsync(Timeout));
        Assert.True(await fast.WaitAsync(Timeout));
        Assert.Equal(["slow start", "slow end", "fast"], ran);
    }

    [Fact]
    public async Task HeldRouter_FailureDoesNotStopLaterQueuedCommands()
    {
        var ran = false;
        var model = new CommandModel()
            .Register(new CommandDescriptor("boom", (_, _) => ValueTask.FromException(new InvalidOperationException("boom"))))
            .Register(new CommandDescriptor("after", _ => ran = true));
        var router = new CommandRouter(model, ready: false);

        var boom = router.ExecuteAsync("/boom");
        var after = router.ExecuteAsync("/after");
        router.MarkReady();

        await Assert.ThrowsAsync<InvalidOperationException>(() => boom.WaitAsync(Timeout));
        Assert.True(await after.WaitAsync(Timeout));
        Assert.True(ran);
    }

    [Fact]
    public async Task CommandsSentWhileTheQueueDrains_WaitBehindIt()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ran = new List<string>();
        var model = new CommandModel()
            .Register(new CommandDescriptor("queued", async (_, _) => { await gate.Task; ran.Add("queued"); }))
            .Register(new CommandDescriptor("later", _ => ran.Add("later")));
        var router = new CommandRouter(model, ready: false);

        var queued = router.ExecuteAsync("/queued");
        router.MarkReady();
        var later = router.ExecuteAsync("/later");
        await Task.Delay(20);

        Assert.Empty(ran);
        gate.SetResult();
        Assert.True(await queued.WaitAsync(Timeout));
        Assert.True(await later.WaitAsync(Timeout));
        Assert.Equal(["queued", "later"], ran);

        Assert.True(await router.ExecuteAsync("/later"));
        Assert.Equal(3, ran.Count);
    }

    [Fact]
    public async Task HeldRouter_WithADispatcher_StartsEveryQueuedCommandOnTheEventLoop()
    {
        await using var scene = new RunningApp();
        var model = new CommandModel()
            .Register(new CommandDescriptor("slow", async (_, _) => await Task.Delay(50)))
            .Register(new CommandDescriptor("sync", _ => scene.Prompt.Placeholder = "changed"));
        var router = new CommandRouter(model, ready: false) { Dispatcher = scene.App };
        scene.App.Started += router.MarkReady;

        var slow = router.ExecuteAsync("/slow");
        var sync = router.ExecuteAsync("/sync");
        scene.Start();

        Assert.True(await slow.WaitAsync(Timeout));
        Assert.True(await sync.WaitAsync(Timeout));
        Assert.Equal("changed", scene.Prompt.Placeholder);
    }

    [Fact]
    public async Task HeldRouter_WithADispatcher_AQueuedCommandCanAwaitADialog()
    {
        await using var scene = new RunningApp();
        var ran = new List<string>();
        var model = new CommandModel()
            .Register(new CommandDescriptor("slow", async (_, _) => await Task.Delay(20)))
            .Register(new CommandDescriptor("ask", async (_, ct) =>
            {
                var answer = await scene.Dialogs.ConfirmAsync("Sure?", cancellationToken: ct);
                ran.Add($"ask {answer.IsSubmitted}");
            }))
            .Register(new CommandDescriptor("after", _ => ran.Add("after")));
        var router = new CommandRouter(model, ready: false) { Dispatcher = scene.App };
        scene.App.Started += router.MarkReady;

        var slow = router.ExecuteAsync("/slow");
        var ask = router.ExecuteAsync("/ask");
        var after = router.ExecuteAsync("/after");
        scene.Start();
        Assert.True(await slow.WaitAsync(Timeout));

        // The loop goes on while the command waits for the answer.
        var open = false;
        for (var end = DateTime.UtcNow + Timeout; !open && DateTime.UtcNow < end; await Task.Delay(5))
            await scene.App.InvokeAsync(() => { open = scene.Host.HasOpenDialog; }).AsTask().WaitAsync(Timeout);
        Assert.True(open);
        Assert.False(after.IsCompleted);
        await scene.App.InvokeAsync(() => { scene.App.HandleInput(new KeyEvent(KeyCode.Enter)); }).AsTask().WaitAsync(Timeout);

        Assert.True(await ask.WaitAsync(Timeout));
        Assert.True(await after.WaitAsync(Timeout));
        Assert.Equal(["ask True", "after"], ran);
    }

    [Fact]
    public async Task Failed_WithADispatcher_IsRaisedOnTheEventLoop()
    {
        await using var scene = new RunningApp();
        var router = new CommandRouter(new CommandModel().Register(new CommandDescriptor("boom", async (_, _) =>
        {
            await Task.Delay(20);
            throw new InvalidOperationException("late");
        }))) { Dispatcher = scene.App };
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        router.Failed += (_, exception) =>
        {
            scene.Prompt.Placeholder = exception.Message;
            shown.SetResult();
        };
        scene.Start();

        await scene.App.InvokeAsync(() => { router.TryExecute("/boom"); }).AsTask().WaitAsync(Timeout);

        await shown.Task.WaitAsync(Timeout);
        Assert.Equal("late", scene.Prompt.Placeholder);
    }

    [Fact]
    public async Task HeldRouter_WithADispatcherThatDoesNotRun_CanCancelACommand_AndFailsTheOthersWhenItIsGone()
    {
        var scene = new RunningApp();
        var ran = false;
        var model = new CommandModel().Register(new CommandDescriptor("a", _ => ran = true));
        var router = new CommandRouter(model, ready: false) { Dispatcher = scene.App };
        using var cts = new CancellationTokenSource();
        var cancelled = router.ExecuteAsync("/a", cts.Token);
        router.MarkReady();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(Timeout));

        var gone = new CommandRouter(model, ready: false) { Dispatcher = scene.App };
        var first = gone.ExecuteAsync("/a");
        var second = gone.ExecuteAsync("/a");
        await scene.DisposeAsync();
        gone.MarkReady();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => first.WaitAsync(Timeout));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => second.WaitAsync(Timeout));
        Assert.False(ran);
    }

    private sealed class RunningApp : IAsyncDisposable
    {
        private readonly IdleTerminal _terminal = new();
        private readonly CancellationTokenSource _stop = new();
        private Task? _run;

        public RunningApp()
        {
            App = new TuiApplication(_terminal);
            Prompt = new PromptModel();
            Host = new DialogHost(new PromptView(Prompt, new PromptController(Prompt)), App.Focus);
            Dialogs = new DialogService(Host, new DialogServiceOptions { Dispatcher = App });
            App.SetRoot(Host);
        }

        public TuiApplication App { get; }

        public PromptModel Prompt { get; }

        public DialogHost Host { get; }

        public DialogService Dialogs { get; }

        public void Start() => _run = App.RunAsync(cancellationToken: _stop.Token);

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            if (_run is not null)
                await _run.WaitAsync(Timeout);
            App.Dispose();
            _stop.Dispose();
        }
    }

    // A terminal nobody types in.
    private sealed class IdleTerminal : ITerminal, ITerminalInput
    {
        public ITerminalInput Input => this;

        public TerminalSize GetSize() => new(40, 10);

        public void Write(ReadOnlySpan<char> text) { }

        public void Flush() { }

        public void HideCursor() { }

        public void ShowCursor() { }

        public async ValueTask<TerminalInputEvent> ReadAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            return default;
        }

        public void Dispose() { }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public void CommandModel_OrderedCommandsSortsByOrderThenRegistration()
    {
        var model = new CommandModel()
            .Register(Command("c", 10))
            .Register(Command("a"))
            .Register(Command("d", 10))
            .Register(Command("b", -1));

        Assert.Equal(["c", "a", "d", "b"], model.Commands.Select(static command => command.Name));
        Assert.Equal(["b", "a", "c", "d"], model.OrderedCommands.Select(static command => command.Name));
    }

    [Fact]
    public void Router_CompletePresentsByOrder()
    {
        var model = new CommandModel().Register(Command("help2", 5)).Register(Command("help1"));
        var destination = new CommandDescriptor[4];

        var count = new CommandRouter(model).Complete("/he", destination);

        Assert.Equal(["help1", "help2"], destination[..count].Select(static command => command.Name));
    }

    [Fact]
    public void Palette_ListsCommandsByOrder_IncludingLaterRegistrations()
    {
        var model = new CommandModel().Register(Command("zeta", 5)).Register(Command("alpha"));
        var palette = new CommandPaletteView(model, new CommandRouter(model));
        var surface = new ComponentSurface(() => { });
        surface.ReplaceRoot(palette);

        model.Register(Command("first", -5));

        var lines = TuiCapture.RenderToLines(palette, 40, 10);
        var first = Array.FindIndex(lines, static line => line.Contains("/first"));
        var alpha = Array.FindIndex(lines, static line => line.Contains("/alpha"));
        var zeta = Array.FindIndex(lines, static line => line.Contains("/zeta"));
        Assert.True(first >= 0 && first < alpha && alpha < zeta, string.Join('\n', lines));
    }

    [Fact]
    public void ModelAutocomplete_CompletesNamesByOrder_SkippingHiddenAndMatchingAliases()
    {
        var model = new CommandModel()
            .Register(new CommandDescriptor("session-list", _ => { }) { SlashName = "sessions", Order = 5, Description = "List", ArgumentHint = "[filter]" })
            .Register(new CommandDescriptor("search", _ => { }) { Aliases = ["s"] })
            .Register(new CommandDescriptor("secret", _ => { }) { Hidden = true });
        var autocomplete = new AutocompleteController().Register(new SlashCommandAutocompleteProvider(model));
        var prompt = new PromptModel();
        prompt.SetText("/se");

        Assert.True(autocomplete.Refresh(prompt));

        Assert.Equal(2, autocomplete.SuggestionCount);
        Assert.Equal("/search", autocomplete.GetSuggestion(0).InsertText);
        Assert.Equal("/sessions", autocomplete.GetSuggestion(1).InsertText);
        Assert.Equal("[filter] - List", autocomplete.GetSuggestion(1).Description);

        prompt.SetText("/s");
        autocomplete.Refresh(prompt);
        Assert.Equal(2, autocomplete.SuggestionCount);
    }

    [Fact]
    public void ModelAutocomplete_SeesCommandsRegisteredLater_AndCompletesArguments()
    {
        var model = new CommandModel();
        var autocomplete = new AutocompleteController().Register(new SlashCommandAutocompleteProvider(model));
        model.Register(new CommandDescriptor("model", _ => { })
        {
            Aliases = ["m"],
            CompleteArgumentsAsync = static (context, _) =>
            {
                Assert.Equal("model", context.Command.Name);
                context.Suggestions.Add(new AutocompleteSuggestion(
                    "deepseek-chat",
                    "deepseek-chat",
                    ReplacementStart: context.ArgumentStart,
                    ReplacementLength: context.ArgumentLength));
                return ValueTask.CompletedTask;
            }
        });
        var prompt = new PromptModel();

        prompt.SetText("/mo");
        Assert.True(autocomplete.Refresh(prompt));
        Assert.Equal("/model", autocomplete.GetSuggestion(0).InsertText);

        prompt.SetText("/m dee");
        Assert.True(autocomplete.Refresh(prompt));
        Assert.True(autocomplete.Accept(prompt));
        Assert.Equal("/m deepseek-chat", prompt.Value);
    }

    private static CommandDescriptor Command(string name, int order = 0) => new(name, static _ => { }) { Order = order };
}
