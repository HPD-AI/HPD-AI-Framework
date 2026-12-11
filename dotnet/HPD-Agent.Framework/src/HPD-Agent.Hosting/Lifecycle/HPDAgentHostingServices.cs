using HPD.Agent.Serialization;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>
/// Complete set of hosting services used by the built-in HPD Agent endpoint groups.
/// </summary>
/// <remarks>
/// Applications that want to replace behavior behind built-in routes should replace
/// <see cref="IHPDAgentHostingServicesProvider"/>. Individual service interfaces are
/// still useful for composing HPD Agent behavior in application-owned routes or services.
/// </remarks>
public sealed record HPDAgentHostingServices(
    IAgentSessionService Sessions,
    IAgentThreadService Threads,
    IAgentThreadExecutionService ThreadExecutions,
    IAgentContentService Content,
    IAgentDefinitionService Agents,
    IAgentMiddlewareResponseService MiddlewareResponses,
    IAgentStreamingService Streaming,
    IAgentCapabilityService Capabilities,
    IAgentCompositionService Composition,
    IProviderAccountManagementService ProviderAccounts)
{
    /// <summary>Creates the in-process hosting services for one hosted runtime.</summary>
    /// <param name="host">The hosted runtime the services read and write.</param>
    /// <param name="inputComposition">The inputs the streaming service accepts; null uses the default composition.</param>
    /// <param name="streamingLogger">An optional logger for the streaming service.</param>
    public static HPDAgentHostingServices Create(
        HPDAgentHost host,
        AgentInputComposition? inputComposition = null,
        ILogger<AgentStreamingService>? streamingLogger = null)
    {
        ArgumentNullException.ThrowIfNull(host);
        return new HPDAgentHostingServices(
            new AgentSessionService(host),
            new AgentThreadService(host),
            new AgentThreadExecutionService(host),
            new AgentContentService(host),
            new AgentDefinitionService(host),
            new AgentMiddlewareResponseService(host),
            new AgentStreamingService(host, streamingLogger, inputComposition),
            new AgentCapabilityService(host),
            new AgentCompositionService(host),
            new ProviderAccountManagementService(host));
    }
}

/// <summary>
/// Resolves the hosting services used by built-in endpoint mappings for a default or named agent.
/// </summary>
/// <remarks>
/// This provider is the public customization contract for changing behavior behind
/// built-in HPD Agent routes. Endpoint mapping calls this provider for both
/// <c>MapHPDAgent()</c> and <c>MapHPDAgent(name)</c>.
/// </remarks>
public interface IHPDAgentHostingServicesProvider
{
    HPDAgentHostingServices Get(string name);
}
