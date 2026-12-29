using System.Threading.Channels;
using HPD.Environment.Contracts;

namespace HPD.Environment.Sandboxing.Platforms;

/// <summary>
/// Platform-specific process-isolation backend.
/// </summary>
internal interface ISandboxBackend : IAsyncDisposable
{
    /// <summary>
    /// Wraps a command with provider-native process isolation plan restrictions.
    /// </summary>
    Task<PreparedSandboxCommand> WrapCommandAsync(
        CommandInvocation command,
        SandboxIsolationPlan plan,
        CancellationToken cancellationToken);

    /// <summary>
    /// Violation event stream (null if not supported on this platform).
    /// </summary>
    ChannelReader<ProcessIsolationViolation>? Violations { get; }

    /// <summary>
    /// Checks required OS tools and optional weaker layers, returning structured diagnostics.
    /// </summary>
    Task<ProcessIsolationDependencyCheck> GetDependencyCheckAsync(CancellationToken cancellationToken);
}
