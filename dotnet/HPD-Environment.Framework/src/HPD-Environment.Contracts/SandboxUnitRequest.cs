namespace HPD.Environment.Contracts;

/// <summary>Whether the provider may fetch a requested image it does not have.</summary>
public enum SandboxImagePullPolicy
{
    /// <summary>Pull when the engine does not already hold the image.</summary>
    IfMissing,

    /// <summary>Never pull; a missing image fails with <see cref="SandboxErrorCodes.ImageMissing"/>.</summary>
    Never,
}

/// <summary>
/// The image a container or VM unit starts from. Which images are acceptable is host policy (digest pinning and a
/// repository allow-list are provider options), not a request field.
/// </summary>
public sealed record SandboxImageRequest
{
    /// <summary>Engine image reference, normally digest-pinned (<c>repo@sha256:...</c>).</summary>
    public required string Reference { get; init; }

    public SandboxImagePullPolicy Pull { get; init; } = SandboxImagePullPolicy.IfMissing;
}

/// <summary>Seccomp posture of the unit.</summary>
public enum SandboxSecurityProfile
{
    /// <summary>The engine's default profile.</summary>
    Default,

    /// <summary>
    /// The default plus the namespace system calls a browser's own sandbox needs (<c>unshare</c>, <c>clone</c> with
    /// namespace flags, <c>setns</c>). Never privileged mode and never added capabilities.
    /// </summary>
    BrowserSandbox,
}

/// <summary>A private writable in-memory directory.</summary>
public sealed record SandboxScratchMount(string Path, ByteSize? Size = null, bool NoExec = false);

/// <summary>How a service is restarted when it exits.</summary>
public enum SandboxServiceRestart
{
    Never,

    /// <summary>Restart after a non-zero exit or an abnormal end, not after a clean exit.</summary>
    OnFailure,

    /// <summary>Restart after any exit.</summary>
    Always,
}

/// <summary>
/// A long-lived process the session starts after the unit is running and keeps running. Environment does not know
/// what a service does: a display server, a window manager and a computer-use helper are all just services.
/// </summary>
public sealed record SandboxServiceRequest
{
    /// <summary>Unique within the unit; used in status and diagnostics.</summary>
    public required string Name { get; init; }

    /// <summary>Executable and arguments, run inside the unit.</summary>
    public required IReadOnlyList<string> Command { get; init; }

    /// <summary>Extra environment for this service only.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    public SandboxServiceRestart Restart { get; init; } = SandboxServiceRestart.OnFailure;

    /// <summary>Restarts allowed before the service is marked <see cref="SandboxServiceState.Failed"/>.</summary>
    public int MaxRestarts { get; init; } = 5;

    /// <summary>How long the readiness command may take to succeed. Defaults to 30 seconds.</summary>
    public TimeSpan? ReadinessTimeout { get; init; }

    /// <summary>
    /// Run repeatedly inside the unit until it exits 0. Without one the service is ready once it has started and
    /// not exited within a short settle interval.
    /// </summary>
    public IReadOnlyList<string>? ReadinessCommand { get; init; }
}

/// <summary>Unit-level settings beyond workspaces, isolation and resources.</summary>
public sealed record SandboxUnitRequest
{
    /// <summary>Defaults: read-only root, private <c>/tmp</c>, the provider's keep-alive command, no services.</summary>
    public static SandboxUnitRequest Default { get; } = new();

    /// <summary>
    /// The unit's primary process. It must keep running; if it exits the unit is failed. Null keeps the provider's
    /// keep-alive command.
    /// </summary>
    public IReadOnlyList<string>? StartCommand { get; init; }

    public bool ReadOnlyRootFilesystem { get; init; } = true;

    public IReadOnlyList<SandboxScratchMount> ScratchMounts { get; init; } = [new("/tmp")];

    /// <summary>Size of <c>/dev/shm</c>; null keeps the engine default.</summary>
    public ByteSize? SharedMemory { get; init; }

    /// <summary>User the unit and its processes run as; null keeps the image's user.</summary>
    public string? User { get; init; }

    public SandboxSecurityProfile SecurityProfile { get; init; } = SandboxSecurityProfile.Default;

    /// <summary>Started in order after the unit, stopped in reverse order before finalization.</summary>
    public IReadOnlyList<SandboxServiceRequest> Services { get; init; } = [];

    /// <summary>True when only <see cref="ScratchMounts"/> may differ from the defaults.</summary>
    public bool OnlyScratchMountsSet =>
        StartCommand is null &&
        ReadOnlyRootFilesystem &&
        SharedMemory is null &&
        User is null &&
        SecurityProfile == SandboxSecurityProfile.Default &&
        Services.Count == 0;

    /// <summary>True when the request equals the defaults.</summary>
    public bool IsDefault =>
        OnlyScratchMountsSet &&
        ScratchMounts.Count == 1 &&
        ScratchMounts[0] == new SandboxScratchMount("/tmp");

    /// <summary>The capabilities a provider must report to honour this request.</summary>
    public IReadOnlyList<CapabilityId> RequiredCapabilities()
    {
        var required = new List<CapabilityId>();
        if (StartCommand is not null)
            required.Add(StandardSandboxEnvironmentCapabilities.UnitStartCommand);
        if (!(ScratchMounts.Count == 1 && ScratchMounts[0] == new SandboxScratchMount("/tmp")))
            required.Add(StandardSandboxEnvironmentCapabilities.UnitScratchMounts);
        if (SharedMemory is not null)
            required.Add(StandardSandboxEnvironmentCapabilities.UnitSharedMemory);
        if (User is not null)
            required.Add(StandardSandboxEnvironmentCapabilities.UnitUser);
        if (SecurityProfile == SandboxSecurityProfile.BrowserSandbox)
            required.Add(StandardSandboxEnvironmentCapabilities.BrowserSandbox);
        if (Services.Count > 0)
            required.Add(StandardSandboxEnvironmentCapabilities.Services);
        return required;
    }

    /// <summary>Checks the request is self-consistent; providers apply their own limits on top.</summary>
    public void Validate()
    {
        foreach (var argument in StartCommand ?? [])
            if (argument.Contains('\0'))
                throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, "StartCommand arguments cannot contain NUL.");
        if (StartCommand is { Count: 0 })
            throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, "StartCommand cannot be empty; use null for the default.");
        var paths = new HashSet<string>(StringComparer.Ordinal);
        foreach (var mount in ScratchMounts)
        {
            if (!IsNormalizedPosixPath(mount.Path) || mount.Path == "/")
                throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"Scratch mount '{mount.Path}' must be an absolute normalized path other than '/'.");
            if (!paths.Add(mount.Path))
                throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"Scratch mount '{mount.Path}' is duplicated.");
            if (mount.Size is { Value: <= 0 })
                throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"Scratch mount '{mount.Path}' size must be positive.");
        }
        if (SharedMemory is { Value: <= 0 })
            throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, "SharedMemory must be positive.");
        if (User is { } user && (user.Length is 0 or > 256 || user.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))))
            throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, "User is invalid.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var service in Services)
        {
            if (string.IsNullOrWhiteSpace(service.Name) || service.Name.Length > 64 ||
                service.Name.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')))
                throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"Service name '{service.Name}' must be 1-64 letters, digits, '-', '_' or '.'.");
            if (!names.Add(service.Name))
                throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"Service '{service.Name}' is declared twice.");
            if (service.Command.Count == 0 || service.Command.Any(a => a.Contains('\0')))
                throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"Service '{service.Name}' needs a NUL-free command.");
            if (service.ReadinessCommand is { } ready && (ready.Count == 0 || ready.Any(a => a.Contains('\0'))))
                throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"Service '{service.Name}' readiness command is invalid.");
            if (service.MaxRestarts < 0)
                throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"Service '{service.Name}' MaxRestarts cannot be negative.");
            if (service.ReadinessTimeout is { } timeout && timeout <= TimeSpan.Zero)
                throw new SandboxRequestException(SandboxErrorCodes.RequestInvalid, $"Service '{service.Name}' readiness timeout must be positive.");
        }
    }

    internal static bool IsNormalizedPosixPath(string value) =>
        value.StartsWith('/') &&
        !value.Contains('\0') && !value.Contains('\\') && !value.Contains(',') && !value.Contains(':') &&
        (value.Length == 1 || !value.EndsWith('/')) &&
        !value.Split('/').Skip(1).Any(segment => segment is "" or "." or "..");
}

/// <summary>Refusals shared by providers that run no image and no unit-level process of their own.</summary>
public static class SandboxUnitSupport
{
    /// <summary>
    /// Throws <see cref="SandboxErrorCodes.CapabilityUnsupported"/> for an image or for unit settings other than
    /// the defaults, before anything starts.
    /// </summary>
    /// <param name="allowServices">
    /// The provider runs services: they are sidecar processes driven by the provider-neutral supervisor, so any
    /// provider with background process execution can.
    /// </param>
    public static void RejectUnitFeatures(string provider, SandboxImageRequest? image, SandboxUnitRequest? unit, bool allowServices = false)
    {
        if (image is not null)
            throw new SandboxRequestException(SandboxErrorCodes.CapabilityUnsupported, $"{provider} does not run images; remove Image.");
        if (unit is null || unit.IsDefault) return;
        unit.Validate();
        var unsupported = new List<string>();
        if (unit.StartCommand is not null) unsupported.Add(nameof(unit.StartCommand));
        if (!unit.ReadOnlyRootFilesystem) unsupported.Add(nameof(unit.ReadOnlyRootFilesystem));
        if (!(unit.ScratchMounts.Count == 1 && unit.ScratchMounts[0] == new SandboxScratchMount("/tmp")))
            unsupported.Add(nameof(unit.ScratchMounts) + " (only the default private /tmp)");
        if (unit.SharedMemory is not null) unsupported.Add(nameof(unit.SharedMemory));
        if (unit.User is not null) unsupported.Add(nameof(unit.User));
        if (unit.SecurityProfile != SandboxSecurityProfile.Default) unsupported.Add(nameof(unit.SecurityProfile));
        if (unit.Services.Count > 0 && !allowServices) unsupported.Add(nameof(unit.Services));
        if (unsupported.Count > 0)
            throw new SandboxRequestException(
                SandboxErrorCodes.CapabilityUnsupported,
                $"{provider} does not support unit settings: {string.Join(", ", unsupported)}.");
    }
}

/// <summary>Lifecycle of one service.</summary>
public enum SandboxServiceState
{
    Starting,
    Ready,
    Restarting,
    Failed,
    Stopped,
}

/// <summary>Observed state of one service.</summary>
public sealed record SandboxServiceStatus(
    string Name,
    SandboxServiceState State,
    int Restarts,
    int? LastExitCode = null,
    string? Message = null,
    DateTimeOffset? ChangedAt = null);

/// <summary>Services a session owns, for the Agent side to surface.</summary>
public interface ISandboxServiceMonitor
{
    IReadOnlyList<SandboxServiceStatus> Services { get; }

    /// <summary>Raised after any service changes state or restart count.</summary>
    event Action<SandboxServiceStatus>? ServiceChanged;
}

/// <summary>Stable error codes for sandbox requests (proposal §7).</summary>
public static class SandboxErrorCodes
{
    public const string CapabilityUnsupported = "sandbox_capability_unsupported";
    public const string ImageUnpinned = "sandbox_image_unpinned";
    public const string ImageNotAllowed = "sandbox_image_not_allowed";
    public const string ImageMissing = "sandbox_image_missing";
    public const string RequestInvalid = "sandbox_request_invalid";
    public const string ServiceNotReady = "sandbox_service_not_ready";
    public const string UnitExited = "sandbox_unit_exited";
}

/// <summary>A sandbox request the provider refused before running any workload command.</summary>
public sealed class SandboxRequestException(string code, string message)
    : InvalidOperationException($"{code}: {message}")
{
    public string Code { get; } = code;
}
