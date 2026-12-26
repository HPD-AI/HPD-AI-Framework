using HPD.Agent.Middleware;
using HPD.Agent.Sandbox;
using HPD.Agent.Sandbox.Desktop;
using HPD.Agent.ToolHarness.Computer.Remote;

using HPD.Agent.ToolHarness.Computer.Sandbox;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>How the computer harness reaches a sandbox desktop's apps.</summary>
/// <param name="HelperPath">hpd-computer-helper as the sandbox's processes see it; null to find it
/// (<see cref="HelperLocator"/>: the image's copy in a container, the installed one for a macOS agent account, or
/// next to the app, the package's, <c>HPD_COMPUTER_HELPER</c> or the PATH on the host).</param>
/// <param name="StartTimeout">How long the helper may take to answer (default 30 s).</param>
/// <param name="Diagnostics">The helper's diagnostics (its stderr), line by line.</param>
/// <param name="Environment">Variables for the helper, on top of the sandbox's.</param>
internal sealed record ComputerBindingOptions(
    string? HelperPath = null,
    TimeSpan? StartTimeout = null,
    Action<string>? Diagnostics = null,
    IReadOnlyDictionary<string, string?>? Environment = null);

/// <summary>
/// The computer harness's connection to each sandbox desktop it works on: the helper (hpd-computer-helper), started
/// in the sandbox's unit as a desktop client the first time a session's desktop is asked for, then reused by every
/// turn of that session, and stopped when the agent stops. A run that never asks starts nothing. A session is
/// forgotten when its helper's connection ends (the session went, or the helper exited); asked again, it gets a new one, which keeps
/// the refs and replays of the last (<see cref="DesktopMemory"/>). No two elements ever get the same ref number, whichever desktop,
/// agent or run they are from, as far as a model can still see the first (<see cref="RefNumbers"/>).
/// </summary>
/// <remarks>
/// <see cref="ComputerToolHarness"/> declares it as its agent resource, so registering the harness is all it takes:
/// HPD creates one per built agent, runs its lifecycle hooks with the agent's and disposes it with the agent. Tools
/// reach it with <c>context.GetAgentResource&lt;ComputerDesktops&gt;()</c> and the run's sandbox with
/// <c>context.RuntimeCapabilities.TryGet&lt;ISandboxSession&gt;(...)</c>.
/// </remarks>
[ToolHarnessAgentResource(typeof(ComputerDesktops))]
internal sealed class ComputerDesktops : IAgentMiddleware, IAsyncDisposable
{
    private readonly Func<ISandboxSession, ComputerBindingOptions, CancellationToken, Task<RemoteDesktop>> _start;
    private readonly Dictionary<ISandboxSession, Task<ComputerSession>> _desktops = new(ReferenceEqualityComparer.Instance);
    /// <summary>Kept with the sandbox session, not with its helper; gone when the sandbox session is.</summary>
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ISandboxSession, DesktopMemory> _memories = new();
    private readonly RefNumbers _numbers;
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>The functions this agent has, by its definition.</summary>
    internal OfferedTools Offered { get; private set; } = OfferedTools.All;

    /// <summary>Starts the helper in the session's unit (what HPD creates for the harness).</summary>
    public ComputerDesktops() : this(null) { }

    /// <param name="start">How a session's desktop is reached (tests); by default the helper is started in the session's
    /// execution unit as a desktop client (<see cref="SandboxComputer"/>, <see cref="SandboxDesktop.ClientIsolation(ISandboxSession)"/>).</param>
    internal ComputerDesktops(Func<ISandboxSession, ComputerBindingOptions, CancellationToken, Task<RemoteDesktop>>? start, RefNumbers? numbers = null)
    {
        _start = start ?? StartHelperAsync;
        _numbers = numbers ?? RefNumbers.Shared;
    }

    /// <summary>
    /// New refs are numbered past the last number saved with the session, and skip every ref the conversation shows. The conversation covers a run that ended before it could save; the saved number covers old results the
    /// conversation no longer shows but the model can still open.
    /// </summary>
    public async Task BeforeIterationAsync(BeforeIterationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        Offered = ComputerHarnessConfig.Offered(context.AgentConfig);
        if (context.Options?.Tools is { } tools) HideLooking(tools, Offered);
        if (context.GetMiddlewareState<ComputerRefState>() is { } saved) _numbers.Past(saved.Windows, saved.Elements);
        Seen(context.Messages);
        var now = new ComputerRefState { Windows = _numbers.Windows, Elements = _numbers.Elements };
        if (now != (context.GetMiddlewareState<ComputerRefState>() ?? new())) context.UpdateMiddlewareState<ComputerRefState>(_ => now);
        if (Listening(context) is not var (a11y, conversation)) return;
        if (conversation.Watch is { } last) await last.DisposeAsync().ConfigureAwait(false);
        conversation.Watch = DesktopWatch.Start(a11y, conversation, conversation.Notes!.Value.Awareness, conversation.Notes.Value.Options);
    }

    /// <summary>
    /// With automatic views the agent looks by acting: Observe and Capture are left out of what the model is offered, unless
    /// the definition asks for them.
    /// </summary>
    internal static void HideLooking(IList<Microsoft.Extensions.AI.AITool> tools, OfferedTools offered)
    {
        for (var i = tools.Count - 1; i >= 0; i--)
            if (tools[i] is { } tool && (tool.Name is nameof(ComputerToolHarness.Observe) && !offered.Observe || tool.Name is nameof(ComputerToolHarness.Capture) && !offered.Capture)
                && tool.AdditionalProperties.TryGetValue("ToolHarnessName", out var owner) && owner is nameof(ComputerToolHarness))
                tools.RemoveAt(i);
    }

    /// <summary>
    /// Tells the model what changed on the desktop since it was last shown it. Here, and not before the next model call: what a
    /// call is given is collected before those hooks run. Not after the model's last answer either: it would start it again.
    /// </summary>
    public async Task AfterIterationAsync(AfterIterationContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        await ComputerView.OpenAsync(this, context, cancellationToken).ConfigureAwait(false);
        if (Listening(context) is not var (a11y, conversation)) return;
        var watch = conversation.Watch;
        conversation.Watch = null;
        if (watch is not null) await watch.DisposeAsync().ConfigureAwait(false);
        if (context.ToolResults.Count == 0) return;
        var (awareness, options) = conversation.Notes!.Value;
        string? note;
        try { note = await DesktopNotes.ComposeAsync(a11y, conversation, awareness, options, watch, cancellationToken).ConfigureAwait(false); }
        catch (Exception e) when (e is not OperationCanceledException) { return; /* the helper went: the next call says so */ }
        if (note is not null)
            await context.NotifyAsync(AgentNotificationSource.ForHarness("computer", "desktop"), new ToolResultPayload(Text: note),
                new AgentNotificationDelivery { WhenIdle = AgentNotificationWhenIdle.NextTurn }).ConfigureAwait(false);
    }

    /// <summary>Puts the picture an Act answer brings beside its text.</summary>
    public Task AfterFunctionAsync(AfterFunctionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Exception is null && context.ResultMetadata.TryGet<IReadOnlyList<Microsoft.Extensions.AI.AIContent>>(ComputerView.Parts, out var parts)) context.Result = parts;
        return Task.CompletedTask;
    }

    /// <summary>The desktop and this conversation's record of it, when the conversation has used it and is to hear of its changes.</summary>
    private (IAccessibilityBackend A11y, ObserveState Conversation)? Listening(HookContext context)
    {
        if (!context.RuntimeCapabilities.TryGet<ISandboxSession>(out var sandbox)) return null;
        Task<ComputerSession>? started;
        lock (_gate) if (!_desktops.TryGetValue(sandbox, out started)) return null;
        if (started is not { IsCompletedSuccessfully: true, Result: { Desktop: { Closed: null, Accessibility: { } a11y } } session }) return null;
        var conversation = session.Conversation(context.ThreadId);
        return conversation.Notes is { Awareness: not DesktopAwareness.Off } ? (a11y, conversation) : null;
    }

    internal void Seen(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages)
    {
        var (windows, elements) = SeenRefs.In(messages);
        _numbers.Skip(windows, elements);
    }

    /// <summary>The run's sandbox session, or why the run has no desktop.</summary>
    public static ISandboxSession RequireSession(IRuntimeCapabilityRegistry capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        return capabilities.TryGet<ISandboxSession>(out var session) ? session : throw new InvalidOperationException(
            "The run has no sandbox session, so it has no desktop: configure WithSandbox(...) with a desktop request (SandboxDesktop.WithHostDesktop or WithLinuxDesktop).");
    }

    /// <summary>Whether the helper is already running for <paramref name="session"/>.</summary>
    public bool IsStarted(ISandboxSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (_gate) return _desktops.TryGetValue(session, out var task) && task.IsCompletedSuccessfully;
    }

    /// <summary>
    /// The desktop's accessibility, input and capture, starting the helper in the sandbox the first time. Fails with the
    /// reason when the helper cannot start; a later call tries again. <paramref name="options"/> applies to that start.
    /// </summary>
    public async Task<RemoteDesktop> GetAsync(ISandboxSession session, ComputerBindingOptions? options = null, CancellationToken cancellationToken = default) =>
        (await GetSessionAsync(session, options, cancellationToken).ConfigureAwait(false)).Desktop;

    /// <summary>
    /// The session's computer state (the helper's connection, the model's refs, the input gate), starting the helper the
    /// first time, as <see cref="GetAsync"/> does.
    /// </summary>
    public async Task<ComputerSession> GetSessionAsync(ISandboxSession session, ComputerBindingOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        options ??= new ComputerBindingOptions();
        if (options.HelperPath is { } path) ArgumentException.ThrowIfNullOrWhiteSpace(path, nameof(options));
        Task<ComputerSession> task;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            // A connection that already ended (the race before Forget runs) is not reused: start a fresh one.
            if (!_desktops.TryGetValue(session, out task!) || task is { IsCompletedSuccessfully: true, Result.Desktop.Closed: not null })
            {
                // Not the caller's token: the start is shared by every later caller of this session.
                task = StartSessionAsync(session, options);
                _desktops[session] = task;
                Watch(session, task);
            }
        }
        try
        {
            return await task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch when (task.IsFaulted || task.IsCanceled)
        {
            // A failed start is not remembered: the next call tries again.
            lock (_gate)
                if (_desktops.TryGetValue(session, out var current) && current == task)
                    _desktops.Remove(session);
            throw;
        }
    }

    /// <summary>
    /// Forgets a session once its helper's connection ends, which it does when the session goes (the helper dies with
    /// its unit) or the helper exits on its own: the entry, and with it the session, is not kept for the agent's life.
    /// </summary>
    private async Task<ComputerSession> StartSessionAsync(ISandboxSession session, ComputerBindingOptions options) =>
        new(await _start(session, options, CancellationToken.None).ConfigureAwait(false), _memories.GetValue(session, _ => new DesktopMemory(_numbers)));

    private void Watch(ISandboxSession session, Task<ComputerSession> task) =>
        _ = task.ContinueWith(started =>
        {
            if (started.IsCompletedSuccessfully)
                _ = started.Result.Desktop.Ended.ContinueWith(_ => ForgetAsync(session, task), CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default).Unwrap();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

    private async Task ForgetAsync(ISandboxSession session, Task<ComputerSession> task)
    {
        lock (_gate)
        {
            // Only this connection's entry: a newer helper for the same session stays.
            if (!_desktops.TryGetValue(session, out var current) || current != task) return;
            _desktops.Remove(session);
        }
        try { await task.Result.StopOpenedAsync().ConfigureAwait(false); await task.Result.Desktop.DisposeAsync().ConfigureAwait(false); }
        catch (Exception) { /* the helper is already gone; disposing only releases this side's handles */ }
    }

    /// <summary>How many sessions have a helper (started or starting); for tests.</summary>
    internal int Count
    {
        get { lock (_gate) return _desktops.Count; }
    }

    public Task AfterStoppedAsync(AfterStoppedContext context, CancellationToken cancellationToken) => StopAllAsync();

    public async ValueTask DisposeAsync()
    {
        lock (_gate) _disposed = true;
        await StopAllAsync().ConfigureAwait(false);
    }

    private async Task StopAllAsync()
    {
        List<Task<ComputerSession>> running;
        lock (_gate)
        {
            running = [.. _desktops.Values];
            _desktops.Clear();
        }
        foreach (var task in running)
        {
            try
            {
                var started = await task.ConfigureAwait(false);
                await started.StopOpenedAsync().ConfigureAwait(false);
                await started.Desktop.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A helper that never started, or whose sandbox is already gone, has nothing left to stop.
            }
        }
    }

    private static Task<RemoteDesktop> StartHelperAsync(ISandboxSession session, ComputerBindingOptions options, CancellationToken cancellationToken)
    {
        // Found when first used: where the helper is depends on the session (a container, an account, the host).
        var helper = options.HelperPath ?? HelperLocator.Find(session);
        return SandboxComputer.StartAsync(session.Execution,
            new SandboxComputerOptions(helper, options.Environment, options.Diagnostics, HelperLocator.IsolationFor(session, helper)),
            Deadline.After(options.StartTimeout ?? TimeSpan.FromSeconds(30)), cancellationToken);
    }
}
