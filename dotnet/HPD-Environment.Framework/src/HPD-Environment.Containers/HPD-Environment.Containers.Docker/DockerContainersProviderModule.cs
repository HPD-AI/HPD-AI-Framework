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
                StringComparison.OrdinalIgnoreCase);
        CapabilityState available = supported
            ? CapabilityState.Supported
            : CapabilityState.Unsupported;
        bool engineConfigured =
            !string.IsNullOrWhiteSpace(options.EngineSocketPath) &&
            File.Exists(options.EngineSocketPath);
        bool dockerCliAvailable;
        try
        {
            _ = DockerContainersCli.ResolvePath(options);
            dockerCliAvailable = true;
        }
        catch
        {
            dockerCliAvailable = false;
        }
        CapabilityState sandboxAvailable =
            !supported || !dockerCliAvailable
                ? CapabilityState.Unsupported
                : engineConfigured
                    ? CapabilityState.Supported
                    : CapabilityState.RequiresConfiguration;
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
                        : "The container engine may execute Linux workloads in an engine-managed VM; direct macOS kernel sharing is not claimed."),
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
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.ProcessExecution,
                    sandboxAvailable,
                    "Commands execute through Docker exec inside the retained sandbox container."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.ProcessOutput,
                    sandboxAvailable,
                    "Docker exec standard output and standard error are captured and streamed."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.ProcessCancellation,
                    sandboxAvailable,
                    "Retained process handles support stop and process-tree cleanup."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.RetainedProcessObservation,
                    sandboxAvailable,
                    "The provider retains process status and output."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.BackgroundProcessOwnership,
                    CapabilityState.Unsupported,
                    "A detached Docker exec process cannot yet be adopted and owned through a scoped container-side process authority."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.ProcessOutputReplay,
                    sandboxAvailable,
                    "Completed output remains replayable by the retained process handle."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.FilesystemReadRestrictions,
                    sandboxAvailable,
                    "The container root filesystem and validated bind mounts define visible content."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.FilesystemWriteRestrictions,
                    sandboxAvailable,
                    "A read-only root filesystem and mount flags enforce writes."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.SymlinkHandling,
                    sandboxAvailable == CapabilityState.Supported
                        ? CapabilityState.Degraded
                        : sandboxAvailable,
                    "Workspace file access denies symlinks; the container process view preserves mount-provided symlinks."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.NetworkBlock,
                    sandboxAvailable,
                    "Network-none containers provide a blocked network namespace."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.UnixSocketRestriction,
                    sandboxAvailable,
                    "The host engine socket is never mounted into sandbox containers."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.EnvironmentFiltering,
                    sandboxAvailable,
                    "Only provider-validated environment entries are injected."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.ProcessIdentity,
                    sandboxAvailable,
                    "Docker exec applies the requested container user."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.StandardInput,
                    sandboxAvailable,
                    "Docker exec interactive stdin is connected to the process handle."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.ResourceLimits,
                    sandboxAvailable,
                    "Container CPU, memory, and PID limits are applied at creation."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.ContentProjection,
                    sandboxAvailable,
                    "Validated bind mounts realize directory content projections."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.SessionCleanup,
                    sandboxAvailable,
                    "Processes, projections, and the retained container are released in order."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.UnitImage,
                    sandboxAvailable,
                    "A request may name its image; digest pinning and the repository allow-list are host policy."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.UnitStartCommand,
                    sandboxAvailable,
                    "The start command is the container's primary process; its exit fails the unit."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.UnitScratchMounts,
                    sandboxAvailable,
                    "Scratch mounts are private tmpfs mounts with optional size and noexec."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.UnitSharedMemory,
                    sandboxAvailable,
                    "Shared memory is sized with the engine's shm-size."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.UnitUser,
                    sandboxAvailable,
                    "The container and its exec processes run as the requested user."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.BrowserSandbox,
                    DockerContainersProviderModule.BrowserSandboxAvailable()
                        ? sandboxAvailable
                        : CapabilityState.Unsupported,
                    DockerContainersProviderModule.BrowserSandboxAvailable()
                        ? "A shipped seccomp profile allows namespace creation; no privileged mode, no added capabilities."
                        : "User namespaces in the engine's kernel cannot be proven on this host."),
                SandboxFact(
                    StandardSandboxEnvironmentCapabilities.Services,
                    sandboxAvailable,
                    "Services run as sidecar exec processes, gated on readiness and restarted per policy."),
                .. UnsupportedSandboxFact(
                    StandardSandboxEnvironmentCapabilities.NetworkAllowlist,
                    "Container sandboxing currently supports blocked or engine-default networks only."),
                .. UnsupportedSandboxFact(
                    StandardSandboxEnvironmentCapabilities.NetworkFiltering,
                    "Container sandboxing does not mediate filtered egress."),
                .. UnsupportedSandboxFact(
                    StandardSandboxEnvironmentCapabilities.NetworkProxyMediation,
                    "Container sandboxing does not inject an HPD egress proxy."),
                .. UnsupportedSandboxFact(
                    StandardSandboxEnvironmentCapabilities.Pty,
                    "Retained-process Docker exec does not expose a PTY in this provider."),
                .. UnsupportedSandboxFact(
                    StandardSandboxEnvironmentCapabilities.LocalPortBinding,
                    "Sandbox containers do not publish local ports through an approved endpoint policy."),
                .. UnsupportedSandboxFact(
                    StandardSandboxEnvironmentCapabilities.ViolationObservation,
                    "Container policy violations are not exported as provider events."),
                .. WorkspaceFacts(sandboxAvailable),
            ],
            HostDependencies =
            [
                new HostDependencyFact(
                    new HostDependencyRef(
                        HostDependencyKind.ProviderDefined,
                        "local-container-engine"),
                    string.IsNullOrWhiteSpace(options.EngineSocketPath)
                        ? DependencyState.Missing
                        : DependencyState.Present,
                    Detail: string.IsNullOrWhiteSpace(options.EngineSocketPath)
                        ? "No explicit engine socket is configured; bounded well-known discovery may resolve one during activation."
                        : "An explicit local engine socket is configured."),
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
        CapabilityState state) =>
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
                Detail =
                    "Workspace operations use a verified local bind source or provider-owned content through the retained container process lane.",
            })
            .ToArray();
}
