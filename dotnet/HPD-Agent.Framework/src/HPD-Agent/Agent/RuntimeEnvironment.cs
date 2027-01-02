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

    /// <summary>What was created while the runtime runs. It is created again when the environment is opened again.</summary>
    private readonly Dictionary<EnvironmentPartRef, EnvironmentPartDefinition> _created = [];
    private EnvironmentFeatures? _features;

    /// <summary>Who works in it now. Its lock also keeps a part from getting a new user while it is deleted.</summary>
    private readonly HashSet<EnvironmentUse> _uses = [];
    private readonly HashSet<EnvironmentPartRef> _deleting = [];
    private bool _retired;

    internal RuntimeEnvironment(string name, IAgentEnvironment environment, string runtimeId, TimeProvider? time = null)
    {
        (Name, _environment, _runtimeId, _time) = (name, environment, runtimeId, time ?? TimeProvider.System);
        _forgotAt = _time.GetTimestamp();
        Sandboxes = new(this, EnvironmentPartKinds.Sandbox);
        Desktops = new(this, EnvironmentPartKinds.Desktop);
        Services = new(this, EnvironmentPartKinds.Service);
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

    /// <summary>What it offers now: what it was declared with and what was created since.</summary>
    public EnvironmentFeatures Features => Volatile.Read(ref _features) ?? _environment.Features;

    /// <summary>What it was declared with.</summary>
    internal EnvironmentFeatures Declared => _environment.Features;

    /// <summary>Its sandboxes. One that is created here can be used at once by an agent or a run that names it.</summary>
    public RuntimeEnvironmentParts<SandboxDefinition> Sandboxes { get; }

    /// <summary>Its desktops.</summary>
    public RuntimeEnvironmentParts<DesktopDefinition> Desktops { get; }

    /// <summary>Its services, such as a database.</summary>
    public RuntimeEnvironmentParts<ServiceDefinition> Services { get; }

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

    private AgentEnvironmentSettings SettingsFor(AgentConfig? agent, IReadOnlyList<string> needs, AgentRunConfig? run) =>
        EnvironmentSettings.ForRun(EnvironmentSettings.WithNeeds(agent?.Environment, needs, Declared), run);

    /// <summary>Gives one run the access its agent has, as the capabilities tools read.</summary>
    /// <param name="capabilities">Where tools find it.</param>
    /// <param name="thread">The run's thread; null when it has none.</param>
    /// <param name="agent">The agent.</param>
    /// <param name="needs">The features its harnesses cannot work without.</param>
    /// <param name="run">The run's own settings.</param>
    /// <param name="cancellationToken">Stops waiting for the sandbox.</param>
    /// <returns>
    /// That the run works here, to be disposed when it ends, and an event for each part, the sandbox included, that is not the one the thread's
    /// last run with these settings had.
    /// </returns>
    internal async ValueTask<(EnvironmentUse Use, IReadOnlyList<EnvironmentPartReplacedEvent> Replaced)> BindAsync(
        IRuntimeCapabilityRegistry capabilities, ThreadKey? thread, AgentConfig? agent, IReadOnlyList<string> needs, AgentRunConfig? run,
        CancellationToken cancellationToken)
    {
        var settings = SettingsFor(agent, needs, run);
        var use = Use(settings, $"agent '{agent?.Name}'" + (thread is { } on ? $" on thread '{on.ThreadId}' of session '{on.SessionId}'" : ""));
        try
        {
            var replaced = await BindAsync(capabilities, thread, settings, cancellationToken).ConfigureAwait(false);
            capabilities.Set(use);
            return (use, replaced);
        }
        catch
        {
            use.Dispose();
            throw;
        }
    }

    private async ValueTask<IReadOnlyList<EnvironmentPartReplacedEvent>> BindAsync(
        IRuntimeCapabilityRegistry capabilities, ThreadKey? thread, AgentEnvironmentSettings settings, CancellationToken cancellationToken)
    {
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
        var (access, workspace, process) = await StartingAsync(() => bound.GetAsync(settings, cancellationToken), cancellationToken).ConfigureAwait(false);
        capabilities.Set(access);
        if (workspace is not null) capabilities.Set(workspace);
        if (process is not null) capabilities.Set(process);

        if (thread is not { } key || !GrantsSomething(access))
            return [];
        ForgetIdle();
        List<EnvironmentPartReplacedEvent> replaced = [];
        var used = new LastUsed((access.Commands?.Target, access.Files?.Content), access.Desktop, null, access.Services.Select(static service => new LastService(service, null)).ToArray(), _time.GetTimestamp());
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

            var services = used.Services.ToArray();
            for (var index = 0; index < services.Length; index++)
            {
                var name = services[index].Service.Name;
                if (last.Services.FirstOrDefault(service => service.Service.Name == name)?.LastOpened is not { } opened)
                    continue;
                if (await opened.IsRunningAsync(cancellationToken).ConfigureAwait(false))
                    services[index] = new(services[index].Service, opened);
                else
                    Replaced(EnvironmentPartKinds.Service, name);
            }

            used = used with { Services = services };
        }

        _lastUsed[(key, settings)] = used;
        return replaced;

        void Replaced(string kind, string name) =>
            replaced.Add(new() { EnvironmentId = bound.SessionId, EnvironmentName = Name, PartKind = kind, PartName = name });
    }

    /// <summary>Starts a program that works for an agent with these settings, in a sandbox of its own.</summary>
    internal async ValueTask<IAgentCompanion> StartCompanionAsync(
        AgentEnvironmentSettings settings, AgentCompanionRequest request, CancellationToken cancellationToken)
    {
        IEnvironmentSession session;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { session = await OpenLockedAsync(cancellationToken).ConfigureAwait(false); }
        finally { _gate.Release(); }

        if (session is not IAgentCompanionHost host)
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.FeatureMissing, $"Environment '{Name}' cannot run programs beside an agent, which '{request.Name}' would be.");
        return await StartingAsync(() => host.StartCompanionAsync(settings, request, cancellationToken), cancellationToken).ConfigureAwait(false);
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
        IRuntimeCapabilityRegistry capabilities, AgentConfig? agent, IReadOnlyList<string> needs, AgentRunConfig? run, CancellationToken cancellationToken)
    {
        if (!capabilities.TryGet<IAgentEnvironmentAccess>(out var used) || !GrantsSomething(used))
            return;
        if (used.Desktop?.Opened is { } desktop && !await desktop.IsRunningAsync(cancellationToken).ConfigureAwait(false))
            throw new AgentEnvironmentException(EnvironmentErrorCodes.Lost,
                $"Desktop '{desktop.Name}' ended while the agent worked on it. The next run gets a new one.");
        foreach (var service in used.Services)
            if (service.Opened && !await service.IsRunningAsync(cancellationToken).ConfigureAwait(false))
                throw new AgentEnvironmentException(EnvironmentErrorCodes.Lost,
                    $"Service '{service.Name}' ended while the agent worked with it. The next run gets a new one.");
        if ((used.Files ?? (object?)used.Commands) is null)
            return;
        Exception? reason = null;
        if (Volatile.Read(ref _session) is { } session)
        {
            try
            {
                var now = await session.ForAgentAsync(SettingsFor(agent, needs, run), cancellationToken).ConfigureAwait(false);
                if (Equals(now.Commands?.Target, used.Commands?.Target) && Equals(now.Files?.Content, used.Files?.Content))
                    return;
            }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                // One that was deleted is missing, and one that ended is listed as failed, also when no other could be started. Otherwise nobody
                // knows whether it still is there.
                if (session.Health is { State: not EnvironmentHealthState.Closed } health && error is not AgentEnvironmentException { Code: EnvironmentErrorCodes.Lost or EnvironmentErrorCodes.PartMissing } &&
                    !health.Failed.Any(failed => failed.Part == new EnvironmentPartRef(EnvironmentPartKinds.Sandbox, used.Sandbox)))
                    throw new AgentEnvironmentException(EnvironmentErrorCodes.StartFailed,
                        $"Sandbox '{used.Sandbox}' does not answer any more: {error.Message}", error);
                reason = error;
            }
        }

        throw new AgentEnvironmentException(EnvironmentErrorCodes.Lost,
            $"Sandbox '{used.Sandbox}' ended while the agent worked in it. The next run gets a new one.", reason);
    }

    private static bool GrantsSomething(IAgentEnvironmentAccess access) => (access.Files ?? access.Commands ?? (object?)access.Desktop) is not null || access.Services.Count > 0;

    /// <summary>What a thread's last run had.</summary>
    /// <param name="OpenedBefore">The desktop an earlier run opened, when the last one did not.</param>
    /// <param name="Services">The services it was given.</param>
    /// <param name="At">When that run began.</param>
    private sealed record LastUsed(
        (object? Target, object? Content) Sandbox, IAgentDesktop? Desktop, IOpenDesktop? OpenedBefore, IReadOnlyList<LastService> Services, long At);

    /// <param name="OpenedBefore">The one an earlier run opened, when the last one did not.</param>
    private sealed record LastService(IAgentService Service, IAgentService? OpenedBefore)
    {
        internal IAgentService? LastOpened => Service.Opened ? Service : OpenedBefore;
    }

    private async ValueTask<IEnvironmentSession> OpenLockedAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_closed, typeof(AgentRuntime));
        if (_session is { } open && open.Health.State != EnvironmentHealthState.Closed)
            return open;
        await EndLockedAsync().ConfigureAwait(false);
        var session = await StartingAsync(
            () => _environment.OpenAsync(new EnvironmentOpenRequest { RuntimeId = _runtimeId }, cancellationToken), cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (var (part, definition) in _created)
                await ManagerOf(session).CreateAsync(part.Name, definition, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        Volatile.Write(ref _session, session);
        return session;
    }

    /// <summary>Gives what an environment throws while it starts a code, so that nobody takes it for a failure of the agent. What has one keeps it.</summary>
    private async ValueTask<T> StartingAsync<T>(Func<ValueTask<T>> start, CancellationToken cancellationToken)
    {
        try { return await start().ConfigureAwait(false); }
        // Who only starts has lost nothing yet: that is for the run that worked in it.
        catch (Exception error) when (error is not AgentEnvironmentException { Code: not EnvironmentErrorCodes.Lost } && !cancellationToken.IsCancellationRequested)
        {
            throw new AgentEnvironmentException(EnvironmentErrorCodes.StartFailed, $"Environment '{Name}' did not start: {error.Message}", error);
        }
    }

    private async ValueTask EndLockedAsync()
    {
        _bound.Clear();
        if (Interlocked.Exchange(ref _session, null) is { } session)
            await session.DisposeAsync().ConfigureAwait(false);
    }

    // The object the application gave says what it is; not every environment can be changed.
    private IEnvironmentManager ManagerOf(IEnvironmentSession session) => session as IEnvironmentManager ?? throw new AgentEnvironmentException(
        EnvironmentErrorCodes.FeatureMissing, $"Nothing can be added to environment '{Name}' while it is open.");

    internal async ValueTask CreateAsync(EnvironmentPartRef part, EnvironmentPartDefinition definition, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var manager = ManagerOf(await OpenLockedAsync(cancellationToken).ConfigureAwait(false));
            await manager.CreateAsync(part.Name, definition, cancellationToken).ConfigureAwait(false);
            _created.Add(part, definition);
            Volatile.Write(ref _features, manager.Features);
        }
        finally { _gate.Release(); }
    }

    internal async ValueTask RestartAsync(EnvironmentPartRef part, CancellationToken cancellationToken) =>
        // Ending a part can take long, and other agents' runs must not wait for it.
        await (await ManagerAsync(cancellationToken).ConfigureAwait(false)).RestartAsync(part, cancellationToken).ConfigureAwait(false);

    internal async ValueTask DeleteAsync(EnvironmentPartRef part, bool force, CancellationToken cancellationToken)
    {
        var manager = await ManagerAsync(cancellationToken).ConfigureAwait(false);
        lock (_uses)
        {
            var users = _uses.Where(use => use.Parts.Contains(part)).Select(static use => use.By).ToArray();
            if (users.Length > 0 && !force)
                throw InUse($"The {part.Kind} '{part.Name}'", users);
            _deleting.Add(part);
        }

        try { await manager.DeleteAsync(part, cancellationToken).ConfigureAwait(false); }
        finally
        {
            // It is gone, also when it did not close cleanly.
            if (manager.Features[FeatureOf(part.Kind)]?.Parts.Any(left => left.Name == part.Name) != true)
            {
                await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                try
                {
                    _created.Remove(part);
                    Volatile.Write(ref _features, manager.Features);
                }
                finally { _gate.Release(); }
            }

            lock (_uses)
                _deleting.Remove(part);
        }
    }

    internal IReadOnlyList<RuntimeEnvironmentPart> List(string kind)
    {
        var declared = _environment.Features[FeatureOf(kind)]?.Parts.Select(static part => part.Name).ToHashSet(StringComparer.Ordinal) ?? [];
        lock (_uses)
            return (Features[FeatureOf(kind)]?.Parts ?? []).Select(part => new RuntimeEnvironmentPart(
                part.Name, declared.Contains(part.Name), _uses.Any(use => use.Parts.Contains(new(kind, part.Name))), part.Facts)).ToArray();
    }

    /// <summary>Refuses new users and names those there are, unless <paramref name="force"/>.</summary>
    internal void Retire(bool force)
    {
        lock (_uses)
        {
            if (_uses.Count > 0 && !force)
                throw InUse($"Environment '{Name}'", _uses.Select(static use => use.By));
            _retired = true;
        }
    }

    private async ValueTask<IEnvironmentManager> ManagerAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try { return ManagerOf(await OpenLockedAsync(cancellationToken).ConfigureAwait(false)); }
        finally { _gate.Release(); }
    }

    private static string FeatureOf(string kind) => kind switch
    {
        EnvironmentPartKinds.Desktop => EnvironmentFeatureIds.Desktop,
        EnvironmentPartKinds.Service => EnvironmentFeatureIds.Services,
        _ => EnvironmentFeatureIds.Commands,
    };

    private static AgentEnvironmentException InUse(string what, IEnumerable<string> users) => new(
        EnvironmentErrorCodes.PartInUse, $"{what} is in use by {string.Join(", ", users.Distinct().Order(StringComparer.Ordinal))}. Wait for it, or delete by force, which ends its work.");

    internal EnvironmentUse Use(AgentEnvironmentSettings settings, string by)
    {
        List<EnvironmentPartRef> parts = [new(EnvironmentPartKinds.Sandbox, settings.Sandbox ?? EnvironmentPartNames.Default)];
        if (settings.Desktop?.Name is { } desktop)
            parts.Add(new(EnvironmentPartKinds.Desktop, desktop));
        parts.AddRange((settings.Services ?? []).Select(static service => new EnvironmentPartRef(EnvironmentPartKinds.Service, service)));
        return Use(new EnvironmentUse(this, parts, by));
    }

    internal EnvironmentUse Use(EnvironmentUse use)
    {
        lock (_uses)
        {
            if (_retired)
                throw new AgentEnvironmentException(EnvironmentErrorCodes.PartMissing, $"Environment '{Name}' was removed.");
            if (use.Parts.FirstOrDefault(_deleting.Contains) is { Name: not null } deleting)
                throw new AgentEnvironmentException(EnvironmentErrorCodes.PartMissing, $"The {deleting.Kind} '{deleting.Name}' is being deleted.");
            _uses.Add(use);
            return use;
        }
    }

    internal void Leave(EnvironmentUse use)
    {
        lock (_uses)
            _uses.Remove(use);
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
                        Programs = commands.Programs,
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
