using HPD.Agent.Middleware;
using HPD.Agent.Sandbox;
using HPD.Agent.Sandbox.Desktop;
using HPD.Agent.ToolHarness.Computer.Remote;

namespace HPD.Agent.ToolHarness.Computer.Sandbox;

/// <summary>How the computer harness reaches a sandbox desktop's apps.</summary>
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
/// The computer harness's connection to each sandbox desktop it works on: the helper (hpd-computer-helper), started
/// in the sandbox's unit as a desktop client the first time a session's desktop is asked for, then reused by every
/// turn of that session, and stopped when the agent stops. A run that never asks starts nothing.
/// </summary>
/// <remarks>
/// <see cref="ComputerToolHarness"/> declares it as its agent resource, so registering the harness is all it takes:
/// HPD creates one per built agent, runs its lifecycle hooks with the agent's and disposes it with the agent. Tools
/// reach it with <c>context.GetAgentResource&lt;ComputerDesktops&gt;()</c> and the run's sandbox with
/// <c>context.RuntimeCapabilities.TryGet&lt;ISandboxSession&gt;(...)</c>.
/// </remarks>
public sealed class ComputerDesktops : IAgentMiddleware, IAsyncDisposable
{
    private readonly Func<ISandboxSession, ComputerBindingOptions, CancellationToken, Task<RemoteDesktop>> _start;
    private readonly Dictionary<ISandboxSession, Task<RemoteDesktop>> _desktops = new(ReferenceEqualityComparer.Instance);
    private readonly object _gate = new();
    private bool _disposed;

    /// <summary>Starts the helper in the session's unit (what HPD creates for the harness).</summary>
    public ComputerDesktops() : this(null) { }

    /// <param name="start">How a session's desktop is reached (tests); by default the helper is started in the session's
    /// execution unit as a desktop client (<see cref="SandboxComputer"/>, <see cref="SandboxDesktop.ClientIsolation(ISandboxSession)"/>).</param>
    internal ComputerDesktops(Func<ISandboxSession, ComputerBindingOptions, CancellationToken, Task<RemoteDesktop>>? start) =>
        _start = start ?? StartHelperAsync;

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
    public async Task<RemoteDesktop> GetAsync(ISandboxSession session, ComputerBindingOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(session);
        options ??= new ComputerBindingOptions();
        if (options.HelperPath is { } path) ArgumentException.ThrowIfNullOrWhiteSpace(path, nameof(options));
        Task<RemoteDesktop> task;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_desktops.TryGetValue(session, out task!))
            {
                // Not the caller's token: the start is shared by every later caller of this session.
                task = _start(session, options, CancellationToken.None);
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

    public Task AfterStoppedAsync(AfterStoppedContext context, CancellationToken cancellationToken) => StopAllAsync();

    public async ValueTask DisposeAsync()
    {
        lock (_gate) _disposed = true;
        await StopAllAsync().ConfigureAwait(false);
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

    private static Task<RemoteDesktop> StartHelperAsync(ISandboxSession session, ComputerBindingOptions options, CancellationToken cancellationToken)
    {
        // Found when first used: where the helper is depends on the session (a container, an account, the host).
        var helper = options.HelperPath ?? HelperLocator.Find(session);
        return SandboxComputer.StartAsync(session.Execution,
            new SandboxComputerOptions(helper, options.Environment, options.Diagnostics, HelperLocator.IsolationFor(session, helper)),
            Deadline.After(options.StartTimeout ?? TimeSpan.FromSeconds(30)), cancellationToken);
    }
}
