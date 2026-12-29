namespace HPD.Environment.Runtime;

using System.Collections.Concurrent;
using HPD.Environment.Contracts;

internal sealed class ProvisionedEnvironmentSession(
    ProvisionedEnvironment environment,
    IReadOnlyDictionary<string, FolderDefinition> folders,
    IReadOnlyDictionary<string, SandboxDefinition> declaredSandboxes,
    IReadOnlyDictionary<string, DesktopDefinition> declaredDesktops) : IEnvironmentSession, IEnvironmentManager
{
    private static readonly SandboxDefinition DefaultSandbox = new();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ProvisionedPlace _place = environment.CreatePlace();
    private readonly Dictionary<Rights, Slot> _units = [];

    // Replaced as a whole under the gate, and read without it.
    private volatile IReadOnlyDictionary<string, SandboxDefinition> _sandboxes = declaredSandboxes;
    private volatile IReadOnlyDictionary<string, DesktopSlot> _desktops =
        declaredDesktops.ToDictionary(desktop => desktop.Key, desktop => new DesktopSlot(desktop.Value), StringComparer.Ordinal);

    /// <summary>What failed, by the rights of a sandbox or the name of a desktop.</summary>
    private readonly ConcurrentDictionary<object, EnvironmentPartHealth> _failed = [];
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
            if (rights.Folders.Count == 0 && !commands)
                return new Access(rights.Sandbox, null, null, desktop);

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

                slot.Unit ??= await OpenUnitAsync(rights, slot, cancellationToken).ConfigureAwait(false);
                _failed.TryRemove(rights, out _);
                return Grant(rights.Sandbox, slot.Unit.Sandbox, commands, desktop);
            }
            finally
            {
                slot.Gate.Release();
            }
        }
    }

    private async Task<ProvisionedUnit> OpenUnitAsync(Rights rights, Slot slot, CancellationToken cancellationToken)
    {
        try
        {
            return await environment.OpenUnitAsync(
                _place,
                rights.Folders.Select(folder => new GrantedFolder(folder.Key, folders[folder.Key], folder.Value)).ToArray(),
                folders.Where(folder => !rights.Folders.ContainsKey(folder.Key)).Select(folder => folder.Value).ToArray(),
                rights.Internet,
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

            if (error is NotSupportedException or SandboxRequestException or SandboxCapabilityAdmissionException)
                throw new AgentEnvironmentException(
                    EnvironmentErrorCodes.LimitNotEnforceable,
                    $"The environment cannot enforce these settings: {error.Message}", error);
            throw;
        }
    }

    /// <summary>The running desktop with this name, started when it is not running.</summary>
    private async ValueTask<OpenDesktop> OpenDesktopAsync(string name, DesktopSlot slot, CancellationToken cancellationToken)
    {
        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed), this);
            if (slot.Deleted)
                throw Missing("desktop", name, _desktops.Keys);
            if (slot.Desktop is { } running)
            {
                if (await running.FindEndAsync(cancellationToken).ConfigureAwait(false) is not { } reason)
                    return running;
                _failed[name] = new(new(EnvironmentPartKinds.Desktop, name), reason);
                slot.Desktop = null;
                // What is left of it may not close any more.
                try { await running.DisposeAsync().ConfigureAwait(false); }
                catch (AggregateException) { }
            }

            try { slot.Desktop = await environment.OpenDesktopAsync(_place, name, slot.Definition, cancellationToken).ConfigureAwait(false); }
            catch (Exception error) when (!cancellationToken.IsCancellationRequested)
            {
                _failed[name] = new(new(EnvironmentPartKinds.Desktop, name), error.Message);
                throw;
            }

            _failed.TryRemove(name, out _);
            return slot.Desktop;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    public EnvironmentFeatures Features => environment.Describe(
        _sandboxes, _desktops.ToDictionary(static desktop => desktop.Key, static desktop => desktop.Value.Definition, StringComparer.Ordinal));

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
                    _desktops = With(_desktops, name, new DesktopSlot(desktop));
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
        DesktopSlot? desktop = null;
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
                    foreach (var (rights, _) in slots)
                    {
                        _units.Remove(rights);
                        _failed.TryRemove(rights, out _);
                    }

                    break;
                case EnvironmentPartKinds.Desktop:
                    if (!_desktops.TryGetValue(part.Name, out desktop))
                        throw Missing(part.Kind, part.Name, _desktops.Keys);
                    if (delete)
                    {
                        RefuseDeclared(declaredDesktops.ContainsKey(part.Name));
                        _desktops = Without(_desktops, part.Name);
                    }

                    _failed.TryRemove(part.Name, out _);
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

        if (desktop is not null)
        {
            await desktop.Gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                desktop.Deleted = delete;
                await CloseAsync(desktop, failures).ConfigureAwait(false);
            }
            finally { desktop.Gate.Release(); }
        }

        if (failures.Count > 0)
            throw new AggregateException($"The {part.Kind} '{part.Name}' did not close cleanly.", failures);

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
            : "Sandboxes and desktops can."));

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

    /// <summary>Ends the desktop in the slot. The caller holds its gate.</summary>
    private static async ValueTask CloseAsync(DesktopSlot slot, List<Exception> failures)
    {
        try
        {
            if (slot.Desktop is { } desktop)
                await desktop.DisposeAsync().ConfigureAwait(false);
        }
        catch (Exception error) { failures.Add(error); }
        finally { slot.Desktop = null; }
    }

    public async ValueTask DisposeAsync()
    {
        Slot[] slots;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_closed)
                return;
            Volatile.Write(ref _closed, true);
            slots = [.. _units.Values];
            _units.Clear();
        }
        finally
        {
            _gate.Release();
        }

        List<Exception> failures = [];
        foreach (var slot in _desktops.Values)
        {
            await slot.Gate.WaitAsync().ConfigureAwait(false);
            try { await CloseAsync(slot, failures).ConfigureAwait(false); }
            finally { slot.Gate.Release(); }
        }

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
            if (_units.Count > 0 && !environment.KeepsUnitsApart)
                throw new AgentEnvironmentException(
                    EnvironmentErrorCodes.LimitNotEnforceable,
                    "Another agent already works in this environment with other rights, and the environment cannot keep the two apart. Give them the same settings, or another environment.");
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
    private (Rights Rights, bool Commands) Resolve(AgentEnvironmentSettings settings, SandboxDefinition sandbox)
    {
        if (settings.Browser?.Name is not null)
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.FeatureMissing, "The agent uses a browser, but this runtime's environment has none.");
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
        if (refusedFiles && settings.Commands == true)
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.SettingsInvalid, "The agent has commands but no files, and a command can read files.");
        bool commands = settings.Commands ?? !refusedFiles;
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

    private static AgentEnvironmentException Missing(string kind, string name, IEnumerable<string> known)
    {
        string names = string.Join(", ", known.Order(StringComparer.Ordinal));
        return new(EnvironmentErrorCodes.PartMissing,
            $"There is no {kind} named '{name}'. " + (names.Length == 0 ? $"The environment has no {kind}." : $"There is: {names}."));
    }

    private Access Grant(string name, ProvisionedSandbox sandbox, bool commands, IAgentDesktop? desktop) => new(
        name,
        sandbox.Workspace is { } workspace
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
                    sandbox.Workspace is { } folders ? folders.Paths.ToExecutionPath(folders.WorkingDirectory).Value : null,
                    environment.AllowsEscape),
                Target = sandbox.Target,
                Isolation = sandbox.Isolation,
                EnforcementLocation = sandbox.EnforcementLocation,
                Platform = sandbox.Platform,
                EscapeAllowed = environment.AllowsEscape,
            }
            : null,
        desktop);

    private sealed record Access(string Sandbox, EnvironmentFileAccess? Files, EnvironmentCommandAccess? Commands, IAgentDesktop? Desktop)
        : IAgentEnvironmentAccess;

    private sealed class AgentDesktop(ProvisionedEnvironmentSession session, string name, DesktopSlot slot) : IAgentDesktop
    {
        private OpenDesktop? _opened;

        public string Name => name;
        public IReadOnlyList<DesktopApp> Apps => slot.Definition.Apps;
        public IOpenDesktop? Opened => Volatile.Read(ref _opened);
        public IOpenDesktop? Running => slot.Desktop;

        public async ValueTask<IOpenDesktop> OpenAsync(CancellationToken cancellationToken = default)
        {
            var desktop = await session.OpenDesktopAsync(name, slot, cancellationToken).ConfigureAwait(false);
            if (Interlocked.CompareExchange(ref _opened, desktop, null) is { } used && used != desktop)
                throw new AgentEnvironmentException(
                    EnvironmentErrorCodes.Lost, $"Desktop '{name}' ended while the agent worked on it. The next run gets a new one.");
            return desktop;
        }
    }

    private sealed class DesktopSlot(DesktopDefinition definition)
    {
        public DesktopDefinition Definition => definition;

        /// <summary>The desktop was deleted; an agent may still hold the slot.</summary>
        public bool Deleted { get; set; }
        public SemaphoreSlim Gate { get; } = new(1, 1);
        private OpenDesktop? _desktop;

        /// <summary>Set under the gate; read without it by who only asks whether it runs.</summary>
        public OpenDesktop? Desktop { get => Volatile.Read(ref _desktop); set => Volatile.Write(ref _desktop, value); }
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
