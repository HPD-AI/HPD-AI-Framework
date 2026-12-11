using HPD.TUI.Components;
using HPD.TUI.Controllers;
using HPD.TUI.Core;
using HPD.TUI.Forms;
using HPD.TUI.Layout;
using HPD.TUI.Models;

namespace HPD.TUI.Flows;

/// <summary>
/// Shows dialogs on a <see cref="DialogHost"/> and returns their results as tasks. A dialog ends as
/// <see cref="PromptResultStatus.Submitted"/>, <see cref="PromptResultStatus.Back"/> (the prompt's cancel key),
/// <see cref="PromptResultStatus.Canceled"/> (abandoned), or <see cref="PromptResultStatus.Dismissed"/> (closed from
/// outside: Escape handled by the host, <see cref="Close"/>, <see cref="CloseTop"/> or navigation). When the
/// cancellation token fires, the dialog closes and its task is canceled.
/// </summary>
public sealed class DialogService
{
    private readonly DialogHost _host;
    private readonly DialogServiceOptions _options;
    private readonly Action _requestRender;
    private readonly Dictionary<string, OpenDialog> _keys = new(StringComparer.Ordinal);
    private readonly object _gate = new();

    /// <summary>Creates a service that shows dialogs on <paramref name="host"/>.</summary>
    public DialogService(DialogHost host, DialogServiceOptions? options = null)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _options = options ?? new DialogServiceOptions();
        ArgumentOutOfRangeException.ThrowIfNegative(_options.Width, nameof(options));
        _requestRender = _options.RequestRender ?? (static () => { });
    }

    /// <summary>Whether the host has any dialog open.</summary>
    public bool HasOpenDialog => _host.HasOpenDialog;

    /// <summary>The component showing this service's inline dialogs; the app places it in its layout.</summary>
    public InlineDialogs InlineDialogs { get; } = new();

    /// <summary>Shows the component built by <paramref name="factory"/> until it completes through its context.</summary>
    public Task<PromptResult<T>> ShowAsync<T>(
        Func<DialogContext<T>, IComponent> factory,
        DialogShowOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        options ??= new DialogShowOptions();
        return OpenAsync<T>(
            options,
            options.Title ?? options.Key ?? "Dialog",
            null,
            complete =>
            {
                var component = factory(new DialogContext<T>(options.Key, complete));
                return new DialogContent(component, component, FocusHandlesEscape: false);
            },
            cancellationToken);
    }

    /// <summary>Shows a prompt flow as a dialog; the flow's cancel becomes <see cref="PromptResultStatus.Back"/>.</summary>
    public Task<PromptResult<T>> ShowAsync<T>(
        PromptFlow<T> flow,
        DialogShowOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(flow);
        options ??= new DialogShowOptions();
        return ShowFlowAsync(flow, options, options.Title ?? options.Key ?? "Dialog", cancellationToken);
    }

    /// <summary>Asks a yes or no question.</summary>
    public Task<PromptResult<bool>> ConfirmAsync(
        string title,
        bool? defaultValue = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var flow = PromptFlow.Confirm(title);
        if (defaultValue is { } value)
            flow.Default(value);

        return ShowFlowAsync(flow, null, title, cancellationToken);
    }

    /// <summary>Asks for one of <paramref name="options"/>; with none, returns dismissed without showing anything.</summary>
    public Task<PromptResult<T>> SelectAsync<T>(
        string title,
        IReadOnlyList<T> options,
        Func<T, string> titleSelector,
        bool allowFilter = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(titleSelector);
        if (options.Count == 0)
            return Task.FromResult(PromptResult<T>.Dismissed());

        var model = new SelectionModel<T> { AllowFilter = allowFilter };
        foreach (var option in options)
            model.Add(option, titleSelector(option));

        return ShowFlowAsync(PromptFlow.Select(title, model), null, title, cancellationToken);
    }

    /// <summary>Asks for a line of text.</summary>
    public Task<PromptResult<string>> InputAsync(
        string title,
        string? defaultValue = null,
        bool allowEmpty = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        var flow = PromptFlow.Text(title).AllowEmpty(allowEmpty);
        if (!string.IsNullOrEmpty(defaultValue))
            flow.Default(defaultValue);

        return ShowFlowAsync(flow, null, title, cancellationToken);
    }

    /// <summary>Asks for a secret, shown masked.</summary>
    public Task<PromptResult<string>> SecretInputAsync(
        string title,
        bool allowEmpty = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        return ShowFlowAsync(PromptFlow.Secret(title).AllowEmpty(allowEmpty), null, title, cancellationToken);
    }

    /// <summary>
    /// Shows a form. Submitting returns the form's result and Escape returns <see cref="PromptResultStatus.Back"/>,
    /// each after pending live updates are saved; a failed save keeps the form open.
    /// </summary>
    public Task<PromptResult<T>> FormAsync<T>(
        string title,
        FormDefinition<T> form,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(form);
        return OpenAsync<T>(
            null,
            title,
            title,
            complete =>
            {
                var controller = new FormController(form.Model);
                var updates = new FormUpdateSession<T>(form, controller, _requestRender, cancellationToken);
                var finishing = 0;

                void Finish(PromptResult<T> result)
                {
                    if (Interlocked.Exchange(ref finishing, 1) == 0)
                        _ = FinishAsync(result);
                }

                async Task FinishAsync(PromptResult<T> result)
                {
                    bool saved;
                    try
                    {
                        saved = await updates.FlushAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                        saved = false;
                    }

                    if (!saved)
                    {
                        Interlocked.Exchange(ref finishing, 0);
                        _requestRender();
                        return;
                    }

                    complete(result);
                }

                controller.Submitted = _ => Finish(PromptResult<T>.Submitted(form.BuildResult()));
                controller.Canceled = () => Finish(PromptResult<T>.Back());
                var view = new FormView(form.Model, controller, updateMode: form.UpdateMode);
                return new DialogContent(view, view, FocusHandlesEscape: true, Closed: updates.Dispose);
            },
            cancellationToken);
    }

    /// <summary>
    /// Runs the steps added by <paramref name="configure"/> in order over <paramref name="state"/>. A step returning
    /// <see cref="FlowStep.Back"/> reruns the previous step with the state as it is; Back on the first step returns
    /// <see cref="PromptResultStatus.Back"/>. <see cref="FlowStep.Cancel"/> returns canceled. Moving past the last step,
    /// or <see cref="FlowStep.Finish"/>, returns the state as submitted.
    /// </summary>
    public async Task<PromptResult<TState>> RunStepsAsync<TState>(
        TState state,
        Action<DialogSteps<TState>> configure,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var steps = new DialogSteps<TState>();
        configure(steps);

        var index = 0;
        var direction = 1;
        while (true)
        {
            if (index < 0)
                return PromptResult<TState>.Back();
            if (index >= steps.Count)
                return PromptResult<TState>.Submitted(state);

            var step = steps[index];
            if (step.Skip?.Invoke(state) == true)
            {
                index += direction;
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            switch (await step.Run(this, state, cancellationToken).ConfigureAwait(false))
            {
                case FlowStep.Next:
                    direction = 1;
                    index++;
                    break;
                case FlowStep.Back:
                    direction = -1;
                    index--;
                    break;
                case FlowStep.Finish:
                    return PromptResult<TState>.Submitted(state);
                default:
                    return PromptResult<TState>.Canceled();
            }
        }
    }

    /// <summary>Dismisses the dialog opened with <paramref name="key"/>, and any opened above it; false when none is open.</summary>
    public bool Close(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        OpenDialog? dialog;
        lock (_gate)
        {
            if (!_keys.TryGetValue(key, out dialog))
                return false;
        }

        Mutate(() => CloseLayers(dialog));
        return true;
    }

    /// <summary>Dismisses the top dialog on the host; false when none is open.</summary>
    public bool CloseTop()
    {
        if (!_host.HasOpenDialog)
            return false;

        Mutate(() =>
        {
            _host.Pop();
            _requestRender();
        });
        return true;
    }

    private Task<PromptResult<T>> ShowFlowAsync<T>(
        PromptFlow<T> flow,
        DialogShowOptions? options,
        string title,
        CancellationToken cancellationToken)
        => OpenAsync<T>(
            options,
            title,
            null,
            complete =>
            {
                var (component, focus) = flow.CreateDialogContent(result => complete(
                    result.Status == PromptResultStatus.Canceled ? PromptResult<T>.Back() : result));
                return new DialogContent(component, focus, FocusHandlesEscape: false);
            },
            cancellationToken);

    private Task<PromptResult<T>> OpenAsync<T>(
        DialogShowOptions? options,
        string title,
        string? header,
        Func<Action<PromptResult<T>>, DialogContent> contentFactory,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return Task.FromCanceled<PromptResult<T>>(cancellationToken);

        var key = options?.Key;
        var presentation = options?.Presentation ?? _options.Presentation;
        var completion = new TaskCompletionSource<PromptResult<T>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dialog = new OpenDialog(key);
        lock (_gate)
        {
            if (key is not null && !_keys.TryAdd(key, dialog))
                throw new InvalidOperationException($"A dialog is already open for '{key}'.");
        }

        void Finish(Action<TaskCompletionSource<PromptResult<T>>> setResult)
        {
            if (Interlocked.Exchange(ref dialog.Completed, 1) != 0)
                return;

            Mutate(() =>
            {
                CloseLayers(dialog);
                setResult(completion);
            });
        }

        DialogContent content;
        try
        {
            content = contentFactory(result => Finish(c => c.TrySetResult(result)));
        }
        catch
        {
            Release(dialog);
            throw;
        }

        dialog.Closed = content.Closed;
        var registration = cancellationToken.Register(() => Finish(c => c.TrySetCanceled(cancellationToken)));
        _ = completion.Task.ContinueWith(
            static (_, state) => ((CancellationTokenRegistration)state!).Dispose(),
            registration,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);

        var card = CreateCard(content.Component, header);
        Mutate(() =>
        {
            if (Volatile.Read(ref dialog.Completed) != 0)
            {
                Release(dialog);
                return;
            }

            if (_options.Navigation is { } navigation)
                dialog.FrameId = navigation.PushDialog(title, () => CloseLayers(dialog));

            void OnClose()
            {
                dialog.IsOpen = false;
                Release(dialog);
                if (Interlocked.Exchange(ref dialog.Completed, 1) == 0)
                    completion.TrySetResult(PromptResult<T>.Dismissed());
            }

            dialog.IsOpen = true;
            if (presentation == DialogPresentation.Inline)
            {
                dialog.InlineCard = card;
                InlineDialogs.Add(card);
                _host.PushInline(card, content.Focus, OnClose, content.FocusHandlesEscape);
            }
            else
            {
                var overlay = Overlay.Centered(card, _options.Width > 0 ? _options.Width : int.MaxValue);
                _host.Push(overlay, content.Focus, OnClose, content.FocusHandlesEscape);
            }

            _requestRender();
        });

        return completion.Task;
    }

    private IComponent CreateCard(IComponent component, string? header)
    {
        var frame = Frame.Create(component)
            .WithBorder(BorderSpec.Rounded)
            .WithPadding(new Thickness(0, 1))
            .WithSize(_options.Width > 0 ? _options.Width : null);
        return header is null ? frame : frame.WithHeader(header);
    }

    // Pops the host until the dialog's layer is gone; layers opened above it are dismissed first.
    private void CloseLayers(OpenDialog dialog)
    {
        if (!dialog.IsOpen)
        {
            Release(dialog);
            return;
        }

        while (dialog.IsOpen && _host.Pop())
        {
        }

        _requestRender();
    }

    private void Release(OpenDialog dialog)
    {
        if (dialog.Released)
            return;

        dialog.Released = true;
        if (dialog.Key is { } key)
        {
            lock (_gate)
            {
                if (_keys.TryGetValue(key, out var current) && ReferenceEquals(current, dialog))
                    _keys.Remove(key);
            }
        }

        if (dialog.FrameId is { } frameId)
            _options.Navigation?.RemoveDialog(frameId);
        if (dialog.InlineCard is { } card)
            InlineDialogs.Remove(card);
        dialog.Closed?.Invoke();
        _requestRender();
    }

    private void Mutate(Action action)
    {
        if (_options.Dispatcher is { } dispatcher &&
            !dispatcher.CheckAccess() &&
            (_options.IsDispatcherRunning?.Invoke() ?? true))
        {
            dispatcher.Post(action);
            return;
        }

        action();
    }

    private sealed class OpenDialog(string? key)
    {
        public int Completed;

        public string? Key { get; } = key;

        public bool IsOpen { get; set; }

        public bool Released { get; set; }

        public string? FrameId { get; set; }

        public IComponent? InlineCard { get; set; }

        public Action? Closed { get; set; }
    }

    private sealed record DialogContent(
        IComponent Component,
        IComponent? Focus,
        bool FocusHandlesEscape,
        Action? Closed = null);
}

/// <summary>What a step of <see cref="DialogService.RunStepsAsync{TState}"/> asks for next.</summary>
public enum FlowStep
{
    /// <summary>Go to the next step; past the last step the flow is submitted.</summary>
    Next,

    /// <summary>Go to the previous step; before the first step the flow returns back.</summary>
    Back,

    /// <summary>Abandon the flow.</summary>
    Cancel,

    /// <summary>Submit the flow now, skipping the remaining steps.</summary>
    Finish
}

/// <summary>One step of a multi-step dialog flow.</summary>
public delegate ValueTask<FlowStep> DialogStep<TState>(DialogService dialogs, TState state, CancellationToken cancellationToken);

/// <summary>The ordered steps of a multi-step dialog flow.</summary>
public sealed class DialogSteps<TState>
{
    private readonly List<(DialogStep<TState> Run, Func<TState, bool>? Skip)> _steps = [];

    internal DialogSteps()
    {
    }

    internal int Count => _steps.Count;

    internal (DialogStep<TState> Run, Func<TState, bool>? Skip) this[int index] => _steps[index];

    /// <summary>Adds a step; when <paramref name="skip"/> returns true the step is passed over in both directions.</summary>
    public DialogSteps<TState> Step(DialogStep<TState> run, Func<TState, bool>? skip = null)
    {
        ArgumentNullException.ThrowIfNull(run);
        _steps.Add((run, skip));
        return this;
    }
}
