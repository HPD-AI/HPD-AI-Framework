namespace HPD.Environment.Containers.Docker;

using HPD.Environment.Contracts;
using System.Text.Json.Serialization;

public enum DockerContainersDurableVolumeBackendKind
{
    ObservedDirectory,
    PlatformHardQuota,
}

public sealed record DockerContainersProviderOptions
{
    /// <summary>Image used when a request names none. Host configuration, so it need not be digest-pinned.</summary>
    public string? SandboxImage { get; init; }
    /// <summary>Accept request images given by tag rather than digest.</summary>
    public bool AllowUnpinnedImages { get; init; }
    /// <summary>
    /// Repositories a request image may come from (for example <c>ghcr.io/acme/desktop</c>); a trailing
    /// <c>/</c> or <c>/*</c> admits a namespace. Empty admits any repository.
    /// </summary>
    public IReadOnlyList<string> AllowedImageRepositories { get; init; } = Array.Empty<string>();
    /// <summary>
    /// The AppArmor profile of a container with sandboxes, on a machine that has AppArmor. The engine's own profile refuses every sandbox.
    /// The default one comes with this package (<c>hpd-sandbox/apparmor</c>), and the machine's owner loads it once. <c>unconfined</c> goes
    /// without: then the sandboxes themselves, seccomp and the container still hold.
    /// </summary>
    public string SandboxAppArmorProfile { get; init; } = SecurityProfiles.AppArmorName;
    public string? EngineSocketPath { get; init; }
    public string? WorkloadStateRoot { get; init; }
    public string? StorageRoot { get; init; }
    public string? EngineDataRootPath { get; init; }
    public DockerContainersDurableVolumeBackendKind DurableVolumeBackend { get; init; } =
        DockerContainersDurableVolumeBackendKind.ObservedDirectory;
    [JsonIgnore]
    public IStorageBackupKeyProvider? BackupKeyProvider { get; init; }
    public string? DockerCliPath { get; init; }
    public string? DockerComposeCliPath { get; init; }
    public EngineControlPlaneKind EngineKind { get; init; } =
        EngineControlPlaneKind.DockerCompatible;
    public EngineApiKind EngineApi { get; init; } =
        EngineApiKind.DockerCompatible;
    public TimeSpan ProbeTimeout { get; init; } = TimeSpan.FromSeconds(3);
    public bool AllowRootfulEngine { get; init; } = true;
    public bool EnableWellKnownSocketDiscovery { get; init; } = true;
    public IReadOnlyList<string> AllowedHostExecutableRoots { get; init; } =
        Array.Empty<string>();
    public IReadOnlyList<string> AllowedHostEnvironmentVariables { get; init; } =
        Array.Empty<string>();
}
