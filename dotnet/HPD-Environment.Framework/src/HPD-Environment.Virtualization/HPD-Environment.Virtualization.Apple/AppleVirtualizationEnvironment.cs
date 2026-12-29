namespace HPD.Environment.Virtualization.Apple;

using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Virtualization.Apple.Protocol;

/// <summary>
/// A Linux virtual machine on this Mac. Its agents need the same rights, because nothing in the guest keeps them apart yet; others are refused.
/// The default folder is at <c>/workspace</c> and a named one at <c>/workspaces/{name}</c>.
/// A guest reaches the network directly and nothing can limit it, so <see cref="ProvisionedEnvironment.Internet"/> must
/// be set to <see cref="SandboxInternet.All"/>.
/// </summary>
public sealed class AppleVirtualizationEnvironment : ProvisionedEnvironment
{
    private readonly Func<AppleVirtualizationProviderOptions> _guest;

    /// <param name="guest">Called for every guest that starts, which is one for each open environment and one to replace a guest that ended. Each needs writable disks of its own.</param>
    /// <param name="folder">The only folder; name several in <see cref="ProvisionedEnvironment.Folders"/> instead.</param>
    public AppleVirtualizationEnvironment(Func<AppleVirtualizationProviderOptions> guest, string? folder = null)
        : base(folder)
    {
        ArgumentNullException.ThrowIfNull(guest);
        _guest = guest;
    }

    /// <summary>For tests: starts guests that are not real.</summary>
    internal Func<IAppleVirtualizationHelperClient>? PretendGuest { get; init; }

    protected override IReadOnlyList<NetworkEgressMode> InternetModes { get; } = [NetworkEgressMode.Unrestricted];

    // The guest holds only the granted folders, so there are no host paths to protect in it.
    protected override ProcessIsolationPolicy BaseIsolation { get; } = ProcessIsolationPolicy.Default with
    {
        Mode = ProcessIsolationMode.Isolated,
        Filesystem = FilesystemAccessPolicy.Default with
        {
            DangerousPaths = DangerousPathPolicy.Default with { ProtectSensitiveDefaults = false },
        },
    };

    protected override string? RejectFolder(string name, FolderDefinition folder) =>
        folder.Copy ? "it is shared with the guest, so it cannot be copied." : null;

    protected override bool SeparatesUnits => false;

    protected override ISandboxProvisioningProvider CreateProvider() =>
        new AppleVirtualizationProviderModule(
            _guest(), PretendGuest?.Invoke(), ledger: null, hostPlatformOverride: PretendGuest is null ? null : new PlatformSpec("macos", "arm64"));

    protected override string ExecutionPath(string name, FolderDefinition folder) =>
        name == EnvironmentPartNames.Default ? "/workspace" : $"/workspaces/{name}";
}
