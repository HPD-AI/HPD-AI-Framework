namespace HPD.Environment.Containers.Docker;

using HPD.Environment.Contracts;

public sealed partial class DockerContainersProviderModule
{
    public ISandboxProvisioningProvider CreateSessionProvider() => new DockerContainersProviderModule(_options);

    public SandboxProvisioningPlan PrepareSandbox(
        SandboxProvisioningRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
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
        var staged = request.Workspaces.Where(workspace => workspace.CopyInOut).ToArray();
        foreach (var workspace in staged)
        {
            if (workspace.Source is not { Kind: ContentSelectorKind.HostPath, HostPath.Kind: HostPathKind.Directory } ||
                workspace.Root.Access != AccessMode.ReadWrite)
                throw new NotSupportedException("Staged workspace copy-in/out requires a writable host directory.");
        }

        var workspaces = request.Workspaces.Select(workspace => workspace with
        {
            ExecutionPath = new WorkspaceExecutionPath(NormalizeContainerPath(workspace.ExecutionPath.Value)),
            Source = workspace.CopyInOut
                ? new ContentSelector
                {
                    Kind = ContentSelectorKind.ProviderSource,
                    ProviderSource = new ProviderSourceSelection(
                        Descriptor.Id, $"copy-in-out:{workspace.Root.Id.Value}"),
                }
                : workspace.Source,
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
            InitializeWorkspace = async (files, token) =>
            {
                foreach (var workspace in staged)
                {
                    await CopyHostDirectoryAsync(
                        Path.GetFullPath(workspace.Source.HostPath!.Path.Value),
                        files,
                        new WorkspacePath(workspace.Root.Id, string.Empty),
                        token).ConfigureAwait(false);
                }
            },
            FinalizeWorkspace = async files =>
            {
                foreach (var workspace in staged)
                    await CopyWorkspaceFromEnvironmentAsync(workspace, files).ConfigureAwait(false);
            },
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
                    "Filtered container egress is not implemented by the retained Docker Containers sandbox."),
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

    private static async Task CopyHostDirectoryAsync(
        string hostDirectory,
        IWorkspaceFileStore files,
        WorkspacePath logicalDirectory,
        CancellationToken cancellationToken)
    {
        await files.CreateDirectoryAsync(
            logicalDirectory,
            cancellationToken).ConfigureAwait(false);
        foreach (string entry in Directory.EnumerateFileSystemEntries(
                     hostDirectory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            FileAttributes attributes = File.GetAttributes(entry);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                throw new UnauthorizedAccessException(
                    $"Copy-in workspace symlink '{entry}' is denied.");
            }
            WorkspacePath logical = new(
                logicalDirectory.RootId,
                logicalDirectory.RelativePath.Length == 0
                    ? Path.GetFileName(entry)
                    : logicalDirectory.RelativePath.TrimEnd('/') +
                        "/" + Path.GetFileName(entry));
            if ((attributes & FileAttributes.Directory) != 0)
            {
                await CopyHostDirectoryAsync(
                    entry,
                    files,
                    logical,
                    cancellationToken).ConfigureAwait(false);
                continue;
            }
            byte[] content = await File.ReadAllBytesAsync(
                entry,
                cancellationToken).ConfigureAwait(false);
            WorkspaceMutationResult write =
                await files.WriteBytesAsync(
                    logical,
                    content,
                    new WorkspaceWriteCondition(),
                    cancellationToken).ConfigureAwait(false);
            if (write.Outcome != WorkspaceMutationOutcome.Succeeded)
            {
                throw new IOException(
                    write.Message ??
                    $"Copy-in failed for '{logical}'.");
            }
        }
    }

    private static async Task CopyWorkspaceFromEnvironmentAsync(
        SandboxWorkspaceRequest workspace,
        IWorkspaceFileStore files)
    {
        string destination = Path.GetFullPath(
            workspace.Source.HostPath?.Path.Value ??
            throw new ArgumentException(
                "A CopyInOut workspace requires Path.",
                nameof(workspace)));
        Directory.CreateDirectory(destination);
        WorkspaceListResultSet listing =
            await files.ListAsync(
                new WorkspacePath(
                    workspace.Root.Id,
                    string.Empty),
                new WorkspaceListOptions
                {
                    Recursive = true,
                    IncludeHidden = true,
                    RespectIgnoreFiles = false,
                    MaxEntries = 100_000,
                },
                CancellationToken.None).ConfigureAwait(false);
        if (listing.Status is
            WorkspaceListStatus.Failed or
            WorkspaceListStatus.TimedOut or
            WorkspaceListStatus.Cancelled)
        {
            throw new IOException(
                listing.Message ??
                "Copy-out workspace enumeration did not complete.");
        }
        foreach (WorkspaceDirectoryEntry entry in listing.Entries)
        {
            string target = Path.GetFullPath(
                Path.Combine(
                    destination,
                    entry.Path.RelativePath.Replace(
                        '/',
                        Path.DirectorySeparatorChar)));
            string relative = Path.GetRelativePath(
                destination,
                target);
            if (relative == ".." ||
                relative.StartsWith(
                    $"..{Path.DirectorySeparatorChar}",
                    StringComparison.Ordinal) ||
                Path.IsPathRooted(relative))
            {
                throw new UnauthorizedAccessException(
                    $"Copy-out path '{entry.Path}' escapes the host workspace.");
            }
            if (entry.Kind == WorkspaceEntryKind.Directory)
            {
                Directory.CreateDirectory(target);
                continue;
            }
            Directory.CreateDirectory(
                Path.GetDirectoryName(target) ?? destination);
            await using FileStream output = new(
                target,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                useAsync: true);
            long offset = 0;
            while (true)
            {
                WorkspaceBinarySnapshot? snapshot =
                    await files.ReadBytesAsync(
                        entry.Path,
                        new WorkspaceByteReadOptions
                        {
                            Offset = offset,
                            MaxBytes = 1024 * 1024,
                        }).ConfigureAwait(false);
                if (snapshot is null)
                {
                    throw new IOException(
                        $"Copy-out source '{entry.Path}' disappeared.");
                }
                await output.WriteAsync(
                    snapshot.Content,
                    CancellationToken.None).ConfigureAwait(false);
                offset += snapshot.Content.Length;
                if (!snapshot.Truncated ||
                    snapshot.Content.Length == 0)
                {
                    break;
                }
            }
        }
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
