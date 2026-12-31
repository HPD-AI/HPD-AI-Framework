namespace HPD.Environment.HostProcess;

using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing;
using HPD.Environment.Runtime;

/// <summary>
/// Owns provider-scoped identities for the lifetime of one Host Process provider.
/// The Environment runtime remains the owner of session ordering and cleanup.
/// </summary>
internal sealed class HostProcessProviderState
{
    public HostProcessProviderState()
        : this(new ProviderResourceLedger(HostProcessProviderDescriptor.ProviderId))
    {
    }

    internal HostProcessProviderState(ProviderResourceLedger ledger)
    {
        Ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
    }

    public ProviderResourceLedger Ledger { get; }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _privateTemp =
        new(StringComparer.Ordinal);

    /// <summary>The unit's private temporary directory, created on first use (the Linux and macOS sandboxes).</summary>
    public string? PrivateTemp(string unitId) =>
        OperatingSystem.IsLinux() || OperatingSystem.IsMacOS()
            ? _privateTemp.GetOrAdd(unitId, _ => SandboxPrivateTemp.Create())
            : null;

    private readonly Dictionary<string, WindowsUnitWorkspaces> _workspaces = new(StringComparer.Ordinal);

    /// <summary>Lets the unit's processes, and no other unit's, into these folders and gives them these programs until the unit is deleted (Windows).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void GrantWorkspaces(string unitId, IReadOnlyList<(string Path, bool Writable)> roots, IReadOnlyList<SandboxProgram> programs)
    {
        lock (_workspaces)
        {
            if (!_workspaces.ContainsKey(unitId))
                _workspaces[unitId] = new WindowsUnitWorkspaces(roots, programs);
        }
    }

    /// <summary>The folders the unit's processes were let into, and as whom (Windows).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public WindowsUnitWorkspaces Workspaces(string unitId)
    {
        lock (_workspaces)
        {
            if (!_workspaces.TryGetValue(unitId, out var workspaces))
                _workspaces[unitId] = workspaces = new WindowsUnitWorkspaces([]);
            return workspaces;
        }
    }

    /// <summary>Takes back what units that were never deleted were given.</summary>
    public void ReleaseAllWorkspaces()
    {
        string[] units;
        lock (_workspaces) units = [.. _workspaces.Keys];
        foreach (string unitId in units)
            ReleaseWorkspaces(unitId);
    }

    public void ReleaseWorkspaces(string unitId)
    {
        WindowsUnitWorkspaces? workspaces;
        lock (_workspaces) _workspaces.Remove(unitId, out workspaces);
        if (OperatingSystem.IsWindows())
            workspaces?.Dispose();
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Name, IDisposable Handle)> _desktops =
        new(StringComparer.Ordinal);

    /// <summary>The unit's desktop that is never shown, created on first use and kept open for the unit (Windows).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public string UnitDesktop(string unitId) =>
        _desktops.GetOrAdd(unitId, _ =>
        {
            var name = "HPD-Unit-" + Guid.NewGuid().ToString("N");
            return (name, HPD.Environment.Sandboxing.Platforms.Windows.WindowsLaunchSecurity.CreateSharedDesktop(name));
        }).Name;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Lazy<Task<HPD.Environment.HostProcess.Sessions.WindowsAgentSession>>> _sessions =
        new(StringComparer.Ordinal);

    /// <summary>
    /// The unit's connection to the agent account's session (Windows, <see cref="ProcessInteractivePolicy.SessionAccount"/>),
    /// connected on first use and held for the unit: its processes run there, and the session ends with the unit.
    /// </summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task<HPD.Environment.HostProcess.Sessions.WindowsAgentSession> UnitSessionAsync(string unitId, string account, CancellationToken cancellationToken)
    {
        var session = _sessions.GetOrAdd(unitId, _ => new(() => HPD.Environment.HostProcess.Sessions.WindowsAgentSession.ConnectAsync(
            account, HPD.Environment.HostProcess.Sessions.WindowsSessionAccounts.SessionTimeout, null, CancellationToken.None)));
        try
        {
            var connected = await session.Value.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (!string.Equals(connected.Account, account, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"The unit's session is {connected.Account}'s, not {account}'s.");
            return connected;
        }
        catch (Exception) when (session.Value.IsFaulted)
        {
            _sessions.TryRemove(new(unitId, session)); // a failed connection is tried again by the next process
            throw;
        }
    }

    public async ValueTask ReleaseUnitSessionAsync(string unitId)
    {
        if (OperatingSystem.IsWindows() && _sessions.TryRemove(unitId, out var session) && session.IsValueCreated)
        {
            try { await (await session.Value.ConfigureAwait(false)).DisposeAsync().ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
    }

    public void ReleaseUnitDesktop(string unitId)
    {
        if (_desktops.TryRemove(unitId, out var desktop))
            desktop.Handle.Dispose();
    }

    public void ReleasePrivateTemp(string unitId)
    {
        if (_privateTemp.TryRemove(unitId, out var root))
            SandboxPrivateTemp.Delete(root);
    }
}
