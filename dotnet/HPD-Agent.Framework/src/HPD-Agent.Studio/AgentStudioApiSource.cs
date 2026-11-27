using HPD.AI.Platform.Studio;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent.Studio;

/// <summary>
/// Declares the host's agent HTTP API to the Agent Studio module, at the path the host mapped it,
/// so the module calls it with the public client. Nothing is declared until the API is mapped.
/// </summary>
internal sealed class AgentStudioApiSource(IServiceProvider services) : IStudioModuleApiSource
{
    /// <summary>The API identity the Agent Studio module asks for.</summary>
    public const string AgentApiId = "hpd-agent";

    public string ModuleId => "agents";

    public IEnumerable<StudioModuleApi> GetApis()
    {
        if (services.GetService<HPDAgentHost>() is { } host &&
            services.GetRequiredService<HPDAgentApiMounts>().TryGetRoutePrefix(host, out string prefix) &&
            prefix.Length > 1)
            yield return new StudioModuleApi(AgentApiId, prefix);
    }
}
