using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace HPD.Agent.Bots.Session;

/// <summary>Registers platform session routing over the hosted agent runtime.</summary>
public static class PlatformSessionMapperServiceCollectionExtensions
{
    /// <summary>Registers one mapper over the default hosted <see cref="global::HPD.Agent.Hosting.Lifecycle.HPDAgentHost"/>.</summary>
    public static IServiceCollection TryAddPlatformSessionMapper(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(sp => new PlatformSessionMapper(
            sp.GetRequiredService<global::HPD.Agent.Hosting.Lifecycle.HPDAgentHost>()));
        return services;
    }
}
