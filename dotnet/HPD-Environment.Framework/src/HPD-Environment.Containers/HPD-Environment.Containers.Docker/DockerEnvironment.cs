namespace HPD.Environment.Containers.Docker;

using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

/// <summary>
/// Containers on a Docker engine. Agents with the same rights share a container; an agent with fewer gets one of its own
/// over the same folders. The default folder is at <c>/workspace</c> and a named one at <c>/workspaces/{name}</c>.
/// </summary>
public sealed class DockerEnvironment : ProvisionedEnvironment
{
    private readonly string _image;

    /// <param name="image">The image of its sandboxes and desktops. A desktop needs one that has the desktop's parts (<c>Desktop/Dockerfile</c>).</param>
    /// <param name="folder">The only folder; name several in <see cref="ProvisionedEnvironment.Folders"/> instead.</param>
    public DockerEnvironment(string image, string? folder = null)
        : base(folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        _image = image;
    }

    /// <summary>The engine to use and how. Its <see cref="DockerContainersProviderOptions.SandboxImage"/> is not used.</summary>
    public DockerContainersProviderOptions Engine { get; init; } = new();

    /// <summary>The processor, memory and storage of a container; the engine decides what is left out.</summary>
    public ResourceQuotaPolicy Resources { get; init; } = ResourceQuotaPolicy.Default;

    protected override ResourceQuotaPolicy UnitResources => Resources;

    protected override IReadOnlyList<NetworkEgressMode> InternetModes { get; } =
        [NetworkEgressMode.Blocked, NetworkEgressMode.Unrestricted];

    // A container's processes can follow links inside its mounts, which reach nothing outside the container.
    protected override ProcessIsolationPolicy BaseIsolation { get; } = ProcessIsolationPolicy.Default with
    {
        Mode = ProcessIsolationMode.Isolated,
        Degradation = ProcessIsolationDegradationPolicy.FailClosed with
        {
            Mode = ProcessIsolationDegradationMode.AllowProviderDegraded,
            AllowDegradedFeatures = [StandardSandboxEnvironmentCapabilities.SymlinkHandling.Value],
        },
    };

    protected override string? RejectFolder(string name, FolderDefinition folder) =>
        folder is { Copy: true, ReadOnly: true } ? "a read-only folder is mounted, not copied." : null;

    protected override string? RejectDesktop(string name, DesktopDefinition desktop) => DockerDesktops.Reject(desktop);

    protected override string? RejectDesktopFolder(string name, FolderDefinition folder) => folder.Copy
        ? "it is copied into one container and written back, and a second copy would overwrite the first."
        : null;

    protected override SandboxInternet DesktopInternet => Internet;

    protected override DesktopPlan PlanDesktop(DesktopDefinition desktop, SandboxSessionRequest request) => DockerDesktops.Plan(desktop, request);

    protected override ISandboxProvisioningProvider CreateProvider() =>
        new DockerContainersProviderModule(Engine with { SandboxImage = _image });

    // The root filesystem is read-only, so a copied folder needs a writable place. It is held in memory.
    protected override SandboxUnitRequest UnitFor(IEnumerable<KeyValuePair<string, FolderDefinition>> folders) =>
        SandboxUnitRequest.Default with
        {
            ScratchMounts =
            [
                .. SandboxUnitRequest.Default.ScratchMounts,
                .. folders.Where(folder => folder.Value.Copy)
                    .Select(folder => new SandboxScratchMount(ExecutionPath(folder.Key, folder.Value))),
            ],
        };

    protected override string ExecutionPath(string name, FolderDefinition folder) =>
        name == EnvironmentPartNames.Default ? "/workspace" : $"/workspaces/{name}";
}
