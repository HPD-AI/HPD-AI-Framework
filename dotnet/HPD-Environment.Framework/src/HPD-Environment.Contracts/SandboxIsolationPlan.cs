namespace HPD.Environment.Contracts;


public sealed record SandboxIsolationPlan
{
    public required SandboxFilesystemIsolationPlan Filesystem { get; init; }
    public required SandboxNetworkIsolationPlan Network { get; init; }
    public required SandboxUnixSocketIsolationPlan UnixSockets { get; init; }
    public required SandboxEnvironmentIsolationPlan Environment { get; init; }
    public required SandboxTlsIsolationPlan Tls { get; init; }
    public required SandboxInteractiveIsolationPlan Interactive { get; init; }
    public required SandboxViolationIsolationPlan Violations { get; init; }
    public required SandboxIsolationDegradationPlan Degradation { get; init; }
    /// <summary>What the sandbox can run by name. They are its own, not of a process, so no policy names them.</summary>
    public IReadOnlyList<SandboxProgram> Programs { get; init; } = [];
    public IReadOnlyList<ResourceRef<AuthorityBinding>> AuthorityBindings { get; init; } = [];
    public IReadOnlyList<ProviderExtensionData> ProviderExtensions { get; init; } = [];
}

public sealed record SandboxFilesystemIsolationPlan
{
    public IReadOnlyList<SandboxPathAccessRule> Rules { get; init; } = [];
    public DangerousPathPolicy DangerousPaths { get; init; } = DangerousPathPolicy.Default;
    public SymlinkEvaluationPolicy Symlinks { get; init; } = SymlinkEvaluationPolicy.ResolveExistingPaths;
    public MoveProtectionPolicy MoveProtection { get; init; } = MoveProtectionPolicy.ProtectDeniedPaths;
    public FilesystemRootView RootView { get; init; } = FilesystemRootView.Host;
}

public sealed record SandboxPathAccessRule(
    PathAccessRuleKind Kind,
    HostPath Path,
    PathPatternKind PatternKind,
    string? Reason);

public sealed record SandboxNetworkIsolationPlan
{
    public required NetworkEgressMode Mode { get; init; }
    public IReadOnlyList<SandboxDomainRule> AllowedDomains { get; init; } = [];
    public IReadOnlyList<SandboxDomainRule> DeniedDomains { get; init; } = [];
    public ParentProxyPolicy? ParentProxy { get; init; }
    public RequestFilterPolicy? RequestFilter { get; init; }
    public bool RequireProxyMediation { get; init; }
}

public sealed record SandboxDomainRule(
    DomainRule Source,
    string CanonicalPattern);

public sealed record SandboxUnixSocketIsolationPlan
{
    public bool AllowAll { get; init; }
    public IReadOnlyList<UnixSocketAccessRule> AllowedSockets { get; init; } = [];
}

public sealed record SandboxEnvironmentIsolationPlan
{
    public IReadOnlyList<string> AllowedVariables { get; init; } = [];
    public IReadOnlyDictionary<string, string> InjectedVariables { get; init; } = new Dictionary<string, string>(0, StringComparer.Ordinal);
    public bool StripUnlistedVariables { get; init; } = true;
}

public sealed record SandboxTlsIsolationPlan
{
    public TlsTrustMode Mode { get; init; } = TlsTrustMode.None;
    public ResourceRef<AuthorityBinding>? TrustAuthority { get; init; }
    public bool InjectTrustEnvironmentVariables { get; init; }
}

public sealed record SandboxInteractiveIsolationPlan
{
    public bool AllowPty { get; init; }
    public bool AllowStdin { get; init; } = true;
    public bool AllowLocalBinding { get; init; }
    public IReadOnlyList<string> AllowedMachLookups { get; init; } = [];
    public IReadOnlyList<string> OwnMachNames { get; init; } = [];
    public SandboxApps Apps { get; init; }
    public IReadOnlyList<int> OwnPorts { get; init; } = [];
    public bool PrivateDesktop { get; init; }
    public string? SessionAccount { get; init; }
}

public sealed record SandboxViolationIsolationPlan
{
    public ProcessViolationAction Action { get; init; } = ProcessViolationAction.ObserveOnly;
    public IReadOnlyList<string> IgnorePatterns { get; init; } = [];
    public int ObservationTailLimit { get; init; } = 100;
}

public sealed record SandboxIsolationDegradationPlan
{
    public ProcessIsolationDegradationMode Mode { get; init; } = ProcessIsolationDegradationMode.FailClosed;
    public IReadOnlyList<string> AllowDegradedFeatures { get; init; } = [];
}
