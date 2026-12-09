using HPD.Audio.Calls;
using HPD.Audio.Carriers;
using HPD.Audio.Carriers.Twilio;
using HPD.Audio.LiveKit;
using HPD.Audio.Sip;
using HPD.Audio.WebRTC;
using HPD.Media.LiveKit;

namespace HPD.Agent.Voice;

/// <summary>
/// A route on the call host voice owns: built with the host when the runtime is built, started when it starts, disposed
/// with it. Its extension (<c>AddWebRtcCalls</c>, <c>AddSipCalls</c>, ...) adds it and reaches its own handle through
/// <see cref="VoiceFeature.Route{TRoute}"/>.
/// </summary>
internal interface IVoiceCallRoute : IAsyncDisposable
{
    /// <summary>The route's dialers; empty when it does not place calls.</summary>
    IReadOnlyList<IAudioCallDialer> Dialers { get; }

    /// <summary>Starts the route when the runtime starts.</summary>
    Task StartAsync(CancellationToken cancellationToken);
}

/// <summary>Browser calls on the runtime's call host (<c>AddWebRtcCalls</c>); the application passes it the browser's signalling.</summary>
internal sealed class WebRtcCallsRoute(AudioCallHost host, WebRtcAudioCallOptions options) : IVoiceCallRoute
{
    public WebRtcAudioCallEndpoint Endpoint { get; } = new(host, options);

    public IReadOnlyList<IAudioCallDialer> Dialers => [];

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask DisposeAsync() => Endpoint.DisposeAsync();
}

/// <summary>Phone calls over SIP on the runtime's call host (<c>AddSipCalls</c>); the endpoint listens from the runtime's start and dials.</summary>
internal sealed class SipCallsRoute(AudioCallHost host, SipEndpointOptions options) : IVoiceCallRoute
{
    public SipEndpoint Endpoint { get; } = new(host, options);

    public IReadOnlyList<IAudioCallDialer> Dialers => [Endpoint];

    public Task StartAsync(CancellationToken cancellationToken) => Endpoint.StartAsync(cancellationToken).AsTask();

    public ValueTask DisposeAsync() => Endpoint.DisposeAsync();
}

/// <summary>
/// Phone carriers on the runtime's call host (<c>AddTwilioCalls</c>): the endpoint that takes the carriers' webhooks and
/// media sockets, and the carriers it serves, disposed with it.
/// </summary>
internal sealed class CarrierCallsRoute : IVoiceCallRoute
{
    private readonly IReadOnlyList<Carrier> _carriers;

    public CarrierCallsRoute(AudioCallHost host, CarrierCallsBuilder builder)
    {
        _carriers = [.. builder.Carriers];
        try
        {
            Endpoint = new CarrierCallEndpoint(host, builder.Build());
        }
        catch
        {
            DisposeCarriers();
            throw;
        }
    }

    public CarrierCallEndpoint Endpoint { get; }

    // A carrier assigns each placed call's id itself (Twilio's CallSid).
    public IReadOnlyList<IAudioCallDialer> Dialers =>
        [.. _carriers.OfType<IAudioCallDialer>().Select(dialer => new CallIdAssigningDialer(dialer))];

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        await Endpoint.DisposeAsync().ConfigureAwait(false);
        DisposeCarriers();
    }

    private void DisposeCarriers()
    {
        foreach (var carrier in _carriers)
            (carrier as IDisposable)?.Dispose();
    }

    /// <summary>The Twilio route: a carrier endpoint serving one <see cref="TwilioCarrier"/>.</summary>
    public static CarrierCallsRoute Twilio(AudioCallHost host, TwilioCarrierOptions options, Action<CarrierCallsBuilder>? configure)
    {
        var builder = new CarrierCallsBuilder();
        configure?.Invoke(builder);
        if (builder.Carriers.Count > 0)
            throw new InvalidOperationException(
                "AddTwilioCalls adds the Twilio carrier itself: configure the endpoint's settings, not its carriers.");
        builder.AddTwilio(options);
        return new CarrierCallsRoute(host, builder);
    }
}

/// <summary>
/// LiveKit rooms on the runtime's call host (<c>AddLiveKitCalls</c>): each remote participant that becomes a call is
/// answered like any other call. The configured rooms are joined when the runtime starts; the route dials through LiveKit
/// SIP when its options name a trunk.
/// </summary>
internal sealed class LiveKitCallsRoute : IVoiceCallRoute
{
    private readonly LiveKitServerClient? _server;

    public LiveKitCallsRoute(AudioCallHost host, LiveKitOptions options)
    {
        options.Validate();
        if (!string.IsNullOrWhiteSpace(options.ApiKey) && !string.IsNullOrWhiteSpace(options.ApiSecret))
        {
            _server = new LiveKitServerClient(new LiveKitServerOptions
            {
                Url = options.Url,
                ApiKey = options.ApiKey,
                ApiSecret = options.ApiSecret,
                TimeProvider = options.TimeProvider,
                LoggerFactory = options.LoggerFactory,
                MeterFactory = options.MeterFactory
            });
        }

        try
        {
            Rooms = new LiveKitRooms(host, options, _server);
            Dialer = options.Sip is null ? null : new LiveKitDialer(Rooms);
        }
        catch
        {
            _server?.Dispose();
            throw;
        }
    }

    public LiveKitRooms Rooms { get; }

    public LiveKitDialer? Dialer { get; }

    public IReadOnlyList<IAudioCallDialer> Dialers => Dialer is null ? [] : [Dialer];

    public Task StartAsync(CancellationToken cancellationToken) => Rooms.StartAsync(cancellationToken);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Rooms.DisposeAsync().ConfigureAwait(false);
        }
        finally
        {
            _server?.Dispose();
        }
    }
}

/// <summary>
/// A dialer that assigns each call's id itself and refuses one in the request, such as a carrier (Twilio's CallSid). Voice
/// learns the id only when the dial returns, so a call it places this way is answered once the dial has returned.
/// </summary>
internal sealed class CallIdAssigningDialer(IAudioCallDialer inner) : IAudioCallDialer
{
    public IReadOnlyList<string> Routes => inner.Routes;

    public ValueTask<AudioCall> DialAsync(AudioCallDialRequest request, CancellationToken cancellationToken = default) =>
        inner.DialAsync(request, cancellationToken);
}
