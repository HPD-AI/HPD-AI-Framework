namespace HPD.Environment.Containers.Docker;

using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

public sealed partial class DockerContainersProviderModule
{
    public SandboxProvisioningPlan PrepareSandbox(
        SandboxProvisioningRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Isolation.Mode == ProcessIsolationMode.Isolated)
            return PrepareSharedSandbox(request);
        if (request.Workspaces.Any(workspace => workspace.CopyInOut))
            throw new NotSupportedException("A container of its own mounts folders; only an environment's sandboxes can have a copy.");
        SandboxUnitRequest unit = request.Unit ?? SandboxUnitRequest.Default;
        unit.Validate();
        if (unit.ReadOnlyRootFilesystem && !unit.ScratchMounts.Any(mount => mount.Path == "/tmp" && !mount.NoExec))
            throw new SandboxRequestException(
                SandboxErrorCodes.RequestInvalid,
                "A read-only container unit needs an executable scratch mount at /tmp; the provider keeps process bookkeeping there.");
        if (unit.SecurityProfile == SandboxSecurityProfile.BrowserSandbox && !BrowserSandboxAvailable())
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported,
                "The browser sandbox needs a Linux engine host with user namespaces enabled; refusing to run without it.");
        (string image, SandboxImagePullPolicy pull) = ResolveImage(request.Image);
        var workspaces = request.Workspaces.Select(workspace => workspace with
        {
            ExecutionPath = new WorkspaceExecutionPath(NormalizeContainerPath(workspace.ExecutionPath.Value)),
            Root = workspace.Root with { PathSemantics = new WorkspacePathSemantics(true, SymlinkEvaluationPolicy.DenySymlinks) },
            SecurityPolicy = workspace.SecurityPolicy with { ReadOnlyEnforcement = ReadOnlyEnforcementPolicy.GuestEnforced },
        }).ToArray();

        return new SandboxProvisioningPlan(new RuntimeHostSpec
        {
            PreferredProvider = Descriptor.Id,
            Platform = DockerContainersProviderDescriptor.CurrentPlatform(),
            Capacity = request.Resources,
            LifecyclePolicy = request.Lifecycle,
        }, SandboxEnforcementLocation.Container)
        {
            Workspaces = workspaces,
            CreateUnit = host => CreateUnitSpec(request with { Workspaces = workspaces }, host, image, pull, unit),
        };
    }

    /// <summary>A sandbox in the shared container. Its rules are what separates it from the others there.</summary>
    private SandboxProvisioningPlan PrepareSharedSandbox(SandboxProvisioningRequest request)
    {
        if (_state.Shared is not { } shared)
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported,
                $"Sandboxes in a container need the container of a {nameof(DockerEnvironment)}. Leave the isolation at {nameof(ProcessIsolationMode.ProviderDefault)} for a container that is the limit itself.");
        SandboxUnitSupport.RejectUnitFeatures("A sandbox in a container", request.Image, request.Unit, allowServices: true);
        (string image, _) = ResolveImage(null);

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
            WorkingDirectory = new GuestPath(workspaces.FirstOrDefault()?.ExecutionPath.Value ?? "/"),
            Mounts = workspaces.Where(workspace => workspace.Source.Kind == ContentSelectorKind.HostPath).Select(workspace => new DockerContainersSandboxMount
            {
                HostSource = workspace.Source.HostPath!.Path,
                ContainerPath = new GuestPath(workspace.ExecutionPath.Value),
                Access = workspace.Root.Access,
            }).ToArray(),
        };
        var plan = SandboxIsolationCompiler.Compile(isolation);
        return new SandboxProvisioningPlan(new RuntimeHostSpec
        {
            PreferredProvider = Descriptor.Id,
            Platform = DockerContainersProviderDescriptor.CurrentPlatform(),
            Capacity = request.Resources,
            LifecyclePolicy = request.Lifecycle,
        }, SandboxEnforcementLocation.Container, WithSandboxRules)
        {
            Workspaces = workspaces,
            Isolation = isolation,
            CreateUnit = host => new ExecutionUnitSpec
            {
                PreferredHost = host,
                QuotaPolicy = request.Resources,
                LifecyclePolicy = request.Lifecycle,
            }.WithSandbox(options).WithRules(plan),
        };
    }

    /// <summary>What a sandbox can do that a container by itself cannot.</summary>
    private static ProviderCapabilityReport WithSandboxRules(ProviderCapabilityReport report)
    {
        CapabilityId[] added =
        [
            StandardSandboxEnvironmentCapabilities.SymlinkHandling,
            StandardSandboxEnvironmentCapabilities.NetworkAllowlist,
            StandardSandboxEnvironmentCapabilities.NetworkFiltering,
            StandardSandboxEnvironmentCapabilities.NetworkProxyMediation,
        ];
        var container = report.Capabilities.First(fact => fact.Id == StandardSandboxEnvironmentCapabilities.FilesystemReadRestrictions).State;
        return report with
        {
            Capabilities = report.Capabilities.Select(fact => added.Contains(fact.Id)
                ? fact with { State = container, Detail = "The operating system's sandbox inside the container enforces it." }
                : fact).ToArray(),
        };
    }

    private static ExecutionUnitSpec CreateUnitSpec(
        SandboxProvisioningRequest request,
        ResourceRef<RuntimeHost> host, string image,
        SandboxImagePullPolicy pull, SandboxUnitRequest unit)
    {
        SandboxWorkspaceRequest? first = request.Workspaces.FirstOrDefault();
        var mounts = request.Workspaces
            .Where(workspace =>
                workspace.Source.Kind ==
                    ContentSelectorKind.HostPath)
            .Select(workspace =>
                new DockerContainersSandboxMount
                {
                    HostSource =
                        workspace.Source.HostPath!.Path,
                    ContainerPath = new GuestPath(
                        workspace.ExecutionPath.Value),
                    Access = workspace.Root.Access,
                })
            .ToArray();
        DockerContainersSandboxNetworkMode network =
            request.Isolation.Network.Mode switch
            {
                NetworkEgressMode.Blocked =>
                    DockerContainersSandboxNetworkMode.None,
                NetworkEgressMode.Unrestricted =>
                    DockerContainersSandboxNetworkMode.EngineDefault,
                _ => throw new NotSupportedException(
                    "A container of its own has all of the internet or none; only a sandbox can be limited to some names."),
            };
        var options = new DockerContainersSandboxUnitOptions
        {
            Image = image,
            WorkingDirectory = new GuestPath(
                first?.ExecutionPath.Value ?? "/"),
            Mounts = mounts,
            NetworkMode = network,
            Environment =
                new Dictionary<string, string>(
                    request.Isolation.Environment
                        .InjectedVariables,
                    StringComparer.Ordinal),
            ReadOnlyRootFilesystem = unit.ReadOnlyRootFilesystem,
            ScratchMounts = unit.ScratchMounts,
            StartCommand = unit.StartCommand ?? DockerContainersSandboxUnitOptions.DefaultStartCommand,
            SharedMemoryBytes = unit.SharedMemory?.Value,
            User = unit.User,
            SecurityProfile = unit.SecurityProfile,
            Pull = pull,
        };
        return new ExecutionUnitSpec
        {
            PreferredHost = host,
            QuotaPolicy = request.Resources,
            LifecyclePolicy = request.Lifecycle,
        }.WithSandbox(options);
    }

    /// <summary>
    /// The request's image, checked against host policy, or the configured image. A configured image is host
    /// configuration and is not held to the pinning rule; a requested one is.
    /// </summary>
    private (string Image, SandboxImagePullPolicy Pull) ResolveImage(SandboxImageRequest? requested)
    {
        if (requested is null)
        {
            return _options.SandboxImage is { Length: > 0 } configured
                ? (configured, SandboxImagePullPolicy.IfMissing)
                : throw new InvalidOperationException("A SandboxImage is required for a retained container sandbox.");
        }
        string reference = requested.Reference ?? string.Empty;
        if (reference.Length is 0 or > 512 ||
            reference.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)) ||
            reference.StartsWith('-'))
            throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, "The image reference is malformed.");
        if (!IsDigestPinned(reference) && !_options.AllowUnpinnedImages)
            throw new SandboxRequestException(
                SandboxErrorCodes.ImageUnpinned,
                $"Image '{reference}' is not pinned by digest (repo@sha256:...), and this host does not allow unpinned images.");
        string repository = ImageRepository(reference);
        if (_options.AllowedImageRepositories.Count > 0 &&
            !_options.AllowedImageRepositories.Any(allowed => RepositoryMatches(allowed, repository)))
            throw new SandboxRequestException(
                SandboxErrorCodes.ImageNotAllowed,
                $"Image repository '{repository}' is not in this host's allowed repositories.");
        return (reference, requested.Pull);
    }

    internal static bool IsDigestPinned(string reference)
    {
        int at = reference.IndexOf("@sha256:", StringComparison.Ordinal);
        if (at <= 0) return false;
        ReadOnlySpan<char> digest = reference.AsSpan(at + "@sha256:".Length);
        return digest.Length == 64 && !digest.ContainsAnyExcept("0123456789abcdef");
    }

    /// <summary>The repository part of a reference: no digest, no tag (a ':' after the last '/').</summary>
    internal static string ImageRepository(string reference)
    {
        string name = reference.Split('@')[0];
        int slash = name.LastIndexOf('/');
        int colon = name.LastIndexOf(':');
        return colon > slash ? name[..colon] : name;
    }

    internal static bool RepositoryMatches(string allowed, string repository)
    {
        string entry = allowed.EndsWith("/*", StringComparison.Ordinal) ? allowed[..^1] : allowed;
        return entry.EndsWith('/')
            ? repository.StartsWith(entry, StringComparison.Ordinal) && repository.Length > entry.Length
            : string.Equals(entry, repository, StringComparison.Ordinal);
    }

    /// <summary>
    /// The engine shares this kernel only on a Linux host; elsewhere it runs in a VM whose user-namespace support
    /// the provider cannot prove, so the browser sandbox is not claimed there.
    /// </summary>
    public static bool BrowserSandboxAvailable()
    {
        if (!OperatingSystem.IsLinux()) return false;
        try
        {
            if (!int.TryParse(File.ReadAllText("/proc/sys/user/max_user_namespaces").Trim(), out int max) || max <= 0)
                return false;
            const string debianGate = "/proc/sys/kernel/unprivileged_userns_clone";
            return !File.Exists(debianGate) || File.ReadAllText(debianGate).Trim() != "0";
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private static string NormalizeContainerPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) ||
            !path.StartsWith('/') ||
            path.Contains('\\') ||
            path.Contains('\0') ||
            path.Split('/').Any(segment =>
                segment is "." or ".."))
        {
            throw new ArgumentException(
                $"Container workspace path '{path}' must be absolute and normalized.",
                nameof(path));
        }
        return path.Length > 1
            ? path.TrimEnd('/')
            : path;
    }
}
