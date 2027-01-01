namespace HPD.Environment.Contracts;

/// <summary>How a process is restarted when it exits.</summary>
public enum SandboxProcessRestart
{
    Never,

    /// <summary>Restart after a non-zero exit or an abnormal end, not after a clean exit.</summary>
    OnFailure,

    /// <summary>Restart after any exit.</summary>
    Always,
}

/// <summary>
/// A long-lived process a sandbox starts when it opens and keeps running. The environment does not know
/// what it does: a display server, a window manager and a computer-use helper are all the same to it.
/// </summary>
public sealed record SandboxProcessRequest
{
    /// <summary>Unique within the unit; used in status and diagnostics.</summary>
    public required string Name { get; init; }

    /// <summary>Executable and arguments, run inside the unit.</summary>
    public required IReadOnlyList<string> Command { get; init; }

    /// <summary>Extra environment for this process only.</summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } =
        new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Whether its home, on the application's own machine, is the temporary folder of the unit, which it can write to.</summary>
    public bool TemporaryHome { get; init; }

    /// <summary>Where it starts, as a path inside the unit; null leaves it to the provider.</summary>
    public string? WorkingDirectory { get; init; }

    /// <summary>
    /// The ports of 127.0.0.1 it listens at that whoever opened the sandbox may connect to, each offered by one process of the sandbox only.
    /// It is ready when all of them answer. Nothing else can reach a port of a sandbox with a network of its own.
    /// </summary>
    public IReadOnlyList<int> Ports { get; init; } = [];

    /// <summary>
    /// Its input and output are a private pipe to whoever opened the sandbox: there is no port and no file, so nothing else can use it. It is
    /// ready once it has started, unless <see cref="ReadinessCommand"/> or <see cref="Ports"/> say otherwise. What it writes as errors stays
    /// apart. When it starts again it has a new pipe.
    /// </summary>
    public bool Pipe { get; init; }

    public SandboxProcessRestart Restart { get; init; } = SandboxProcessRestart.OnFailure;

    /// <summary>Restarts allowed before the process is marked <see cref="SandboxProcessState.Failed"/>.</summary>
    public int MaxRestarts { get; init; } = 5;

    /// <summary>How long the readiness command may take to succeed. Defaults to 30 seconds.</summary>
    public TimeSpan? ReadinessTimeout { get; init; }

    /// <summary>
    /// Run repeatedly inside the unit until it exits 0. Without one, and without <see cref="Ports"/> or <see cref="Pipe"/>, the process is ready once it has
    /// started and not exited within a short settle interval.
    /// </summary>
    public IReadOnlyList<string>? ReadinessCommand { get; init; }
}

/// <summary>Lifecycle of one process.</summary>
public enum SandboxProcessState
{
    Starting,
    Ready,
    Restarting,
    Failed,
    Stopped,
}

/// <summary>Observed state of one process.</summary>
public sealed record SandboxProcessStatus(
    string Name,
    SandboxProcessState State,
    int Restarts,
    int? LastExitCode = null,
    string? Message = null,
    DateTimeOffset? ChangedAt = null);

/// <summary>Processes a session owns, for the Agent side to surface.</summary>
public interface ISandboxProcessMonitor
{
    IReadOnlyList<SandboxProcessStatus> Processes { get; }

    /// <summary>Raised after any process changes state or restart count.</summary>
    event Action<SandboxProcessStatus>? ProcessChanged;
}

/// <summary>Stable error codes for sandbox requests (proposal §7).</summary>
public static class SandboxErrorCodes
{
    public const string CapabilityUnsupported = "sandbox_capability_unsupported";
    public const string RequestInvalid = "sandbox_request_invalid";
    public const string ProcessNotReady = "sandbox_process_not_ready";
    public const string UnitExited = "sandbox_unit_exited";
}

/// <summary>A sandbox request the provider refused before running any workload command.</summary>
public sealed class SandboxRequestException(string code, string message)
    : InvalidOperationException($"{code}: {message}")
{
    public string Code { get; } = code;
}
