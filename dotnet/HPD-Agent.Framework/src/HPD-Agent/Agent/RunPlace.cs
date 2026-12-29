using HPD.Environment.Contracts;

namespace HPD.Agent;

/// <summary>
/// Where one run works. Its run configuration says so first (<see cref="AgentRunConfig.Environment"/>), then the definition of its agent, then
/// the run that caused it; when nobody says anything it is the runtime's default environment. It gives no rights: an agent gets what its
/// definition takes of what the place offers.
/// </summary>
/// <param name="Environment">The environment's name in the runtime.</param>
/// <param name="Sandbox">The sandbox in it; null is the environment's default one.</param>
public sealed record RunPlace(string Environment, string? Sandbox = null)
{
    internal static RunPlace Default { get; } = new(EnvironmentPartNames.Default);

    /// <summary>Where the run works. Asking again after the answer became its <see cref="AgentRunConfig.Place"/> gives the same.</summary>
    internal static RunPlace Of(AgentRunConfig run, EnvironmentSettings? definition)
    {
        var unchosen = OfAgent(run.FollowsCaller ? null : definition, run.Place);
        return run.Environment switch
        {
            { Name: { } name } chosen => new(name, chosen.Sandbox),
            // Another sandbox where the run would work anyway.
            { Sandbox: { } sandbox } => unchosen with { Sandbox = sandbox },
            _ => unchosen,
        };
    }

    /// <summary>Where a run works whose configuration does not say.</summary>
    /// <param name="definition">What the agent's definition says.</param>
    /// <param name="caller">Where the run works that caused this one.</param>
    internal static RunPlace OfAgent(EnvironmentSettings? definition, RunPlace? caller) =>
        definition is null or { Name: null, Sandbox: null }
            ? caller ?? Default
            : new(definition.Name ?? EnvironmentPartNames.Default, definition.Sandbox);
}
