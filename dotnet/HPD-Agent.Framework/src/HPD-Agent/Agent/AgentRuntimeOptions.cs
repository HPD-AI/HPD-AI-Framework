#pragma warning disable MEAI001
using System.Collections.Immutable;
using Microsoft.Extensions.AI;
using HPD.Agent.Serialization;

namespace HPD.Agent;

/// <summary>
/// Host-owned state used to construct and run an agent.
/// These values are intentionally excluded from the portable <see cref="AgentConfig"/>.
/// </summary>
internal sealed class AgentRuntimeOptions
{
    public string? SourceDirectory { get; set; }

    public string? AgentId { get; set; }

    /// <summary>
    /// The event coordinator of the runtime's default agent. Agents the runtime builds publish
    /// under it with the same owner, so subscribers on the default agent see every agent's events.
    /// </summary>
    public HPD.Events.IEventCoordinator? RuntimeEventOwner { get; set; }

    /// <summary>
    /// The runtime's builder middleware, shared by every agent it builds. The runtime's default agent
    /// owns their start, stop, and disposal.
    /// </summary>
    public IReadOnlySet<Middleware.IAgentMiddleware>? RuntimeOwnedMiddlewares { get; set; }

    public ISessionStore? SessionStore { get; set; }

    public AgentEventComposition? EventComposition { get; set; }

    public IAgentStore? AgentStore { get; set; }

    /// <summary>Limits every definition the runtime builds or writes is validated against.</summary>
    public Validation.AgentConfigValidationLimits? DefinitionValidationLimits { get; set; }

    public AgentStoreOptions? AgentStoreOptions { get; set; }

    public SessionStoreOptions? SessionStoreOptions { get; set; }

    public ImmutableHashSet<string> ExplicitlyRegisteredToolHarnesses { get; set; } =
        ImmutableHashSet<string>.Empty;

    /// <summary>
    /// The transferred chat clients of the runtime's definitions. Shared by every agent the runtime builds,
    /// so a code definition copied to several agents installs its client once; the runtime's default agent
    /// disposes them.
    /// </summary>
    public AgentChatOverrideRoots ClientOverrides { get; set; } = new();
}
