using HPD.TUI.Components;
using HPD.TUI.Controllers;
using HPD.TUI.Core;
using HPD.TUI.Flows;
using HPD.TUI.Forms;
using HPD.TUI.Models;
using HPD.TUI.Rendering;

namespace HPD.TUI.Tests;

public sealed class DialogServiceTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    [Fact]
    public void PromptResult_NewStatusesHaveFactoriesAndFlags()
    {
        Assert.True(PromptResult<int>.Back().IsBack);
        Assert.True(PromptResult<int>.Dismissed().IsDismissed);
        Assert.False(PromptResult<int>.Back().IsCanceled);
        Assert.Equal(FlowStep.Next, PromptResult<int>.Submitted(1).ToStep());
        Assert.Equal(FlowStep.Back, PromptResult<int>.Back().ToStep());
        Assert.Equal(FlowStep.Back, PromptResult<int>.Dismissed().ToStep());
        Assert.Equal(FlowStep.Cancel, PromptResult<int>.Canceled().ToStep());
        Assert.Equal(FlowStep.Cancel, PromptResult<int>.Failed("x").ToStep());
    }

    [Fact]
    public void PromptFlowContext_BackCompletesWithBack()
    {
        PromptResult<string>? result = null;
        var flow = new KeyFlow('b', context => context.Back());
        var component = flow.CreateComponentForTesting(value => result = value);

        component.HandleInput(Char('b'));

        Assert.True(result?.IsBack);
    }

    [Theory]
    [InlineData(DialogPresentation.Overlay)]
    [InlineData(DialogPresentation.Inline)]
    public async Task ShowAsync_SubmitReturnsValueAndClosesDialog(DialogPresentation presentation)
    {
        var (dialogs, host) = Create(presentation);

        var task = dialogs.ShowAsync<string>(context => new KeyComponent("card", key =>
        {
            if (key.Character.Value != 's') return false;
            context.Submit("done");
            return true;
        }));

        Assert.True(dialogs.HasOpenDialog);
        host.HandleInput(Char('s'));

        var result = await task.WaitAsync(Timeout);
        Assert.True(result.IsSubmitted);
        Assert.Equal("done", result.Value);
        Assert.False(dialogs.HasOpenDialog);
        Assert.Equal(0, dialogs.InlineDialogs.Count);
    }

    [Theory]
    [InlineData(DialogPresentation.Overlay)]
    [InlineData(DialogPresentation.Inline)]
    public async Task ShowAsync_EscapeDismisses(DialogPresentation presentation)
    {
        var (dialogs, host) = Create(presentation);
        var task = dialogs.ShowAsync<string>(_ => new KeyComponent("card"));

        host.HandleInput(new KeyEvent(KeyCode.Escape));

        var result = await task.WaitAsync(Timeout);
        Assert.True(result.IsDismissed);
        Assert.False(dialogs.HasOpenDialog);
    }

    [Fact]
    public async Task ShowAsync_ContextBackAndCancel()
    {
        var (dialogs, host) = Create(DialogPresentation.Overlay);
        var back = dialogs.ShowAsync<string>(context => new KeyComponent("card", _ => { context.Back(); return true; }));
        host.HandleInput(Char('x'));
        Assert.True((await back.WaitAsync(Timeout)).IsBack);

        var cancel = dialogs.ShowAsync<string>(context => new KeyComponent("card", _ => { context.Cancel(); return true; }));
        host.HandleInput(Char('x'));
        Assert.True((await cancel.WaitAsync(Timeout)).IsCanceled);
        Assert.False(dialogs.HasOpenDialog);
    }

    [Theory]
    [InlineData(DialogPresentation.Overlay)]
    [InlineData(DialogPresentation.Inline)]
    public async Task ShowFlow_PromptCancelReturnsBack(DialogPresentation presentation)
    {
        var (dialogs, host) = Create(presentation);
        var task = dialogs.ShowAsync(new KeyFlow('c', context => context.Cancel()));

        host.HandleInput(Char('c'));

        var result = await task.WaitAsync(Timeout);
        Assert.True(result.IsBack);
        Assert.False(dialogs.HasOpenDialog);
    }

    [Fact]
    public async Task ShowFlow_SubmitsThroughFlow()
    {
        var (dialogs, host) = Create(DialogPresentation.Overlay);
        var task = dialogs.ConfirmAsync("Continue?");

        host.HandleInput(new KeyEvent(KeyCode.Enter));

        var result = await task.WaitAsync(Timeout);
        Assert.True(result.IsSubmitted);
        Assert.True(result.Value);
    }

    [Theory]
    [InlineData(DialogPresentation.Overlay)]
    [InlineData(DialogPresentation.Inline)]
    public async Task ShowAsync_CancellationCancelsTaskAndRemovesDialog(DialogPresentation presentation)
    {
        var (dialogs, _) = Create(presentation);
        using var cts = new CancellationTokenSource();
        var task = dialogs.ShowAsync<string>(_ => new KeyComponent("card"), cancellationToken: cts.Token);

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Timeout));
        Assert.True(task.IsCanceled);
        Assert.False(dialogs.HasOpenDialog);
        Assert.Equal(0, dialogs.InlineDialogs.Count);
    }

    [Fact]
    public async Task ShowAsync_AlreadyCanceledTokenShowsNothing()
    {
        var (dialogs, _) = Create(DialogPresentation.Overlay);
        var task = dialogs.ShowAsync<string>(_ => new KeyComponent("card"), cancellationToken: new CancellationToken(true));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        Assert.False(dialogs.HasOpenDialog);
    }

    [Fact]
    public async Task ShowAsync_DuplicateOpenKeyThrows_AndKeyIsReusableAfterClose()
    {
        var (dialogs, _) = Create(DialogPresentation.Overlay);
        var options = new DialogShowOptions { Key = "settings" };
        var first = dialogs.ShowAsync<string>(_ => new KeyComponent("card"), options);

        Assert.Throws<InvalidOperationException>(() => { _ = dialogs.ShowAsync<string>(_ => new KeyComponent("again"), options); });

        Assert.True(dialogs.Close("settings"));
        Assert.True((await first.WaitAsync(Timeout)).IsDismissed);
        Assert.False(dialogs.Close("settings"));

        var second = dialogs.ShowAsync<string>(_ => new KeyComponent("card"), options);
        Assert.True(dialogs.HasOpenDialog);
        Assert.True(dialogs.CloseTop());
        Assert.True((await second.WaitAsync(Timeout)).IsDismissed);
    }

    [Fact]
    public async Task Close_DismissesDialogsOpenedAboveIt()
    {
        var (dialogs, host) = Create(DialogPresentation.Overlay);
        var lower = dialogs.ShowAsync<string>(_ => new KeyComponent("lower"), new DialogShowOptions { Key = "lower" });
        var upper = dialogs.ShowAsync<string>(_ => new KeyComponent("upper"));
        Assert.Equal(2, host.Count);

        Assert.True(dialogs.Close("lower"));

        Assert.True((await upper.WaitAsync(Timeout)).IsDismissed);
        Assert.True((await lower.WaitAsync(Timeout)).IsDismissed);
        Assert.Equal(0, host.Count);
        Assert.False(dialogs.CloseTop());
    }

    [Fact]
    public async Task Navigation_FramePushedWhileOpenAndBackDismisses()
    {
        var navigation = new PageNavigation();
        var (dialogs, _) = Create(DialogPresentation.Overlay, navigation);

        var submitted = dialogs.ShowAsync<string>(
            context => new KeyComponent("card", _ => { context.Submit("x"); return true; }),
            new DialogShowOptions { Title = "Settings" });
        Assert.Equal(NavigationFrameKind.Dialog, navigation.ActiveFrame.Kind);
        Assert.Equal("Settings", navigation.ActiveFrame.Title);

        dialogs.CloseTop();
        Assert.True((await submitted.WaitAsync(Timeout)).IsDismissed);
        Assert.Single(navigation.Frames);

        var backed = dialogs.ShowAsync<string>(_ => new KeyComponent("card"));
        Assert.Equal(2, navigation.Frames.Count);
        Assert.True(navigation.Back());

        Assert.True((await backed.WaitAsync(Timeout)).IsDismissed);
        Assert.False(dialogs.HasOpenDialog);
        Assert.Single(navigation.Frames);
    }

    [Fact]
    public async Task Navigation_FrameRemovedWhenDialogSubmits()
    {
        var navigation = new PageNavigation();
        var (dialogs, host) = Create(DialogPresentation.Overlay, navigation);
        var task = dialogs.ShowAsync<string>(context => new KeyComponent("card", _ => { context.Submit("x"); return true; }));

        host.HandleInput(Char('x'));

        Assert.True((await task.WaitAsync(Timeout)).IsSubmitted);
        Assert.Single(navigation.Frames);
    }

    [Fact]
    public async Task InlineDialogs_RendersCardOnlyWhileOpen()
    {
        var (dialogs, host) = Create(DialogPresentation.Inline);
        Assert.DoesNotContain("Pick one", TuiCapture.RenderToString(dialogs.InlineDialogs, 40, 10));

        var task = dialogs.ShowAsync<string>(_ => new KeyComponent("Pick one"));
        var open = TuiCapture.RenderToString(dialogs.InlineDialogs, 40, 10);
        Assert.Contains("Pick one", open);
        Assert.Contains("╭", open);
        Assert.DoesNotContain("Pick one", TuiCapture.RenderToString(host, 40, 10));

        host.HandleInput(new KeyEvent(KeyCode.Escape));
        await task.WaitAsync(Timeout);

        Assert.DoesNotContain("Pick one", TuiCapture.RenderToString(dialogs.InlineDialogs, 40, 10));
    }

    [Fact]
    public void Overlay_RendersCardOverContent()
    {
        var (dialogs, host) = Create(DialogPresentation.Overlay);
        _ = dialogs.ShowAsync<string>(_ => new KeyComponent("Pick one"));

        Assert.Contains("Pick one", TuiCapture.RenderToString(host, 40, 10));
        Assert.Equal(0, dialogs.InlineDialogs.Count);
    }

    [Fact]
    public void ShowOptions_PresentationOverridesService()
    {
        var (dialogs, host) = Create(DialogPresentation.Overlay);
        _ = dialogs.ShowAsync<string>(_ => new KeyComponent("inline"), new DialogShowOptions { Presentation = DialogPresentation.Inline });

        Assert.Equal(1, dialogs.InlineDialogs.Count);
        Assert.Null(host.Layers[0].Overlay);
    }

    [Fact]
    public async Task Dispatcher_OffThreadCallsArePostedToTheDispatcher()
    {
        var dispatcher = new QueueDispatcher();
        var focus = new FocusManager();
        var host = new DialogHost(new Text("content"), focus);
        var dialogs = new DialogService(host, new DialogServiceOptions { Dispatcher = dispatcher });

        var task = dialogs.ShowAsync<string>(context => new KeyComponent("card", _ => { context.Submit("x"); return true; }));
        Assert.False(host.HasOpenDialog);

        dispatcher.RunAll();
        Assert.True(host.HasOpenDialog);

        host.HandleInput(Char('x'));
        Assert.False(task.IsCompleted);
        Assert.True(host.HasOpenDialog);

        dispatcher.RunAll();
        Assert.True((await task.WaitAsync(Timeout)).IsSubmitted);
        Assert.False(host.HasOpenDialog);
    }

    [Fact]
    public void Dispatcher_NotRunningMutatesOnCaller()
    {
        var dispatcher = new QueueDispatcher();
        var host = new DialogHost(new Text("content"), new FocusManager());
        var dialogs = new DialogService(host, new DialogServiceOptions { Dispatcher = dispatcher, IsDispatcherRunning = () => false });

        _ = dialogs.ShowAsync<string>(_ => new KeyComponent("card"));

        Assert.True(host.HasOpenDialog);
        Assert.Equal(0, dispatcher.Pending);
    }

    [Fact]
    public async Task SelectAsync_NoOptionsIsDismissedWithoutDialog()
    {
        var (dialogs, _) = Create(DialogPresentation.Overlay);

        var result = await dialogs.SelectAsync("Pick", Array.Empty<string>(), static value => value);

        Assert.True(result.IsDismissed);
        Assert.False(dialogs.HasOpenDialog);
    }

    [Fact]
    public async Task SelectAsync_SubmitsSelectedOption()
    {
        var (dialogs, host) = Create(DialogPresentation.Overlay);
        var task = dialogs.SelectAsync("Pick", ["a", "b"], static value => value, allowFilter: true);

        host.HandleInput(new KeyEvent(KeyCode.DownArrow));
        host.HandleInput(new KeyEvent(KeyCode.Enter));

        Assert.Equal("b", (await task.WaitAsync(Timeout)).Value);
    }

    [Fact]
    public async Task InputAsync_SubmitsTypedText()
    {
        var (dialogs, host) = Create(DialogPresentation.Inline);
        var task = dialogs.InputAsync("Name");

        host.HandleInput(Char('h'));
        host.HandleInput(Char('i'));
        host.HandleInput(new KeyEvent(KeyCode.Enter));

        Assert.Equal("hi", (await task.WaitAsync(Timeout)).Value);
    }

    [Fact]
    public async Task FormAsync_SubmitReturnsResult()
    {
        var (dialogs, host) = Create(DialogPresentation.Overlay);
        var name = new TextFormField("name", "Name", "hpd");
        var form = new FormDefinition<string>(new FormModel().Add(name), () => name.Value);
        var task = dialogs.FormAsync("Settings", form);

        Assert.Contains("Settings", TuiCapture.RenderToString(host, 50, 12));
        host.HandleInput(new KeyEvent(KeyCode.Enter, Modifiers: KeyModifiers.Ctrl));

        var result = await task.WaitAsync(Timeout);
        Assert.True(result.IsSubmitted);
        Assert.Equal("hpd", result.Value);
        Assert.False(dialogs.HasOpenDialog);
    }

    [Fact]
    public async Task FormAsync_EscapeReturnsBack()
    {
        var (dialogs, host) = Create(DialogPresentation.Overlay);
        var name = new TextFormField("name", "Name", "hpd");
        var task = dialogs.FormAsync("Settings", new FormDefinition<string>(new FormModel().Add(name), () => name.Value));

        host.HandleInput(new KeyEvent(KeyCode.Escape));

        Assert.True((await task.WaitAsync(Timeout)).IsBack);
        Assert.False(dialogs.HasOpenDialog);
    }

    [Fact]
    public async Task RunSteps_ForwardSubmitsState()
    {
        var (dialogs, host) = Create(DialogPresentation.Overlay);
        var task = dialogs.RunStepsAsync(new SetupState(), steps => steps
            .Step(async (d, state, ct) =>
            {
                var provider = await d.SelectAsync("Provider", ["openai", "local"], static p => p, cancellationToken: ct);
                if (!provider.IsSubmitted) return provider.ToStep();
                state.Provider = provider.Value;
                return FlowStep.Next;
            })
            .Step(async (d, state, ct) =>
            {
                var name = await d.InputAsync("Model", cancellationToken: ct);
                if (!name.IsSubmitted) return name.ToStep();
                state.Model = name.Value;
                return FlowStep.Next;
            }));

        await WaitForDialogAsync(host);
        host.HandleInput(new KeyEvent(KeyCode.Enter));
        await WaitForDialogAsync(host);
        host.HandleInput(Char('m'));
        host.HandleInput(new KeyEvent(KeyCode.Enter));

        var result = await task.WaitAsync(Timeout);
        Assert.True(result.IsSubmitted);
        Assert.Equal("openai", result.Value!.Provider);
        Assert.Equal("m", result.Value.Model);
    }

    [Fact]
    public async Task RunSteps_FormBackReturnsToPreviousStepWithStateKept()
    {
        var (dialogs, host) = Create(DialogPresentation.Overlay);
        var visits = new List<string>();
        var task = dialogs.RunStepsAsync(new SetupState(), steps => steps
            .Step(async (d, state, ct) =>
            {
                visits.Add("provider:" + (state.Provider ?? "-"));
                var provider = await d.SelectAsync("Provider", ["openai", "local"], static p => p, cancellationToken: ct);
                if (!provider.IsSubmitted) return provider.ToStep();
                state.Provider = provider.Value;
                return FlowStep.Next;
            })
            .Step(async (d, state, ct) =>
            {
                visits.Add("form:" + state.Provider);
                var name = new TextFormField("model", "Model", "small");
                var form = await d.FormAsync("Settings", new FormDefinition<string>(new FormModel().Add(name), () => name.Value), ct);
                if (!form.IsSubmitted) return form.ToStep();
                state.Model = form.Value;
                return FlowStep.Next;
            }));

        await WaitForDialogAsync(host);
        host.HandleInput(new KeyEvent(KeyCode.DownArrow));
        host.HandleInput(new KeyEvent(KeyCode.Enter));
        await WaitForDialogAsync(host);
        host.HandleInput(new KeyEvent(KeyCode.Escape));
        await WaitForDialogAsync(host);
        host.HandleInput(new KeyEvent(KeyCode.Enter));
        await WaitForDialogAsync(host);
        host.HandleInput(new KeyEvent(KeyCode.Enter, Modifiers: KeyModifiers.Ctrl));

        var result = await task.WaitAsync(Timeout);
        Assert.Equal(["provider:-", "form:local", "provider:local", "form:openai"], visits);
        Assert.Equal("openai", result.Value!.Provider);
        Assert.Equal("small", result.Value.Model);
    }

    [Fact]
    public async Task RunSteps_BackOnFirstStepReturnsBack()
    {
        var (dialogs, host) = Create(DialogPresentation.Overlay);
        var task = dialogs.RunStepsAsync(new SetupState(), steps => steps
            .Step(async (d, _, ct) => (await d.ConfirmAsync("Go?", cancellationToken: ct)).ToStep()));

        await WaitForDialogAsync(host);
        host.HandleInput(new KeyEvent(KeyCode.Escape));

        Assert.True((await task.WaitAsync(Timeout)).IsBack);
    }

    [Fact]
    public async Task RunSteps_CancelFinishAndSkip()
    {
        var (dialogs, _) = Create(DialogPresentation.Overlay);

        var canceled = await dialogs.RunStepsAsync(0, steps => steps
            .Step((_, _, _) => ValueTask.FromResult(FlowStep.Next))
            .Step((_, _, _) => ValueTask.FromResult(FlowStep.Cancel)));
        Assert.True(canceled.IsCanceled);

        var ran = new List<int>();
        var finished = await dialogs.RunStepsAsync(new SetupState(), steps => steps
            .Step((_, _, _) => { ran.Add(1); return ValueTask.FromResult(FlowStep.Finish); })
            .Step((_, _, _) => { ran.Add(2); return ValueTask.FromResult(FlowStep.Next); }));
        Assert.True(finished.IsSubmitted);
        Assert.Equal([1], ran);

        ran.Clear();
        var backs = 0;
        var skipped = await dialogs.RunStepsAsync(new SetupState(), steps => steps
            .Step((_, _, _) => { ran.Add(1); return ValueTask.FromResult(FlowStep.Next); })
            .Step((_, _, _) => { ran.Add(2); return ValueTask.FromResult(FlowStep.Next); }, skip: static _ => true)
            .Step((_, _, _) =>
            {
                ran.Add(3);
                return ValueTask.FromResult(backs++ == 0 ? FlowStep.Back : FlowStep.Next);
            }));
        Assert.True(skipped.IsSubmitted);
        Assert.Equal([1, 3, 1, 3], ran);

        Assert.True((await dialogs.RunStepsAsync("empty", static _ => { })).IsSubmitted);
    }

    [Fact]
    public async Task RunSteps_CancellationTokenCancels()
    {
        var (dialogs, host) = Create(DialogPresentation.Overlay);
        using var cts = new CancellationTokenSource();
        var task = dialogs.RunStepsAsync(new SetupState(), steps => steps
            .Step(async (d, _, ct) => (await d.ConfirmAsync("Go?", cancellationToken: ct)).ToStep()), cts.Token);

        await WaitForDialogAsync(host);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(Timeout));
        Assert.False(host.HasOpenDialog);
    }

    private static (DialogService Dialogs, DialogHost Host) Create(
        DialogPresentation presentation,
        PageNavigation? navigation = null)
    {
        var host = new DialogHost(new Text("content"), new FocusManager());
        var dialogs = new DialogService(host, new DialogServiceOptions
        {
            Presentation = presentation,
            Navigation = navigation
        });
        return (dialogs, host);
    }

    private static async Task WaitForDialogAsync(DialogHost host)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!host.HasOpenDialog)
        {
            if (DateTime.UtcNow > deadline)
                throw new TimeoutException("No dialog opened.");
            await Task.Delay(5);
        }
    }

    private static KeyEvent Char(char value) => new(KeyCode.Character, new Rune(value));

    private sealed class SetupState
    {
        public string? Provider { get; set; }

        public string? Model { get; set; }
    }

    private sealed class KeyComponent(string text, Func<TuiInputEvent, bool>? onKey = null) : Component
    {
        private readonly Text _text = new(text);

        public override Measurement Measure(in RenderContext context, HPD.TUI.Layout.LayoutConstraints constraints)
            => _text.Measure(in context, constraints);

        public override void Render(in RenderContext context, ref DisplayListBuilder output)
            => output.Render(_text, in context, output.MaxWidth);

        public override bool HandleInput(in TuiInputEvent key) => onKey?.Invoke(key) ?? false;
    }

    private sealed class KeyFlow(char key, Action<PromptFlowContext<string>> onKey) : PromptFlow<string>
    {
        protected override IComponent CreateComponent(PromptFlowContext<string> context)
            => new KeyComponent("flow", input =>
            {
                if (input.Character.Value != key) return false;
                onKey(context);
                return true;
            });
    }

    private sealed class QueueDispatcher : ITuiDispatcher
    {
        private readonly Queue<Action> _queue = new();
        private bool _running;

        public int Pending => _queue.Count;

        public bool CheckAccess() => _running;

        public void Post(Action callback) => _queue.Enqueue(callback);

        public ValueTask InvokeAsync(Action callback, CancellationToken cancellationToken = default)
        {
            Post(callback);
            return ValueTask.CompletedTask;
        }

        public ValueTask InvokeAsync(Func<ValueTask> callback, CancellationToken cancellationToken = default)
        {
            Post(() => callback());
            return ValueTask.CompletedTask;
        }

        public void RunAll()
        {
            _running = true;
            while (_queue.TryDequeue(out var action))
                action();
            _running = false;
        }
    }
}
