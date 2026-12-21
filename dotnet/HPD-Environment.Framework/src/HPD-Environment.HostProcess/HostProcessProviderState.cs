namespace HPD.Environment.HostProcess;

using HPD.Environment.Contracts;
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
            ? _privateTemp.GetOrAdd(unitId, _ => HostProcessPrivateTemp.Create())
            : null;

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Name, IDisposable Handle)> _desktops =
        new(StringComparer.Ordinal);

    /// <summary>The unit's desktop that is never shown, created on first use and kept open for the unit (Windows).</summary>
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public string UnitDesktop(string unitId) =>
        _desktops.GetOrAdd(unitId, _ =>
        {
            var name = "HPD-Unit-" + Guid.NewGuid().ToString("N");
            return (name, HPD.Environment.HostProcess.Platforms.Windows.WindowsLaunchSecurity.CreateSharedDesktop(name));
        }).Name;

    public void ReleaseUnitDesktop(string unitId)
    {
        if (_desktops.TryRemove(unitId, out var desktop))
            desktop.Handle.Dispose();
    }

    public void ReleasePrivateTemp(string unitId)
    {
        if (_privateTemp.TryRemove(unitId, out var root))
            HostProcessPrivateTemp.Delete(root);
    }
}
