namespace HPD.Environment.Containers.Docker;

using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Programs;
using HPD.Environment.Runtime;

public sealed partial class DockerContainersProviderModule
{
    /// <summary>A sandbox in the environment's container. Its rules are what separates it from the others there.</summary>
    public SandboxProvisioningPlan PrepareSandbox(SandboxProvisioningRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (_state.Shared is not { } shared)
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported, $"Sandboxes in a container need the container of a {nameof(DockerEnvironment)}.");
        if (request.Isolation.Mode != ProcessIsolationMode.Isolated)
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported, "Everything in a container runs in a sandbox, because others share the container.");
        if (_options.SandboxImage is not { Length: > 0 } image)
            throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"The container of the sandboxes needs a {nameof(_options.SandboxImage)}.");

        var isolation = SandboxRules.WithFolders(request.Isolation, shared.Folders.Select(folder => folder.Path), request.Workspaces, "container");
        var workspaces = request.Workspaces.Select(workspace => workspace with
        {
            Source = workspace.CopyInOut
                ? new ContentSelector
                {
                    Kind = ContentSelectorKind.ProviderSource,
                    ProviderSource = new ProviderSourceSelection(Descriptor.Id, $"copy:{workspace.Root.Id.Value}"),
                }
                : workspace.Source,
            Root = workspace.Root with { PathSemantics = new WorkspacePathSemantics(true, SymlinkEvaluationPolicy.DenySymlinks) },
            SecurityPolicy = workspace.SecurityPolicy with { ReadOnlyEnforcement = ReadOnlyEnforcementPolicy.GuestEnforced },
        }).ToArray();
        var options = new DockerContainersSandboxUnitOptions
        {
            Image = image,
            WorkingDirectory = workspaces.FirstOrDefault()?.ExecutionPath.Value ?? "/",
            Mounts = workspaces.Where(workspace => workspace.Source.Kind == ContentSelectorKind.HostPath).Select(workspace =>
                new DockerContainersSandboxMount(workspace.Source.HostPath!.Path.Value, workspace.ExecutionPath.Value, workspace.Root.Access)).ToArray(),
            Rules = SandboxIsolationCompiler.Compile(isolation) with { Programs = request.Programs },
        };
        return new SandboxProvisioningPlan(new RuntimeHostSpec
        {
            PreferredProvider = Descriptor.Id,
            Platform = DockerContainersProviderDescriptor.CurrentPlatform(),
            Capacity = request.Resources,
            LifecyclePolicy = request.Lifecycle,
        }, SandboxEnforcementLocation.Container)
        {
            Workspaces = workspaces,
            Isolation = isolation,
            CreateUnit = host => new ExecutionUnitSpec
            {
                PreferredHost = host,
                QuotaPolicy = request.Resources,
                LifecyclePolicy = request.Lifecycle,
            }.WithSandbox(options),
        };
    }
}
