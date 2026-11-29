#nullable enable

using HPD.Audio.Calls;
using HPD.Audio.Sip;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>Registers a <see cref="SipEndpoint"/> that starts and stops with the application.</summary>
public static class SipEndpointServiceCollectionExtensions
{
    /// <summary>
    /// Adds a <see cref="SipEndpoint"/> as a singleton, running its calls through the application's <see cref="AudioCallHost"/>
    /// singleton, and a hosted service that starts it with the application (listeners bound, trunks registering) and disposes
    /// it when the application stops (its calls end with <see cref="AudioCallEnd.HostStopped"/>, trunks unregister). Each call
    /// adds another endpoint on the same host; <c>GetServices&lt;SipEndpoint&gt;()</c> returns them all.
    /// </summary>
    /// <param name="services">The services.</param>
    /// <param name="options">Creates the endpoint's options; runs once, when the endpoint is first resolved.</param>
    /// <returns>The services.</returns>
    /// <remarks>Register an <see cref="AudioCallHost"/> singleton too; the endpoint resolves it. Invalid options throw when the endpoint is first resolved, at the latest when the application starts.</remarks>
    public static IServiceCollection AddSipEndpoint(this IServiceCollection services, Func<IServiceProvider, SipEndpointOptions> options)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(options);

        // A key of its own per registration, so several endpoints each get their own hosted service.
        object key = new();
        services.AddKeyedSingleton(key, (provider, _) => new SipEndpoint(provider.GetRequiredService<AudioCallHost>(), options(provider)));
        services.AddSingleton(provider => provider.GetRequiredKeyedService<SipEndpoint>(key));
        services.AddSingleton<IHostedService>(provider => new SipEndpointHostedService(provider.GetRequiredKeyedService<SipEndpoint>(key)));
        return services;
    }
}

/// <summary>Starts a <see cref="SipEndpoint"/> with the application and disposes it when the application stops.</summary>
internal sealed class SipEndpointHostedService(SipEndpoint endpoint) : IHostedService
{
    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) => endpoint.StartAsync(cancellationToken).AsTask();

    /// <inheritdoc />
    /// <remarks>The endpoint's teardown is bounded on its own (each call's signaling wait, the unregistration timeout), so it is not abandoned at the token.</remarks>
    public Task StopAsync(CancellationToken cancellationToken) => endpoint.DisposeAsync().AsTask();
}
