using HPD.Agent.AspNetCore.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HPD.Agent.AspNetCore.Lifecycle;

/// <summary>
/// Builds every hosted runtime when the host starts and disposes them when it stops, so middleware
/// start hooks run once at startup and stop hooks run inside the shutdown window.
/// </summary>
internal sealed class HPDAgentRuntimeHostedService(HPDAgentRuntimeRegistry registry) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        foreach (var name in registry.Names)
            await registry.Get(name).Host.StartAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        foreach (var name in registry.Names)
            await registry.Get(name).Host.DisposeAsync().ConfigureAwait(false);
    }
}
