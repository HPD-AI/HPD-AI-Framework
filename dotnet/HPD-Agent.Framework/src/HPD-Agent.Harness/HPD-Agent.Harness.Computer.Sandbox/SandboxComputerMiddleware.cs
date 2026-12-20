using HPD.Agent.Middleware;
using HPD.Agent.Sandbox;
using HPD.Agent.Sandbox.Desktop;
using HPD.Agent.ToolHarness.Computer.Remote;

namespace HPD.Agent.ToolHarness.Computer.Sandbox;

/// <summary>How <see cref="SandboxComputerMiddleware"/> reaches a sandbox desktop's apps.</summary>
/// <param name="HelperPath">hpd-computer-helper as the sandbox's processes see it; null to find it
/// (<see cref="HelperLocator"/>: the image's copy in a container, the installed one for a macOS agent account, or
/// next to the app, the package's, <c>HPD_COMPUTER_HELPER</c> or the PATH on the host).</param>
/// <param name="StartTimeout">How long the helper may take to answer (default 30 s).</param>
/// <param name="Diagnostics">The helper's diagnostics (its stderr), line by line.</param>
/// <param name="Environment">Variables for the helper, on top of the sandbox's.</param>
public sealed record ComputerBindingOptions(
    string? HelperPath = null,
    TimeSpan? StartTimeout = null,
    Action<string>? Diagnostics = null,
    IReadOnlyDictionary<string, string?>? Environment = null);

/// <summary>
/// The computer harness's view of the run's sandbox desktop (accessibility, input, capture), as a runtime
/// capability: a tool or middleware takes it from <c>RuntimeCapabilities.TryGet&lt;RuntimeComputerBinding&gt;(...)</c>.
/// It is built on the sandbox's desktop (<see cref="RuntimeDesktopBinding"/>, <see cref="SandboxDesktop"/>): the helper
/// is a desktop client, started on first use, once per sandbox session, and reused by every turn of that session; a
/// run that never touches it starts nothing.
/// </summary>
public sealed class RuntimeComputerBinding
{
    private readonly SandboxComputerMiddleware _owner;
    private readonly IRuntimeCapabilityRegistry _capabilities;

    internal RuntimeComputerBinding(SandboxComputerMiddleware owner, IRuntimeCapabilityRegistry capabilities)
    {
        _owner = owner;
        _capabilities = capabilities;
    }

    /// <summary>The run's sandbox session, when the run has one.</summary>
    public ISandboxSession? Session => _capabilities.TryGet<ISandboxSession>(out var session) ? session : null;

    /// <summary>Whether the helper is already running for this run's sandbox session.</summary>
    public bool IsStarted => Session is { } s && _owner.IsStarted(s);

    /// <summary>
    /// The desktop's accessibility, input and capture, starting the helper in the sandbox the first time. Fails
    /// with the reason when the run has no sandbox or the helper cannot start; a later call tries again.
    /// </summary>
    public Task<RemoteDesktop> GetAsync(CancellationToken cancellationToken = default) =>
        Session is { } session
            ? _owner.GetAsync(session, cancellationToken)
            : throw new InvalidOperationException(
                "The run has no sandbox session, so it has no desktop: configure WithSandbox(...) with a desktop request (SandboxDesktop.WithHostDesktop or WithLinuxDesktop).");
}

/// <summary>
/// Publishes the computer harness's view of the run's sandbox desktop (<see cref="RuntimeComputerBinding"/>) before
/// every turn, next to the process and workspace bindings <see cref="EnvironmentSandboxMiddleware"/> publishes, and
/// stops the helpers when the agent stops. The order of the middlewares does not matter: the binding finds the sandbox
/// session when it is first used, not when it is published. Add it with <c>AgentRuntimeBuilder.WithSandboxComputer</c>.
/// </summary>
public sealed class SandboxComputerMiddleware : IAgentOwnedMiddleware
{
    private readonly ComputerBindingOptions _options;
    private readonly Func<ISandboxSession, CancellationToken, Task<RemoteDesktop>> _start;
    private readonly Dictionary<ISandboxSession, Task<RemoteDesktop>> _desktops = new(ReferenceEqualityComparer.Instance);
    private readonly object _gate = new();
    private bool _disposed;

    /// <param name="options">The helper and how long it may take.</param>
    /// <param name="start">How a session's desktop is reached; by default the helper is started in the session's
    /// execution unit as a desktop client (<see cref="SandboxComputer"/>, <see cref="SandboxDesktop.ClientIsolation(ISandboxSession)"/>).</param>
    public SandboxComputerMiddleware(ComputerBindingOptions options, Func<ISandboxSession, CancellationToken, Task<RemoteDesktop>>? start = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (options.HelperPath is { } path) ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _options = options;
        _start = start ?? StartHelperAsync;
    }

    public Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
    {
        Publish(context.RuntimeCapabilities);
        return Task.CompletedTask;
    }

    /// <summary>Publishes the binding into a run's capabilities (what the turn hook does).</summary>
    public RuntimeComputerBinding Publish(IRuntimeCapabilityRegistry capabilities)
    {
        ArgumentNullException.ThrowIfNull(capabilities);
        var binding = new RuntimeComputerBinding(this, capabilities);
        capabilities.Set(binding);
        return binding;
    }

    public Task AfterStoppedAsync(AfterStoppedContext context, CancellationToken cancellationToken) => StopAllAsync();

    public async ValueTask DisposeAsync()
    {
        lock (_gate) _disposed = true;
        await StopAllAsync().ConfigureAwait(false);
    }

    internal bool IsStarted(ISandboxSession session)
    {
        lock (_gate) return _desktops.TryGetValue(session, out var task) && task.IsCompletedSuccessfully;
    }

    internal async Task<RemoteDesktop> GetAsync(ISandboxSession session, CancellationToken cancellationToken)
    {
        Task<RemoteDesktop> task;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_desktops.TryGetValue(session, out task!))
            {
                // Not the caller's token: the start is shared by every later caller of this session.
                task = _start(session, CancellationToken.None);
                _desktops[session] = task;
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

    private async Task StopAllAsync()
    {
        List<Task<RemoteDesktop>> running;
        lock (_gate)
        {
            running = [.. _desktops.Values];
            _desktops.Clear();
        }
        foreach (var task in running)
        {
            try
            {
                var desktop = await task.ConfigureAwait(false);
                await desktop.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // A helper that never started, or whose sandbox is already gone, has nothing left to stop.
            }
        }
    }

    private Task<RemoteDesktop> StartHelperAsync(ISandboxSession session, CancellationToken cancellationToken)
    {
        // Found when first used: where the helper is depends on the session (a container, an account, the host).
        var helper = _options.HelperPath ?? HelperLocator.Find(session);
        return SandboxComputer.StartAsync(session.Execution,
            new SandboxComputerOptions(helper, _options.Environment, _options.Diagnostics, HelperLocator.IsolationFor(session, helper)),
            Deadline.After(_options.StartTimeout ?? TimeSpan.FromSeconds(30)), cancellationToken);
    }
}

/// <summary>Adds the computer harness's view of the sandbox desktop to every agent of a runtime.</summary>
public static class AgentRuntimeBuilderSandboxComputerExtensions
{
    /// <summary>
    /// Publishes <see cref="RuntimeComputerBinding"/> for every agent, replacing any configured earlier, and the
    /// desktop itself (<see cref="RuntimeDesktopBinding"/>) with it. The sandbox comes from <c>WithSandbox(...)</c>,
    /// with a desktop request (<see cref="SandboxDesktop"/>).
    /// </summary>
    public static AgentRuntimeBuilder WithSandboxComputer(this AgentRuntimeBuilder builder, ComputerBindingOptions options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithSandboxDesktop().ReplaceMiddleware<SandboxComputerMiddleware>(new SandboxComputerMiddleware(options));
    }

    /// <summary>
    /// Publishes <see cref="RuntimeComputerBinding"/> for every agent, with the helper found where the sandbox can
    /// reach it (<see cref="HelperLocator"/>), or at <paramref name="helperPath"/> when given.
    /// </summary>
    public static AgentRuntimeBuilder WithSandboxComputer(this AgentRuntimeBuilder builder, string? helperPath = null) =>
        builder.WithSandboxComputer(new ComputerBindingOptions(helperPath));
}
