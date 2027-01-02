using HPD.Environment.Contracts;

namespace HPD.Agent.Middleware;

/// <summary>What a run was given of its environment, and which environment that is. The contexts read it from the run's capabilities.</summary>
/// <param name="Access">The object of this run. Whether a desktop or a service ended is seen by looking at it.</param>
/// <param name="Name">The runtime's name for the environment.</param>
/// <param name="Id">The environment's open session.</param>
internal sealed record GivenEnvironment(IAgentEnvironmentAccess Access, string Name, string Id)
{
    internal static GivenEnvironment? Of(IRuntimeCapabilityRegistry? capabilities) =>
        capabilities is not null && capabilities.TryGet<GivenEnvironment>(out var given) ? given : null;
}
