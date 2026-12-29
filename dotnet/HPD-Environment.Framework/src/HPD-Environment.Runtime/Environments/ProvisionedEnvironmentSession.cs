namespace HPD.Environment.Runtime;

using System.Collections.Concurrent;
using HPD.Environment.Contracts;

internal sealed class ProvisionedEnvironmentSession(
    ProvisionedEnvironment environment,
    IReadOnlyDictionary<string, FolderDefinition> folders,
    IReadOnlyDictionary<string, SandboxDefinition> sandboxes,
    IReadOnlyDictionary<string, DesktopDefinition> desktops) : IEnvironmentSession
{
    private static readonly SandboxDefinition DefaultSandbox = new();

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ProvisionedPlace _place = environment.CreatePlace();
    private readonly Dictionary<Rights, Slot> _units = [];
    private readonly Dictionary<string, DesktopSlot> _desktops = desktops.Keys.ToDictionary(name => name, _ => new DesktopSlot(), StringComparer.Ordinal);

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
        var (rights, commands) = Resolve(settings);
        var desktop = DesktopFor(settings, rights);
        if (rights.Folders.Count == 0 && !commands)
            return new Access(rights.Sandbox, null, null, desktop);

        while (true)
        {
            var slot = await SlotAsync(rights, cancellationToken).ConfigureAwait(false);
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
            // Nothing was opened, so it must not hold a copied folder.
            slot.Abandoned = true;
            await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try { _units.Remove(rights); }
            finally { _gate.Release(); }

            if (error is NotSupportedException or SandboxRequestException or SandboxCapabilityAdmissionException)
                throw new AgentEnvironmentException(
                    EnvironmentErrorCodes.LimitNotEnforceable,
                    $"The environment cannot enforce these settings: {error.Message}", error);
            throw;
        }
    }

    /// <summary>The running desktop with this name, started when it is not running.</summary>
    private async ValueTask<OpenDesktop> OpenDesktopAsync(string name, CancellationToken cancellationToken)
    {
        var slot = _desktops[name];
        await slot.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _closed), this);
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

            try { slot.Desktop = await environment.OpenDesktopAsync(_place, name, desktops[name], cancellationToken).ConfigureAwait(false); }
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
            try
            {
                if (slot.Desktop is { } desktop)
                    await desktop.DisposeAsync().ConfigureAwait(false);
                slot.Desktop = null;
            }
            catch (Exception error) { failures.Add(error); }
            finally { slot.Gate.Release(); }
        }

        foreach (var slot in slots)
        {
            // An agent that is opening this unit finishes first, so that what it opened is closed too.
            await slot.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (slot.Unit is { } unit)
                    await unit.DisposeAsync().ConfigureAwait(false);
                slot.Unit = null;
            }
            catch (Exception error) { failures.Add(error); }
            finally { slot.Gate.Release(); }
        }

        if (failures.Count > 0)
            throw new AggregateException("The environment did not close cleanly.", failures);
    }

    private async Task<Slot> SlotAsync(Rights rights, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (_units.TryGetValue(rights, out var slot))
                return slot;
            if (_units.Count > 0 && !environment.KeepsUnitsApart)
                throw new AgentEnvironmentException(
                    EnvironmentErrorCodes.LimitNotEnforceable,
                    "Another agent already works in this environment with other rights, and the environment cannot keep the two apart. Give them the same settings, or another environment.");
            foreach (string name in rights.Folders.Keys.Where(name => folders[name].Copy))
            {
                // Two copies of one folder would overwrite each other when they are written back.
                if (_units.Keys.Any(other => other.Folders.ContainsKey(name)))
                    throw new AgentEnvironmentException(
                        EnvironmentErrorCodes.LimitNotEnforceable,
                        $"Folder '{name}' is copied into a sandbox, and another agent with other rights already has that copy.");
            }

            _units.Add(rights, slot = new Slot());
            return slot;
        }
        finally
        {
            _gate.Release();
        }
    }

    private SandboxDefinition SandboxOf(string name) =>
        name == EnvironmentPartNames.Default ? DefaultSandbox : sandboxes[name];

    private (Rights Rights, bool Commands) Resolve(AgentEnvironmentSettings settings)
    {
        if (settings.Browser?.Name is not null)
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.FeatureMissing, "The agent uses a browser, but this runtime's environment has none.");
        string sandbox = settings.Sandbox ?? EnvironmentPartNames.Default;
        if (sandbox != EnvironmentPartNames.Default && !sandboxes.ContainsKey(sandbox))
            throw Missing("sandbox", sandbox, sandboxes.Keys.Prepend(EnvironmentPartNames.Default));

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
                    granted.Add(name, folder.ReadOnly ? FolderAccess.ReadOnly : every);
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
                if (access != FolderAccess.None)
                    granted.Add(name, access);
            }
        }

        // An environment without folders can still run commands; an agent that was refused every folder cannot.
        bool refusedFiles = settings.Files is not null && granted.Count == 0;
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
            : environment.InternetOf(SandboxOf(sandbox));
        return (new Rights(sandbox, granted, internet), commands);
    }

    private AgentDesktop? DesktopFor(AgentEnvironmentSettings settings, Rights rights)
    {
        if (settings.Desktop?.Name is not { } name)
            return null;
        if (desktops.Count == 0)
            throw new AgentEnvironmentException(
                EnvironmentErrorCodes.FeatureMissing, "The agent uses a desktop, but this runtime's environment has none.");
        if (!desktops.TryGetValue(name, out var desktop))
            throw Missing("desktop", name, desktops.Keys);

        // Everything on a screen is within reach of who can use it, so a limit on files or the internet must hold for the desktop too.
        foreach (string folder in environment.FoldersOf(desktop))
        {
            var most = folders[folder].ReadOnly ? FolderAccess.ReadOnly : FolderAccess.ReadWrite;
            if (rights.Folders.GetValueOrDefault(folder) < most)
                throw Bypassed($"folder '{folder}'");
        }

        if (settings.Internet == AgentInternetAccess.Blocked && environment.InternetOfDesktops.Mode != NetworkEgressMode.Blocked)
            throw Bypassed("the internet");
        return new AgentDesktop(this, name, desktop.Apps);

        AgentEnvironmentException Bypassed(string what) => new(
            EnvironmentErrorCodes.LimitNotEnforceable,
            $"The agent's settings limit its access to {what}, but desktop '{name}' has more, and an agent can use everything on its desktop.");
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

    private sealed class AgentDesktop(ProvisionedEnvironmentSession session, string name, IReadOnlyList<DesktopApp> apps) : IAgentDesktop
    {
        private OpenDesktop? _opened;

        public string Name => name;
        public IReadOnlyList<DesktopApp> Apps => apps;
        public IOpenDesktop? Opened => Volatile.Read(ref _opened);
        public IOpenDesktop? Running => session._desktops[name].Desktop;

        public async ValueTask<IOpenDesktop> OpenAsync(CancellationToken cancellationToken = default)
        {
            var desktop = await session.OpenDesktopAsync(name, cancellationToken).ConfigureAwait(false);
            if (Interlocked.CompareExchange(ref _opened, desktop, null) is { } used && used != desktop)
                throw new AgentEnvironmentException(
                    EnvironmentErrorCodes.Lost, $"Desktop '{name}' ended while the agent worked on it. The next run gets a new one.");
            return desktop;
        }
    }

    private sealed class DesktopSlot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        private OpenDesktop? _desktop;

        /// <summary>Set under the gate; read without it by who only asks whether it runs.</summary>
        public OpenDesktop? Desktop { get => Volatile.Read(ref _desktop); set => Volatile.Write(ref _desktop, value); }
    }

    private sealed class Slot
    {
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public ProvisionedUnit? Unit { get; set; }

        /// <summary>Opening failed and the slot is no longer listed.</summary>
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
