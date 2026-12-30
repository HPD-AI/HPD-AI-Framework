namespace HPD.Environment.Contracts;

/// <summary>
/// Optional, on a session: programs that work for an agent without being its commands, such as a server that offers it tools. An environment
/// that has it lists <see cref="EnvironmentFeatureIds.Companions"/>.
/// </summary>
public interface IAgentCompanionHost
{
    /// <summary>
    /// Starts a program in a sandbox of its own, with the folders, programs and internet access that an agent with these settings has for its
    /// commands. The agent's commands reach neither the program nor its variables. It runs until it is disposed, its sandbox is restarted or
    /// deleted, or the environment closes; nothing starts it again.
    /// </summary>
    /// <exception cref="AgentEnvironmentException">The environment cannot keep to the settings, or the program did not start.</exception>
    ValueTask<IAgentCompanion> StartCompanionAsync(
        AgentEnvironmentSettings settings, AgentCompanionRequest request, CancellationToken cancellationToken = default);
}

/// <summary>A program that works for an agent.</summary>
public sealed record AgentCompanionRequest
{
    /// <summary>What it is called in messages.</summary>
    public required string Name { get; init; }

    /// <summary>Executable and arguments. The environment has to have the executable.</summary>
    public required IReadOnlyList<string> Command { get; init; }

    /// <summary>
    /// Its variables. Besides these it has only the ones every program needs, such as <c>PATH</c>, and none of the application's. Its home
    /// is a temporary folder of its own, unless <c>HOME</c> is given here.
    /// </summary>
    public IReadOnlyDictionary<string, string> Environment { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>Where it starts, as a path in the environment, or one relative to where the agent's commands start; null is there.</summary>
    public string? WorkingDirectory { get; init; }
}

/// <summary>A running program that works for an agent.</summary>
public interface IAgentCompanion : IAsyncDisposable
{
    /// <summary>Its input and output, which nothing else can use. Reading ends when the program does.</summary>
    Stream Pipe { get; }

    /// <summary>Why it ended, with the last of what it wrote as errors; null while it runs.</summary>
    ValueTask<string?> FindEndAsync(CancellationToken cancellationToken = default);
}
