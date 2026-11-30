#nullable enable

using System.Diagnostics.Metrics;
using HPD.Audio.Calls;
using HPD.Audio.LiveKit;
using HPD.Media.LiveKit;
using HPD.RealtimeMedia;
using HPD.RealtimeMedia.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Adds LiveKit rooms to an application's audio calls.</summary>
public static class LiveKitAudioCallsBuilderExtensions
{
    /// <summary>
    /// Adds a LiveKit route configured from <paramref name="section"/> (<see cref="LiveKitSettings"/>): the server, the API key
    /// and secret, the rooms joined at start, which participants become calls, and the calls' audio and network. The route
    /// joins its rooms when the application starts (a room that fails is retried without stopping the application), runs every
    /// call through the application's handler, and leaves every room when the application stops. Invalid configuration fails
    /// the application's start with a message naming the configuration key.
    /// </summary>
    /// <param name="builder">The audio calls.</param>
    /// <param name="section">The configuration section, such as <c>configuration.GetSection("LiveKit")</c>.</param>
    /// <param name="configure">
    /// Receives the options built from the section and returns the options to use, for what configuration does not hold
    /// (a participant predicate, a <see cref="TimeProvider"/>, certificates): typically <c>options =&gt; options with { ... }</c>;
    /// or null.
    /// </param>
    /// <returns>The builder.</returns>
    /// <remarks>
    /// <para>
    /// Call it once per LiveKit deployment; each needs a distinct <see cref="LiveKitOptions.RouteName"/>. Resolve
    /// <see cref="ILiveKitRooms"/> (or <see cref="LiveKitRooms"/>) to join rooms on demand; with several routes, resolve one by
    /// route name with <c>GetRequiredKeyedService&lt;ILiveKitRooms&gt;(routeName)</c>. The calls' media start from
    /// <see cref="RealtimeMediaDefaults.LiveKit"/>; the logger and meter factories and the clock come from the application's
    /// services unless the options set them.
    /// </para>
    /// <para>
    /// With the API key and secret, the route's <see cref="LiveKitServerClient"/> (the server API, over
    /// <c>IHttpClientFactory</c>'s client <c>HPD.RealtimeMedia.LiveKit</c>) is a singleton too, keyed by route name as well;
    /// resolving it for a route without credentials throws. With <c>Sip:TrunkId</c> the route places calls through LiveKit
    /// SIP: <see cref="IAudioCallDialer"/> dials on the route's name (<c>livekit</c>).
    /// </para>
    /// </remarks>
    public static IAudioCallsBuilder AddLiveKit(this IAudioCallsBuilder builder, IConfigurationSection section, Func<LiveKitOptions, LiveKitOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(section);
        IServiceCollection services = builder.Services;
        int index = services.Count(descriptor => descriptor.ServiceType == typeof(LiveKitRegistration));
        string optionsName = "HPD.RealtimeMedia.LiveKit." + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string path = section.Path;
        services.AddOptions<LiveKitSettings>(optionsName).Bind(section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<LiveKitSettings>>(new LiveKitSettingsValidator(optionsName, path));
        return Register(builder, new LiveKitRegistration(path, provider =>
        {
            LiveKitSettings settings = provider.GetRequiredService<IOptionsMonitor<LiveKitSettings>>().Get(optionsName);
            LiveKitOptions options = LiveKitSettingsMapper.Map(settings, path, RealtimeMediaDefaults.LiveKit);
            return configure is null
                ? options
                : configure(options) ?? throw new InvalidOperationException("The AddLiveKit configure callback returned null.");
        }));
    }

    /// <summary>
    /// Adds a LiveKit route with the options <paramref name="options"/> creates. The route joins its rooms when the
    /// application starts, runs every call through the application's handler, and leaves every room when the application
    /// stops; invalid options fail the application's start.
    /// </summary>
    /// <param name="builder">The audio calls.</param>
    /// <param name="options">Creates the route's options; runs once, before the application starts its routes.</param>
    /// <returns>The builder.</returns>
    /// <remarks>See <see cref="AddLiveKit(IAudioCallsBuilder, IConfigurationSection, Func{LiveKitOptions, LiveKitOptions})"/>.</remarks>
    public static IAudioCallsBuilder AddLiveKit(this IAudioCallsBuilder builder, Func<IServiceProvider, LiveKitOptions> options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        return Register(builder, new LiveKitRegistration(null, provider =>
            options(provider) ?? throw new InvalidOperationException("The AddLiveKit options factory returned null.")));
    }

    private static IAudioCallsBuilder Register(IAudioCallsBuilder builder, LiveKitRegistration registration)
    {
        IServiceCollection services = builder.Services;
        services.AddHttpClient();
        services.AddSingleton(registration);
        services.AddSingleton(provider => registration.Get(provider).Rooms);
        services.AddSingleton<ILiveKitRooms>(provider => registration.Get(provider).Rooms);
        services.AddSingleton(provider => ServerOf(registration.Get(provider).Rooms));
        services.TryAddKeyedSingleton<LiveKitRooms>(KeyedService.AnyKey, static (provider, key) => Find(provider, key)!);
        services.TryAddKeyedSingleton<ILiveKitRooms>(KeyedService.AnyKey, static (provider, key) => Find(provider, key)!);
        services.TryAddKeyedSingleton<LiveKitServerClient>(KeyedService.AnyKey, static (provider, key) => ServerOf(Find(provider, key)
            ?? throw new InvalidOperationException($"No LiveKit route is named '{key}'.")));
        return builder.AddFrontEnd(provider => registration.Get(provider));
    }

    private static LiveKitServerClient ServerOf(LiveKitRooms rooms) => rooms.Server ?? throw new InvalidOperationException(
        $"LiveKit route {rooms.RouteName} has no server API: configure its ApiKey and ApiSecret.");

    private static LiveKitRooms? Find(IServiceProvider provider, object? key)
    {
        foreach (LiveKitRegistration candidate in provider.GetServices<LiveKitRegistration>())
        {
            LiveKitRooms rooms = candidate.Get(provider).Rooms;
            if (key is string name && string.Equals(rooms.RouteName, name, StringComparison.OrdinalIgnoreCase))
            {
                return rooms;
            }
        }

        return null;
    }
}
