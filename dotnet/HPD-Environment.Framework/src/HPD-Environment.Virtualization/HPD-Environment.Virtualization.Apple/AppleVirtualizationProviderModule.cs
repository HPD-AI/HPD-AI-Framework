namespace HPD.Environment.Virtualization.Apple;

using System.Runtime.InteropServices;
using System.Text.Json.Serialization;
using System.Runtime.CompilerServices;
using HPD.Environment.Virtualization.Apple.Activation;
using HPD.Environment.Virtualization.Apple.Authority;
using HPD.Environment.Virtualization.Apple.Engines;
using HPD.Environment.Virtualization.Apple.ExecutionUnits;
using HPD.Environment.Virtualization.Apple.GuestAgent;
using HPD.Environment.Virtualization.Apple.Hosts;
using HPD.Environment.Virtualization.Apple.Networks;
using HPD.Environment.Virtualization.Apple.Processes;
using HPD.Environment.Virtualization.Apple.Projections;
using HPD.Environment.Virtualization.Apple.Protocol;
using HPD.Environment.Virtualization.Apple.State;
using HPD.Environment.Virtualization.Apple.Storage;
using HPD.Environment.Virtualization.Apple.Workspaces;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing.Programs;
using HPD.Environment.Virtualization.Apple.Sandboxing;
using HPD.Environment.Virtualization.GuestAgent;

public sealed class AppleVirtualizationProviderModule : ISandboxProvisioningProvider
{
    private readonly AppleVirtualizationProviderOptions _options;
    private readonly IAppleVirtualizationHelperClient _helperClient;
    private readonly AppleVirtualizationProviderStateLedger _ledger;
    private readonly IProviderCapabilityReporter _capabilityReporter;
    private readonly PlatformSpec? _hostPlatformOverride;
    private readonly IProviderActivator? _activator;
    private readonly SharedSandboxGuestDefinition? _sandboxes;

    public AppleVirtualizationProviderModule()
        : this(new AppleVirtualizationProviderOptions())
    {
    }

    public AppleVirtualizationProviderModule(AppleVirtualizationProviderOptions options)
        : this(options, helperClient: null, ledger: null, capabilityReporter: null, hostPlatformOverride: null)
    {
    }

    internal AppleVirtualizationProviderModule(IProviderCapabilityReporter capabilityReporter)
        : this(new AppleVirtualizationProviderOptions(), helperClient: null, ledger: null, capabilityReporter, hostPlatformOverride: null)
    {
    }

    internal AppleVirtualizationProviderModule(
        AppleVirtualizationProviderOptions options,
        IAppleVirtualizationHelperClient? helperClient,
        AppleVirtualizationProviderStateLedger? ledger,
        IProviderCapabilityReporter? capabilityReporter = null,
        PlatformSpec? hostPlatformOverride = null,
        SharedSandboxGuestDefinition? sandboxes = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _sandboxes = sandboxes;
        // A folder can only be shared with a machine before it starts.
        _options = sandboxes is null ? options : options with
        {
            GuestImage = options.GuestImage with
            {
                SharedDirectories =
                [
                    .. options.GuestImage.SharedDirectories,
                    .. sandboxes.Mounts.Select(mount => new AppleVirtualizationGuestSharedDirectoryOptions
                    {
                        Tag = mount.Tag, HostPath = mount.Source, ReadOnly = mount.ReadOnly,
                    }),
                ],
            },
        };
        _ledger = ledger ?? new AppleVirtualizationProviderStateLedger();
        if (helperClient is null &&
            _options.FeatureGates.EnableRealHelperActivation &&
            _options.HelperTransportMode == AppleVirtualizationHelperTransportMode.StdIo)
        {
            var activator = new AppleVirtualizationHelperActivator(_options, _ledger);
            _helperClient = activator;
            _activator = activator;
        }
        else
        {
            _helperClient = helperClient ?? CreateDefaultHelperClient(_options);
        }

        _capabilityReporter = capabilityReporter ?? new AppleVirtualizationCapabilityReporter(_options, hostPlatformOverride, sandboxes is not null);
        _hostPlatformOverride = hostPlatformOverride;
    }

    /// <summary>A sandbox in the environment's guest. Its rules are what separates it from the others there.</summary>
    public SandboxProvisioningPlan PrepareSandbox(
        SandboxProvisioningRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (_sandboxes is null)
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported, $"Sandboxes in a guest need the guest of an {nameof(AppleVirtualizationEnvironment)}.");
        if (request.Isolation.Mode != ProcessIsolationMode.Isolated)
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported, "Everything in a guest runs in a sandbox, because others share the guest.");
        if (request.Workspaces.Any(workspace => workspace.CopyInOut))
            throw new SandboxRequestException(SandboxErrorCodes.CapabilityUnsupported, "Folders are shared with a guest and cannot be copied into it.");

        var isolation = SandboxRules.WithFolders(request.Isolation, _sandboxes.Folders.Select(folder => folder.Path), request.Workspaces, "guest");
        var options = new SandboxUnitOptions
        {
            WorkingDirectory = request.Workspaces.FirstOrDefault()?.ExecutionPath.Value ?? "/",
            Rules = SandboxIsolationCompiler.Compile(isolation) with { Programs = request.Programs },
        };
        return new SandboxProvisioningPlan(CreateHostSpec(request), SandboxEnforcementLocation.Guest)
        {
            Activation = CreateActivationSpec(),
            Workspaces = request.Workspaces.Select(workspace => workspace with
            {
                Root = workspace.Root with { PathSemantics = new WorkspacePathSemantics(true, SymlinkEvaluationPolicy.DenySymlinks) },
                SecurityPolicy = workspace.SecurityPolicy with { ReadOnlyEnforcement = ReadOnlyEnforcementPolicy.GuestEnforced },
                // It is the folder on this Mac itself, so there is nothing to bring back at the end.
                FinalizationPolicy = FinalizationPolicy.None,
            }).ToArray(),
            Isolation = isolation,
            CreateUnit = host => new ExecutionUnitSpec
            {
                PreferredHost = host,
                QuotaPolicy = request.Resources,
                LifecyclePolicy = request.Lifecycle,
            }.WithSandbox(options),
        };
    }

    private RuntimeHostSpec CreateHostSpec(
        SandboxProvisioningRequest request) =>
        new()
        {
            PreferredProvider =
                AppleVirtualizationProviderDescriptor.ProviderId,
            Platform = GuestPlatform(),
            Capacity = request.Resources with
            {
                CpuCores = request.Resources.CpuCores ??
                    _options.DefaultCpuCores,
                MemoryBytes = request.Resources.MemoryBytes ??
                    _options.DefaultMemoryBytes,
                StorageBytes = request.Resources.StorageBytes ??
                    _options.DefaultDiskBytes,
            },
            LifecyclePolicy = request.Lifecycle,
            Bootstrap = new RuntimeHostBootstrapSpec
            {
                GuestComponents =
                [
                    new GuestComponentSpec(
                        GuestComponentKind.GuestAgent,
                        "hpd-guest-agent"),
                ],
                ReadinessGates =
                [
                    new ReadinessGateSpec(
                        "guest-agent-handshake",
                        ReadinessGateKind.GuestControlReachable,
                        ReadinessGateScope.GuestControl,
                        new RetryPolicy(
                            MaxAttempts: 30,
                            Delay: TimeSpan.FromSeconds(1)),
                        Timeout: TimeSpan.FromSeconds(30)),
                ],
            },
            TopologyPolicy = new RuntimeTopologyPolicy
            {
                Mode = RuntimeTopologyMode.OneHostPerRuntime,
            },
        };

    private PlatformSpec GuestPlatform()
    {
        string architecture =
            _options.GuestImage.Architecture switch
            {
                AppleVirtualizationGuestArchitectureExpectation.Arm64 =>
                    "arm64",
                AppleVirtualizationGuestArchitectureExpectation.X64 =>
                    "x64",
                _ => RuntimeInformation.ProcessArchitecture ==
                    Architecture.Arm64
                        ? "arm64"
                        : "x64",
            };
        return new PlatformSpec("linux", architecture);
    }

    private static ProviderActivationSpec CreateActivationSpec() =>
        new()
        {
            ProviderId =
                AppleVirtualizationProviderDescriptor.ProviderId,
            Scope = ProviderActivationScope.Runtime,
            ScopeKey = "sandbox-apple-virtualization",
            RequiredContracts =
                AppleVirtualizationProviderDescriptor.FirstSliceContracts,
            ActivationKind =
                ProviderActivationKind.SupervisedExecutable,
            Supervisor = new ProviderSupervisorRequirement(
                true,
                RestartOnFailure: false,
                TimeSpan.FromSeconds(5)),
            Transport = new ProviderTransportRequirement(
                ProviderTransportKind.StdIo,
                RequiresStreaming: true,
                RequiresHandlePassing: false,
                RequiresPeerAuthentication: false),
            AuthPolicy = new ProviderAuthPolicy(
                "current-user",
                RequireSameUser: true,
                AllowRemoteIdentity: false),
            HealthPolicy = new ProviderHealthPolicy(
                TimeSpan.FromSeconds(5),
                TimeSpan.FromSeconds(30),
                TimeSpan.FromSeconds(2)),
            LogPolicy = new ProviderLogPolicy(
                "memory",
                CaptureStartupLogs: true,
                CaptureDiagnosticLogs: true),
        };

    public ProviderDescriptor Descriptor => AppleVirtualizationProviderDescriptor.Create(_options);

    public void Register(IProviderRegistrationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddProviderCapabilityReporter(_capabilityReporter);
        if (_activator is not null)
        {
            builder.AddProviderActivator(_activator);
        }

        var projectionProvider = new AppleVirtualizationContentProjectionProvider(_helperClient, _ledger, _options.GuestImage.SharedDirectories);
        var shared = _sandboxes is null ? null : new SharedSandboxGuest(_ledger, _helperClient, _sandboxes);
        var networkProvider = new AppleVirtualizationNetworkProvider(_ledger, _helperClient);
        var serviceDiscoveryProvider = new AppleVirtualizationServiceDiscoveryProvider(_ledger);
        var endpointProvider = new AppleVirtualizationEndpointPublicationProvider(_ledger, _helperClient);
        var authorityProvider = new AppleVirtualizationAuthorityBindingProvider(_ledger, _helperClient);
        var runtimeHostProvider = new AppleVirtualizationRuntimeHostProvider(
            _helperClient,
            _ledger,
            _hostPlatformOverride ?? AppleVirtualizationProviderDescriptor.CurrentPlatform(),
            _options);
        builder.AddRuntimeHostProvider(runtimeHostProvider);
        builder.AddRuntimeHostWakeReconciliationProvider(runtimeHostProvider);
        builder.AddExecutionUnitProvider(new AppleVirtualizationExecutionUnitProvider(_ledger, _helperClient, projectionProvider, authorityProvider, shared));
        builder.AddContentProjectionProvider(projectionProvider);
        var processProvider = new AppleVirtualizationProcessProvider(
            _ledger,
            _helperClient,
            runtimeHostProvider,
            shared);
        builder.AddProcessProvider(processProvider);
        builder.AddWorkspaceFileStoreProvider(
            new AppleVirtualizationWorkspaceFileStoreProvider(
                processProvider));
        builder.AddNetworkProvider(networkProvider);
        builder.AddNetworkMembershipProvider(networkProvider);
        builder.AddServiceDiscoveryProvider(serviceDiscoveryProvider);
        builder.AddEndpointPublicationProvider(endpointProvider);
        builder.AddAuthorityBindingProvider(authorityProvider);
        var storageProvider =
            new AppleVirtualizationStorageProvider(
                _ledger,
                _helperClient,
                _options);
        builder.AddStoragePoolProvider(storageProvider);
        builder.AddDurableVolumeProvider(storageProvider);
        builder.AddStorageReservationProvider(storageProvider);
        builder.AddVolumeBackupProvider(storageProvider);
        builder.AddVolumeRestoreProvider(storageProvider);
        if (_options.FeatureGates.EnableEngineControlPlane)
        {
            builder.AddEngineControlPlaneProvider(new AppleVirtualizationEngineControlPlaneProvider(_ledger, _helperClient, _options));
        }
    }

    public void RegisterJsonTypes(IProviderJsonTypeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.Add(AppleVirtualizationJsonContext.Default.ProviderDescriptor, "hpd.execution.virtualization.apple.provider-descriptor");
        registry.Add(AppleVirtualizationJsonContext.Default.ProviderCapabilityReport, "hpd.execution.virtualization.apple.capability-report");
        registry.Add(AppleVirtualizationJsonContext.Default.ProviderActivationSpec, "hpd.execution.virtualization.apple.activation-spec");
        registry.Add(AppleVirtualizationJsonContext.Default.ProviderActivationStatus, "hpd.execution.virtualization.apple.activation-status");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProviderOptions, "hpd.execution.virtualization.apple.options.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestImageOptions, "hpd.execution.virtualization.apple.guest-image.options.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestSharedDirectoryOptions, "hpd.execution.virtualization.apple.guest-image.shared-directory.options.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationEngineBootstrapOptions, "hpd.execution.virtualization.apple.engine-bootstrap.options.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationEngineProvisioningOptions, "hpd.execution.virtualization.apple.engine-provisioning.options.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProviderFeatureGates, "hpd.execution.virtualization.apple.feature-gates.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationHelperEnvelope, "hpd.execution.virtualization.apple.helper.envelope.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationHelperError, "hpd.execution.virtualization.apple.helper.error.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationHelperHelloRequest, "hpd.execution.virtualization.apple.helper.hello.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationHelperHelloResponse, "hpd.execution.virtualization.apple.helper.hello.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationPreflightFact, "hpd.execution.virtualization.apple.helper.preflight.fact.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationCapabilitiesGetRequest, "hpd.execution.virtualization.apple.helper.capabilities.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationCapabilitiesGetResponse, "hpd.execution.virtualization.apple.helper.capabilities.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationPreflightRunRequest, "hpd.execution.virtualization.apple.helper.preflight.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationPreflightRunResponse, "hpd.execution.virtualization.apple.helper.preflight.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationActivationStatusResponse, "hpd.execution.virtualization.apple.helper.activation-status.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationHealthProbeRequest, "hpd.execution.virtualization.apple.helper.health.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationHealthProbeResponse, "hpd.execution.virtualization.apple.helper.health.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationShutdownRequest, "hpd.execution.virtualization.apple.helper.shutdown.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationShutdownResponse, "hpd.execution.virtualization.apple.helper.shutdown.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationHostEnsureRequest, "hpd.execution.virtualization.apple.helper.host.ensure.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationHostLifecycleRequest, "hpd.execution.virtualization.apple.helper.host.lifecycle.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationHostStatusResponse, "hpd.execution.virtualization.apple.helper.host.status.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestControlWaitReadyRequest, "hpd.execution.virtualization.apple.helper.guest-control.wait-ready.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestControlStatusResponse, "hpd.execution.virtualization.apple.helper.guest-control.status.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentTransportProbeRequest, "hpd.execution.virtualization.apple.helper.guest-agent.transport.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentTransportProbeResponse, "hpd.execution.virtualization.apple.helper.guest-agent.transport.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.VirtualizationGuestAgentTransportEndpoint, "hpd.execution.virtualization.apple.helper.guest-agent.transport.endpoint.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentReadinessProbeRequest, "hpd.execution.virtualization.apple.helper.guest-agent.readiness.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentReadinessProbeResponse, "hpd.execution.virtualization.apple.helper.guest-agent.readiness.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProjectionMountRequest, "hpd.execution.virtualization.apple.helper.projection.mount.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProjectionStatusRequest, "hpd.execution.virtualization.apple.helper.projection.status.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProjectionUnmountRequest, "hpd.execution.virtualization.apple.helper.projection.unmount.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProjectionObserveRequest, "hpd.execution.virtualization.apple.helper.projection.observe.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProjectionSyncRequest, "hpd.execution.virtualization.apple.helper.projection.sync.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProjectionFinalizationRequest, "hpd.execution.virtualization.apple.helper.projection.finalization.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProjectionChangeEnumerationRequest, "hpd.execution.virtualization.apple.helper.projection.change-enumeration.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProjectionPromotionRequest, "hpd.execution.virtualization.apple.helper.projection.promotion.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationHelperProjectionScriptedGuestState, "hpd.execution.virtualization.apple.helper.projection.scripted-guest-state.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProjectionStatusResponse, "hpd.execution.virtualization.apple.helper.projection.status.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationNetworkStatusRequest, "hpd.execution.virtualization.apple.helper.network.status.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationNetworkStatusResponse, "hpd.execution.virtualization.apple.helper.network.status.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationNetworkAttachmentCapabilityFact, "hpd.execution.virtualization.apple.helper.network.attachment-capability.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationEndpointPublicationRequest, "hpd.execution.virtualization.apple.helper.endpoint.publication.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationEndpointPublicationResponse, "hpd.execution.virtualization.apple.helper.endpoint.publication.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationAuthoritySourceDescriptor, "hpd.execution.virtualization.apple.helper.authority.source.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationAuthorityTargetDescriptor, "hpd.execution.virtualization.apple.helper.authority.target.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationAuthorityProjectionDescriptor, "hpd.execution.virtualization.apple.helper.authority.projection.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationAuthorityLeaseDescriptor, "hpd.execution.virtualization.apple.helper.authority.lease.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationAuthorityBindingRequest, "hpd.execution.virtualization.apple.helper.authority.binding.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationAuthorityBindingResponse, "hpd.execution.virtualization.apple.helper.authority.binding.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationEngineStatusRequest, "hpd.execution.virtualization.apple.helper.engine.status.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationEngineStatusResponse, "hpd.execution.virtualization.apple.helper.engine.status.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationEngineProvisioningRequest, "hpd.execution.virtualization.apple.helper.engine.provisioning.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationEngineProvisioningResponse, "hpd.execution.virtualization.apple.helper.engine.provisioning.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationEngineProvisioningPlanStep, "hpd.execution.virtualization.apple.helper.engine.provisioning.plan-step.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationEngineProvisioningPrerequisiteStatus, "hpd.execution.virtualization.apple.helper.engine.provisioning.prerequisites.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationEngineProvisioningOutputCapture, "hpd.execution.virtualization.apple.helper.engine.provisioning.output.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationEngineProvisioningEvidence, "hpd.execution.virtualization.apple.helper.engine.provisioning.evidence.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationStorageRequest, "hpd.execution.virtualization.apple.helper.storage.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationStorageResponse, "hpd.execution.virtualization.apple.helper.storage.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationUnitEnsureRequest, "hpd.execution.virtualization.apple.helper.unit.ensure.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationUnitLifecycleRequest, "hpd.execution.virtualization.apple.helper.unit.lifecycle.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationUnitStatusResponse, "hpd.execution.virtualization.apple.helper.unit.status.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProcessStartRequest, "hpd.execution.virtualization.apple.helper.process.start.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProcessStdinRequest, "hpd.execution.virtualization.apple.helper.process.stdin.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProcessSignalRequest, "hpd.execution.virtualization.apple.helper.process.signal.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProcessStopRequest, "hpd.execution.virtualization.apple.helper.process.stop.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProcessResizeRequest, "hpd.execution.virtualization.apple.helper.process.resize.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProcessLifecycleRequest, "hpd.execution.virtualization.apple.helper.process.lifecycle.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProcessStatusResponse, "hpd.execution.virtualization.apple.helper.process.status.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationProcessOutputEvent, "hpd.execution.virtualization.apple.helper.process.output-event.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationVmConfigurationValidationRequest, "hpd.execution.virtualization.apple.helper.vm-configuration.validation.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationVmConfigurationValidationResponse, "hpd.execution.virtualization.apple.helper.vm-configuration.validation.response.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationVmConfigurationSharedDirectory, "hpd.execution.virtualization.apple.helper.vm-configuration.shared-directory.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentEnvelope, "hpd.execution.virtualization.apple.guest-agent.envelope.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentError, "hpd.execution.virtualization.apple.guest-agent.error.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentHello, "hpd.execution.virtualization.apple.guest-agent.hello.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentReady, "hpd.execution.virtualization.apple.guest-agent.ready.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionIdentity, "hpd.execution.virtualization.apple.guest-agent.projection.identity.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionHostSourceIdentity, "hpd.execution.virtualization.apple.guest-agent.projection.host-source.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionGuestPathExpectation, "hpd.execution.virtualization.apple.guest-agent.projection.guest-path-expectation.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionMountRequest, "hpd.execution.virtualization.apple.guest-agent.projection.mount.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionMountResult, "hpd.execution.virtualization.apple.guest-agent.projection.mount.result.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionStatusRequest, "hpd.execution.virtualization.apple.guest-agent.projection.status.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionStatus, "hpd.execution.virtualization.apple.guest-agent.projection.status.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionUnmountRequest, "hpd.execution.virtualization.apple.guest-agent.projection.unmount.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionUnmountResult, "hpd.execution.virtualization.apple.guest-agent.projection.unmount.result.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionObserveRequest, "hpd.execution.virtualization.apple.guest-agent.projection.observe.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionObserveResult, "hpd.execution.virtualization.apple.guest-agent.projection.observe.result.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionSyncRequest, "hpd.execution.virtualization.apple.guest-agent.projection.sync.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionSyncResult, "hpd.execution.virtualization.apple.guest-agent.projection.sync.result.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionFinalizationRequest, "hpd.execution.virtualization.apple.guest-agent.projection.finalization.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionFinalizationResult, "hpd.execution.virtualization.apple.guest-agent.projection.finalization.result.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionChangeEnumerationRequest, "hpd.execution.virtualization.apple.guest-agent.projection.change-enumeration.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionChangeEnumerationResult, "hpd.execution.virtualization.apple.guest-agent.projection.change-enumeration.result.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionPromotionRequest, "hpd.execution.virtualization.apple.guest-agent.projection.promotion.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionPromotionResult, "hpd.execution.virtualization.apple.guest-agent.projection.promotion.result.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProjectionChange, "hpd.execution.virtualization.apple.guest-agent.projection.change.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentNetworkStatusRequest, "hpd.execution.virtualization.apple.guest-agent.network.status.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentNetworkStatus, "hpd.execution.virtualization.apple.guest-agent.network.status.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentNetworkInterfaceStatus, "hpd.execution.virtualization.apple.guest-agent.network.interface-status.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentNetworkRouteObservation, "hpd.execution.virtualization.apple.guest-agent.network.route-observation.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentNetworkListenerObservation, "hpd.execution.virtualization.apple.guest-agent.network.listener-observation.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentAuthoritySource, "hpd.execution.virtualization.apple.guest-agent.authority.source.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentAuthorityTarget, "hpd.execution.virtualization.apple.guest-agent.authority.target.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentAuthorityProjection, "hpd.execution.virtualization.apple.guest-agent.authority.projection.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentAuthorityLease, "hpd.execution.virtualization.apple.guest-agent.authority.lease.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentAuthorityProjectionRequest, "hpd.execution.virtualization.apple.guest-agent.authority.projection.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentAuthorityStatusRequest, "hpd.execution.virtualization.apple.guest-agent.authority.status.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentAuthorityRevocationRequest, "hpd.execution.virtualization.apple.guest-agent.authority.revocation.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentBoundAuthority, "hpd.execution.virtualization.apple.guest-agent.authority.bound.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentAuthorityStatus, "hpd.execution.virtualization.apple.guest-agent.authority.status.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentAuthorityRevocationResult, "hpd.execution.virtualization.apple.guest-agent.authority.revocation.result.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentEngineStatusRequest, "hpd.execution.virtualization.apple.guest-agent.engine.status.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentEngineStatus, "hpd.execution.virtualization.apple.guest-agent.engine.status.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentEngineApiEndpoint, "hpd.execution.virtualization.apple.guest-agent.engine.endpoint.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentEngineProvisioningRequest, "hpd.execution.virtualization.apple.guest-agent.engine.provisioning.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentEngineProvisioningResult, "hpd.execution.virtualization.apple.guest-agent.engine.provisioning.result.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentContainerObservation, "hpd.execution.virtualization.apple.guest-agent.engine.container-observation.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProcessStartRequest, "hpd.execution.virtualization.apple.guest-agent.process.start.request.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProcessOutputChunk, "hpd.execution.virtualization.apple.guest-agent.process.output.chunk.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProcessResult, "hpd.execution.virtualization.apple.guest-agent.process.result.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProcessStatus, "hpd.execution.virtualization.apple.guest-agent.process.status.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProcessOutputReadResult, "hpd.execution.virtualization.apple.guest-agent.process.output.read-result.v1");
        registry.Add(AppleVirtualizationJsonContext.Default.AppleVirtualizationGuestAgentProcessControlResult, "hpd.execution.virtualization.apple.guest-agent.process.control.result.v1");
        registry.Add(AppleVirtualizationExecutionUnitJsonContext.Default.AppleVirtualizationExecutionUnitContextExtension, "hpd.execution.virtualization.apple.execution-unit.context.v1");
    }

    private static IAppleVirtualizationHelperClient CreateDefaultHelperClient(AppleVirtualizationProviderOptions options) =>
        options.FeatureGates.EnableInMemoryFakeHelper || options.HelperTransportMode == AppleVirtualizationHelperTransportMode.InMemoryFake
            ? new FakeAppleVirtualizationHelperClient()
            : new AppleVirtualizationUnavailableHelperClient();
}

public static class AppleVirtualizationRegistrationExtensions
{
    public static EnvironmentProviderRegistry RegisterAppleVirtualizationProvider(this EnvironmentProviderRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.RegisterModule(new AppleVirtualizationProviderModule());
        return registry;
    }
}

public static class AppleVirtualizationProviderDescriptor
{
    public static readonly ProviderId ProviderId = new("hpd.execution.virtualization.apple");
    public static readonly string HelperExecutableName = "hpd-vz";

    public const string CapabilityPrefix = "hpd.execution.virtualization.apple";

    public static readonly CapabilityId RuntimeHostBootCapability = new($"{CapabilityPrefix}.runtime-host.boot");
    public static readonly CapabilityId HelperPreflightCapability = new($"{CapabilityPrefix}.helper.preflight");
    public static readonly CapabilityId ExecutionUnitCapability = new($"{CapabilityPrefix}.execution-unit");
    public static readonly CapabilityId ProcessInvocationCapability = new($"{CapabilityPrefix}.process-invocation");
    public static readonly CapabilityId ContentProjectionCapability = new($"{CapabilityPrefix}.content-projection");
    public static readonly CapabilityId NetworkCapability = new($"{CapabilityPrefix}.network");
    public static readonly CapabilityId ServiceDiscoveryCapability = new($"{CapabilityPrefix}.service-discovery");
    public static readonly CapabilityId EndpointPublicationCapability = new($"{CapabilityPrefix}.endpoint-publication");
    public static readonly CapabilityId AuthorityBindingCapability = new($"{CapabilityPrefix}.authority-binding");
    public static readonly CapabilityId EngineControlPlaneCapability = new($"{CapabilityPrefix}.engine-control-plane");
    public static readonly CapabilityId ArtifactCapability = new($"{CapabilityPrefix}.artifact");
    public static readonly CapabilityId RootFilesystemCapability = new($"{CapabilityPrefix}.root-filesystem-view");
    public static readonly CapabilityId BlockVolumeCapability = new($"{CapabilityPrefix}.block-volume");
    public static readonly CapabilityId FunctionLaneCapability = new($"{CapabilityPrefix}.function-lanes");

    public static ProviderContractKind FirstSliceContracts =>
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
        ProviderContractKind.StoragePool |
        ProviderContractKind.DurableVolume |
        ProviderContractKind.StorageReservation |
        ProviderContractKind.VolumeBackup |
        ProviderContractKind.VolumeRestore;

    public static ProviderDescriptor Create() =>
        Create(new AppleVirtualizationProviderOptions());

    public static ProviderDescriptor Create(AppleVirtualizationProviderOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ProviderContractKind contractKinds = options.FeatureGates.EnableEngineControlPlane
            ? FirstSliceContracts | ProviderContractKind.EngineControlPlane
            : FirstSliceContracts;

        return
        new()
        {
            Id = ProviderId,
            DisplayName = "HPD Apple Virtualization Provider",
            ContractVersion = new SemanticVersion(1, 0, 0),
            ProviderVersion = new SemanticVersion(0, 1, 0, "preview"),
            ContractKinds = contractKinds,
            TrustLevel = ProviderTrustLevel.BuiltIn,
            DefaultActivationScope = ProviderActivationScope.Runtime,
            SupportedActivationScopes = [ProviderActivationScope.Runtime],
            ActivationModels =
            [
                new ProviderActivationModel(
                    ProviderActivationKind.SupervisedExecutable,
                    ProviderActivationScope.Runtime,
                    ProviderTransportKind.StdIo,
                    RequiresSupervision: true),
            ],
            HostPlatforms =
            [
                new PlatformSpec("macos", "arm64"),
                new PlatformSpec("macos", "x64"),
            ],
            GuestPlatforms =
            [
                new PlatformSpec("linux", "arm64"),
                new PlatformSpec("linux", "x64"),
            ],
            Discovery =
            [
                new ProviderDiscoveryDescriptor(ProviderDiscoveryKind.ExecutablePath, HelperExecutableName),
                new ProviderDiscoveryDescriptor(ProviderDiscoveryKind.WellKnownPath, "/usr/local/bin/hpd-vz"),
            ],
            HostDependencies =
            [
                new HostDependencyRequirement(new HostDependencyRef(HostDependencyKind.Executable, HelperExecutableName), Required: true, Detail: "Swift helper that owns Virtualization.framework objects."),
                new HostDependencyRequirement(new HostDependencyRef(HostDependencyKind.Permission, "com.apple.security.virtualization"), Required: true, Detail: "Entitlement required by Apple's Virtualization.framework."),
                new HostDependencyRequirement(new HostDependencyRef(HostDependencyKind.ProviderDefined, "linux-guest-image"), Required: true, Detail: "Known Linux boot image for the first provider slice."),
                new HostDependencyRequirement(new HostDependencyRef(HostDependencyKind.ProviderDefined, "hpd-guest-agent"), Required: true, Detail: "In-guest agent required for readiness, projections, and process execution."),
            ],
        };
    }

    internal static PlatformSpec CurrentPlatform() =>
        new(
            RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macos" :
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "windows" :
            RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "linux" : "unknown",
            RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant());
}

public sealed class AppleVirtualizationCapabilityReporter : IProviderCapabilityReporter
{
    private readonly AppleVirtualizationProviderOptions _options;
    private readonly PlatformSpec? _hostPlatform;
    private readonly bool _hasSandboxes;

    public AppleVirtualizationCapabilityReporter()
        : this(new AppleVirtualizationProviderOptions())
    {
    }

    public AppleVirtualizationCapabilityReporter(AppleVirtualizationProviderOptions options)
        : this(options, hostPlatform: null)
    {
    }

    internal AppleVirtualizationCapabilityReporter(AppleVirtualizationProviderOptions options, PlatformSpec? hostPlatform, bool hasSandboxes = false)
    {
        _hasSandboxes = hasSandboxes;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _hostPlatform = hostPlatform;
    }

    public ValueTask<ProviderCapabilityReport> GetCapabilitiesAsync(ProviderId providerId, CancellationToken cancellationToken = default) =>
        GetCapabilitiesAsync(providerId, new ProviderCapabilityQuery(CapabilityRequirementSet.Empty), cancellationToken);

    public ValueTask<ProviderCapabilityReport> GetCapabilitiesAsync(ProviderId providerId, ProviderCapabilityQuery query, CancellationToken cancellationToken = default)
    {
        PlatformSpec host = _hostPlatform ?? query.HostPlatform ?? AppleVirtualizationProviderDescriptor.CurrentPlatform();
        bool hostIsMac = string.Equals(host.OperatingSystem, "macos", StringComparison.OrdinalIgnoreCase);

        ProviderCapabilityReport report = new()
        {
            ProviderId = providerId,
            ObservedAt = DateTimeOffset.UtcNow,
            HostPlatform = host,
            Capabilities = CreateCapabilities(hostIsMac, _options, _hasSandboxes),
            HostDependencies = CreateHostDependencies(hostIsMac),
            RequiredPermissions = CreatePermissions(hostIsMac),
            PreflightChecks = CreatePreflightChecks(hostIsMac),
            Conditions = CreateConditions(hostIsMac),
        };

        return ValueTask.FromResult(report);
    }

    private static IReadOnlyList<CapabilityFact> CreateCapabilities(bool hostIsMac, AppleVirtualizationProviderOptions options, bool hasSandboxes) =>
    [
        new CapabilityFact
        {
            Id = StandardEnvironmentCapabilities.ProcessIsolation,
            Category = new CapabilityCategory("isolation"),
            AppliesTo = ProviderContractKind.ExecutionUnit,
            State = hostIsMac ? CapabilityState.Supported : CapabilityState.Unsupported,
            Detail = "Workloads execute inside a managed hardware-virtualized guest.",
        },
        new CapabilityFact
        {
            Id = StandardEnvironmentCapabilities.ContainerIsolation,
            Category = new CapabilityCategory("isolation"),
            AppliesTo = ProviderContractKind.ExecutionUnit,
            State = hostIsMac ? CapabilityState.Supported : CapabilityState.Unsupported,
            Detail = "Container workloads execute inside the managed guest engine.",
        },
        new CapabilityFact
        {
            Id = StandardEnvironmentCapabilities.SharedHostKernel,
            Category = new CapabilityCategory("isolation"),
            AppliesTo = ProviderContractKind.ExecutionUnit,
            State = CapabilityState.Unsupported,
            Detail = "The managed guest does not share the macOS host kernel.",
        },
        new CapabilityFact
        {
            Id = StandardEnvironmentCapabilities.HardwareVirtualization,
            Category = new CapabilityCategory("isolation"),
            AppliesTo = ProviderContractKind.RuntimeHost,
            State = hostIsMac ? CapabilityState.Supported : CapabilityState.Unsupported,
            Detail = "Virtualization.framework provides the hardware-virtualized boundary.",
        },
        new CapabilityFact
        {
            Id = StandardEnvironmentCapabilities.GuestAgentBoundary,
            Category = new CapabilityCategory("isolation"),
            AppliesTo = ProviderContractKind.RuntimeHost,
            State = hostIsMac ? CapabilityState.Supported : CapabilityState.Unsupported,
            Detail = "The guest-agent transport is the bounded guest control boundary.",
        },
        new CapabilityFact
        {
            Id = StandardEnvironmentCapabilities.MediatedEngineAuthority,
            Category = new CapabilityCategory("authority"),
            AppliesTo = ProviderContractKind.AuthorityBinding |
                ProviderContractKind.EngineControlPlane,
            State = hostIsMac ? CapabilityState.Supported : CapabilityState.Unsupported,
            Detail = "Engine authority is mediated through HPD Environment and the guest agent.",
        },
        new CapabilityFact
        {
            Id = StandardEnvironmentCapabilities.HostLocalEndpointPublication,
            Category = new CapabilityCategory("endpoint"),
            AppliesTo = ProviderContractKind.EndpointPublication,
            State = hostIsMac ? CapabilityState.Supported : CapabilityState.Unsupported,
            Detail = "App endpoints are published through bounded host-local routes.",
        },
        new CapabilityFact
        {
            Id = AppleVirtualizationProviderDescriptor.HelperPreflightCapability,
            Category = new CapabilityCategory("preflight"),
            AppliesTo = ProviderContractKind.RuntimeHost,
            State = hostIsMac ? CapabilityState.RequiresConfiguration : CapabilityState.Unsupported,
            Detail = hostIsMac
                ? "Native Swift helper preflight can report host facts, framework support, entitlement/signing inspectability, and missing boot inputs without starting a VM."
                : "Native Apple Virtualization helper preflight is unavailable off macOS.",
        },
        new CapabilityFact
        {
            Id = AppleVirtualizationProviderDescriptor.RuntimeHostBootCapability,
            Category = new CapabilityCategory("runtime-host"),
            AppliesTo = ProviderContractKind.RuntimeHost,
            State = hostIsMac ? CapabilityState.RequiresPermission : CapabilityState.Unsupported,
            Detail = hostIsMac
                ? "Virtualization.framework host boot requires the hpd-vz helper and virtualization entitlement."
                : "Apple Virtualization.framework is available only on macOS hosts.",
        },
        new CapabilityFact
        {
            Id = AppleVirtualizationProviderDescriptor.ExecutionUnitCapability,
            Category = new CapabilityCategory("execution-unit"),
            AppliesTo = ProviderContractKind.ExecutionUnit,
            State = hostIsMac ? CapabilityState.RequiresConfiguration : CapabilityState.Unsupported,
            Detail = hostIsMac
                ? "Execution units require guest-agent readiness and a configured working directory policy."
                : "Apple Virtualization execution units are unavailable off macOS.",
        },
        new CapabilityFact
        {
            Id = AppleVirtualizationProviderDescriptor.ProcessInvocationCapability,
            Category = new CapabilityCategory("process"),
            AppliesTo = ProviderContractKind.ProcessInvocation,
            State = hostIsMac ? CapabilityState.RequiresConfiguration : CapabilityState.Unsupported,
            Detail = hostIsMac
                ? "Process invocation requires the Linux guest agent over the helper transport."
                : "Apple Virtualization process invocation is unavailable off macOS.",
        },
        new CapabilityFact
        {
            Id = AppleVirtualizationProviderDescriptor.ContentProjectionCapability,
            Category = new CapabilityCategory("content-projection"),
            AppliesTo = ProviderContractKind.ContentProjection,
            State = hostIsMac ? CapabilityState.RequiresConfiguration : CapabilityState.Unsupported,
            Detail = hostIsMac
                ? "Content projection requires helper-managed file sharing and guest mount verification."
                : "Apple Virtualization content projection is unavailable off macOS.",
        },
        new CapabilityFact
        {
            Id = AppleVirtualizationProviderDescriptor.NetworkCapability,
            Category = new CapabilityCategory("network"),
            AppliesTo = ProviderContractKind.Network,
            State = hostIsMac ? CapabilityState.RequiresConfiguration : CapabilityState.Unsupported,
            Detail = "Network resources support a conservative default NAT/IPv4 egress shape; endpoint publication and advanced attachment modes remain separate.",
        },
        new CapabilityFact
        {
            Id = AppleVirtualizationProviderDescriptor.ServiceDiscoveryCapability,
            Category = new CapabilityCategory("discovery"),
            AppliesTo = ProviderContractKind.ServiceDiscovery,
            State = hostIsMac ? CapabilityState.RequiresConfiguration : CapabilityState.Unsupported,
            Detail = "Service discovery derives bounded local HPD records from network membership observations; host DNS export/import remain unsupported.",
        },
        new CapabilityFact
        {
            Id = AppleVirtualizationProviderDescriptor.EndpointPublicationCapability,
            Category = new CapabilityCategory("endpoint"),
            AppliesTo = ProviderContractKind.EndpointPublication,
            State = hostIsMac ? CapabilityState.RequiresConfiguration : CapabilityState.Unsupported,
            Detail = "Endpoint publication supports conservative host-local TCP route records; broad exposure and sensitive endpoints remain deferred to policy and authority binding.",
        },
        new CapabilityFact
        {
            Id = AppleVirtualizationProviderDescriptor.AuthorityBindingCapability,
            Category = new CapabilityCategory("authority"),
            AppliesTo = ProviderContractKind.AuthorityBinding,
            State = hostIsMac ? CapabilityState.RequiresConfiguration : CapabilityState.Unsupported,
            Detail = "Authority binding supports contract-shaped lease, audit, redaction, classification, and helper protocol state. Real sensitive authority acceptance still requires explicit policy and remains conservative by default.",
        },
        new CapabilityFact
        {
            Id = AppleVirtualizationProviderDescriptor.EngineControlPlaneCapability,
            Category = new CapabilityCategory("engine"),
            AppliesTo = ProviderContractKind.EngineControlPlane,
            State = options.FeatureGates.EnableEngineControlPlane ? CapabilityState.RequiresConfiguration : CapabilityState.Deferred,
            Detail = "Docker/containerd is planned as an in-VM EngineControlPlane after boot, projection, and process execution are reliable.",
        },
        new CapabilityFact
        {
            Id = AppleVirtualizationProviderDescriptor.ArtifactCapability,
            Category = new CapabilityCategory("artifact"),
            AppliesTo = ProviderContractKind.Artifact,
            State = options.FeatureGates.EnableArtifactAndRootfsProviders ? CapabilityState.RequiresConfiguration : CapabilityState.Deferred,
            Detail = "Artifact import and image resolution are deferred; the first slice assumes known local boot inputs.",
        },
        new CapabilityFact
        {
            Id = AppleVirtualizationProviderDescriptor.RootFilesystemCapability,
            Category = new CapabilityCategory("rootfs"),
            AppliesTo = ProviderContractKind.RootFilesystemView,
            State = options.FeatureGates.EnableArtifactAndRootfsProviders ? CapabilityState.RequiresConfiguration : CapabilityState.Deferred,
            Detail = "Root filesystem materialization is deferred until artifact and image conversion policy are implemented.",
        },
        new CapabilityFact
        {
            Id = AppleVirtualizationProviderDescriptor.BlockVolumeCapability,
            Category = new CapabilityCategory("storage"),
            AppliesTo = ProviderContractKind.BlockVolume,
            State = CapabilityState.Deferred,
            Detail = "Block volumes are deferred; storage support is currently limited to known runtime host boot inputs.",
        },
        new CapabilityFact
        {
            Id = AppleVirtualizationProviderDescriptor.FunctionLaneCapability,
            Category = new CapabilityCategory("function"),
            AppliesTo = ProviderContractKind.FunctionSandbox | ProviderContractKind.FunctionInvocation | ProviderContractKind.FunctionSnapshot,
            State = options.FeatureGates.EnableFunctionLanes ? CapabilityState.RequiresConfiguration : CapabilityState.Deferred,
            Detail = "Function sandbox, invocation, and snapshot lanes are deferred; a Linux VM process agent does not satisfy function contracts.",
        },
        ..CreateSandboxCapabilities(hostIsMac, hasSandboxes),
    ];

    private static IReadOnlyList<CapabilityFact>
        CreateSandboxCapabilities(bool hostIsMac, bool hasSandboxes)
    {
        CapabilityState supported = hostIsMac
            ? CapabilityState.Supported
            : CapabilityState.Unsupported;
        string detail = hostIsMac
            ? "Implemented by the Apple Virtualization guest process lane."
            : "Apple Virtualization is unavailable off macOS.";
        CapabilityState isolated = hasSandboxes ? supported : CapabilityState.Unsupported;
        string isolation = hasSandboxes
            ? "The operating system's sandbox inside the guest enforces it."
            : $"Only the guest of an {nameof(AppleVirtualizationEnvironment)} has sandboxes.";

        CapabilityFact Sandbox(
            CapabilityId id,
            CapabilityState state,
            string reason) =>
            new()
            {
                Id = id,
                Category = new CapabilityCategory("sandbox"),
                AppliesTo =
                    ProviderContractKind.ProcessInvocation |
                    ProviderContractKind.ProcessIsolation,
                State = state,
                Detail = reason,
            };

        return
        [
            Sandbox(
                StandardSandboxEnvironmentCapabilities.ProcessExecution,
                supported,
                detail),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.ProcessOutput,
                supported,
                detail),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.ProcessCancellation,
                supported,
                detail),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.RetainedProcessObservation,
                supported,
                detail),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.BackgroundProcessOwnership,
                supported,
                detail),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.ProcessOutputReplay,
                supported,
                detail),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.FilesystemReadRestrictions,
                isolated,
                isolation),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.FilesystemWriteRestrictions,
                isolated,
                isolation),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.SymlinkHandling,
                isolated,
                isolation),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.EnvironmentFiltering,
                supported,
                "The guest process policy filters and injects process environment variables."),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.StandardInput,
                supported,
                "The guest process protocol supports standard input."),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.ContentProjection,
                supported,
                "The guest provider supports verified Virtiofs content projections."),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.SessionCleanup,
                supported,
                "Session resources are released through owned Environment cleanup."),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.NetworkBlock,
                isolated,
                isolation),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.NetworkFiltering,
                isolated,
                isolation),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.NetworkAllowlist,
                isolated,
                isolation),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.NetworkProxyMediation,
                isolated,
                isolation),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.LongRunningProcesses,
                isolated,
                hasSandboxes ? "Long-running processes belong to their sandbox, gated on readiness and restarted per policy." : isolation),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.UnixSocketRestriction,
                CapabilityState.Unsupported,
                "The current Apple guest policy rejects Unix-socket authorization."),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.ViolationObservation,
                CapabilityState.Unsupported,
                "The current Apple guest process lane does not expose portable violation events."),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.Pty,
                CapabilityState.Unsupported,
                "The current Apple process lane does not expose approved PTY capability."),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.LocalPortBinding,
                CapabilityState.Unsupported,
                "Local guest binding requires explicit endpoint authority and is unsupported."),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.ResourceLimits,
                CapabilityState.Unsupported,
                "Per-process guest resource limits are not implemented."),
            Sandbox(
                StandardSandboxEnvironmentCapabilities.ProcessIdentity,
                CapabilityState.Unsupported,
                "Per-process identity switching is not implemented."),
            .. StandardWorkspaceEnvironmentCapabilities
                .RequiredFor(AccessMode.ReadWrite)
                .Select(id => new CapabilityFact
                {
                    Id = id,
                    Category =
                        new CapabilityCategory("workspace"),
                    AppliesTo =
                        ProviderContractKind.WorkspaceFileStore,
                    State = supported,
                    Detail = hostIsMac
                        ? "Workspace operations execute through bounded guest-side file-service processes."
                        : "Apple Virtualization workspace access is unavailable off macOS.",
                }),
        ];
    }

    private static IReadOnlyList<HostDependencyFact> CreateHostDependencies(bool hostIsMac) =>
    [
        new HostDependencyFact(
            new HostDependencyRef(HostDependencyKind.Executable, AppleVirtualizationProviderDescriptor.HelperExecutableName),
            hostIsMac ? DependencyState.Missing : DependencyState.Misconfigured,
            Detail: hostIsMac
                ? "hpd-vz has not been discovered by this scaffolded provider."
                : "hpd-vz is only meaningful on macOS hosts."),
        new HostDependencyFact(
            new HostDependencyRef(HostDependencyKind.Permission, "com.apple.security.virtualization"),
            hostIsMac ? DependencyState.Unknown : DependencyState.Misconfigured,
            Detail: "The entitlement is verified by the signed Swift helper, not HPD core."),
        new HostDependencyFact(
            new HostDependencyRef(HostDependencyKind.ProviderDefined, "linux-guest-image"),
            hostIsMac ? DependencyState.Missing : DependencyState.Misconfigured,
            Detail: "A known Linux guest image is required before the first boot slice can become ready."),
        new HostDependencyFact(
            new HostDependencyRef(HostDependencyKind.ProviderDefined, "hpd-guest-agent"),
            hostIsMac ? DependencyState.Missing : DependencyState.Misconfigured,
            Detail: "The guest agent is required before process execution can be reported as ready."),
    ];

    private static IReadOnlyList<ProviderPermissionRequirement> CreatePermissions(bool hostIsMac) =>
        hostIsMac
            ?
            [
                new ProviderPermissionRequirement
                {
                    Id = new PermissionId("com.apple.security.virtualization"),
                    Capability = AppleVirtualizationProviderDescriptor.RuntimeHostBootCapability,
                    Scope = PermissionScope.Provider,
                    Required = true,
                    CanPrompt = false,
                    State = PermissionGrantState.VerificationFailed,
                    Severity = PermissionSeverity.Fatal,
                    DisplayMessage = "The signed hpd-vz helper must carry the Apple virtualization entitlement.",
                    Checks =
                    [
                        new PermissionCheck("helper-entitlement", PreflightCheckState.RequiresRemediation, "Entitlement verification is not implemented in the scaffold."),
                    ],
                },
            ]
            : Array.Empty<ProviderPermissionRequirement>();

    private static IReadOnlyList<ProviderPreflightCheck> CreatePreflightChecks(bool hostIsMac) =>
    [
        new ProviderPreflightCheck(
            "host-platform",
            hostIsMac ? PreflightCheckState.Passed : PreflightCheckState.Failed,
            hostIsMac ? DiagnosticSeverity.Info : DiagnosticSeverity.Fatal,
            hostIsMac ? "macOS host detected." : "Apple Virtualization.framework requires macOS."),
        new ProviderPreflightCheck(
            "helper-protocol-compatibility",
            hostIsMac ? PreflightCheckState.Unknown : PreflightCheckState.Skipped,
            DiagnosticSeverity.Info,
            "Protocol compatibility is confirmed by hpd-vz hello/preflight before native VM work proceeds."),
        new ProviderPreflightCheck(
            "virtualization-framework",
            hostIsMac ? PreflightCheckState.Unknown : PreflightCheckState.Skipped,
            DiagnosticSeverity.Info,
            "The Swift helper reports Virtualization.framework availability and VZVirtualMachine.isSupported when it is launched."),
        new ProviderPreflightCheck(
            "vm-boot-inputs",
            hostIsMac ? PreflightCheckState.Warning : PreflightCheckState.Skipped,
            hostIsMac ? DiagnosticSeverity.Warning : DiagnosticSeverity.Info,
            "Known Linux boot/provisioning inputs are not configured in this L3 slice; helper facts report RequiresConfiguration."),
        new ProviderPreflightCheck(
            "helper-health-not-guest-readiness",
            PreflightCheckState.Passed,
            DiagnosticSeverity.Info,
            "Helper health only proves the hpd-vz protocol loop; HPD Ready requires guest-agent readiness."),
        new ProviderPreflightCheck(
            "hpd-vz-helper",
            hostIsMac ? PreflightCheckState.RequiresRemediation : PreflightCheckState.Skipped,
            hostIsMac ? DiagnosticSeverity.Error : DiagnosticSeverity.Info,
            "The hpd-vz helper is not implemented by this scaffold."),
        new ProviderPreflightCheck(
            "guest-agent",
            hostIsMac ? PreflightCheckState.RequiresRemediation : PreflightCheckState.Skipped,
            hostIsMac ? DiagnosticSeverity.Error : DiagnosticSeverity.Info,
            "The Linux guest agent is required for process execution and projection verification."),
    ];

    private static IReadOnlyList<Condition> CreateConditions(bool hostIsMac) =>
    [
        new Condition(
            "AppleVirtualizationHostSupported",
            hostIsMac ? ConditionStatus.True : ConditionStatus.False,
            hostIsMac ? "HostIsMacOS" : "HostNotMacOS",
            hostIsMac ? "Apple Virtualization host platform is available." : "Apple Virtualization requires a macOS host.",
            DateTimeOffset.UtcNow,
            default,
            hostIsMac ? DiagnosticSeverity.Info : DiagnosticSeverity.Fatal),
        new Condition(
            "AppleVirtualizationHelperReady",
            ConditionStatus.False,
            "HelperNotImplemented",
            "The hpd-vz helper has not been implemented or discovered.",
            DateTimeOffset.UtcNow,
            default,
            DiagnosticSeverity.Error),
    ];
}

[JsonSerializable(typeof(ProviderDescriptor))]
[JsonSerializable(typeof(ProviderCapabilityReport))]
[JsonSerializable(typeof(ProviderActivationSpec))]
[JsonSerializable(typeof(ProviderActivationStatus))]
[JsonSerializable(typeof(AppleVirtualizationProviderOptions))]
[JsonSerializable(typeof(AppleVirtualizationGuestImageOptions))]
[JsonSerializable(typeof(AppleVirtualizationDiskAttachmentOptions))]
[JsonSerializable(typeof(AppleVirtualizationDiskRole))]
[JsonSerializable(typeof(AppleVirtualizationDiskCachingMode))]
[JsonSerializable(typeof(AppleVirtualizationDiskSynchronizationMode))]
[JsonSerializable(typeof(AppleVirtualizationGuestSharedDirectoryOptions))]
[JsonSerializable(typeof(AppleVirtualizationEngineBootstrapOptions))]
[JsonSerializable(typeof(AppleVirtualizationEngineProvisioningOptions))]
[JsonSerializable(typeof(AppleVirtualizationGuestBootLoaderKind))]
[JsonSerializable(typeof(AppleVirtualizationGuestArchitectureExpectation))]
[JsonSerializable(typeof(AppleVirtualizationGuestImageConfigurationState))]
[JsonSerializable(typeof(AppleVirtualizationProviderFeatureGates))]
[JsonSerializable(typeof(AppleVirtualizationHelperTransportMode))]
[JsonSerializable(typeof(AppleVirtualizationHelperEnvelope))]
[JsonSerializable(typeof(AppleVirtualizationHelperError))]
[JsonSerializable(typeof(AppleVirtualizationHelperHelloRequest))]
[JsonSerializable(typeof(AppleVirtualizationHelperHelloResponse))]
[JsonSerializable(typeof(AppleVirtualizationPreflightFact))]
[JsonSerializable(typeof(AppleVirtualizationPreflightFactState))]
[JsonSerializable(typeof(AppleVirtualizationCapabilitiesGetRequest))]
[JsonSerializable(typeof(AppleVirtualizationCapabilitiesGetResponse))]
[JsonSerializable(typeof(AppleVirtualizationPreflightRunRequest))]
[JsonSerializable(typeof(AppleVirtualizationPreflightRunResponse))]
[JsonSerializable(typeof(AppleVirtualizationActivationStatusResponse))]
[JsonSerializable(typeof(AppleVirtualizationHealthProbeRequest))]
[JsonSerializable(typeof(AppleVirtualizationHealthProbeResponse))]
[JsonSerializable(typeof(AppleVirtualizationShutdownRequest))]
[JsonSerializable(typeof(AppleVirtualizationShutdownResponse))]
[JsonSerializable(typeof(AppleVirtualizationHostEnsureRequest))]
[JsonSerializable(typeof(AppleVirtualizationHostLifecycleRequest))]
[JsonSerializable(typeof(AppleVirtualizationHostStatusResponse))]
[JsonSerializable(typeof(AppleVirtualizationGuestControlWaitReadyRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestControlStatusResponse))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentTransportProbeRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentTransportProbeResponse))]
[JsonSerializable(typeof(VirtualizationGuestAgentTransportEndpoint))]
[JsonSerializable(typeof(VirtualizationGuestAgentTransportState))]
[JsonSerializable(typeof(VirtualizationGuestAgentTransportKind))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentReadinessProbeRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentReadinessProbeResponse))]
[JsonSerializable(typeof(VirtualizationGuestAgentReadinessState))]
[JsonSerializable(typeof(AppleVirtualizationProjectionMountRequest))]
[JsonSerializable(typeof(AppleVirtualizationProjectionStatusRequest))]
[JsonSerializable(typeof(AppleVirtualizationProjectionUnmountRequest))]
[JsonSerializable(typeof(AppleVirtualizationProjectionObserveRequest))]
[JsonSerializable(typeof(AppleVirtualizationProjectionSyncRequest))]
[JsonSerializable(typeof(AppleVirtualizationProjectionFinalizationRequest))]
[JsonSerializable(typeof(AppleVirtualizationProjectionChangeEnumerationRequest))]
[JsonSerializable(typeof(AppleVirtualizationProjectionPromotionRequest))]
[JsonSerializable(typeof(AppleVirtualizationHelperProjectionScriptedGuestState))]
[JsonSerializable(typeof(AppleVirtualizationProjectionStatusResponse))]
[JsonSerializable(typeof(AppleVirtualizationNetworkStatusRequest))]
[JsonSerializable(typeof(AppleVirtualizationNetworkStatusResponse))]
[JsonSerializable(typeof(AppleVirtualizationNetworkAttachmentCapabilityFact))]
[JsonSerializable(typeof(AppleVirtualizationNetworkAttachmentKind))]
[JsonSerializable(typeof(AppleVirtualizationNetworkObservationState))]
[JsonSerializable(typeof(AppleVirtualizationEndpointPublicationRequest))]
[JsonSerializable(typeof(AppleVirtualizationEndpointPublicationResponse))]
[JsonSerializable(typeof(AppleVirtualizationEndpointPublicationAction))]
[JsonSerializable(typeof(AppleVirtualizationAuthorityBindingAction))]
[JsonSerializable(typeof(AppleVirtualizationAuthoritySourceDescriptor))]
[JsonSerializable(typeof(AppleVirtualizationAuthorityTargetDescriptor))]
[JsonSerializable(typeof(AppleVirtualizationAuthorityProjectionDescriptor))]
[JsonSerializable(typeof(AppleVirtualizationAuthorityLeaseDescriptor))]
[JsonSerializable(typeof(AppleVirtualizationAuthorityBindingRequest))]
[JsonSerializable(typeof(AppleVirtualizationAuthorityBindingResponse))]
[JsonSerializable(typeof(AppleVirtualizationAuthorityRevocationEvidence))]
[JsonSerializable(typeof(AppleVirtualizationAuthorityRevocationEvidenceKind))]
[JsonSerializable(typeof(AppleVirtualizationEngineObservationState))]
[JsonSerializable(typeof(AppleVirtualizationEngineStatusRequest))]
[JsonSerializable(typeof(AppleVirtualizationEngineStatusResponse))]
[JsonSerializable(typeof(AppleVirtualizationStorageAction))]
[JsonSerializable(typeof(AppleVirtualizationStorageRequest))]
[JsonSerializable(typeof(AppleVirtualizationStorageResponse))]
[JsonSerializable(typeof(AppleVirtualizationRuntimeHostFingerprintInput))]
[JsonSerializable(typeof(AppleVirtualizationEngineProvisioningPackageManager))]
[JsonSerializable(typeof(AppleVirtualizationEngineProvisioningAction))]
[JsonSerializable(typeof(AppleVirtualizationEngineProvisioningPhase))]
[JsonSerializable(typeof(AppleVirtualizationEngineProvisioningExecutionState))]
[JsonSerializable(typeof(AppleVirtualizationEngineProvisioningPrerequisiteStatus))]
[JsonSerializable(typeof(AppleVirtualizationEngineProvisioningPlanStep))]
[JsonSerializable(typeof(AppleVirtualizationEngineProvisioningOutputCapture))]
[JsonSerializable(typeof(AppleVirtualizationEngineProvisioningEvidence))]
[JsonSerializable(typeof(AppleVirtualizationEngineProvisioningRequest))]
[JsonSerializable(typeof(AppleVirtualizationEngineProvisioningResponse))]
[JsonSerializable(typeof(AppleVirtualizationUnitEnsureRequest))]
[JsonSerializable(typeof(AppleVirtualizationUnitLifecycleRequest))]
[JsonSerializable(typeof(AppleVirtualizationUnitStatusResponse))]
[JsonSerializable(typeof(AppleVirtualizationProcessStartRequest))]
[JsonSerializable(typeof(SandboxIsolationPlan))]
[JsonSerializable(typeof(SandboxFilesystemIsolationPlan))]
[JsonSerializable(typeof(SandboxPathAccessRule))]
[JsonSerializable(typeof(SandboxNetworkIsolationPlan))]
[JsonSerializable(typeof(SandboxDomainRule))]
[JsonSerializable(typeof(SandboxUnixSocketIsolationPlan))]
[JsonSerializable(typeof(SandboxEnvironmentIsolationPlan))]
[JsonSerializable(typeof(SandboxTlsIsolationPlan))]
[JsonSerializable(typeof(SandboxInteractiveIsolationPlan))]
[JsonSerializable(typeof(SandboxViolationIsolationPlan))]
[JsonSerializable(typeof(SandboxIsolationDegradationPlan))]
[JsonSerializable(typeof(SandboxEnforcementLocation))]
[JsonSerializable(typeof(AppleVirtualizationProcessStdinRequest))]
[JsonSerializable(typeof(AppleVirtualizationProcessSignalRequest))]
[JsonSerializable(typeof(AppleVirtualizationProcessStopRequest))]
[JsonSerializable(typeof(AppleVirtualizationProcessResizeRequest))]
[JsonSerializable(typeof(AppleVirtualizationProcessLifecycleRequest))]
[JsonSerializable(typeof(AppleVirtualizationProcessStatusResponse))]
[JsonSerializable(typeof(AppleVirtualizationProcessOutputEvent))]
[JsonSerializable(typeof(AppleVirtualizationVmConfigurationValidationRequest))]
[JsonSerializable(typeof(AppleVirtualizationVmConfigurationValidationResponse))]
[JsonSerializable(typeof(AppleVirtualizationVmConfigurationSharedDirectory))]
[JsonSerializable(typeof(AppleVirtualizationVmConfigurationValidationPhase))]
[JsonSerializable(typeof(AppleVirtualizationVmConfigurationValidationState))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentEnvelope))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentError))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentHello))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentHealth))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentReady))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentCapabilities))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionHostShareState))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionFrameworkShareState))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionVerificationState))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionIdentity))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionHostSourceIdentity))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionGuestPathExpectation))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionGuestPathObservation))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionGenerationStamp))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionMountRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionMountResult))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionStatusRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionStatus))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionUnmountRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionUnmountResult))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionObserveRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionObserveResult))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionSyncState))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionFinalizationState))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionPromotionState))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionSyncRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionSyncResult))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionFinalizationRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionFinalizationResult))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionChangeEnumerationRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionChangeEnumerationResult))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionPromotionRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionPromotionResult))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProjectionChange))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentNetworkStatusRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentNetworkStatus))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentNetworkInterfaceStatus))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentNetworkRouteObservation))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentNetworkListenerObservation))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentNetworkGenerationStamp))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentAuthorityGenerationStamp))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentAuthoritySource))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentAuthorityTarget))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentAuthorityProjection))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentAuthorityLease))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentAuthorityProjectionRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentAuthorityStatusRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentAuthorityRevocationRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentBoundAuthority))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentAuthorityStatus))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentAuthorityRevocationResult))]
[JsonSerializable(typeof(AppleVirtualizationAuthorityEvidenceExtension))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentEngineGenerationStamp))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentEngineStatusRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentEngineProbeReadiness))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentEngineProbeIssue))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentEngineProbeCandidate))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentEngineProbeObservation))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentEngineStatus))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentEngineApiEndpoint))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentEngineProvisioningRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentEngineProvisioningResult))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentContainerObservation))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessStartRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessStarted))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessStatusRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessStatus))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessStdinRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessCloseStdinRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessSignalRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessStopRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessControlResult))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessResizeRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessWaitRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessReadOutputRequest))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessOutputReadResult))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessOutputChunk))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessResult))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentCaptureAccounting))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentTerminalState))]
[JsonSerializable(typeof(AppleVirtualizationGuestAgentProcessGenerationStamp))]
internal sealed partial class AppleVirtualizationJsonContext : JsonSerializerContext;

internal sealed class AppleVirtualizationUnavailableHelperClient : IAppleVirtualizationHelperClient
{
    private long _sequence;

    public ValueTask<AppleVirtualizationHelperEnvelope> SendAsync(
        AppleVirtualizationHelperEnvelope request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string operation = AppleVirtualizationHelperOperationNames.ToWireName(request.Operation);
        var error = new AppleVirtualizationHelperError
        {
            Code = "AppleVirtualization.HelperUnavailable",
            Message = "The Apple Virtualization hpd-vz helper is not configured for this provider module instance.",
            Operation = operation,
            Retryable = true,
            FailedPhase = "Activation",
            Severity = DiagnosticSeverity.Error,
        };

        return ValueTask.FromResult(request.ToErrorResponse(Interlocked.Increment(ref _sequence), error));
    }

}
