#nullable enable

using System.Diagnostics.Metrics;
using HPD.Calls;
using HPD.Calls.Carriers;
using HPD.Calls.Carriers.Twilio;
using HPD.RealtimeMedia.AspNetCore;
using HPD.RealtimeMedia.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>The application's carriers: the Twilio registration and the <c>AddCarriers</c> callbacks, built into one front end.</summary>
internal sealed class CarrierRegistration
{
    private readonly object gate = new();
    private CarrierFrontEnd? frontEnd;

    public List<Action<CarrierCallsBuilder>> Configure { get; } = [];

    public string? TwilioPath { get; private set; }

    public Func<IServiceProvider, (TwilioCarrierOptions Options, Action<CarrierCallsBuilder> Endpoint)>? Twilio { get; private set; }

    public void SetTwilio(string? path, Func<IServiceProvider, (TwilioCarrierOptions, Action<CarrierCallsBuilder>)> twilio)
    {
        if (Twilio is not null)
        {
            throw new InvalidOperationException("Twilio was already added; call AddTwilio once.");
        }

        TwilioPath = path;
        Twilio = twilio;
    }

    public CarrierFrontEnd Get(IServiceProvider provider)
    {
        lock (gate)
        {
            return frontEnd ??= new CarrierFrontEnd(this, provider);
        }
    }
}

/// <summary>Runs the <see cref="CarrierCallEndpoint"/> as a front end, built when its routes are mapped.</summary>
internal sealed class CarrierFrontEnd(CarrierRegistration registration, IServiceProvider provider) : ICallFrontEnd
{
    private const string DefaultPattern = "/phone";
    private readonly object gate = new();
    private CarrierCallEndpoint? endpoint;
    private string? builtFor;
    private bool mapped;
    private int missingWebSocketsReported;

    public string Name => "carriers";

    /// <summary>Gets the endpoint, building it for the default pattern when it is not mapped yet.</summary>
    public CarrierCallEndpoint Endpoint => Build(null);

    /// <summary>Gets the Twilio carrier, or null when Twilio is not added.</summary>
    public TwilioCarrier? Twilio => Endpoint.Carriers.OfType<TwilioCarrier>().FirstOrDefault();

    /// <inheritdoc />
    public CallMediaKinds Media => CallMediaKinds.Audio;

    public IReadOnlyList<ICallDialer> Dialers => [.. Endpoint.Carriers.OfType<ICallDialer>()];

    /// <summary>Returns true the first time a media socket arrives without the WebSocket middleware, so it is logged once.</summary>
    public bool ReportMissingWebSockets() => Interlocked.Exchange(ref missingWebSocketsReported, 1) == 0;

    /// <summary>Builds the endpoint for the routes mapped at <paramref name="pattern"/>.</summary>
    /// <exception cref="InvalidOperationException">The routes are already mapped, or the endpoint was built for another pattern.</exception>
    public CarrierCallEndpoint Map(string pattern)
    {
        lock (gate)
        {
            if (mapped)
            {
                throw new InvalidOperationException("The carrier routes are already mapped; call MapCalls once.");
            }

            CarrierCallEndpoint built = Build(pattern);
            mapped = true;
            return built;
        }
    }

    public ValueTask StartAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!mapped)
            {
                throw new InvalidOperationException("Carriers were added (AddTwilio or AddCarriers), but their routes are not mapped: call app.MapCalls() after builder.Build().");
            }
        }

        return ValueTask.CompletedTask;
    }

    public async ValueTask StopAsync(CancellationToken cancellationToken)
    {
        CarrierCallEndpoint? running;
        lock (gate)
        {
            running = endpoint;
        }

        if (running is null)
        {
            return;
        }

        await running.DisposeAsync().ConfigureAwait(false);
        await DisposeCarriersAsync(running.Carriers).ConfigureAwait(false);
    }

    private CarrierCallEndpoint Build(string? pattern)
    {
        lock (gate)
        {
            if (endpoint is not null)
            {
                if (pattern is not null && !string.Equals(pattern, builtFor, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"The carrier endpoint was already built for '{builtFor}' before MapCalls mapped it at '{pattern}'; map the routes before placing calls.");
                }

                return endpoint;
            }

            string routePattern = pattern ?? DefaultPattern;
            var builder = new CarrierCallsBuilder
            {
                LoggerFactory = provider.GetService<ILoggerFactory>(),
                MeterFactory = provider.GetService<IMeterFactory>(),
                TimeProvider = provider.GetService<TimeProvider>() ?? TimeProvider.System,
                RequestUrlIsPublic = ForwardsHostAndScheme(provider)
            };

            var created = new List<Carrier>();
            try
            {
                TwilioCarrierOptions? twilioOptions = null;
                if (registration.Twilio is { } twilio)
                {
                    (twilioOptions, Action<CarrierCallsBuilder> endpointSettings) = twilio(provider);
                    endpointSettings(builder);
                }

                foreach (Action<CarrierCallsBuilder> configure in registration.Configure)
                {
                    configure(builder);
                }

                if (twilioOptions is not null)
                {
                    if (twilioOptions.LoggerFactory is null && builder.LoggerFactory is not null)
                    {
                        twilioOptions = twilioOptions with { LoggerFactory = builder.LoggerFactory };
                    }

                    TwilioCarrier carrier;
                    try
                    {
                        carrier = new TwilioCarrier(twilioOptions);
                    }
                    catch (ArgumentException exception) when (registration.TwilioPath is { } path)
                    {
                        throw new ArgumentException($"{path}: {exception.Message}", exception);
                    }

                    created.Add(carrier);
                    builder.Add(carrier);
                }

                created.AddRange(builder.Carriers.Where(carrier => !created.Contains(carrier)));
                if (builder.Path == DefaultPattern)
                {
                    builder.Path = routePattern;
                }

                endpoint = new CarrierCallEndpoint(provider.GetRequiredService<CallHost>(), builder.Build());
                builtFor = routePattern;
                return endpoint;
            }
            catch
            {
                DisposeCarriersAsync(created).AsTask().GetAwaiter().GetResult();
                throw;
            }
        }
    }

    /// <summary>Whether the application's forwarded headers restore both the host and the scheme, so request URLs are public.</summary>
    private static bool ForwardsHostAndScheme(IServiceProvider provider)
    {
        ForwardedHeaders forwarded = provider.GetService<IOptions<ForwardedHeadersOptions>>()?.Value.ForwardedHeaders ?? ForwardedHeaders.None;
        return forwarded.HasFlag(ForwardedHeaders.XForwardedHost) && forwarded.HasFlag(ForwardedHeaders.XForwardedProto);
    }

    private static async ValueTask DisposeCarriersAsync(IEnumerable<Carrier> carriers)
    {
        foreach (Carrier carrier in carriers)
        {
            if (carrier is IAsyncDisposable asyncDisposable)
            {
                await asyncDisposable.DisposeAsync().ConfigureAwait(false);
            }
            else if (carrier is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}

/// <summary>Validates <see cref="TwilioSettings"/> at start by mapping them, so errors name the configuration key.</summary>
internal sealed class TwilioSettingsValidator(string optionsName, string path) : IValidateOptions<TwilioSettings>
{
    public ValidateOptionsResult Validate(string? name, TwilioSettings options)
    {
        if (!string.Equals(name, optionsName, StringComparison.Ordinal))
        {
            return ValidateOptionsResult.Skip;
        }

        try
        {
            TwilioSettingsMapper.Map(options, path);
            return ValidateOptionsResult.Success;
        }
        catch (ArgumentException exception)
        {
            return ValidateOptionsResult.Fail(exception.Message);
        }
    }
}
