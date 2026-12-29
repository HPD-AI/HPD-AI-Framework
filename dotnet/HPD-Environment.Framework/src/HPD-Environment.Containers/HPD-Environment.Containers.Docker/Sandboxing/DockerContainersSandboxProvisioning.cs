namespace HPD.Environment.Containers.Docker;

using HPD.Environment.Contracts;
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

        var rules = new List<PathAccessRule>(request.Isolation.Filesystem.Rules);
        var asked = request.Workspaces.ToDictionary(workspace => workspace.ExecutionPath.Value, StringComparer.Ordinal);
        foreach (var folder in shared.Folders)
        {
            var access = asked.Remove(folder.Path, out var workspace) ? workspace.Root.Access : (AccessMode?)null;
            rules.Add(Rule(access is null ? PathAccessRuleKind.DenyRead : PathAccessRuleKind.AllowRead));
            rules.Add(Rule(access == AccessMode.ReadWrite ? PathAccessRuleKind.AllowWrite : PathAccessRuleKind.DenyWrite));

            PathAccessRule Rule(PathAccessRuleKind kind) => new() { Kind = kind, Path = new HostPath(folder.Path) };
        }

        if (asked.Count > 0)
            throw new SandboxRequestException(
                SandboxErrorCodes.RequestInvalid, $"The container has no folder at {string.Join(", ", asked.Keys)}. Its folders are set when it starts.");

        var isolation = request.Isolation with { Filesystem = request.Isolation.Filesystem with { Rules = rules } };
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
            Rules = SandboxIsolationCompiler.Compile(isolation),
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
