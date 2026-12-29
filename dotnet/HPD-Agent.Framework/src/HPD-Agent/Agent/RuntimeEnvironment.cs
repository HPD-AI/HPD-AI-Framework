using System.Collections.Concurrent;
using HPD.Agent.Middleware;
using HPD.Environment.Contracts;

namespace HPD.Agent;

/// <summary>
/// One environment of a runtime. The runtime opens it when an agent first needs it and closes what it opened when it is disposed.
/// </summary>
public sealed class RuntimeEnvironment
{
    private readonly IAgentEnvironment _environment;
    private readonly string _runtimeId;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<AgentEnvironmentSettings, Bound> _bound = [];
    private readonly ConcurrentDictionary<(ThreadKey Thread, AgentEnvironmentSettings), LastUsed> _lastUsed = [];
    private readonly TimeProvider _time;
    private long _forgotAt;
    private IEnvironmentSession? _session;
    private bool _closed;

    internal RuntimeEnvironment(string name, IAgentEnvironment environment, string runtimeId, TimeProvider? time = null)
    {
        (Name, _environment, _runtimeId, _time) = (name, environment, runtimeId, time ?? TimeProvider.System);
        _forgotAt = _time.GetTimestamp();
    }

    /// <summary>
    /// How long it is kept what a thread had. A thread that comes back later is not told that its sandbox or desktop was replaced: nothing says
    /// any more which one it had. It is the same after the runtime itself was started again.
    /// </summary>
    internal static readonly TimeSpan Remembered = TimeSpan.FromHours(24);

    /// <summary>How many threads' last access is kept.</summary>
    internal int RememberedCount => _lastUsed.Count;

    /// <summary>Its name in the runtime.</summary>
    public string Name { get; }

    /// <summary>What it offers and what it was declared with.</summary>
    public EnvironmentFeatures Features => _environment.Features;

    /// <summary>The id of the open environment; null while it is not open.</summary>
    public string? Id => Volatile.Read(ref _session)?.Id;

    /// <summary>The state of the environment; <see cref="EnvironmentHealthState.Closed"/> while it is not open.</summary>
    public EnvironmentHealth Health => Volatile.Read(ref _session)?.Health ?? EnvironmentHealth.Closed;

    /// <summary>Opens the environment now, so that a failure shows at startup and not in an agent's first run. Does nothing when it is open.</summary>
    public async ValueTask OpenAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await OpenLockedAsync(cancellationToken).ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Ends the open environment while the runtime stays; the next run that needs one opens it again. Commands that still run in it end, so
    /// call it when no agent is working.
    /// </summary>
    public async ValueTask StopAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { await EndLockedAsync().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    internal async ValueTask CloseAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            _closed = true;
            await EndLockedAsync().ConfigureAwait(false);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Gives one run the access its agent has, as the capabilities tools read.</summary>
    /// <returns>An event for the sandbox and one for the desktop when it is not the one the thread's last run with these settings had.</returns>
    internal async ValueTask<IReadOnlyList<EnvironmentPartReplacedEvent>> BindAsync(
        IRuntimeCapabilityRegistry capabilities, ThreadKey? thread, AgentConfig? agent, AgentRunConfig? run, CancellationToken cancellationToken)
    {
        var settings = EnvironmentSettings.ForRun(agent?.Environment, run);
        Bound bound;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var session = await OpenLockedAsync(cancellationToken).ConfigureAwait(false);
            if (!_bound.TryGetValue(settings, out bound!))
                _bound.Add(settings, bound = new Bound(Name, session));
        }
        finally { _gate.Release(); }

        // Starting a sandbox can take long, and other agents' runs must not wait for it.
        var (access, workspace, process) = await bound.GetAsync(settings, cancellationToken).ConfigureAwait(false);
        capabilities.Set(access);
        if (workspace is not null) capabilities.Set(workspace);
        if (process is not null) capabilities.Set(process);

        if (thread is not { } key || !GrantsSomething(access))
            return [];
        ForgetIdle();
        List<EnvironmentPartReplacedEvent> replaced = [];
        var used = new LastUsed((access.Commands?.Target, access.Files?.Content), access.Desktop, null, _time.GetTimestamp());
        if (_lastUsed.TryGetValue((key, settings), out var last))
        {
            if (!last.Sandbox.Equals(used.Sandbox))
                Replaced(EnvironmentPartKinds.Sandbox, access.Sandbox);
            // The run between may not have opened it.
            if ((last.Desktop?.Opened ?? last.OpenedBefore) is { } desktop)
            {
                if (await desktop.IsRunningAsync(cancellationToken).ConfigureAwait(false))
                    used = used with { OpenedBefore = desktop };
                else
                    Replaced(EnvironmentPartKinds.Desktop, desktop.Name);
            }
        }

        _lastUsed[(key, settings)] = used;
        return replaced;

        void Replaced(string kind, string name) =>
            replaced.Add(new() { EnvironmentId = bound.SessionId, EnvironmentName = Name, PartKind = kind, PartName = name });
    }

    /// <summary>Forgets what a deleted thread had.</summary>
    internal void Forget(ThreadKey thread)
    {
        foreach (var key in _lastUsed.Keys)
            if (key.Thread == thread)
                _lastUsed.TryRemove(key, out _);
    }

    /// <summary>Forgets the threads that did not run for <see cref="Remembered"/>, looking once an hour.</summary>
    private void ForgetIdle()
    {
        var last = Volatile.Read(ref _forgotAt);
        if (_time.GetElapsedTime(last) < TimeSpan.FromHours(1) || Interlocked.CompareExchange(ref _forgotAt, _time.GetTimestamp(), last) != last)
            return;
        foreach (var entry in _lastUsed)
            if (_time.GetElapsedTime(entry.Value.At) >= Remembered)
                _lastUsed.TryRemove(entry);
    }

    /// <summary>
    /// Ends a run whose sandbox or desktop ended: asking for the same access again gives another sandbox, or none. The run is not continued in the new
    /// one, because the model would take what it left in the old one to be there.
    /// </summary>
    internal async ValueTask ThrowIfLostAsync(
        IRuntimeCapabilityRegistry capabilities, AgentConfig? agent, AgentRunConfig? run, CancellationToken cancellationToken)
    {
        if (!capabilities.TryGet<IAgentEnvironmentAccess>(out var used) || !GrantsSomething(used))
            return;
        if (used.Desktop?.Opened is { } desktop && !await desktop.IsRunningAsync(cancellationToken).ConfigureAwait(false))
            throw new AgentEnvironmentException(EnvironmentErrorCodes.Lost,
                $"Desktop '{desktop.Name}' ended while the agent worked on it. The next run gets a new one.");
        if ((used.Files ?? (object?)used.Commands) is null)
            return;
        Exception? reason = null;
        if (Volatile.Read(ref _session) is { } session)
        {
            try
            {
                var now = await session.ForAgentAsync(EnvironmentSettings.ForRun(agent?.Environment, run), cancellationToken).ConfigureAwait(false);
                if (Equals(now.Commands?.Target, used.Commands?.Target) && Equals(now.Files?.Content, used.Files?.Content))
                    return;
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested) { reason = error; }
        }

        throw new AgentEnvironmentException(EnvironmentErrorCodes.Lost,
            $"Sandbox '{used.Sandbox}' ended while the agent worked in it. The next run gets a new one.", reason);
    }

    private static bool GrantsSomething(IAgentEnvironmentAccess access) => (access.Files ?? access.Commands ?? (object?)access.Desktop) is not null;

    /// <summary>What a thread's last run had.</summary>
    /// <param name="OpenedBefore">The desktop an earlier run opened, when the last one did not.</param>
    /// <param name="At">When that run began.</param>
    private sealed record LastUsed((object? Target, object? Content) Sandbox, IAgentDesktop? Desktop, IOpenDesktop? OpenedBefore, long At);

    private async ValueTask<IEnvironmentSession> OpenLockedAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_closed, typeof(AgentRuntime));
        if (_session is { } open && open.Health.State != EnvironmentHealthState.Closed)
            return open;
        await EndLockedAsync().ConfigureAwait(false);
        var session = await _environment.OpenAsync(new EnvironmentOpenRequest { RuntimeId = _runtimeId }, cancellationToken).ConfigureAwait(false);
        Volatile.Write(ref _session, session);
        return session;
    }

    private async ValueTask EndLockedAsync()
    {
        _bound.Clear();
        if (Interlocked.Exchange(ref _session, null) is { } session)
            await session.DisposeAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// The access of every agent with the same settings. The bindings are kept while the sandbox behind them is the same, because language
    /// servers and debuggers are kept by binding.
    /// </summary>
    private sealed class Bound(string name, IEnvironmentSession session)
    {
        internal string SessionId => session.Id;

        private readonly object _lock = new();
        private RuntimeWorkspaceBinding? _workspace;
        private RuntimeProcessExecutionBinding? _process;

        internal async ValueTask<(IAgentEnvironmentAccess, RuntimeWorkspaceBinding?, RuntimeProcessExecutionBinding?)> GetAsync(
            AgentEnvironmentSettings settings, CancellationToken cancellationToken)
        {
            var access = await session.ForAgentAsync(settings, cancellationToken).ConfigureAwait(false);
            lock (_lock)
            {
                if (access.Files is not { } files)
                    _workspace = null;
                else if (_workspace is null || !_workspace.Content.Equals(files.Content))
                    _workspace = new RuntimeWorkspaceBinding
                    {
                        Files = files.Store,
                        Paths = files.Paths,
                        WorkingDirectory = files.WorkingDirectory,
                        Roots = files.Folders,
                        Content = files.Content,
                    };

                if (access.Commands is not { } commands)
                    _process = null;
                else if (_process is null || !_process.ExecutionTarget.Equals(commands.Target))
                    _process = new RuntimeProcessExecutionBinding
                    {
                        EnvironmentId = session.Id,
                        EnvironmentName = name,
                        SandboxName = access.Sandbox,
                        EnvironmentRevision = 1,
                        Platform = commands.Platform,
                        EnforcementLocation = commands.EnforcementLocation,
                        ProcessProvider = commands.Processes,
                        ExecutionTarget = commands.Target,
                        WorkspaceContent = access.Files?.Content,
                        Isolation = commands.Isolation,
                    };
                return (access, _workspace, _process);
            }
        }
    }
}
