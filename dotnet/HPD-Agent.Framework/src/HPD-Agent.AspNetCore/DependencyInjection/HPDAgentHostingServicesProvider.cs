using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.AspNetCore.DependencyInjection;

internal sealed class HPDAgentHostingServicesProvider : IHPDAgentHostingServicesProvider
{
    private readonly HPDAgentRuntimeRegistry _registry;

    public HPDAgentHostingServicesProvider(HPDAgentRuntimeRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    public HPDAgentHostingServices Get(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return _registry.Get(name).HostingServices;
    }
}
