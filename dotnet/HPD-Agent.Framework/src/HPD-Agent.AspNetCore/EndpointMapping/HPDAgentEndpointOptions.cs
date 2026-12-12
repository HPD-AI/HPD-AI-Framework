using Microsoft.AspNetCore.Routing;

namespace HPD.Agent.AspNetCore;

public sealed class HPDAgentEndpointOptions
{
    public string RoutePrefix { get; set; } = "";

    public bool MapSessions { get; set; } = true;
    public bool MapThreads { get; set; } = true;
    public bool MapCapabilities { get; set; } = true;

    /// <summary>Maps the <c>/composition/*</c> routes: what the runtime can run agents with.</summary>
    public bool MapComposition { get; set; } = true;

    public bool MapContent { get; set; } = true;
    public bool MapStreaming { get; set; } = true;
    public bool MapMiddlewareResponses { get; set; } = true;
    public bool MapClientToolProviders { get; set; } = true;
    public bool MapAgents { get; set; } = true;
    public bool MapRuntimeExtensions { get; set; } = true;
    public bool MapRuntimeExtensionManagement { get; set; }

    /// <summary>
    /// Maps the provider sign-in, account, and connection-test routes under <c>/composition/providers</c>. Off by
    /// default, like runtime extension management: they sign accounts out and spend provider quota. Authorize the
    /// group before turning them on.
    /// </summary>
    public bool MapProviderAccounts { get; set; }

    public Action<RouteGroupBuilder>? ConfigureRoutes { get; set; }
}
