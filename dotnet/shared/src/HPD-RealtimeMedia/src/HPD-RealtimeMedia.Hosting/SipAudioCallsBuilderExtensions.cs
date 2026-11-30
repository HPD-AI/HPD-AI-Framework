#nullable enable

using System.Diagnostics.Metrics;
using HPD.Audio.Calls;
using HPD.Audio.Sip;
using HPD.Media.Sip;
using HPD.RealtimeMedia.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Adds SIP endpoints to an application's audio calls.</summary>
public static class SipAudioCallsBuilderExtensions
{
    /// <summary>
    /// Adds a SIP endpoint configured from <paramref name="section"/> (<see cref="SipSettings"/>): listeners, public address,
    /// media, and trunks, with the <c>Twilio</c> and <c>Telnyx</c> presets. The endpoint starts with the application, runs its
    /// calls through the application's handler, and stops with it. Invalid configuration fails the application's start with a
    /// message naming the configuration key.
    /// </summary>
    /// <param name="builder">The audio calls.</param>
    /// <param name="section">The configuration section, such as <c>configuration.GetSection("Sip")</c>.</param>
    /// <param name="configure">
    /// Receives the options built from the section and returns the options to use, for what configuration does not hold
    /// (hooks such as <see cref="SipEndpointOptions.IncomingCall"/>, a <see cref="TimeProvider"/>, certificates): typically
    /// <c>options =&gt; options with { ... }</c>; or null.
    /// </param>
    /// <returns>The builder.</returns>
    /// <remarks>
    /// Call it once per endpoint; each endpoint needs a distinct <see cref="SipEndpointOptions.Name"/>. Resolve the endpoints with
    /// <c>GetServices&lt;SipEndpoint&gt;()</c>, or one by name with <c>GetRequiredKeyedService&lt;SipEndpoint&gt;(name)</c>.
    /// The logger and meter factories come from the application's services unless the options set them.
    /// </remarks>
    public static IAudioCallsBuilder AddSip(this IAudioCallsBuilder builder, IConfigurationSection section, Func<SipEndpointOptions, SipEndpointOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(section);
        IServiceCollection services = builder.Services;
        int index = services.Count(descriptor => descriptor.ServiceType == typeof(SipEndpointRegistration));
        string optionsName = "HPD.RealtimeMedia.Sip." + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
        string path = section.Path;
        services.AddOptions<SipSettings>(optionsName).Bind(section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<SipSettings>>(new SipSettingsValidator(optionsName, path));
        return Register(builder, new SipEndpointRegistration(path, provider =>
        {
            SipSettings settings = provider.GetRequiredService<IOptionsMonitor<SipSettings>>().Get(optionsName);
            SipConfiguration configuration = SipSettingsMapper.Map(settings, path);
            SipEndpointOptions options = configure is null
                ? configuration.Options
                : configure(configuration.Options) ?? throw new InvalidOperationException("The AddSip configure callback returned null.");
            return (options, configuration.Pings);
        }));
    }

    /// <summary>
    /// Adds a SIP endpoint with the options <paramref name="options"/> creates. The endpoint starts with the application, runs
    /// its calls through the application's handler, and stops with it; invalid options fail the application's start.
    /// </summary>
    /// <param name="builder">The audio calls.</param>
    /// <param name="options">Creates the endpoint's options; runs once, before the application starts its routes.</param>
    /// <returns>The builder.</returns>
    /// <remarks>See <see cref="AddSip(IAudioCallsBuilder, IConfigurationSection, Func{SipEndpointOptions, SipEndpointOptions})"/>.</remarks>
    public static IAudioCallsBuilder AddSip(this IAudioCallsBuilder builder, Func<IServiceProvider, SipEndpointOptions> options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        return Register(builder, new SipEndpointRegistration(null, provider =>
            (options(provider) ?? throw new InvalidOperationException("The AddSip options factory returned null."), [])));
    }

    private static IAudioCallsBuilder Register(IAudioCallsBuilder builder, SipEndpointRegistration registration)
    {
        IServiceCollection services = builder.Services;
        services.AddSingleton(registration);
        services.AddSingleton(provider => registration.Get(provider).Endpoint);
        services.TryAddKeyedSingleton<SipEndpoint>(KeyedService.AnyKey, static (provider, key) =>
        {
            foreach (SipEndpointRegistration candidate in provider.GetServices<SipEndpointRegistration>())
            {
                SipEndpoint endpoint = candidate.Get(provider).Endpoint;
                if (key is string name && string.Equals(endpoint.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    return endpoint;
                }
            }

            return null!;
        });
        return builder.AddFrontEnd(provider => registration.Get(provider));
    }
}
