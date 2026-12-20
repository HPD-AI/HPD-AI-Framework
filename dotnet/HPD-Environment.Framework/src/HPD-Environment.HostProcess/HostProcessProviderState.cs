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

    public void ReleasePrivateTemp(string unitId)
    {
        if (_privateTemp.TryRemove(unitId, out var root))
            HostProcessPrivateTemp.Delete(root);
    }
}
