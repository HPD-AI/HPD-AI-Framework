namespace HPD.Environment.Containers.Docker;

using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing.Container;

internal sealed class DockerContainersExecutionUnitProvider(DockerContainersProviderState state)
    : IExecutionUnitProvider
{
    private static readonly ProviderResourceShape Shape = new(
        new TargetKind("execution-unit"),
        TargetRouteSegmentKind.ExecutionUnit,
        TargetHandleLifetime.Lease,
        TargetHandleAuthority.Observe |
        TargetHandleAuthority.Control |
        TargetHandleAuthority.Invoke,
        new SchemaId("hpd.execution.docker-containers.execution-unit.handle.v1"));

    public ProviderId ProviderId =>
        DockerContainersProviderDescriptor.ProviderId;

    public async ValueTask<ExecutionUnitStatus> EnsureAsync(
        ResourceMetadata<ExecutionUnit> metadata,
        ExecutionUnitSpec spec,
        ExecutionUnitStatus? observed,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (spec.PreferredHost is not { } host)
            return Failed(
                metadata,
                "DockerContainers.ExecutionUnitHostRequired",
                "Docker Containers execution units require the Docker Containers runtime host.");
        ProviderLedgerLookup<
            ProviderResourceEntry<
                RuntimeHost,
                RuntimeHostSpec,
                RuntimeHostStatus>> hostLookup = state.Ledger.TryGet<
                    RuntimeHost,
                    RuntimeHostSpec,
                    RuntimeHostStatus>(host);
        if (!hostLookup.Succeeded ||
            hostLookup.Entry!.Status.HostPhase != RuntimeHostPhase.Ready)
        {
            return Failed(
                metadata,
                "DockerContainers.ExecutionUnitHostNotReady",
                hostLookup.Diagnostic?.Message ??
                "The Docker Containers runtime host is not ready.");
        }

        DockerContainersSandboxUnitOptions? sandboxOptions =
            DockerContainersSandboxUnitExtension.TryRead(spec);
        var status = new ExecutionUnitStatus
        {
            Phase = ResourcePhase.Ready,
            UnitPhase = ExecutionUnitPhase.Ready,
            ObservedGeneration = metadata.Generation,
            AssignedHost = host,
            LastTransitionAt = DateTimeOffset.UtcNow,
        };
        ProviderResourceEntry<
            ExecutionUnit,
            ExecutionUnitSpec,
            ExecutionUnitStatus> entry =
            state.Ledger.Upsert(metadata, spec, status, Shape);
        status = status with
        {
            Handle = entry.TargetHandle,
            NamespaceHandle = entry.ProviderHandle,
            WorkloadStorage = ResolveStorage(
                metadata,
                spec,
                entry.ProviderHandle),
        };
        state.Ledger.Upsert(metadata, spec, status, Shape);
        if (sandboxOptions is null)
        {
            return status;
        }

        try
        {
            DockerContainersSandboxContainer container =
                DockerContainersSandboxUnitExtension.TryReadRules(spec) is { } rules
                    ? await OpenSandboxAsync(
                        metadata,
                        sandboxOptions,
                        rules,
                        spec.QuotaPolicy,
                        cancellationToken).ConfigureAwait(false)
                    : await CreateSandboxContainerAsync(
                        metadata,
                        sandboxOptions,
                        spec.QuotaPolicy,
                        cancellationToken).ConfigureAwait(false);
            state.RegisterSandboxContainer(container);
            return status;
        }
        catch
        {
            state.Ledger.Remove<
                ExecutionUnit,
                ExecutionUnitSpec,
                ExecutionUnitStatus>(entry.Resource);
            throw;
        }
    }

    public async ValueTask<ExecutionUnitStatus> StopAsync(
        TargetHandle<ExecutionUnit> unit,
        StopPolicy policy,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ProviderResourceEntry<
            ExecutionUnit,
            ExecutionUnitSpec,
            ExecutionUnitStatus> entry = Require(unit);
        if (state.GetSandboxContainer(
                entry.Resource.Id.Value) is { Rules: not null } sandbox)
        {
            await CloseSandboxAsync(sandbox, cancellationToken)
                .ConfigureAwait(false);
        }
        else if (state.GetSandboxContainer(
                entry.Resource.Id.Value) is { } container)
        {
            int timeoutSeconds = Math.Clamp(
                checked((int)Math.Ceiling(
                    policy.GracePeriod.TotalSeconds)),
                1,
                300);
            await DockerContainersCli.RunAsync(
                    state.Options,
                    container.EngineSocketPath,
                    [
                        "stop",
                        "--time",
                        timeoutSeconds.ToString(
                            System.Globalization.CultureInfo
                                .InvariantCulture),
                        container.ContainerId,
                    ],
                    TimeSpan.FromSeconds(timeoutSeconds + 20),
                    cancellationToken).ConfigureAwait(false);
        }
        ExecutionUnitStatus stopped = entry.Status with
        {
            Phase = ResourcePhase.Ready,
            UnitPhase = ExecutionUnitPhase.Stopped,
            LastTransitionAt = DateTimeOffset.UtcNow,
        };
        state.Ledger.Upsert(
            Metadata(entry.Resource),
            entry.Spec,
            stopped,
            Shape);
        return stopped;
    }

    public async ValueTask DeleteAsync(
        ResourceRef<ExecutionUnit> unit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ProviderLedgerLookup<
            ProviderResourceEntry<
                ExecutionUnit,
                ExecutionUnitSpec,
                ExecutionUnitStatus>> lookup = state.Ledger.TryGet<
                    ExecutionUnit,
                    ExecutionUnitSpec,
                    ExecutionUnitStatus>(unit);
        DockerContainersSandboxContainer? container =
            state.GetSandboxContainer(unit.Id.Value);
        if (container is { Rules: not null })
        {
            await CloseSandboxAsync(container, cancellationToken)
                .ConfigureAwait(false);
            _ = state.RemoveSandboxContainer(unit.Id.Value);
        }
        else if (container is not null)
        {
            await DockerContainersCli.RunAsync(
                    state.Options,
                    container.EngineSocketPath,
                    [
                        "rm",
                        "--force",
                        container.ContainerId,
                    ],
                    TimeSpan.FromSeconds(30),
                    cancellationToken).ConfigureAwait(false);
            _ = state.RemoveSandboxContainer(unit.Id.Value);
        }
        if (lookup.Succeeded &&
            lookup.Entry!.Status.WorkloadStorage is { } allocation &&
            allocation.StorageClass is not StorageClass.AppDurable)
            DeleteOwnedStorage(allocation.EffectiveRuntimePath);
        state.Ledger.Remove<
            ExecutionUnit,
            ExecutionUnitSpec,
            ExecutionUnitStatus>(unit);
        return;
    }

    /// <summary>
    /// Opens a sandbox in the shared container, and starts nothing in it once: where the container cannot hold it, that must show now and not
    /// at the agent's first command.
    /// </summary>
    private async Task<DockerContainersSandboxContainer> OpenSandboxAsync(
        ResourceMetadata<ExecutionUnit> metadata,
        DockerContainersSandboxUnitOptions options,
        SandboxIsolationPlan rules,
        ResourceQuotaPolicy quota,
        CancellationToken cancellationToken)
    {
        SharedSandboxContainer shared = state.Shared!;
        string id = await shared.EnsureAsync(options.Image, quota, cancellationToken).ConfigureAwait(false);
        var sandbox = new DockerContainersSandboxContainer(
            metadata.Id.Value, metadata.Scope, id, id, options,
            DockerContainersCli.ResolvePath(state.Options), state.EngineSocket, metadata.Generation) { Rules = rules };
        try
        {
            var check = new RunInSandbox { Sandbox = metadata.Id.Value, Process = "check", Rules = rules };
            if (!await shared.RequestAsync(id, check, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false))
                throw new SandboxRequestException(SandboxErrorCodes.UnitExited, "The container of the sandboxes ended while one was opened.");
            return sandbox;
        }
        catch (InvalidOperationException error)
        {
            await CloseSandboxAsync(sandbox, CancellationToken.None).ConfigureAwait(false);
            if (error is SandboxRequestException)
                throw;
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported, $"The container cannot hold a sandbox with these rules: {error.Message}");
        }
    }

    private Task CloseSandboxAsync(DockerContainersSandboxContainer sandbox, CancellationToken cancellationToken) =>
        state.Shared!.RequestAsync(
            sandbox.ContainerId, new CloseSandbox { Sandbox = sandbox.ExecutionUnitId }, TimeSpan.FromSeconds(30), cancellationToken);

    private async ValueTask<DockerContainersSandboxContainer>
        CreateSandboxContainerAsync(
            ResourceMetadata<ExecutionUnit> metadata,
            DockerContainersSandboxUnitOptions options,
            ResourceQuotaPolicy quota,
            CancellationToken cancellationToken)
    {
        string docker = DockerContainersCli.ResolvePath(
            state.Options);
        string? socket = state.EngineSocket;
        string name = DockerContainersCli.ContainerName(
            metadata.Id.Value);
        if (options.Pull == SandboxImagePullPolicy.Never)
        {
            try
            {
                _ = await DockerContainersCli.RunAsync(
                        state.Options,
                        socket,
                        ["image", "inspect", "--format", "{{.Id}}", options.Image],
                        TimeSpan.FromSeconds(15),
                        cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException)
            {
                throw new SandboxRequestException(
                    SandboxErrorCodes.ImageMissing,
                    $"Image '{options.Image}' is not present in the engine and the request does not allow a pull.");
            }
        }
        IReadOnlyList<string> createArguments =
            BuildCreateArguments(
                metadata,
                name,
                options,
                quota);
        string containerId = await DockerContainersCli.RunAsync(
                state.Options,
                socket,
                createArguments,
                options.Pull == SandboxImagePullPolicy.Never
                    ? TimeSpan.FromSeconds(60)
                    : TimeSpan.FromMinutes(10),
                cancellationToken).ConfigureAwait(false);
        containerId = containerId.Trim().Split('\n')[^1].Trim();
        if (containerId.Length is < 12 or > 64 ||
            containerId.Any(character =>
                !char.IsAsciiHexDigit(character)))
        {
            throw new InvalidOperationException(
                "DockerContainers.SandboxContainerIdentityInvalid: Docker did not return a valid container identity.");
        }
        try
        {
            _ = await DockerContainersCli.RunAsync(
                    state.Options,
                    socket,
                    [
                        "start",
                        containerId,
                    ],
                    TimeSpan.FromSeconds(30),
                    cancellationToken).ConfigureAwait(false);
            if (!options.StartCommand.SequenceEqual(
                    DockerContainersSandboxUnitOptions.DefaultStartCommand))
            {
                // A start command that exits at once (bad path, missing display server...) fails creation here
                // rather than on the first workload command.
                await Task.Delay(
                    TimeSpan.FromMilliseconds(300),
                    cancellationToken).ConfigureAwait(false);
                string state_ = await DockerContainersCli.RunAsync(
                        state.Options,
                        socket,
                        ["inspect", "--format", "{{.State.Running}} {{.State.ExitCode}}", containerId],
                        TimeSpan.FromSeconds(10),
                        cancellationToken).ConfigureAwait(false);
                if (!state_.StartsWith("true", StringComparison.OrdinalIgnoreCase))
                {
                    string logs = string.Empty;
                    try
                    {
                        logs = await DockerContainersCli.RunAsync(
                                state.Options,
                                socket,
                                ["logs", "--tail", "20", containerId],
                                TimeSpan.FromSeconds(10),
                                cancellationToken,
                                includeStandardError: true).ConfigureAwait(false);
                    }
                    catch (InvalidOperationException)
                    {
                    }
                    throw new SandboxRequestException(
                        SandboxErrorCodes.UnitExited,
                        $"The unit's start command exited (state '{state_.Trim()}'). {logs.Trim()}");
                }
            }
        }
        catch
        {
            try
            {
                _ = await DockerContainersCli.RunAsync(
                        state.Options,
                        socket,
                        [
                            "rm",
                            "--force",
                            containerId,
                        ],
                        TimeSpan.FromSeconds(30),
                        CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
            }
            throw;
        }
        return new DockerContainersSandboxContainer(
            metadata.Id.Value,
            metadata.Scope,
            containerId,
            name,
            options,
            docker,
            socket,
            metadata.Generation);
    }

    private IReadOnlyList<string> BuildCreateArguments(
        ResourceMetadata<ExecutionUnit> metadata,
        string name,
        DockerContainersSandboxUnitOptions options,
        ResourceQuotaPolicy quota)
    {
        var arguments = new List<string>
        {
            "create",
            "--name",
            name,
            "--label",
            $"io.hpd.provider={ProviderId.Value}",
            "--label",
            $"io.hpd.execution-unit={metadata.Id.Value}",
            "--workdir",
            options.WorkingDirectory.Value,
        };
        if (options.ReadOnlyRootFilesystem)
        {
            arguments.Add("--read-only");
        }
        arguments.Add("--network");
        arguments.Add(options.NetworkMode switch
        {
            DockerContainersSandboxNetworkMode.None => "none",
            DockerContainersSandboxNetworkMode.EngineDefault =>
                "bridge",
            _ => throw new ArgumentOutOfRangeException(
                nameof(options),
                "Unsupported sandbox network mode."),
        });
        foreach (DockerContainersSandboxMount mount in options.Mounts)
        {
            string source = Path.GetFullPath(
                mount.HostSource.Value);
            if (source.Contains(':', StringComparison.Ordinal) ||
                source.Contains(',', StringComparison.Ordinal))
            {
                throw new InvalidOperationException(
                    $"DockerContainers.SandboxMountPathUnsupported: '{source}' contains a character reserved by the Docker volume syntax.");
            }
            arguments.Add("--volume");
            arguments.Add(
                $"{source}:{mount.ContainerPath.Value}:" +
                (mount.Access == AccessMode.ReadOnly
                    ? "ro"
                    : "rw"));
        }
        foreach (SandboxScratchMount mount in options.ScratchMounts)
        {
            arguments.Add("--tmpfs");
            arguments.Add(
                $"{mount.Path}:rw,nosuid,nodev" +
                (mount.NoExec ? ",noexec" : string.Empty) +
                (mount.Size is { } size
                    ? ",size=" + size.Value.ToString(
                        System.Globalization.CultureInfo.InvariantCulture)
                    : string.Empty));
        }
        if (options.SharedMemoryBytes is { } shm)
        {
            arguments.Add("--shm-size");
            arguments.Add(shm.ToString(
                System.Globalization.CultureInfo.InvariantCulture));
        }
        if (options.SecurityProfile ==
            SandboxSecurityProfile.BrowserSandbox)
        {
            arguments.Add("--security-opt");
            arguments.Add("seccomp=" + SecurityProfiles.WriteSeccomp(state.WorkloadStateRoot, "browser-sandbox.json"));
        }
        arguments.Add("--pull");
        arguments.Add(options.Pull == SandboxImagePullPolicy.Never
            ? "never"
            : "missing");
        foreach ((string key, string value) in
                 options.Environment.OrderBy(
                     pair => pair.Key,
                     StringComparer.Ordinal))
        {
            arguments.Add("--env");
            arguments.Add($"{key}={value}");
        }
        if (options.User is not null)
        {
            arguments.Add("--user");
            arguments.Add(options.User);
        }
        arguments.AddRange(ResourceArguments(quota));
        arguments.Add(options.Image);
        arguments.AddRange(options.StartCommand);
        return arguments;
    }

    /// <summary>What a container may use of the machine.</summary>
    internal static IEnumerable<string> ResourceArguments(ResourceQuotaPolicy quota)
    {
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        if (quota.CpuCores is { } cpu)
            yield return $"--cpus={cpu.ToString(invariant)}";
        if (quota.MemoryBytes is { } memory)
            yield return $"--memory={memory.ToString(invariant)}";
        if (quota.ProcessCount is { } processes)
            yield return $"--pids-limit={processes.ToString(invariant)}";
    }

    private void DeleteOwnedStorage(string effectivePath)
    {
        string allocationsRoot = Path.GetFullPath(
            Path.Combine(state.WorkloadStateRoot, "allocations"));
        string candidate = Path.GetFullPath(effectivePath);
        if (!candidate.StartsWith(
                allocationsRoot + Path.DirectorySeparatorChar,
                StringComparison.Ordinal) ||
            Path.GetDirectoryName(candidate) != allocationsRoot)
            throw new InvalidOperationException(
                "DockerContainers.WorkloadStorageOwnershipInvalid: refusing to delete storage outside the provider allocation root.");
        if (Directory.Exists(candidate))
            Directory.Delete(candidate, recursive: true);
    }

    public async ValueTask<ExecutionUnitStatus> GetStatusAsync(
        TargetHandle<ExecutionUnit> unit,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ProviderResourceEntry<
            ExecutionUnit,
            ExecutionUnitSpec,
            ExecutionUnitStatus> entry = Require(unit);
        if (state.GetSandboxContainer(
                entry.Resource.Id.Value) is not { } container)
        {
            return entry.Status;
        }
        string running;
        try
        {
            running = await DockerContainersCli.RunAsync(
                    state.Options,
                    container.EngineSocketPath,
                    [
                        "container",
                        "inspect",
                        "--format",
                        "{{.State.Running}} {{.State.ExitCode}}",
                        container.ContainerId,
                    ],
                    TimeSpan.FromSeconds(10),
                    cancellationToken).ConfigureAwait(false);
        }
        catch (InvalidOperationException error) when (
            error.Message.Contains("No such container", StringComparison.OrdinalIgnoreCase))
        {
            running = "removed";
        }
        bool isRunning = running.StartsWith(
            "true",
            StringComparison.OrdinalIgnoreCase);
        // A unit nobody stopped whose primary process is gone has failed: its start command must keep running.
        bool exited = !isRunning &&
            entry.Status.UnitPhase is not (
                ExecutionUnitPhase.Stopped or ExecutionUnitPhase.Failed);
        ExecutionUnitStatus observed = exited
            ? entry.Status with
            {
                Phase = ResourcePhase.Failed,
                UnitPhase = ExecutionUnitPhase.Failed,
                LastTransitionAt = DateTimeOffset.UtcNow,
                Diagnostics =
                [
                    new Diagnostic
                    {
                        Severity = DiagnosticSeverity.Error,
                        Code = new DiagnosticCode(SandboxErrorCodes.UnitExited),
                        Message = $"The unit's container is not running (state '{running.Trim()}').",
                        ProviderId = ProviderId,
                    },
                ],
            }
            : entry.Status with
            {
                UnitPhase = isRunning
                    ? ExecutionUnitPhase.Running
                    : entry.Status.UnitPhase,
                LastTransitionAt = DateTimeOffset.UtcNow,
            };
        state.Ledger.Upsert(
            Metadata(entry.Resource),
            entry.Spec,
            observed,
            Shape);
        return observed;
    }

    private ProviderResourceEntry<
        ExecutionUnit,
        ExecutionUnitSpec,
        ExecutionUnitStatus> Require(TargetHandle<ExecutionUnit> handle)
    {
        ProviderLedgerLookup<
            ProviderResourceEntry<
                ExecutionUnit,
                ExecutionUnitSpec,
                ExecutionUnitStatus>> lookup = state.Ledger.TryGet<
                    ExecutionUnit,
                    ExecutionUnitSpec,
                    ExecutionUnitStatus>(handle);
        return lookup.Succeeded
            ? lookup.Entry!
            : throw new InvalidOperationException(
                $"{lookup.Diagnostic!.Code.Value}: {lookup.Diagnostic.Message}");
    }

    private ExecutionUnitStatus Failed(
        ResourceMetadata<ExecutionUnit> metadata,
        string code,
        string message) =>
        new()
        {
            Phase = ResourcePhase.Failed,
            UnitPhase = ExecutionUnitPhase.Failed,
            ReconciliationOutcome =
                ResourceReconciliationOutcome.Rejected,
            ObservedGeneration = metadata.Generation,
            Diagnostics =
            [
                new Diagnostic
                {
                    Severity = DiagnosticSeverity.Error,
                    Code = new DiagnosticCode(code),
                    Message = message,
                    ProviderId = ProviderId,
                },
            ],
        };

    private WorkloadStorageAllocation? ResolveStorage(
        ResourceMetadata<ExecutionUnit> metadata,
        ExecutionUnitSpec spec,
        ProviderOpaqueHandle providerHandle)
    {
        if (spec.WorkloadStorage is not { } request)
            return null;
        if (string.IsNullOrWhiteSpace(request.LogicalId) ||
            request.LogicalId.Length > 128 ||
            request.LogicalId.Any(character =>
                !(char.IsAsciiLetterOrDigit(character) ||
                  character is '.' or '_' or '-')) ||
            !Enum.IsDefined(request.StorageClass))
            throw new InvalidOperationException(
                "DockerContainers.WorkloadStorageRequestInvalid: the workload storage request is malformed.");

        string path = Path.Combine(
            state.WorkloadStateRoot,
            "allocations",
            Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(
                        $"{metadata.Scope.Value}\n{request.LogicalId}")))
                .ToLowerInvariant()[..32]);
        Directory.CreateDirectory(path);
        return new WorkloadStorageAllocation
        {
            LogicalId = request.LogicalId,
            ProviderHandle = providerHandle,
            EffectiveRuntimePath = path,
            StorageClass = request.StorageClass,
            Generation = metadata.Generation,
        };
    }

    private static ResourceMetadata<ExecutionUnit> Metadata(
        ResourceRef<ExecutionUnit> resource) =>
        new()
        {
            Id = resource.Id,
            Kind = new ResourceKind("ExecutionUnit"),
            Scope = resource.Scope,
            Generation =
                resource.Generation ?? new ResourceGeneration(1),
            SchemaVersion = new SchemaVersion("1"),
        };
}
