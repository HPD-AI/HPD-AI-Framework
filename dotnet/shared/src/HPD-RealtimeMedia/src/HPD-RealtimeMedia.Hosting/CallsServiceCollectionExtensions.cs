#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;
using HPD.Calls;
using HPD.RealtimeMedia.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Adds calls to an application: one handler for every call, whatever route it arrives on.</summary>
public static class CallsServiceCollectionExtensions
{
    /// <summary>
    /// Adds calls whose handler is <typeparamref name="THandler"/>, resolved from a dependency injection scope created for
    /// each call and disposed once the call has closed, so the handler can take scoped services.
    /// </summary>
    /// <typeparam name="THandler">The handler; registered as scoped unless already registered.</typeparam>
    /// <param name="services">The application's services.</param>
    /// <param name="configure">
    /// Receives the host options (the default <see cref="CallHostOptions"/>) and returns the options to use, or null for the
    /// defaults. A <see cref="CallHostOptions.LoggerFactory"/> or <see cref="CallHostOptions.MeterFactory"/> it leaves
    /// null is filled from the application's services.
    /// </param>
    /// <returns>The builder routes are added to.</returns>
    /// <exception cref="InvalidOperationException">Calls were already added.</exception>
    public static ICallsBuilder AddCalls<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THandler>(
        this IServiceCollection services,
        Func<CallHostOptions, CallHostOptions>? configure = null)
        where THandler : class, ICallHandler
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

    /// <summary>Adds calls that all run <paramref name="handler"/>.</summary>
    /// <param name="services">The application's services.</param>
    /// <param name="handler">The handler of every call.</param>
    /// <param name="configure">Receives the host options and returns the options to use, or null for the defaults; see <see cref="AddCalls{THandler}"/>.</param>
    /// <returns>The builder routes are added to.</returns>
    /// <exception cref="InvalidOperationException">Calls were already added.</exception>
    public static ICallsBuilder AddCalls(
        this IServiceCollection services,
        CallHandler handler,
        Func<CallHostOptions, CallHostOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(handler);
        return AddCore(services, configure, _ => _ => (handler, null));
    }

    /// <summary>
    /// Adds calls whose handler <paramref name="handler"/> creates for each call from the services of a dependency
    /// injection scope created for that call and disposed once the call has closed.
    /// </summary>
    /// <param name="services">The application's services.</param>
    /// <param name="handler">Creates a call's handler from the call's scoped services.</param>
    /// <param name="configure">Receives the host options and returns the options to use, or null for the defaults; see <see cref="AddCalls{THandler}"/>.</param>
    /// <returns>The builder routes are added to.</returns>
    /// <exception cref="InvalidOperationException">Calls were already added.</exception>
    public static ICallsBuilder AddCalls(
        this IServiceCollection services,
        Func<IServiceProvider, CallHandler> handler,
        Func<CallHostOptions, CallHostOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(handler);
        return AddCore(services, configure, provider => call =>
        {
            AsyncServiceScope scope = provider.CreateAsyncScope();
            try
            {
                CallHandler created = handler(scope.ServiceProvider)
                    ?? throw new InvalidOperationException("The call handler factory returned null.");
                return (created, scope);
            }
            catch
            {
                _ = scope.DisposeAsync();
                throw;
            }
        });
    }

    private static ICallsBuilder AddCore(
        IServiceCollection services,
        Func<CallHostOptions, CallHostOptions>? configure,
        Func<IServiceProvider, Func<Call, (CallHandler, IAsyncDisposable?)>> handlers)
    {
        if (services.Any(descriptor => descriptor.ServiceType == typeof(CallsMarker)))
        {
            throw new InvalidOperationException("Calls were already added; call AddCalls once and add every route to the builder it returns.");
        }

        services.AddSingleton<CallsMarker>();
        services.AddSingleton(provider => new CallHost(handlers(provider), CreateHostOptions(provider, configure)));
        services.AddSingleton(provider => new CallsRuntime(provider, provider.GetServices<CallFrontEndRegistration>()));
        services.AddSingleton<ICallDialer>(provider => new CallRouter(provider.GetRequiredService<CallsRuntime>()));
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostedService>(provider =>
            new CallsHostedService(provider, provider.GetRequiredService<CallsRuntime>()));
        return new CallsBuilder(services);
    }

    private static CallHostOptions CreateHostOptions(IServiceProvider provider, Func<CallHostOptions, CallHostOptions>? configure)
    {
        var defaults = new CallHostOptions
        {
            LoggerFactory = provider.GetService<ILoggerFactory>(),
            MeterFactory = provider.GetService<IMeterFactory>(),
            TimeProvider = provider.GetService<TimeProvider>() ?? TimeProvider.System
        };
        if (configure is null)
        {
            return defaults;
        }

        CallHostOptions configured = configure(defaults)
            ?? throw new InvalidOperationException("The AddCalls configure callback returned null.");
        return configured with
        {
            LoggerFactory = configured.LoggerFactory ?? defaults.LoggerFactory,
            MeterFactory = configured.MeterFactory ?? defaults.MeterFactory
        };
    }
}

/// <summary>Extends <see cref="ICallsBuilder"/> for route packages.</summary>
public static class CallsBuilderExtensions
{
    /// <summary>
    /// Adds a front end the calls hosted service starts with the application (after the front ends added before it) and
    /// stops in reverse order. Route packages call it; applications add routes with <c>AddSip</c>, <c>AddWebRtc</c>,
    /// <c>AddTwilio</c>, and <c>AddCarriers</c>.
    /// </summary>
    /// <param name="builder">The calls.</param>
    /// <param name="frontEnd">Resolves the front end; runs once, before any front end starts.</param>
    /// <returns>The builder.</returns>
    public static ICallsBuilder AddFrontEnd(this ICallsBuilder builder, Func<IServiceProvider, ICallFrontEnd> frontEnd)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(frontEnd);
        builder.Services.AddSingleton(new CallFrontEndRegistration(frontEnd));
        return builder;
    }
}
