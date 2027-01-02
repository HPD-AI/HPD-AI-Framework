namespace HPD.Environment.Runtime;

using System.Collections.Concurrent;
using HPD.Environment.Contracts;

internal sealed class ProvisionedEnvironmentSession(
    ProvisionedEnvironment environment,
    IReadOnlyDictionary<string, FolderDefinition> folders,
    IReadOnlyDictionary<string, SandboxDefinition> declaredSandboxes,
    IReadOnlyDictionary<string, DesktopDefinition> declaredDesktops,
    IReadOnlyDictionary<string, ServiceDefinition> declaredServices) : IEnvironmentSession, IEnvironmentManager, IAgentCompanionHost
{
    private static readonly SandboxDefinition DefaultSandbox = new();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ProvisionedPlace _place = environment.CreatePlace();
    private readonly Dictionary<Rights, Slot> _units = [];
    private readonly HashSet<Companion> _companions = [];

    // Replaced as a whole under the gate, and read without it.
    private volatile IReadOnlyDictionary<string, SandboxDefinition> _sandboxes = declaredSandboxes;
    private volatile IReadOnlyDictionary<string, PartSlot<DesktopDefinition, OpenDesktop>> _desktops =
        declaredDesktops.ToDictionary(
            static desktop => desktop.Key, static desktop => new PartSlot<DesktopDefinition, OpenDesktop>(desktop.Value), StringComparer.Ordinal);
    private volatile IReadOnlyDictionary<string, PartSlot<ServiceDefinition, OpenService>> _services =
        declaredServices.ToDictionary(
            static service => service.Key, static service => new PartSlot<ServiceDefinition, OpenService>(service.Value), StringComparer.Ordinal);

    /// <summary>What failed, by the rights of a sandbox or the kind and name of another part.</summary>
    private readonly ConcurrentDictionary<object, EnvironmentPartHealth> _failed = [];

    /// <summary>The rights of sandboxes that were restarted and have no new one yet.</summary>
    private readonly ConcurrentDictionary<Rights, byte> _restarted = [];
    private bool _closed;

    public string Id { get; } = Guid.NewGuid().ToString("N");

    /// <summary>As of the last time an agent asked for access.</summary>
    public EnvironmentHealth Health =>
        Volatile.Read(ref _closed) ? EnvironmentHealth.Closed
        : _failed.IsEmpty ? EnvironmentHealth.Ready
        : new EnvironmentHealth(EnvironmentHealthState.Degraded) { Failed = [.. _failed.Values.Distinct()] };

    public async ValueTask<IAgentEnvironmentAccess> ForAgentAsync(
        AgentEnvironmentSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        while (true)
        {
            var sandbox = SandboxOf(settings.Sandbox ?? EnvironmentPartNames.Default);
            var (rights, commands) = Resolve(settings, sandbox);
            var desktop = DesktopFor(settings, sandbox, rights);
            var services = ServicesFor(settings);
            if (rights.Folders.Count == 0 && !commands)
                return new Access(rights.Sandbox, null, null, desktop, services);

            if (await SlotAsync(rights, sandbox, cancellationToken).ConfigureAwait(false) is not { } slot)
                continue;
            await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed), this);
                if (slot.Abandoned)
                    continue;
                if (slot.Unit is { } unit && await unit.Sandbox.FindEndAsync(cancellationToken).ConfigureAwait(false) is { } reason)
                {
                    _failed[rights] = new(new(EnvironmentPartKinds.Sandbox, rights.Sandbox), reason);
                    slot.Unit = null;
                    // What still can be saved from it is; the rest is gone, and so may be the means to clean up.
                    try { await unit.DisposeAsync().ConfigureAwait(false); }
                    catch (AggregateException) { }
                }

                var ended = _failed.GetValueOrDefault(rights)?.Message ?? (_restarted.ContainsKey(rights) ? "It was restarted." : null);
                try { slot.Unit ??= await OpenUnitAsync(rights, sandbox, slot, cancellationToken).ConfigureAwait(false); }
                catch (Exception error) when (ended is not null && !cancellationToken.IsCancellationRequested)
                {
                    // Who worked in it is told here: another agent that gets one started takes it off the list of what failed.
                    throw new AgentEnvironmentException(
                        EnvironmentErrorCodes.Lost, $"Sandbox '{rights.Sandbox}' ended ({ended}), and no other could be started: {error.Message}", error);
                }
                _failed.TryRemove(rights, out _);
                _restarted.TryRemove(rights, out _);
                return Grant(rights.Sandbox, slot.Unit.Sandbox, commands, environment.AllowsEscape, desktop, services);
            }
            finally
            {
                slot.Gate.Release();
            }
        }
    }

    private async Task<ProvisionedUnit> OpenUnitAsync(Rights rights, SandboxDefinition sandbox, Slot slot, CancellationToken cancellationToken)
    {
        try
        {
            return await environment.OpenUnitAsync(
                _place,
                Granted(rights),
                NotGranted(rights),
                rights.Internet,
                sandbox.Programs,
                cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            // Nothing was opened, so it must not keep an agent with other rights out.
            slot.Abandoned = true;
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                if (_units.TryGetValue(rights, out var listed) && listed == slot)
                    _units.Remove(rights);
            }
            finally { _gate.Release(); }

            if (IsRefusal(error))
                throw NotEnforceable(error);
            throw;
        }
    }

    private static bool IsRefusal(Exception error) => error is NotSupportedException or SandboxRequestException or SandboxCapabilityAdmissionException;

    private static AgentEnvironmentException NotEnforceable(Exception error) => new(
        EnvironmentErrorCodes.LimitNotEnforceable, $"The environment cannot enforce these settings: {error.Message}", error);

    public async ValueTask<IAgentCompanion> StartCompanionAsync(
        AgentEnvironmentSettings settings, AgentCompanionRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(request);
        if (request.Command.Count == 0 || string.IsNullOrWhiteSpace(request.Command[0]))
            throw new ArgumentException($"'{request.Name}' has no command.", nameof(request));
        var sandbox = SandboxOf(settings.Sandbox ?? EnvironmentPartNames.Default);
        var (rights, _) = Resolve(settings, sandbox, companion: true);
        var companion = new Companion(this, request.Name, rights.Sandbox);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (SandboxOf(rights.Sandbox) != sandbox)
                throw Missing(EnvironmentPartKinds.Sandbox, rights.Sandbox, _sandboxes.Keys.Prepend(EnvironmentPartNames.Default));
            _companions.Add(companion);
        }
        finally { _gate.Release(); }

        try
        {
            await companion.StartAsync(() => environment.OpenCompanionAsync(
                _place, Granted(rights), NotGranted(rights), rights.Internet, sandbox.Programs, request, cancellationToken)).ConfigureAwait(false);
            return companion;
        }
        catch (Exception error)
        {
            await companion.DisposeAsync().ConfigureAwait(false);
            if (error is SandboxRequestException { Code: SandboxErrorCodes.ProcessNotReady })
                throw new AgentEnvironmentException(EnvironmentErrorCodes.CompanionFailed, $"'{request.Name}' did not start: {error.Message}", error);
            if (IsRefusal(error))
                throw NotEnforceable(error);
            throw;
        }
    }

    /// <summary>Ends the program in it, and is not started again.</summary>
    private sealed class Companion(ProvisionedEnvironmentSession session, string name, string sandbox) : IAgentCompanion
    {
        private readonly SemaphoreSlim _gate = new(1, 1);
        private ProvisionedUnit? _unit;
        private Stream? _pipe;
        private string? _reason;
        private bool _ended;

        public string Sandbox => sandbox;
        public Stream Pipe => _pipe ?? throw new InvalidOperationException($"'{name}' was not started.");

        public async Task StartAsync(Func<Task<ProvisionedUnit>> open)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (!_ended)
                {
                    _unit = await open().ConfigureAwait(false);
                    _pipe = _unit.Sandbox.OpenPipe(ProvisionedEnvironment.CompanionProcess);
                }
            }
            finally { _gate.Release(); }

            // Who ends it while it starts waits for the gate, so it is seen here or there.
            if (Volatile.Read(ref _ended))
                throw new AgentEnvironmentException(EnvironmentErrorCodes.Lost, $"The sandbox of '{name}' was ended while it started.");
        }

        public async ValueTask<string?> FindEndAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref _ended) || _unit is not { } unit)
                return _reason ?? $"'{name}' was ended.";
            return EndOf(unit) ?? await unit.Sandbox.FindEndAsync(cancellationToken).ConfigureAwait(false);
        }

        private string? EndOf(ProvisionedUnit unit) =>
            unit.Sandbox.LongRunning?.Processes.SingleOrDefault() is { State: SandboxProcessState.Failed or SandboxProcessState.Stopped } status
                ? $"'{name}' {status.Message ?? "ended"}" : null;

        public async ValueTask DisposeAsync()
        {
            await session._gate.WaitAsync().ConfigureAwait(false);
            try { session._companions.Remove(this); }
            finally { session._gate.Release(); }

            List<Exception> failures = [];
            await EndAsync(failures).ConfigureAwait(false);
            if (failures.Count > 0)
                throw new AggregateException($"'{name}' did not close cleanly.", failures);
        }

        /// <summary>Who starts it finishes first, so that what was started is closed too.</summary>
        public async ValueTask EndAsync(List<Exception> failures)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_ended)
                    return;
                // Who closes one that ended by itself can still ask why.
                _reason = _unit is { } running ? EndOf(running) : null;
                Volatile.Write(ref _ended, true);
                if (_unit is { } unit)
                    await unit.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error) { failures.Add(error); }
            finally { _gate.Release(); }
        }
    }

    private GrantedFolder[] Granted(Rights rights) =>
        rights.Folders.Select(folder => new GrantedFolder(folder.Key, folders[folder.Key], folder.Value)).ToArray();

    private FolderDefinition[] NotGranted(Rights rights) =>
        folders.Where(folder => !rights.Folders.ContainsKey(folder.Key)).Select(folder => folder.Value).ToArray();

    /// <summary>The running part in the slot, started when it is not running.</summary>
    private async ValueTask<TOpen> OpenAsync<TDefinition, TOpen>(
        string name, PartSlot<TDefinition, TOpen> slot, Func<ProvisionedPlace, string, TDefinition, CancellationToken, Task<TOpen>> start,
        CancellationToken cancellationToken)
        where TDefinition : EnvironmentPartDefinition where TOpen : class, IOpenPart
    {
        var part = new EnvironmentPartRef(slot.Definition.Kind, name);
        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed), this);
            if (slot.Deleted)
                throw new AgentEnvironmentException(EnvironmentErrorCodes.PartMissing, $"The {part.Kind} '{name}' was deleted.");
            if (slot.Open is { } running)
            {
                if (await running.FindEndAsync(cancellationToken).ConfigureAwait(false) is not { } reason)
                    return running;
                _failed[part] = new(part, reason);
                slot.Open = null;
                // What is left of it may not close any more.
                try { await running.DisposeAsync().ConfigureAwait(false); }
                catch (AggregateException) { }
            }

            try { slot.Open = await start(_place, name, slot.Definition, cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                _failed[part] = new(part, error.Message);
                throw;
            }

            _failed.TryRemove(part, out _);
            return slot.Open;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    public EnvironmentFeatures Features => environment.Describe(
        _sandboxes,
        _desktops.ToDictionary(static desktop => desktop.Key, static desktop => desktop.Value.Definition, StringComparer.Ordinal),
        _services.ToDictionary(static service => service.Key, static service => service.Value.Definition, StringComparer.Ordinal));

    public async ValueTask CreateAsync(string name, EnvironmentPartDefinition part, CancellationToken cancellationToken = default)
    {
        EnvironmentPartNames.Validate(name);
        ArgumentNullException.ThrowIfNull(part);
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            switch (part)
            {
                case SandboxDefinition sandbox:
                    if (name == EnvironmentPartNames.Default || _sandboxes.ContainsKey(name))
                        throw Exists();
                    environment.CheckCreated(name, sandbox);
                    _sandboxes = With(_sandboxes, name, sandbox);
                    break;
                case DesktopDefinition desktop:
                    if (_desktops.ContainsKey(name))
                        throw Exists();
                    environment.CheckCreated(name, desktop, _desktops.Select(static other => KeyValuePair.Create(other.Key, other.Value.Definition)));
                    _desktops = With(_desktops, name, new(desktop));
                    break;
                case ServiceDefinition service:
                    if (_services.ContainsKey(name))
                        throw Exists();
                    environment.CheckCreated(name, service);
                    _services = With(_services, name, new(service));
                    break;
                default:
                    throw Fixed(part.Kind);
            }
        }
        finally
        {
            _gate.Release();
        }

        AgentEnvironmentException Exists() => new(EnvironmentErrorCodes.PartExists, $"There already is a {part.Kind} named '{name}'.");
    }

    public ValueTask RestartAsync(EnvironmentPartRef part, CancellationToken cancellationToken = default) =>
        EndAsync(part, delete: false, cancellationToken);

    public ValueTask DeleteAsync(EnvironmentPartRef part, CancellationToken cancellationToken = default) =>
        EndAsync(part, delete: true, cancellationToken);

    private async ValueTask EndAsync(EnvironmentPartRef part, bool delete, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(part.Name);
        KeyValuePair<Rights, Slot>[] slots = [];
        Companion[] companions = [];
        IPartSlot? other = null;
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            switch (part.Kind)
            {
                case EnvironmentPartKinds.Sandbox:
                    SandboxOf(part.Name);
                    if (delete)
                    {
                        RefuseDeclared(part.Name == EnvironmentPartNames.Default || declaredSandboxes.ContainsKey(part.Name));
                        _sandboxes = Without(_sandboxes, part.Name);
                    }

                    slots = _units.Where(unit => unit.Key.Sandbox == part.Name).ToArray();
                    companions = _companions.Where(companion => companion.Sandbox == part.Name).ToArray();
                    _companions.ExceptWith(companions);
                    foreach (var (rights, slot) in slots)
                    {
                        _units.Remove(rights);
                        // Who worked in one that ended has lost it, also when somebody restarts it.
                        if ((_failed.TryRemove(rights, out _) || slot.Unit is not null) && !delete)
                            _restarted[rights] = 0;
                    }

                    if (delete)
                    {
                        foreach (var rights in _restarted.Keys.Where(rights => rights.Sandbox == part.Name))
                            _restarted.TryRemove(rights, out _);
                    }

                    break;
                case EnvironmentPartKinds.Desktop:
                    _desktops = Taken(_desktops, declaredDesktops.ContainsKey(part.Name));
                    break;
                case EnvironmentPartKinds.Service:
                    _services = Taken(_services, declaredServices.ContainsKey(part.Name));
                    break;
                default:
                    throw Fixed(part.Kind);
            }
        }
        finally
        {
            _gate.Release();
        }

        // Nothing leads to them any more, so they are ended whatever happens to the caller.
        List<Exception> failures = [];
        foreach (var companion in companions)
            await companion.EndAsync(failures).ConfigureAwait(false);
        foreach (var (_, slot) in slots)
        {
            await slot.Gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                slot.Abandoned = true;
                await CloseAsync(slot, failures).ConfigureAwait(false);
            }
            finally { slot.Gate.Release(); }
        }

        if (other is not null)
            await other.CloseAsync(delete, failures).ConfigureAwait(false);

        if (failures.Count > 0)
            throw new AggregateException($"The {part.Kind} '{part.Name}' did not close cleanly.", failures);

        IReadOnlyDictionary<string, TSlot> Taken<TSlot>(IReadOnlyDictionary<string, TSlot> parts, bool declared) where TSlot : IPartSlot
        {
            if (!parts.TryGetValue(part.Name, out var slot))
                throw Missing(part.Kind, part.Name, parts.Keys);
            if (delete)
                RefuseDeclared(declared);
            other = slot;
            _failed.TryRemove(part, out _);
            return delete ? Without(parts, part.Name) : parts;
        }

        void RefuseDeclared(bool declared)
        {
            if (declared)
                throw new AgentEnvironmentException(
                    EnvironmentErrorCodes.PartDeclared, $"The {part.Kind} '{part.Name}' was declared in code, so it stays while the application runs.");
        }
    }

    private static AgentEnvironmentException Fixed(string kind) => new(
        EnvironmentErrorCodes.FeatureMissing,
        $"A {kind} cannot be changed while the environment is open. " + (kind == EnvironmentPartKinds.Folder
            ? "Add another environment that has the folder."
            : kind == EnvironmentPartKinds.Program ? "Declare it in code, or add another environment that has it."
            : "Sandboxes, desktops and services can."));

    private static Dictionary<string, T> With<T>(IReadOnlyDictionary<string, T> parts, string name, T part) =>
        new(parts, StringComparer.Ordinal) { [name] = part };

    private static Dictionary<string, T> Without<T>(IReadOnlyDictionary<string, T> parts, string name)
    {
        var left = new Dictionary<string, T>(parts, StringComparer.Ordinal);
        left.Remove(name);
        return left;
    }

    /// <summary>Ends the sandbox in the slot. The caller holds its gate.</summary>
    private static async ValueTask CloseAsync(Slot slot, List<Exception> failures)
    {
        try
        {
            if (slot.Unit is { } unit)
                await unit.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error) { failures.Add(error); }
        finally { slot.Unit = null; }
    }

    public async ValueTask DisposeAsync()
    {
        Slot[] slots;
        Companion[] companions;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_closed)
                return;
            Volatile.Write(ref _closed, true);
            slots = [.. _units.Values];
            _units.Clear();
            companions = [.. _companions];
            _companions.Clear();
        }
        finally
        {
            _gate.Release();
        }

        List<Exception> failures = [];
        foreach (var companion in companions)
            await companion.EndAsync(failures).ConfigureAwait(false);
        foreach (var slot in _desktops.Values.Concat<IPartSlot>(_services.Values))
            await slot.CloseAsync(delete: false, failures).ConfigureAwait(false);

        foreach (var slot in slots)
        {
            // An agent that is opening this unit finishes first, so that what it opened is closed too.
            await slot.Gate.WaitAsync().ConfigureAwait(false);
            try { await CloseAsync(slot, failures).ConfigureAwait(false); }
            finally { slot.Gate.Release(); }
        }

        if (failures.Count > 0)
            throw new AggregateException("The environment did not close cleanly.", failures);
    }

    /// <summary>The slot of these rights; null when the sandbox is not the one they were worked out from any more.</summary>
    private async Task<Slot?> SlotAsync(Rights rights, SandboxDefinition sandbox, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (SandboxOf(rights.Sandbox) != sandbox)
                return null;
            if (_units.TryGetValue(rights, out var slot))
                return slot;
            _units.Add(rights, slot = new Slot());
            return slot;
        }
        finally
        {
            _gate.Release();
        }
    }

    private SandboxDefinition SandboxOf(string name) =>
        name == EnvironmentPartNames.Default ? DefaultSandbox
        : _sandboxes.TryGetValue(name, out var sandbox) ? sandbox
        : throw Missing("sandbox", name, _sandboxes.Keys.Prepend(EnvironmentPartNames.Default));

    /// <summary>The lesser of what the agent asks for and what the sandbox has.</summary>
    /// <param name="companion">For a program beside the agent, which runs whether or not the agent has commands.</param>
    private (Rights Rights, bool Commands) Resolve(AgentEnvironmentSettings settings, SandboxDefinition sandbox, bool companion = false)
    {
        var granted = new SortedDictionary<string, FolderAccess>(StringComparer.Ordinal);
        if (settings.Files is null or { Every: not null })
        {
            var every = settings.Files?.Every ?? FolderAccess.ReadWrite;
            if (settings.Files is not null && every != FolderAccess.None && folders.Count == 0)
                throw new AgentEnvironmentException(
                    EnvironmentErrorCodes.FeatureMissing, "The agent uses files, but this runtime's environment has no folder.");
            if (every != FolderAccess.None)
            {
                foreach (var (name, folder) in folders)
                    Grant(name, folder.ReadOnly ? FolderAccess.ReadOnly : every);
            }
        }
        else
        {
            foreach (var (name, access) in settings.Files.Folders)
            {
                if (!folders.TryGetValue(name, out var folder))
                    throw Missing("folder", name, folders.Keys);
                if (access == FolderAccess.ReadWrite && folder.ReadOnly)
                    throw new AgentEnvironmentException(
                        EnvironmentErrorCodes.FeatureMissing, $"The agent asks to write to folder '{name}', which is read-only here.");
                Grant(name, access);
            }
        }

        // An environment without folders can still run commands; an agent that was refused every folder cannot.
        bool refusedFiles = settings.Files is { GrantsNothing: true };
        if (refusedFiles && settings.Commands == true && !companion)
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.SettingsInvalid, "The agent has commands but no files, and a command can read files.");
        bool commands = companion || (settings.Commands ?? !refusedFiles);
        bool blocked = settings.Internet == AgentInternetAccess.Blocked;
        if (blocked && commands && !environment.CanBlockInternet)
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.LimitNotEnforceable, "The agent may not use the internet, and this environment cannot keep a command from it.");
        // Without commands nothing can use the internet, so such an agent shares the unit that has none.
        var internet = (blocked || !commands) && environment.CanBlockInternet
            ? SandboxInternet.Blocked
            : environment.InternetOf(sandbox);
        return (new Rights(settings.Sandbox ?? EnvironmentPartNames.Default, granted, internet), commands);

        void Grant(string folder, FolderAccess access)
        {
            if (access != FolderAccess.None && sandbox.Folders?.Contains(folder) != false)
                granted.Add(folder, sandbox.ReadOnly ? FolderAccess.ReadOnly : access);
        }
    }

    private AgentDesktop? DesktopFor(AgentEnvironmentSettings settings, SandboxDefinition sandbox, Rights rights)
    {
        if (settings.Desktop?.Name is not { } name)
            return null;
        var desktops = _desktops;
        if (desktops.Count == 0)
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.FeatureMissing, "The agent uses a desktop, but this runtime's environment has none.");
        if (!desktops.TryGetValue(name, out var slot))
            throw Missing("desktop", name, desktops.Keys);

        // Everything on a screen is within reach of who can use it, so a limit on files or the internet must hold for the desktop too.
        foreach (string folder in environment.FoldersOf(slot.Definition))
        {
            var most = folders[folder].ReadOnly ? FolderAccess.ReadOnly : FolderAccess.ReadWrite;
            if (rights.Folders.GetValueOrDefault(folder) < most)
                throw Bypassed($"folder '{folder}'");
        }

        var internet = environment.InternetOfDesktops;
        if (internet.Mode != NetworkEgressMode.Blocked && (settings.Internet == AgentInternetAccess.Blocked ||
            sandbox.Internet is { } allowed && allowed.Mode != NetworkEgressMode.Unrestricted && !allowed.Equals(internet)))
            throw Bypassed("the internet");
        return new AgentDesktop(this, name, slot);

        AgentEnvironmentException Bypassed(string what) => new(
            EnvironmentErrorCodes.LimitNotEnforceable,
            $"The agent's settings or its sandbox limit its access to {what}, but desktop '{name}' has more, and an agent can use everything on its desktop.");
    }

    private IReadOnlyList<IAgentService> ServicesFor(AgentEnvironmentSettings settings)
    {
        var known = _services;
        return settings.Services is not { Count: > 0 } names ? [] : names.Select(name => known.TryGetValue(name, out var slot)
            ? new AgentService(this, name, slot)
            : throw Missing(EnvironmentPartKinds.Service, name, known.Keys)).ToArray();
    }

    private static AgentEnvironmentException Missing(string kind, string name, IEnumerable<string> known)
    {
        string names = string.Join(", ", known.Order(StringComparer.Ordinal));
        return new(EnvironmentErrorCodes.PartMissing,
            $"There is no {kind} named '{name}'. " + (names.Length == 0 ? $"The environment has no {kind}." : $"There is: {names}."));
    }

    internal static IAgentEnvironmentAccess Grant(
        string name, ProvisionedSandbox sandbox, bool commands, bool escape, IAgentDesktop? desktop, IReadOnlyList<IAgentService> services) => new Access(
        name,
        sandbox.Folders is { } workspace
            ? new EnvironmentFileAccess
            {
                Store = workspace.Files,
                Paths = workspace.Paths,
                WorkingDirectory = workspace.WorkingDirectory,
                Folders = workspace.Roots,
                Content = workspace.Content,
            }
            : null,
        commands
            ? new EnvironmentCommandAccess
            {
                Processes = new GrantedProcessProvider(
                    sandbox.Processes,
                    sandbox.Target,
                    sandbox.Isolation,
                    sandbox.Folders is { } folders ? folders.Paths.ToExecutionPath(folders.WorkingDirectory).Value : null,
                    escape),
                Target = sandbox.Target,
                Isolation = sandbox.Isolation,
                EnforcementLocation = sandbox.EnforcementLocation,
                Platform = sandbox.Platform,
                Programs = sandbox.Programs,
                EscapeAllowed = escape,
            }
            : null,
        desktop,
        services);

    private sealed record Access(
        string Sandbox, EnvironmentFileAccess? Files, EnvironmentCommandAccess? Commands, IAgentDesktop? Desktop,
        IReadOnlyList<IAgentService> Services) : IAgentEnvironmentAccess;

    private sealed class AgentDesktop(
        ProvisionedEnvironmentSession session, string name, PartSlot<DesktopDefinition, OpenDesktop> slot) : IAgentDesktop
    {
        private OpenDesktop? _opened;

        public string Name => name;
        public IReadOnlyList<DesktopApp> Apps => slot.Definition.Apps;
        public IOpenDesktop? Opened => Volatile.Read(ref _opened);
        public IOpenDesktop? Running => slot.Open;

        public async ValueTask<IOpenDesktop> OpenAsync(CancellationToken cancellationToken = default)
        {
            var desktop = await session.OpenAsync(name, slot, session.StartDesktopAsync, cancellationToken).ConfigureAwait(false);
            if (Interlocked.CompareExchange(ref _opened, desktop, null) is { } used && used != desktop)
                throw new AgentEnvironmentException(
                    EnvironmentErrorCodes.Lost, $"Desktop '{name}' ended while the agent worked on it. The next run gets a new one.");
            return desktop;
        }
    }

    private Task<OpenDesktop> StartDesktopAsync(ProvisionedPlace place, string name, DesktopDefinition desktop, CancellationToken cancellationToken) =>
        environment.OpenDesktopAsync(place, name, desktop, cancellationToken);

    private Task<OpenService> StartServiceAsync(ProvisionedPlace place, string name, ServiceDefinition service, CancellationToken cancellationToken) =>
        environment.OpenServiceAsync(place, name, service, cancellationToken);

    private sealed class AgentService(
        ProvisionedEnvironmentSession session, string name, PartSlot<ServiceDefinition, OpenService> slot) : IAgentService
    {
        private OpenService? _opened;

        public string Name => name;
        public Type Type => slot.Definition.Type;
        public bool Opened => Volatile.Read(ref _opened) is not null;

        public async ValueTask<object> OpenAsync(CancellationToken cancellationToken = default)
        {
            var service = await session.OpenAsync(name, slot, session.StartServiceAsync, cancellationToken).ConfigureAwait(false);
            if (Interlocked.CompareExchange(ref _opened, service, null) is { } used && used != service)
                throw new AgentEnvironmentException(
                    EnvironmentErrorCodes.Lost, $"Service '{name}' ended while the agent worked with it. The next run gets a new one.");
            return service.Value;
        }

        public async ValueTask<bool> IsRunningAsync(CancellationToken cancellationToken = default) =>
            Volatile.Read(ref _opened) is { } service && await service.FindEndAsync(cancellationToken).ConfigureAwait(false) is null;
    }

    private interface IPartSlot
    {
        /// <summary>Ends what runs in it, and keeps it from starting again when it was deleted.</summary>
        ValueTask CloseAsync(bool delete, List<Exception> failures);
    }

    /// <summary>A desktop or a service, started or not.</summary>
    private sealed class PartSlot<TDefinition, TOpen>(TDefinition definition) : IPartSlot
        where TDefinition : EnvironmentPartDefinition where TOpen : class, IOpenPart
    {
        private TOpen? _open;

        public TDefinition Definition => definition;

        /// <summary>It was deleted; an agent may still hold the slot.</summary>
        public bool Deleted { get; private set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);

        /// <summary>Set under the gate; read without it by who only asks whether it runs.</summary>
        public TOpen? Open { get => Volatile.Read(ref _open); set => Volatile.Write(ref _open, value); }

        public async ValueTask CloseAsync(bool delete, List<Exception> failures)
        {
            // Who is starting it finishes first, so that what it started is closed too.
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                Deleted |= delete;
                if (Open is { } open)
                    await open.DisposeAsync().ConfigureAwait(false);
            }
            catch (Exception error) { failures.Add(error); }
            finally
            {
                Open = null;
                Gate.Release();
            }
        }
    }

    private sealed class Slot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public ProvisionedUnit? Unit { get; set; }

        /// <summary>The slot is no longer listed: opening failed, or the sandbox was ended.</summary>
        public bool Abandoned { get; set; }
    }

    /// <summary>What a unit is created with. Agents with equal rights share it.</summary>
    private sealed class Rights(
        string sandbox, SortedDictionary<string, FolderAccess> granted, SandboxInternet internet) : IEquatable<Rights>
    {
        public string Sandbox => sandbox;
        public IReadOnlyDictionary<string, FolderAccess> Folders => granted;
        public SandboxInternet Internet => internet;

        public bool Equals(Rights? other) => other is not null && sandbox == other.Sandbox &&
            internet.Equals(other.Internet) && granted.SequenceEqual(other.Folders);

        public override bool Equals(object? obj) => Equals(obj as Rights);

        public override int GetHashCode()
        {
            var hash = new HashCode();
            hash.Add(sandbox);
            hash.Add(internet);
            foreach (var folder in granted)
                hash.Add(folder);
            return hash.ToHashCode();
        }
    }
}
