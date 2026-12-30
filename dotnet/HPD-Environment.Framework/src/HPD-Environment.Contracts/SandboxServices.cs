namespace HPD.Environment.Contracts;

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
/// A long-lived process a sandbox starts when it opens and keeps running. Environment does not know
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

    /// <summary>
    /// Whether it also has the application's variables, where it runs on the application's machine. Without, it has only <see cref="Environment"/>
    /// and the ones every program needs, such as <c>PATH</c>, and its home is a temporary folder of the unit. A unit elsewhere never has them.
    /// </summary>
    public bool InheritEnvironment { get; init; } = true;

    /// <summary>Where it starts, as a path inside the unit; null leaves it to the provider.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// The ports of 127.0.0.1 it listens at that whoever opened the sandbox may connect to, each offered by one service of the sandbox only.
    /// It is ready when all of them answer. Nothing else can reach a port of a sandbox with a network of its own.
    /// </summary>
    public IReadOnlyList<int> Ports { get; init; } = [];

    /// <summary>
    /// Its input and output are a private pipe to whoever opened the sandbox: there is no port and no file, so nothing else can use it. It is
    /// ready once it has started, unless <see cref="ReadinessCommand"/> or <see cref="Ports"/> say otherwise. What it writes as errors stays
    /// apart. When it starts again it has a new pipe.
    /// </summary>
    public bool Pipe { get; init; }

    public SandboxServiceRestart Restart { get; init; } = SandboxServiceRestart.OnFailure;

    /// <summary>Restarts allowed before the service is marked <see cref="SandboxServiceState.Failed"/>.</summary>
    public int MaxRestarts { get; init; } = 5;

    /// <summary>How long the readiness command may take to succeed. Defaults to 30 seconds.</summary>
    public TimeSpan? ReadinessTimeout { get; init; }

    /// <summary>
    /// Run repeatedly inside the unit until it exits 0. Without one, and without <see cref="Ports"/> or <see cref="Pipe"/>, the service is ready once it has
    /// started and not exited within a short settle interval.
    /// </summary>
    public IReadOnlyList<string>? ReadinessCommand { get; init; }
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
