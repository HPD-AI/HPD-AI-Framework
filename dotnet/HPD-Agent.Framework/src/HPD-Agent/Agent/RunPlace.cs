using HPD.Environment.Contracts;

namespace HPD.Agent;

/// <summary>
/// Where one run works: the place its agent's definition names, else the place of the run that caused it, else the runtime's default
/// environment. It gives no rights: an agent gets what its definition takes of what the place offers.
/// </summary>
/// <param name="Environment">The environment's name in the runtime.</param>
/// <param name="Sandbox">The sandbox in it; null is the environment's default one.</param>
public sealed record RunPlace(string Environment, string? Sandbox = null)
{
    internal static RunPlace Default { get; } = new(EnvironmentPartNames.Default);

    /// <param name="agent">What the agent's definition says.</param>
    /// <param name="caller">Where the run works that caused this one.</param>
    internal static RunPlace Of(EnvironmentSettings? agent, RunPlace? caller) =>
        agent is null or { Name: null, Sandbox: null }
            ? caller ?? Default
            : new(agent.Name ?? EnvironmentPartNames.Default, agent.Sandbox);
}
