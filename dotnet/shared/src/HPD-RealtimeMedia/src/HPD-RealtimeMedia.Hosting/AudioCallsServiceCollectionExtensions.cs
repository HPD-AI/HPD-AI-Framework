#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using HPD.Audio.Calls;
using HPD.RealtimeMedia.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Adds audio calls to an application: one handler for every call, whatever route it arrives on.</summary>
public static class AudioCallsServiceCollectionExtensions
{
    /// <summary>
    /// Adds audio calls whose handler is <typeparamref name="THandler"/>, resolved from a dependency injection scope created for
    /// each call and disposed once the call has closed, so the handler can take scoped services.
    /// </summary>
    /// <typeparam name="THandler">The handler; registered as scoped unless already registered.</typeparam>
    /// <param name="services">The application's services.</param>
    /// <param name="configure">
    /// Receives the host options (the default <see cref="AudioCallHostOptions"/>) and returns the options to use, or null for the
    /// defaults. A <see cref="AudioCallHostOptions.LoggerFactory"/> or <see cref="AudioCallHostOptions.MeterFactory"/> it leaves
    /// null is filled from the application's services.
    /// </param>
    /// <returns>The builder routes are added to.</returns>
    /// <exception cref="InvalidOperationException">Audio calls were already added.</exception>
    public static IAudioCallsBuilder AddAudioCalls<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        this IServiceCollection services,
        Func<AudioCallHostOptions, AudioCallHostOptions>? configure = null)
        where THandler : class, IAudioCallHandler
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<THandler>();
        return AddCore(services, configure, provider => call =>
        {
            AsyncServiceScope scope = provider.CreateAsyncScope();
            try
            {
                THandler handler = scope.ServiceProvider.GetRequiredService<THandler>();
                return (handler.HandleAsync, scope);
            }
            catch
            {
                _ = scope.DisposeAsync();
                throw;
            }
        });
    }

    /// <summary>Adds audio calls that all run <paramref name="handler"/>.</summary>
    /// <param name="services">The application's services.</param>
    /// <param name="handler">The handler of every call.</param>
    /// <param name="configure">Receives the host options and returns the options to use, or null for the defaults; see <see cref="AddAudioCalls{THandler}"/>.</param>
    /// <returns>The builder routes are added to.</returns>
    /// <exception cref="InvalidOperationException">Audio calls were already added.</exception>
    public static IAudioCallsBuilder AddAudioCalls(
        this IServiceCollection services,
        AudioCallHandler handler,
        Func<AudioCallHostOptions, AudioCallHostOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(handler);
        return AddCore(services, configure, _ => _ => (handler, null));
    }

    /// <summary>
    /// Adds audio calls whose handler <paramref name="handler"/> creates for each call from the services of a dependency
    /// injection scope created for that call and disposed once the call has closed.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="handler">Creates a call's handler from the call's scoped services.</param>
    /// <param name="configure">Receives the host options and returns the options to use, or null for the defaults; see <see cref="AddAudioCalls{THandler}"/>.</param>
    /// <returns>The builder routes are added to.</returns>
    /// <exception cref="InvalidOperationException">Audio calls were already added.</exception>
    public static IAudioCallsBuilder AddAudioCalls(
        this IServiceCollection services,
        Func<IServiceProvider, AudioCallHandler> handler,
        Func<AudioCallHostOptions, AudioCallHostOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(handler);
        return AddCore(services, configure, provider => call =>
        {
            AsyncServiceScope scope = provider.CreateAsyncScope();
            try
            {
                AudioCallHandler created = handler(scope.ServiceProvider)
                    ?? throw new InvalidOperationException("The audio call handler factory returned null.");
                return (created, scope);
            }
            catch
            {
                _ = scope.DisposeAsync();
                throw;
            }
        });
    }

    private static IAudioCallsBuilder AddCore(
        IServiceCollection services,
        Func<AudioCallHostOptions, AudioCallHostOptions>? configure,
        Func<IServiceProvider, Func<AudioCall, (AudioCallHandler, IAsyncDisposable?)>> handlers)
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(AudioCallsMarker)))
        {
            throw new InvalidOperationException("Audio calls were already added; call AddAudioCalls once and add every route to the builder it returns.");
        }

        services.AddSingleton<AudioCallsMarker>();
        services.AddSingleton(provider => new AudioCallHost(handlers(provider), CreateHostOptions(provider, configure)));
        services.AddSingleton(provider => new AudioCallsRuntime(provider, provider.GetServices<AudioCallFrontEndRegistration>()));
        services.AddSingleton<IAudioCallDialer>(provider => new AudioCallRouter(provider.GetRequiredService<AudioCallsRuntime>()));
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(provider =>
            new AudioCallsHostedService(provider, provider.GetRequiredService<AudioCallsRuntime>()));
        return new AudioCallsBuilder(services);
    }

    private static AudioCallHostOptions CreateHostOptions(IServiceProvider provider, Func<AudioCallHostOptions, AudioCallHostOptions>? configure)
    {
        var defaults = new AudioCallHostOptions
        {
            LoggerFactory = provider.GetService<ILoggerFactory>(),
            MeterFactory = provider.GetService<IMeterFactory>(),
            TimeProvider = provider.GetService<TimeProvider>() ?? TimeProvider.System
        };
        if (configure is null)
        {
            return defaults;
        }

        AudioCallHostOptions configured = configure(defaults)
            ?? throw new InvalidOperationException("The AddAudioCalls configure callback returned null.");
        return configured with
        {
            LoggerFactory = configured.LoggerFactory ?? defaults.LoggerFactory,
            MeterFactory = configured.MeterFactory ?? defaults.MeterFactory
        };
    }
}

/// <summary>Extends <see cref="IAudioCallsBuilder"/> for route packages.</summary>
public static class AudioCallsBuilderExtensions
{
    /// <summary>
    /// Adds a front end the audio calls hosted service starts with the application (after the front ends added before it) and
    /// stops in reverse order. Route packages call it; applications add routes with <c>AddSip</c>, <c>AddWebRtc</c>,
    /// <c>AddTwilio</c>, and <c>AddCarriers</c>.
    /// </summary>
    /// <param name="builder">The audio calls.</param>
    /// <param name="frontEnd">Resolves the front end; runs once, before any front end starts.</param>
    /// <returns>The builder.</returns>
    public static IAudioCallsBuilder AddFrontEnd(this IAudioCallsBuilder builder, Func<IServiceProvider, IAudioCallFrontEnd> frontEnd)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(frontEnd);
        builder.Services.AddSingleton(new AudioCallFrontEndRegistration(frontEnd));
        return builder;
    }
}
