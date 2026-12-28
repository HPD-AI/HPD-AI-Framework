namespace HPD.Environment.Virtualization.Apple;

using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Virtualization.Apple.Protocol;

/// <summary>
/// Linux virtual machines on this Mac. Agents with the same rights share a guest; an agent with fewer gets one of its
/// own over the same folders. The default folder is at <c>/workspace</c> and a named one at <c>/workspaces/{name}</c>.
/// A guest reaches the network directly and nothing can limit it, so <see cref="ProvisionedEnvironment.Internet"/> must
/// be set to <see cref="SandboxInternet.All"/>.
/// </summary>
public sealed class AppleVirtualizationEnvironment : ProvisionedEnvironment
{
    private readonly Func<AppleVirtualizationProviderOptions> _guest;

    /// <param name="guest">Called for every guest that starts. Guests run at the same time, so each needs writable disks of its own.</param>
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

    protected override string? RejectSandbox(string name, SandboxDefinition sandbox) =>
        sandbox.Image is not null ? "a guest starts from its disks, so it cannot have an image." : null;

    protected override ISandboxProvisioningProvider CreateProvider(SandboxDefinition sandbox) =>
        new AppleVirtualizationProviderModule(
            _guest(), PretendGuest?.Invoke(), ledger: null, hostPlatformOverride: PretendGuest is null ? null : new PlatformSpec("macos", "arm64"));

    protected override string ExecutionPath(string name, FolderDefinition folder) =>
        name == EnvironmentPartNames.Default ? "/workspace" : $"/workspaces/{name}";
}
