#nullable enable

using System.Diagnostics.Metrics;
using HPD.Audio.Calls;
using HPD.Audio.Carriers;
using HPD.Audio.Carriers.Twilio;
using HPD.RealtimeMedia.AspNetCore;
using HPD.RealtimeMedia.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Adds phone calls through carriers (Twilio and others) to an application's audio calls.</summary>
/// <remarks>
/// <para>
/// Every carrier is served by one <see cref="CarrierCallEndpoint"/>, which <c>MapAudioCalls</c> maps under its carrier pattern
/// (default <c>/phone</c>): a carrier's webhook is <c>POST /phone/{carrier}</c>. The endpoint starts with the application and
/// stops with it: its calls end with <see cref="AudioCallEnd.HostStopped"/>, and then every carrier that is disposable is
/// disposed. Media sockets need <c>app.UseWebSockets()</c>.
/// </para>
/// <para>
/// Carriers sign the public URL they call. Set the public base URL behind a TLS-terminating proxy or tunnel, or restore the
/// forwarded scheme and host with <c>UseForwardedHeaders</c>: when <see cref="ForwardedHeadersOptions"/> in the application's
/// services forward both the host and the scheme, request URLs count as public
/// (<see cref="CarrierCallsBuilder.RequestUrlIsPublic"/>) and the <c>CarrierNoPublicBaseUrl</c> warning is not logged. Set
/// <see cref="CarrierCallsBuilder.RequestUrlIsPublic"/> in <c>AddCarriers</c> when forwarded headers are configured another
/// way.
/// </para>
/// </remarks>
public static class CarrierAudioCallsBuilderExtensions
{
    /// <summary>
    /// Adds Twilio calls configured from <paramref name="section"/> (<see cref="TwilioSettings"/>): the account, the public base
    /// URL, the stream token key, and the call options. Calls to the account's numbers arrive at <c>POST /phone/twilio</c>,
    /// and <see cref="IAudioCallDialer"/> places calls on the <c>twilio</c> route. Invalid configuration fails the application's
    /// start with a message naming the configuration key.
    /// </summary>
    /// <param name="builder">The audio calls.</param>
    /// <param name="section">The configuration section, such as <c>configuration.GetSection("Twilio")</c>.</param>
    /// <param name="configure">
    /// Receives the carrier options built from the section and returns the options to use, for what configuration does not
    /// hold (<see cref="TwilioCarrierOptions.CallStatusChanged"/>, <see cref="TwilioCarrierOptions.HttpHandler"/>); or null.
    /// A <see cref="TwilioCarrierOptions.LoggerFactory"/> left null is filled from the application's services.
    /// </param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">Twilio was already added.</exception>
    public static IAudioCallsBuilder AddTwilio(this IAudioCallsBuilder builder, IConfigurationSection section, Func<TwilioCarrierOptions, TwilioCarrierOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(section);
        const string OptionsName = "HPD.RealtimeMedia.Twilio";
        string path = section.Path;
        CarrierRegistration carriers = Carriers(builder);
        IServiceCollection services = builder.Services;
        services.AddOptions<TwilioSettings>(OptionsName).Bind(section).ValidateOnStart();
        services.AddSingleton<IValidateOptions<TwilioSettings>>(new TwilioSettingsValidator(OptionsName, path));
        carriers.SetTwilio(path, provider =>
        {
            TwilioConfiguration configuration = TwilioSettingsMapper.Map(provider.GetRequiredService<IOptionsMonitor<TwilioSettings>>().Get(OptionsName), path);
            TwilioCarrierOptions options = configure is null
                ? configuration.Carrier
                : configure(configuration.Carrier) ?? throw new InvalidOperationException("The AddTwilio configure callback returned null.");
            return (options, configuration.Endpoint);
        });
        services.AddSingleton(provider => carriers.Get(provider).Twilio!);
        return builder;
    }

    /// <summary>
    /// Adds Twilio calls with the options <paramref name="options"/> creates; set the carrier endpoint's settings (the public
    /// base URL, the token key) with <see cref="AddCarriers"/>. See
    /// <see cref="AddTwilio(IAudioCallsBuilder, IConfigurationSection, Func{TwilioCarrierOptions, TwilioCarrierOptions})"/>.
    /// </summary>
    /// <param name="builder">The audio calls.</param>
    /// <param name="options">Creates the carrier options; runs once, before the application starts its routes.</param>
    /// <returns>The builder.</returns>
    /// <exception cref="InvalidOperationException">Twilio was already added.</exception>
    public static IAudioCallsBuilder AddTwilio(this IAudioCallsBuilder builder, Func<IServiceProvider, TwilioCarrierOptions> options)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(options);
        CarrierRegistration carriers = Carriers(builder);
        carriers.SetTwilio(null, provider =>
            (options(provider) ?? throw new InvalidOperationException("The AddTwilio options factory returned null."), static _ => { }));
        builder.Services.AddSingleton(provider => carriers.Get(provider).Twilio!);
        return builder;
    }

    /// <summary>
    /// Adds carriers and carrier endpoint settings: <paramref name="configure"/> adds carriers other than Twilio
    /// (<see cref="CarrierCallsBuilder.Add"/>) and sets the endpoint's public base URL, token key, call options, answer hook, and
    /// rejection callback. It runs once, before the application starts its routes, after the settings from
    /// <see cref="AddTwilio(IAudioCallsBuilder, IConfigurationSection, Func{TwilioCarrierOptions, TwilioCarrierOptions})"/>, so
    /// it overrides them; calls run in the order added.
    /// </summary>
    /// <param name="builder">The audio calls.</param>
    /// <param name="configure">Configures the carrier endpoint.</param>
    /// <returns>The builder.</returns>
    /// <remarks>
    /// <see cref="CarrierCallsBuilder.Path"/> is the path carriers request, with any path base; left at its default it becomes
    /// the carrier pattern of <c>MapAudioCalls</c>. The logger and meter factories and the clock come from the application's
    /// services unless set here.
    /// </remarks>
    public static IAudioCallsBuilder AddCarriers(this IAudioCallsBuilder builder, Action<CarrierCallsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);
        Carriers(builder).Configure.Add(configure);
        return builder;
    }

    private static CarrierRegistration Carriers(IAudioCallsBuilder builder)
    {
        foreach (ServiceDescriptor descriptor in builder.Services)
        {
            if (descriptor.ServiceType == typeof(CarrierRegistration) && descriptor.ImplementationInstance is CarrierRegistration existing)
            {
                return existing;
            }
        }

        var registration = new CarrierRegistration();
        builder.Services.AddSingleton(registration);
        builder.Services.AddSingleton(provider => registration.Get(provider).Endpoint);
        builder.AddFrontEnd(provider => registration.Get(provider));
        return registration;
    }
}
