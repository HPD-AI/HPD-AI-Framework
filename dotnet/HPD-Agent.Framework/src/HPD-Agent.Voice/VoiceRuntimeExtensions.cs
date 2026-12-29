using HPD.Agent.Channels;
using HPD.Calls;
using HPD.Calls.Carriers;
using HPD.Calls.Carriers.Twilio;
using HPD.Calls.LiveKit;
using HPD.Calls.Sip;
using HPD.Calls.WebRTC;

namespace HPD.Agent.Voice;

/// <summary>Calls to a runtime's agents: answering them, their routes, and placing them.</summary>
public static partial class VoiceRuntimeExtensions
{
    extension(AgentRuntime runtime)
    {
        /// <summary>
        /// The WebRTC route added with <see cref="AddWebRtcCalls"/>: give it the browser's offers, candidates and
        /// hang-ups from your signalling endpoint.
        /// </summary>
        /// <exception cref="InvalidOperationException">No WebRTC route was added.</exception>
        public WebRtcCallEndpoint WebRtcCalls =>
            FeatureOf(runtime)?.Route<WebRtcCallsRoute>()?.Endpoint ?? throw new InvalidOperationException(
                "The runtime has no WebRTC route: add one with AgentRuntimeBuilder.AddWebRtcCalls(options).");

        /// <summary>
        /// The carrier route added with <see cref="AddTwilioCalls"/>: give it the carrier's webhooks
        /// (<c>HandleWebhookAsync</c>) and media sockets (<c>AuthorizeMediaSocket</c>, then <c>RunMediaSocketAsync</c>) from
        /// your HTTP endpoints.
        /// </summary>
        /// <exception cref="InvalidOperationException">No carrier route was added.</exception>
        public CarrierCallEndpoint CarrierCalls =>
            FeatureOf(runtime)?.Route<CarrierCallsRoute>()?.Endpoint ?? throw new InvalidOperationException(
                "The runtime has no carrier route: add one with AgentRuntimeBuilder.AddTwilioCalls(options).");

        /// <summary>
        /// The LiveKit route added with <see cref="AddLiveKitCalls"/>: its rooms, for joining a room on demand
        /// (<c>JoinAsync</c>). Every remote participant of a joined room that becomes a call is answered by the runtime.
        /// </summary>
        /// <exception cref="InvalidOperationException">No LiveKit route was added.</exception>
        public LiveKitRooms LiveKitCalls =>
            FeatureOf(runtime)?.Route<LiveKitCallsRoute>()?.Rooms ?? throw new InvalidOperationException(
                "The runtime has no LiveKit route: add one with AgentRuntimeBuilder.AddLiveKitCalls(options).");
    }

    /// <summary>
    /// Answers calls with the runtime's agents. Each caller gets one channel keyed <c>("call", caller)</c>, so one
    /// conversation across their calls, answered by the runtime's default agent on thread <c>main</c> unless
    /// <paramref name="configure"/> says otherwise. Add routes with <see cref="AddWebRtcCalls"/>,
    /// <see cref="AddSipCalls"/>, <see cref="AddTwilioCalls"/> or <see cref="AddLiveKitCalls"/>, or host the calls in ASP.NET with <c>AddVoiceCalls</c>.
    /// </summary>
    /// <remarks>
    /// The first voice extension on a builder (this, <see cref="AddWebRtcCalls"/> or <see cref="AddSipCalls"/>) also adds
    /// the voice middleware as shared middleware, which reaches every agent the runtime builds
    /// and acts per agent by its <see cref="AgentConfig.Voice"/>: <see cref="GreetingMiddleware"/> (says
    /// <see cref="VoiceSettings.Greeting"/> when a call starts) and <see cref="ReadAloudMiddleware"/> (reads replies aloud
    /// outside calls, <see cref="VoiceSettings.ReadAloud"/>). Remove or replace either with the builder's
    /// <c>RemoveMiddleware&lt;T&gt;</c> or <c>ReplaceMiddleware&lt;T&gt;</c> after <c>AddVoice</c>. Spoken approvals
    /// (<see cref="VoiceSettings.Approvals"/>) are part of each call, not middleware.
    /// </remarks>
    public static AgentRuntimeBuilder AddVoice(this AgentRuntimeBuilder builder, Action<VoiceOptions>? configure = null)
    {
        Feature(builder).Configure(configure);
        return builder;
    }

    /// <summary>
    /// Answers browser calls over WebRTC, on a call host the runtime owns. Reach the route with
    /// <c>runtime.WebRtcCalls</c> to pass it the browser's signalling.
    /// </summary>
    public static AgentRuntimeBuilder AddWebRtcCalls(this AgentRuntimeBuilder builder, WebRtcCallOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Feature(builder).AddRoute(host => new WebRtcCallsRoute(host, options));
        return builder;
    }

    /// <summary>
    /// Answers and places phone calls over SIP, on a call host the runtime owns. The endpoint starts with the runtime and
    /// is the runtime's dialer for <see cref="DialAsync(AgentRuntime, string, ChannelBinding?, CancellationToken)"/>.
    /// </summary>
    public static AgentRuntimeBuilder AddSipCalls(this AgentRuntimeBuilder builder, SipEndpointOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Feature(builder).AddRoute(host => new SipCallsRoute(host, options));
        return builder;
    }

    /// <summary>
    /// Answers and places phone calls through Twilio Media Streams, on a call host the runtime owns. Twilio reaches your
    /// server: pass its webhooks and media sockets to <c>runtime.CarrierCalls</c> from your HTTP endpoints (in ASP.NET,
    /// use <c>AddVoiceCalls().AddTwilio(...)</c> and <c>MapVoiceCalls</c> instead). Twilio echoes a mark once the audio
    /// before it has played, so a call's heard text is what the caller heard, not what was sent. The route is the
    /// runtime's dialer for <see cref="DialAsync(AgentRuntime, string, ChannelBinding?, CancellationToken)"/> when it
    /// is the first route added that dials; dialing needs <see cref="CarrierCallsBuilder.PublicBaseUrl"/>.
    /// </summary>
    /// <param name="builder">The runtime builder.</param>
    /// <param name="options">The Twilio account and its settings.</param>
    /// <param name="configure">
    /// Sets the endpoint's settings, such as <see cref="CarrierCallsBuilder.PublicBaseUrl"/>, <see cref="CarrierCallsBuilder.Path"/>
    /// and <see cref="CarrierCallsBuilder.Answer"/>; the route adds the Twilio carrier itself.
    /// </param>
    /// <exception cref="InvalidOperationException">A carrier route was already added.</exception>
    public static AgentRuntimeBuilder AddTwilioCalls(
        this AgentRuntimeBuilder builder,
        TwilioCarrierOptions options,
        Action<CarrierCallsBuilder>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        Feature(builder).AddRoute(host => CarrierCallsRoute.Twilio(host, options, configure), once: true);
        return builder;
    }

    /// <summary>
    /// Answers calls from LiveKit rooms, with RealtimeMedia's managed LiveKit client, on a call host the runtime owns.
    /// The rooms in <see cref="LiveKitOptions.Rooms"/> are joined when the runtime starts; join others with
    /// <c>runtime.LiveKitCalls.JoinAsync</c>. Each remote participant that becomes a call is answered like any other call,
    /// keyed by the participant's identity. With <see cref="LiveKitOptions.Sip"/> set, the route also places calls through
    /// LiveKit SIP when it is the first route added that dials.
    /// </summary>
    /// <param name="builder">The runtime builder.</param>
    /// <param name="options">The LiveKit server, credentials, rooms and media; the codecs must include Opus.</param>
    public static AgentRuntimeBuilder AddLiveKitCalls(this AgentRuntimeBuilder builder, LiveKitOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Feature(builder).AddRoute(host => new LiveKitCallsRoute(host, options));
        return builder;
    }

    /// <summary>
    /// Runs <paramref name="call"/> on the runtime until it ends: the handler for a call host you own. Routes added with
    /// <see cref="AddWebRtcCalls"/> and <see cref="AddSipCalls"/>, and <c>AddVoiceCalls</c> in ASP.NET, call it for you.
    /// </summary>
    /// <param name="runtime">The runtime whose agents answer.</param>
    /// <param name="call">A connected call.</param>
    /// <param name="cancellationToken">The call host's token, cancelled when the call ends.</param>
    public static async Task AnswerCallAsync(
        this AgentRuntime runtime,
        Call call,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(call);
        var feature = await runtime.GetOrAddFeatureAsync(() => new VoiceFeature(), cancellationToken).ConfigureAwait(false);
        await feature.AnswerAsync(call, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Calls <paramref name="to"/>, a phone number or an address the route understands. The call is answered on this side
    /// like an incoming one, on the channel <c>("call", to)</c>.
    /// </summary>
    /// <param name="runtime">The runtime whose agents talk.</param>
    /// <param name="to">Who to call.</param>
    /// <param name="binding">Who talks on this call; null for the voice options' binding.</param>
    /// <param name="cancellationToken">Cancels placing the call.</param>
    /// <returns>The call, admitted and still connecting.</returns>
    public static Task<Call> DialAsync(
        this AgentRuntime runtime,
        string to,
        ChannelBinding? binding = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(to);
        return runtime.DialAsync(new CallDialRequest { To = to }, binding, cancellationToken);
    }

    /// <summary>Places the call <paramref name="request"/> describes; see <see cref="DialAsync(AgentRuntime, string, ChannelBinding?, CancellationToken)"/>.</summary>
    public static async Task<Call> DialAsync(
        this AgentRuntime runtime,
        CallDialRequest request,
        ChannelBinding? binding = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        ArgumentNullException.ThrowIfNull(request);
        var feature = await runtime.GetOrAddFeatureAsync(() => new VoiceFeature(), cancellationToken).ConfigureAwait(false);
        return await feature.DialAsync(request, binding, cancellationToken).ConfigureAwait(false);
    }

    // The runtime's voice feature; the first use also adds the voice middleware.
    private static VoiceFeature Feature(AgentRuntimeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var feature = builder.GetOrAddFeature(() => new VoiceFeature());
        if (feature.TryClaimMiddleware())
        {
            builder.WithMiddleware(new GreetingMiddleware());
            builder.WithMiddleware(new ReadAloudMiddleware());
            // First, so it knows a turn by the message the call sent, before another hook replaces that.
            builder.InsertMiddlewareBefore<HPD.Agent.Middleware.IAgentMiddleware>(feature.TurnGate);
        }
        return feature;
    }

    private static VoiceFeature? FeatureOf(AgentRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        try
        {
            return runtime.GetFeature<VoiceFeature>();
        }
        catch (InvalidOperationException)
        {
            return null; // built without voice
        }
    }
}
