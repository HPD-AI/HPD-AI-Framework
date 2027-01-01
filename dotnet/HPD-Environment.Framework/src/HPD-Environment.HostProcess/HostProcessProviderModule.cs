namespace HPD.Environment.HostProcess;

using System.Runtime.InteropServices;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing;
using HPD.Environment.Sandboxing.Security;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing.Platforms.Windows;
using Microsoft.Extensions.Logging;

/// <summary>
/// Registers direct host process execution, operating-system enforcement,
/// content visibility, and capability reporting as one Environment backend.
/// </summary>
public sealed class HostProcessProviderModule : ISandboxProvisioningProvider, IAsyncDisposable
{
    private readonly HostProcessProviderState _state = new();
    private readonly ILogger<HostProcessProviderModule>? _logger;
    private readonly SandboxIsolationManager _isolationManager;
    private readonly HostProcessProcessProvider _processProvider;

    public HostProcessProviderModule(
        ILogger<HostProcessProviderModule>? logger = null)
    {
        _logger = logger;
        _isolationManager = new SandboxIsolationManager(logger);
        _processProvider = new HostProcessProcessProvider(
            _state,
            new SandboxIsolationPlanner(),
            new HostSandboxApplicator(_isolationManager));
    }

    public ProviderDescriptor Descriptor { get; } =
        HostProcessProviderDescriptor.Create();

    public IProcessProvider ProcessProvider => _processProvider;

    internal SandboxIsolationManager Isolation => _isolationManager;

    public SandboxProvisioningPlan PrepareSandbox(
        SandboxProvisioningRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        if (request.Workspaces.Any(workspace => workspace.CopyInOut))
            throw new NotSupportedException("Host Process requires live workspace projection.");
        if (request.Isolation.Interactive.PrivateDesktop && !OperatingSystem.IsWindows())
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported,
                "Host Process gives a unit a desktop of its own on Windows only.");
        if (request.Isolation.Interactive.SessionAccount is not null && !OperatingSystem.IsMacOS() && !OperatingSystem.IsWindows())
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported,
                "Host Process runs processes in another account's GUI session on macOS and Windows Server only (its session launcher).");
        if (request.Isolation.Interactive.SessionAccount is not null && OperatingSystem.IsWindows())
        {
            if (!HPD.Environment.HostProcess.Sessions.WindowsSessionAccounts.IsServer())
                throw new SandboxRequestException(
                    SandboxErrorCodes.CapabilityUnsupported,
                    "An agent account's session needs Windows Server: a client edition runs one interactive session at a time, and a second would take the user's.");
            // Not yet: the AppContainer launch inside the agent's session (the launcher would make the profile, as the account).
            if (request.Isolation.Mode == ProcessIsolationMode.Isolated)
                throw new SandboxRequestException(
                    SandboxErrorCodes.CapabilityUnsupported,
                    "Host Process does not yet confine processes in a Windows agent session (AppContainer there is the next step); ask for isolation Disabled or ProviderDefault.");
            if (request.Isolation.Interactive.PrivateDesktop)
                throw new SandboxRequestException(
                    SandboxErrorCodes.RequestInvalid,
                    "A unit runs either on a desktop of its own in the user's session or in an agent account's session, not both.");
        }
        if (request.Isolation.Filesystem.RootView == FilesystemRootView.SystemOnly && !OperatingSystem.IsLinux())
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported,
                "Host Process builds a system-only filesystem view on Linux only (bubblewrap); refusing rather than show the whole host.");

        var readOnlyRoots = request.Workspaces.Where(workspace => workspace.Root.Access == AccessMode.ReadOnly).ToArray();
        var writableRoots = request.Workspaces.Where(workspace => workspace.Root.Access == AccessMode.ReadWrite).ToArray();
        foreach (var readOnly in readOnlyRoots)
        {
            foreach (var writable in writableRoots)
            {
                string readOnlyPath = readOnly.ExecutionPath.Value;
                string writablePath = writable.ExecutionPath.Value;
                if (PathNormalizer.IsWithinPath(readOnlyPath, writablePath) ||
                    PathNormalizer.IsWithinPath(writablePath, readOnlyPath))
                    throw new ArgumentException("Read-only and writable host workspace roots must be disjoint.", nameof(request));
            }
        }

        var isolation = request.Isolation;
        if (isolation.Mode == ProcessIsolationMode.Disabled && readOnlyRoots.Length != 0)
            throw new InvalidOperationException("Read-only host workspaces require process isolation.");
        if (request.Workspaces.Count > 0 && isolation.Mode == ProcessIsolationMode.ProviderDefault)
            isolation = isolation with { Mode = ProcessIsolationMode.Isolated };

        if (!OperatingSystem.IsWindows() && isolation.Mode == ProcessIsolationMode.Isolated)
        {
            var workspaceRules = request.Workspaces.SelectMany(static workspace => new[]
            {
                new PathAccessRule { Kind = PathAccessRuleKind.AllowRead, Path = new HostPath(workspace.ExecutionPath.Value) },
                new PathAccessRule
                {
                    Kind = workspace.Root.Access == AccessMode.ReadWrite ? PathAccessRuleKind.AllowWrite : PathAccessRuleKind.DenyWrite,
                    Path = new HostPath(workspace.ExecutionPath.Value),
                },
            });
            isolation = isolation with
            {
                Filesystem = isolation.Filesystem with
                {
                    Rules = [.. isolation.Filesystem.Rules, .. workspaceRules],
                },
            };
        }
        bool liveWorkspace = OperatingSystem.IsWindows() && request.Workspaces.Count > 0 &&
            request.Workspaces.All(workspace =>
                workspace.Source is { Kind: ContentSelectorKind.HostPath, HostPath.Kind: HostPathKind.Directory } &&
                workspace.Root.Access is AccessMode.ReadWrite or AccessMode.ReadOnly) &&
            isolation.Filesystem.Rules.Count == 0 &&
            isolation.Network.Mode is NetworkEgressMode.Blocked or NetworkEgressMode.Filtered &&
            isolation.Mode != ProcessIsolationMode.Disabled;

        return new SandboxProvisioningPlan(
            new RuntimeHostSpec
            {
                PreferredProvider = Descriptor.Id,
                Platform = HostProcessProviderDescriptor.CurrentPlatform(),
                Capacity = request.Resources,
                LifecyclePolicy = request.Lifecycle,
            },
            SandboxEnforcementLocation.Host,
            report => RefineSandboxCapabilities(
                report, isolation, request.Workspaces.Count != 0 && !liveWorkspace))
        {
            Isolation = isolation,
            CreateUnit = !liveWorkspace && request.Programs.Count == 0 ? null : host => new ExecutionUnitSpec
            {
                PreferredHost = host,
                ProviderExtensions =
                [
                    .. (liveWorkspace ? request.Workspaces : []).Select(static workspace => WindowsUnitWorkspaces.Extension(
                        workspace.Source.HostPath!.Path.Value, workspace.Root.Access == AccessMode.ReadWrite)),
                    .. request.Programs.Select(HostUnitPrograms.Extension),
                ],
            },
        };
    }

    /// <summary>Refines Windows capability facts for a specific process policy.</summary>
    public static ProviderCapabilityReport RefineSandboxCapabilities(
        ProviderCapabilityReport report, ProcessIsolationPolicy policy, bool hasWorkspaceBindings)
    {
        if (!OperatingSystem.IsWindows())
            return report;

        // A Windows agent session: the account's session launcher starts, relays, stops and cleans up the processes;
        // they are not confined there yet, so nothing that needs the AppContainer is claimed.
        if (policy.Interactive.SessionAccount is not null)
        {
            bool server = HPD.Environment.HostProcess.Sessions.WindowsSessionAccounts.IsServer();
            var launched = new HashSet<CapabilityId>
            {
                StandardSandboxEnvironmentCapabilities.ProcessExecution,
                StandardSandboxEnvironmentCapabilities.ProcessOutput,
                StandardSandboxEnvironmentCapabilities.ProcessCancellation,
                StandardSandboxEnvironmentCapabilities.SessionCleanup,
                StandardSandboxEnvironmentCapabilities.StandardInput,
                StandardSandboxEnvironmentCapabilities.LongRunningProcesses,
            };
            var confined = new HashSet<CapabilityId>
            {
                StandardSandboxEnvironmentCapabilities.FilesystemReadRestrictions,
                StandardSandboxEnvironmentCapabilities.FilesystemWriteRestrictions,
                StandardSandboxEnvironmentCapabilities.SymlinkHandling,
                StandardSandboxEnvironmentCapabilities.NetworkBlock,
                StandardSandboxEnvironmentCapabilities.NetworkAllowlist,
                StandardSandboxEnvironmentCapabilities.NetworkFiltering,
                StandardSandboxEnvironmentCapabilities.NetworkProxyMediation,
                StandardSandboxEnvironmentCapabilities.EnvironmentFiltering,
            };
            return report with
            {
                Capabilities = report.Capabilities.Select(fact =>
                    launched.Contains(fact.Id) ? fact with
                    {
                        State = server && !hasWorkspaceBindings ? CapabilityState.Supported : CapabilityState.Unsupported,
                        Detail = server
                            ? hasWorkspaceBindings
                                ? "Workspaces are not yet bound into a Windows agent session."
                                : "The agent account's session launcher starts, relays and stops the processes in its session."
                            : "Agent sessions need Windows Server.",
                    }
                    : confined.Contains(fact.Id) ? fact with
                    {
                        State = CapabilityState.Unsupported,
                        Detail = "Processes in a Windows agent session are not confined yet (AppContainer there is the next step).",
                    }
                    : fact).ToArray(),
            };
        }

        bool supported = !hasWorkspaceBindings &&
            WindowsProcessIsolationBackend.CanUseAppContainer(SandboxIsolationCompiler.Compile(policy)) &&
            policy.Mode != ProcessIsolationMode.Disabled;
        var appContainerFacts = new HashSet<CapabilityId>
        {
            StandardSandboxEnvironmentCapabilities.ProcessExecution,
            StandardSandboxEnvironmentCapabilities.ProcessOutput,
            StandardSandboxEnvironmentCapabilities.ProcessCancellation,
            StandardSandboxEnvironmentCapabilities.FilesystemReadRestrictions,
            StandardSandboxEnvironmentCapabilities.FilesystemWriteRestrictions,
            StandardSandboxEnvironmentCapabilities.SymlinkHandling,
            StandardSandboxEnvironmentCapabilities.SessionCleanup,
            StandardSandboxEnvironmentCapabilities.NetworkBlock,
            StandardSandboxEnvironmentCapabilities.NetworkAllowlist,
            StandardSandboxEnvironmentCapabilities.NetworkFiltering,
            StandardSandboxEnvironmentCapabilities.NetworkProxyMediation,
            StandardSandboxEnvironmentCapabilities.StandardInput,
            StandardSandboxEnvironmentCapabilities.EnvironmentFiltering,
            // Long-running processes are sidecars under the same launcher, driven by the provider-neutral supervisor.
            StandardSandboxEnvironmentCapabilities.LongRunningProcesses,
        };
        return report with
        {
            Capabilities = report.Capabilities.Select(fact => !appContainerFacts.Contains(fact.Id) ? fact : fact with
            {
                State = supported ? CapabilityState.Supported : CapabilityState.Unsupported,
                Detail = supported
                    ? "Supported by the Windows AppContainer command launcher."
                    : hasWorkspaceBindings
                        ? "Windows AppContainer sessions with shared workspace bindings require a supported live workspace grant."
                        : "The requested process policy cannot be enforced by the Windows AppContainer launcher.",
            }).ToArray(),
        };
    }

    public void Register(IProviderRegistrationBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.AddProviderCapabilityReporter(
            new HostProcessCapabilityReporter());
        builder.AddRuntimeHostProvider(
            new HostProcessRuntimeHostProvider(_state));
        builder.AddExecutionUnitProvider(
            new HostProcessExecutionUnitProvider(_state, _isolationManager));
        builder.AddProcessProvider(_processProvider);
        builder.AddContentProjectionProvider(
            new HostProcessContentProjectionProvider(_state));
        builder.AddWorkspaceFileStoreProvider(
            new HostProcessWorkspaceFileStoreProvider(
                _processProvider));
    }

    public void RegisterJsonTypes(IProviderJsonTypeRegistry registry)
    {
        ArgumentNullException.ThrowIfNull(registry);
    }

    public async ValueTask DisposeAsync()
    {
        try { await _isolationManager.DisposeAsync().ConfigureAwait(false); }
        finally { _state.ReleaseAllWorkspaces(); }
    }
}

/// <summary>Stable Host Process provider identity and platform information.</summary>
public static class HostProcessProviderDescriptor
{
    public static ProviderId ProviderId { get; } =
        new("hpd.execution.host-process");

    public static PlatformSpec CurrentPlatform() =>
        new(
            RuntimeInformation.IsOSPlatform(OSPlatform.Windows)
                ? "windows"
                : RuntimeInformation.IsOSPlatform(OSPlatform.OSX)
                    ? "macos"
                    : RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
                        ? "linux"
                        : "unknown",
            RuntimeInformation.ProcessArchitecture
                .ToString()
                .ToLowerInvariant());

    internal static ProviderDescriptor Create() =>
        new()
        {
            Id = ProviderId,
            DisplayName = "HPD Host Process Environment",
            ContractVersion = new SemanticVersion(1, 0, 0),
            ProviderVersion = new SemanticVersion(0, 1, 0, "preview"),
            ContractKinds =
                ProviderContractKind.RuntimeHost |
                ProviderContractKind.ExecutionUnit |
                ProviderContractKind.ProcessInvocation |
                ProviderContractKind.ProcessIsolation |
                ProviderContractKind.ContentProjection |
                ProviderContractKind.WorkspaceFileStore,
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
            Discovery =
            [
                new ProviderDiscoveryDescriptor(
                    ProviderDiscoveryKind.StaticModule),
            ],
        };
}

public static class HostProcessRegistrationExtensions
{
    /// <summary>Registers the Host Process Environment backend.</summary>
    public static EnvironmentProviderRegistry RegisterHostProcess(
        this EnvironmentProviderRegistry registry,
        HostProcessProviderModule? module = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        registry.RegisterModule(module ?? new HostProcessProviderModule());
        return registry;
    }
}
