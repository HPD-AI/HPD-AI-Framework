namespace HPD.Environment.Containers.Docker;

using System.Runtime.InteropServices;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

public sealed partial class DockerContainersProviderModule : ISandboxProvisioningProvider, IAsyncDisposable
{
    private readonly DockerContainersProviderOptions _options;
    private readonly IContainerEngineProbe _engineProbe;
    private readonly IContainerEngineNetworkClient _networkClient;
    private readonly DockerContainersProviderState _state;

    /// <summary>Closes the container of the sandboxes. Its copied folders are written back here, however long that takes: the runtime gives a host seconds to end.</summary>
    public async ValueTask DisposeAsync()
    {
        if (_state.Shared is { } shared)
            await shared.CloseAsync().ConfigureAwait(false);
    }

    public DockerContainersProviderModule()
        : this(new DockerContainersProviderOptions())
    {
    }

    public DockerContainersProviderModule(
        DockerContainersProviderOptions options)
        : this(options, engineProbe: null, networkClient: null)
    {
    }

    internal DockerContainersProviderModule(
        DockerContainersProviderOptions options,
        IContainerEngineProbe? engineProbe,
        IContainerEngineNetworkClient? networkClient = null,
        SharedSandboxContainerDefinition? shared = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _engineProbe = engineProbe ?? new DockerCompatibleEngineProbe(options);
        _networkClient =
            networkClient ?? new DockerCompatibleNetworkClient();
        _state = new DockerContainersProviderState(_options, shared);
    }

    public ProviderDescriptor Descriptor =>
        DockerContainersProviderDescriptor.Create(_options);

    internal AuthorityAuditEvent[] GetAuthorityAuditEvents(
        string authorityId) =>
        _state.GetAuthorityAudit(authorityId);

    public void Register(IProviderRegistrationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddProviderCapabilityReporter(
            new DockerContainersCapabilityReporter(_options));
        var hostProvider = new DockerContainersRuntimeHostProvider(_state);
        builder.AddRuntimeHostProvider(hostProvider);
        builder.AddRuntimeHostResetProvider(hostProvider);
        builder.AddExecutionUnitProvider(
            new DockerContainersExecutionUnitProvider(_state));
        var processProvider =
            new DockerContainersProcessProvider(_state);
        builder.AddProcessProvider(processProvider);
        builder.AddContentProjectionProvider(
            new DockerContainersContentProjectionProvider(
                _state,
                processProvider));
        builder.AddWorkspaceFileStoreProvider(
            new DockerContainersWorkspaceFileStoreProvider(
                _state,
                processProvider));
        builder.AddEngineControlPlaneProvider(
            new DockerContainersEngineControlPlaneProvider(
                _state,
                _engineProbe));
        builder.AddAuthorityBindingProvider(
            new DockerContainersAuthorityBindingProvider(_state));
        builder.AddEndpointPublicationProvider(
            new DockerContainersEndpointPublicationProvider(_state));
        var networkProvider =
            new DockerContainersNetworkProvider(_state, _networkClient);
        builder.AddNetworkProvider(networkProvider);
        builder.AddNetworkMembershipProvider(networkProvider);
        builder.AddServiceDiscoveryProvider(
            new DockerContainersServiceDiscoveryProvider(_state));
        var storageProvider = new DockerContainersStorageProvider(_state);
        builder.AddStoragePoolProvider(storageProvider);
        builder.AddDurableVolumeProvider(storageProvider);
        builder.AddStorageReservationProvider(storageProvider);
        builder.AddVolumeBackupProvider(storageProvider);
        builder.AddVolumeRestoreProvider(storageProvider);
    }

    public void RegisterJsonTypes(IProviderJsonTypeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
    }
}

public static class DockerContainersRegistrationExtensions
{
    public static EnvironmentProviderRegistry RegisterDockerContainers(
        this EnvironmentProviderRegistry registry,
        DockerContainersProviderOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.RegisterModule(
            new DockerContainersProviderModule(
                options ?? new DockerContainersProviderOptions()));
        return registry;
    }
}

public static class DockerContainersProviderDescriptor
{
    public static readonly ProviderId ProviderId =
        new("hpd.execution.docker-containers");

    public const string CapabilityPrefix = "hpd.execution.docker-containers";
    public static readonly CapabilityId NativeHostCapability =
        new($"{CapabilityPrefix}.runtime-host.native");
    public static readonly CapabilityId ContainerIsolationCapability =
        StandardEnvironmentCapabilities.ContainerIsolation;
    public static readonly CapabilityId ProcessIsolationCapability =
        StandardEnvironmentCapabilities.ProcessIsolation;
    public static readonly CapabilityId SharedHostKernelCapability =
        StandardEnvironmentCapabilities.SharedHostKernel;
    public static readonly CapabilityId HardwareVirtualizationCapability =
        StandardEnvironmentCapabilities.HardwareVirtualization;
    public static readonly CapabilityId GuestAgentBoundaryCapability =
        StandardEnvironmentCapabilities.GuestAgentBoundary;
    public static readonly CapabilityId MediatedEngineAuthorityCapability =
        StandardEnvironmentCapabilities.MediatedEngineAuthority;
    public static readonly CapabilityId HostLocalEndpointCapability =
        StandardEnvironmentCapabilities.HostLocalEndpointPublication;

    public static readonly ProviderContractKind FirstSliceContracts =
        ProviderContractKind.RuntimeHost |
        ProviderContractKind.ExecutionUnit |
        ProviderContractKind.ProcessInvocation |
        ProviderContractKind.ContentProjection |
        ProviderContractKind.WorkspaceFileStore |
        ProviderContractKind.Network |
        ProviderContractKind.NetworkMembership |
        ProviderContractKind.ServiceDiscovery |
        ProviderContractKind.EndpointPublication |
        ProviderContractKind.AuthorityBinding |
        ProviderContractKind.EngineControlPlane |
        ProviderContractKind.StoragePool |
        ProviderContractKind.DurableVolume |
        ProviderContractKind.StorageReservation |
        ProviderContractKind.VolumeBackup |
        ProviderContractKind.VolumeRestore;

    public static ProviderDescriptor Create(
        DockerContainersProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new ProviderDescriptor
        {
            Id = ProviderId,
            DisplayName = "HPD Local Environment Provider",
            ContractVersion = new SemanticVersion(1, 0, 0),
            ProviderVersion = new SemanticVersion(0, 1, 0, "preview"),
            ContractKinds = FirstSliceContracts,
            TrustLevel = ProviderTrustLevel.BuiltIn,
            DefaultActivationScope = ProviderActivationScope.Runtime,
            SupportedActivationScopes = [ProviderActivationScope.Runtime],
            ActivationModels =
            [
                new ProviderActivationModel(
                    ProviderActivationKind.InProcess,
                    ProviderActivationScope.Runtime,
                    ProviderTransportKind.None),
            ],
            HostPlatforms =
            [
                new PlatformSpec("macos", "arm64"),
                new PlatformSpec("macos", "x64"),
                new PlatformSpec("linux", "arm64"),
                new PlatformSpec("linux", "x64"),
                new PlatformSpec("windows", "arm64"),
                new PlatformSpec("windows", "x64"),
            ],
            GuestPlatforms = [],
            Discovery =
            [
                new ProviderDiscoveryDescriptor(
                    ProviderDiscoveryKind.StaticModule),
            ],
            HostDependencies =
            [
                new HostDependencyRequirement(
                    new HostDependencyRef(
                        HostDependencyKind.ProviderDefined,
                        "local-container-engine"),
                    Required: true,
                    Detail:
                        "An explicitly configured or unambiguous well-known local container-engine socket."),
            ],
        };
    }

    public static PlatformSpec CurrentPlatform() =>
        new(
            RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                ? "macos"
                : RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
                    ? "linux"
                    : RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                        ? "windows"
                        : "unknown",
            RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant());
}

internal sealed class DockerContainersCapabilityReporter(
    DockerContainersProviderOptions options)
    : IProviderCapabilityReporter
{
    public ValueTask<ProviderCapabilityReport> GetCapabilitiesAsync(
        ProviderId providerId,
        CancellationToken cancellationToken = default) =>
        GetCapabilitiesAsync(
            providerId,
            new ProviderCapabilityQuery(CapabilityRequirementSet.Empty),
            cancellationToken);

    public ValueTask<ProviderCapabilityReport> GetCapabilitiesAsync(
        ProviderId providerId,
        ProviderCapabilityQuery query,
        CancellationToken cancellationToken = default)
    {
        PlatformSpec host =
            query.HostPlatform ??
            DockerContainersProviderDescriptor.CurrentPlatform();
        bool supported =
            string.Equals(
                host.OperatingSystem,
                "macos",
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(
                host.OperatingSystem,
                "linux",
                StringComparison.OrdinalIgnoreCase) ||
            string.Equals(
                host.OperatingSystem,
                "windows",
                StringComparison.OrdinalIgnoreCase);
        CapabilityState available = supported
            ? CapabilityState.Supported
            : CapabilityState.Unsupported;
        CapabilityState sandboxAvailable = CapabilityState.Unsupported;
        string? missing = null;
        try
        {
            _ = DockerContainersCli.ResolvePath(options);
            sandboxAvailable = CapabilityState.RequiresConfiguration;
            _ = DockerContainersCli.ResolveEngineSocket(options);
            sandboxAvailable = available;
        }
        catch (InvalidOperationException error)
        {
            missing = error.Message;
        }

        CapabilityFact Sandbox(CapabilityId id, string detail) => SandboxFact(id, sandboxAvailable, missing ?? detail);
        return ValueTask.FromResult(new ProviderCapabilityReport
        {
            ProviderId = providerId,
            ObservedAt = DateTimeOffset.UtcNow,
            HostPlatform = host,
            Capabilities =
            [
                Fact(
                    DockerContainersProviderDescriptor.NativeHostCapability,
                    ProviderContractKind.RuntimeHost,
                    available,
                    "The current operating-system host is the logical runtime host."),
                Fact(
                    DockerContainersProviderDescriptor.ProcessIsolationCapability,
                    ProviderContractKind.ExecutionUnit,
                    available,
                    "Workloads use provider-owned execution-unit and process boundaries."),
                Fact(
                    DockerContainersProviderDescriptor.ContainerIsolationCapability,
                    ProviderContractKind.ExecutionUnit,
                    available,
                    "Workloads use the selected host container engine."),
                Fact(
                    DockerContainersProviderDescriptor.SharedHostKernelCapability,
                    ProviderContractKind.ExecutionUnit,
                    !supported
                        ? CapabilityState.Unsupported
                        : OperatingSystem.IsLinux()
                            ? CapabilityState.Supported
                            : CapabilityState.Degraded,
                    OperatingSystem.IsLinux()
                        ? "The selected local engine executes workloads in Linux containers sharing the Linux host kernel."
                        : "The container engine may execute Linux workloads in an engine-managed VM; sharing this machine's kernel is not claimed."),
                Fact(
                    DockerContainersProviderDescriptor.HardwareVirtualizationCapability,
                    ProviderContractKind.RuntimeHost,
                    OperatingSystem.IsLinux()
                        ? CapabilityState.Unsupported
                        : CapabilityState.Degraded,
                    OperatingSystem.IsLinux()
                        ? "The provider does not create a hardware-virtualized boundary on Linux."
                        : "A container engine may use a hardware-virtualized VM, but the provider does not own or prove that boundary."),
                Fact(
                    DockerContainersProviderDescriptor.GuestAgentBoundaryCapability,
                    ProviderContractKind.RuntimeHost,
                    CapabilityState.Unsupported,
                    "The Local provider has no guest or guest-agent boundary."),
                Fact(
                    DockerContainersProviderDescriptor.MediatedEngineAuthorityCapability,
                    ProviderContractKind.AuthorityBinding |
                    ProviderContractKind.EngineControlPlane,
                    available,
                    "Engine authority remains inside the provider and is leased to HPDOS operations."),
                Fact(
                    DockerContainersProviderDescriptor.HostLocalEndpointCapability,
                    ProviderContractKind.EndpointPublication,
                    available,
                    "HPD-owned loopback TCP publications mediate private App service access."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.ProcessExecution,
                    "Commands execute through Docker exec inside the retained sandbox container."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.ProcessOutput,
                    "Docker exec standard output and standard error are captured and streamed."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.ProcessCancellation,
                    "Retained process handles support stop and process-tree cleanup."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.RetainedProcessObservation,
                    "The provider retains process status and output."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.BackgroundProcessOwnership,
                    CapabilityState.Unsupported,
                    "A detached Docker exec process cannot yet be adopted and owned through a scoped container-side process authority."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.ProcessOutputReplay,
                    "Completed output remains replayable by the retained process handle."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.FilesystemReadRestrictions,
                    "The operating system's sandbox inside the container enforces it."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.FilesystemWriteRestrictions,
                    "The operating system's sandbox inside the container enforces it."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.SymlinkHandling,
                    "The operating system's sandbox inside the container enforces it."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.NetworkBlock,
                    "The operating system's sandbox inside the container enforces it."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.UnixSocketRestriction,
                    "The host engine socket is never mounted into sandbox containers."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.EnvironmentFiltering,
                    "Only provider-validated environment entries are injected."),
                .. UnsupportedSandboxFact(
                    StandardSandboxEnvironmentCapabilities.ProcessIdentity,
                    "Every process of a sandbox runs as the container's user."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.StandardInput,
                    "Docker exec interactive stdin is connected to the process handle."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.ResourceLimits,
                    "Container CPU, memory, and PID limits are applied at creation."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.ContentProjection,
                    "Validated bind mounts realize directory content projections."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.SessionCleanup,
                    "Processes, projections, and the sandbox are released in order."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.LongRunningProcesses,
                    "Long-running processes are sidecar exec processes, gated on readiness and restarted per policy."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.NetworkAllowlist,
                    "The operating system's sandbox inside the container enforces it."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.NetworkFiltering,
                    "The operating system's sandbox inside the container enforces it."),
                Sandbox(
                    StandardSandboxEnvironmentCapabilities.NetworkProxyMediation,
                    "The operating system's sandbox inside the container enforces it."),
                .. UnsupportedSandboxFact(
                    StandardSandboxEnvironmentCapabilities.Pty,
                    "Retained-process Docker exec does not expose a PTY in this provider."),
                .. UnsupportedSandboxFact(
                    StandardSandboxEnvironmentCapabilities.LocalPortBinding,
                    "Sandbox containers do not publish local ports through an approved endpoint policy."),
                .. UnsupportedSandboxFact(
                    StandardSandboxEnvironmentCapabilities.ViolationObservation,
                    "Container policy violations are not exported as provider events."),
                .. WorkspaceFacts(
                    sandboxAvailable,
                    missing ?? "Workspace operations use a verified local bind source or provider-owned content through the retained container process lane."),
            ],
            HostDependencies =
            [
                new HostDependencyFact(
                    new HostDependencyRef(
                        HostDependencyKind.ProviderDefined,
                        "local-container-engine"),
                    missing is null ? DependencyState.Present : DependencyState.Missing,
                    Detail: missing ?? "A local engine socket was found."),
            ],
            PreflightChecks =
            [
                new ProviderPreflightCheck(
                    "host-platform",
                    supported
                        ? PreflightCheckState.Passed
                        : PreflightCheckState.Failed,
                    supported
                        ? DiagnosticSeverity.Info
                        : DiagnosticSeverity.Error),
            ],
        });
    }

    private static CapabilityFact Fact(
        CapabilityId id,
        ProviderContractKind appliesTo,
        CapabilityState state,
        string detail) =>
        new()
        {
            Id = id,
            Category = new CapabilityCategory("local-environment"),
            AppliesTo = appliesTo,
            State = state,
            Detail = detail,
        };

    private static CapabilityFact SandboxFact(
        CapabilityId id,
        CapabilityState state,
        string detail) =>
        new()
        {
            Id = id,
            Category = new CapabilityCategory("sandbox"),
            AppliesTo =
                ProviderContractKind.ExecutionUnit |
                ProviderContractKind.ProcessInvocation,
            State = state,
            Detail = detail,
        };

    private static CapabilityFact[] UnsupportedSandboxFact(
        CapabilityId id,
        string detail) =>
    [
        SandboxFact(id, CapabilityState.Unsupported, detail),
    ];

    private static CapabilityFact[] WorkspaceFacts(
        CapabilityState state,
        string detail) =>
        StandardWorkspaceEnvironmentCapabilities
            .RequiredFor(AccessMode.ReadWrite)
            .Select(id => new CapabilityFact
            {
                Id = id,
                Category =
                    new CapabilityCategory("workspace"),
                AppliesTo =
                    ProviderContractKind.WorkspaceFileStore,
                State = state,
                Detail = detail,
            })
            .ToArray();
}
