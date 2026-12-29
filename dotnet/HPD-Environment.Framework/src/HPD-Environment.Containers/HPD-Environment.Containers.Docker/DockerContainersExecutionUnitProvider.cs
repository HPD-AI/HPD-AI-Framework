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
            DockerContainersSandboxContainer container = await OpenSandboxAsync(
                metadata, sandboxOptions, spec.QuotaPolicy, cancellationToken).ConfigureAwait(false);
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
        if (state.GetSandboxContainer(entry.Resource.Id.Value) is { } sandbox)
            await CloseSandboxAsync(sandbox, cancellationToken).ConfigureAwait(false);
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
        if (container is not null)
        {
            await CloseSandboxAsync(container, cancellationToken).ConfigureAwait(false);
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
        ResourceQuotaPolicy quota,
        CancellationToken cancellationToken)
    {
        SharedSandboxContainer shared = state.Shared!;
        string id = await shared.EnsureAsync(
            options.Image, quota, internet: options.Rules.Network.Mode != NetworkEgressMode.Blocked, cancellationToken).ConfigureAwait(false);
        var sandbox = new DockerContainersSandboxContainer(
            metadata.Id.Value, metadata.Scope, id, id, options,
            DockerContainersCli.ResolvePath(state.Options), state.EngineSocket, metadata.Generation);
        try
        {
            var check = new RunInSandbox { Sandbox = metadata.Id.Value, Process = "check", Rules = options.Rules };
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
        // A sandbox nobody closed has failed when its container is gone.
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
