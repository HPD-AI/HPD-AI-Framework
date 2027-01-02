namespace HPD.Environment.Containers.Docker;

using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Search.Ripgrep;

/// <summary>
/// A container on a Docker engine. Its sandboxes are the operating system's, as on this machine: agents with the same rights share one, and an
/// agent with fewer gets one of its own, in the same container and over the same folders. The image needs nothing installed for it. The
/// default folder is at <c>/workspace</c> and a named one at <c>/workspaces/{name}</c>. A desktop runs in a sandbox there too.
/// </summary>
public sealed class DockerEnvironment : ProvisionedEnvironment
{
    private readonly string _image;

    /// <param name="image">Its image. A desktop needs one that has the desktop's parts (<c>Desktop/Dockerfile</c>).</param>
    /// <param name="folder">The only folder; name several in <see cref="ProvisionedEnvironment.Folders"/> instead.</param>
    public DockerEnvironment(string image, string? folder = null)
        : base(folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(image);
        _image = image;
        RipgrepProgram.AddTo(Programs);
    }

    /// <summary>The engine to use and how. Its <see cref="DockerContainersProviderOptions.SandboxImage"/> is not used.</summary>
    public DockerContainersProviderOptions Engine { get; init; } = new();

    /// <summary>The processor, memory and storage of all its sandboxes and desktops together; the engine decides what is left out.</summary>
    public ResourceQuotaPolicy Resources { get; init; } = ResourceQuotaPolicy.Default;

    protected override ResourceQuotaPolicy UnitResources => Resources;

    protected override IReadOnlyList<NetworkEgressMode> InternetModes { get; } =
        [NetworkEgressMode.Blocked, NetworkEgressMode.Filtered, NetworkEgressMode.Unrestricted];

    protected override ProcessIsolationPolicy BaseIsolation { get; } =
        ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Isolated };

    protected override string? RejectFolder(string name, FolderDefinition folder) =>
        folder is { Copy: true, ReadOnly: true } ? "a read-only folder is mounted, not copied." : null;

    protected override string? RejectDesktop(string name, DesktopDefinition desktop) => DockerDesktops.Reject(desktop);

    protected override SandboxInternet DesktopInternet => Internet;

    protected override DesktopPlan PlanDesktop(DesktopDefinition desktop, SandboxSessionRequest request) => DockerDesktops.Plan(desktop, request);

    protected override ISandboxProvisioningProvider CreateProvider() =>
        new DockerContainersProviderModule(Engine with { SandboxImage = _image }, engineProbe: null, networkClient: null, new SharedSandboxContainerDefinition
        {
            Folders = Folders.Select(folder =>
                new SharedSandboxFolder(folder.Value.Path, ExecutionPath(folder.Key, folder.Value), folder.Value.ReadOnly, folder.Value.Copy)).ToArray(),
            Programs = architecture => ProgramsFor(ProgramFiles.Linux(architecture)),
        });

    protected override string ExecutionPath(string name, FolderDefinition folder) =>
        name == EnvironmentPartNames.Default ? SharedSandboxFolder.Default : $"/workspaces/{name}";
}
