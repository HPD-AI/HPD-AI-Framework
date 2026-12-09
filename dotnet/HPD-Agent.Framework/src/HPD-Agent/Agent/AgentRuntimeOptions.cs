#pragma warning disable MEAI001
using System.Collections.Immutable;
using HPD.Agent.Serialization;

namespace HPD.Agent;

/// <summary>
/// The runtime parts one agent was built with: its id and source directory, and the runtime's stores, event
/// composition, and shared ownership roots as the agent sees them. These values are intentionally excluded from the
/// portable <see cref="AgentConfig"/>; the runtime's own state lives on <see cref="AgentRuntime"/>.
/// </summary>
internal sealed class AgentRuntimeOptions
{
    /// <summary>The directory the agent's definition was read from, for its relative paths.</summary>
    public string? SourceDirectory { get; set; }

    /// <summary>The id the runtime knows the agent by.</summary>
    public string? AgentId { get; set; }

    /// <summary>
    /// The runtime's root event coordinator. The agent publishes under a child of it with the same owner, so
    /// subscribers on the runtime see every agent's events.
    /// </summary>
    public HPD.Events.IEventCoordinator? RuntimeEventOwner { get; set; }

    /// <summary>
    /// The runtime's shared middleware this agent runs but does not own. The agent that claimed their runtime
    /// lifecycle runs their start and stop hooks and disposes them; for every other agent they are listed here.
    /// </summary>
    public IReadOnlySet<Middleware.IAgentMiddleware>? RuntimeOwnedMiddlewares { get; set; }

    public ISessionStore? SessionStore { get; set; }

    public AgentEventComposition? EventComposition { get; set; }

    public IAgentStore? AgentStore { get; set; }

    /// <summary>Limits every definition the runtime builds or writes is validated against.</summary>
    public Validation.AgentConfigValidationLimits? DefinitionValidationLimits { get; set; }

    public SessionStoreOptions? SessionStoreOptions { get; set; }

    public ImmutableHashSet<string> ExplicitlyRegisteredToolHarnesses { get; set; } =
        ImmutableHashSet<string>.Empty;

    /// <summary>
    /// The transferred chat clients of the runtime's definitions, shared by every agent the runtime builds, so a code
    /// definition copied to several agents installs its client once; the runtime disposes them.
    /// </summary>
    public AgentChatOverrideRoots ClientOverrides { get; set; } = new();

    /// <summary>The input types the runtime handles, shared by every agent it builds.</summary>
    public AgentInputRegistry Inputs { get; set; } = AgentInputRegistry.CreateBuiltIn();

    /// <summary>Cancelled when the runtime begins to stop: an input waiting for a busy thread leaves the line.</summary>
    public CancellationToken RuntimeStopping { get; set; }

    /// <summary>The runtime's open channels, where a run finds the channel that started it.</summary>
    public Channels.AgentChannels? Channels { get; set; }

    /// <summary>
    /// The transport of a run whose run configuration and agent definition set none
    /// (<see cref="AgentRuntimeBuilder.WithDefaultTransport"/>); null means <see cref="AgentModelTransportMode.Chat"/>.
    /// </summary>
    public AgentModelTransportMode? DefaultTransport { get; set; }
}
