using HPD.Agent.Channels;
using HPD.Audio.Calls;
using HPD.Audio.Sip;
using HPD.Audio.WebRTC;

namespace HPD.Agent.Voice;

/// <summary>Calls to a runtime's agents: answering them, their routes, and placing them.</summary>
public static class VoiceRuntimeExtensions
{
    extension(AgentRuntime runtime)
    {
        /// <summary>
        /// The WebRTC route added with <see cref="AddWebRtcCalls"/>: give it the browser's offers, candidates and
        /// hang-ups from your signalling endpoint.
        /// </summary>
        /// <exception cref="InvalidOperationException">No WebRTC route was added.</exception>
        public WebRtcAudioCallEndpoint WebRtcCalls =>
            WebRtcOf(runtime) ?? throw new InvalidOperationException(
                "The runtime has no WebRTC route: add one with AgentRuntimeBuilder.AddWebRtcCalls(options).");
    }

    /// <summary>
    /// Answers calls with the runtime's agents. Each caller gets one channel keyed <c>("call", caller)</c>, so one
    /// conversation across their calls, answered by the runtime's default agent on thread <c>main</c> unless
    /// <paramref name="configure"/> says otherwise. Add routes with <see cref="AddWebRtcCalls"/> or
    /// <see cref="AddSipCalls"/>, or host the calls in ASP.NET with <c>AddVoiceCalls</c>.
    /// </summary>
    /// <remarks>
    /// The first voice extension on a builder (this, <see cref="AddWebRtcCalls"/> or <see cref="AddSipCalls"/>) also adds
    /// the voice middleware as shared middleware, which reaches every agent the runtime builds
    /// and acts per agent by its <see cref="AgentConfig.Voice"/>: <see cref="GreetingMiddleware"/> (says
    /// <see cref="VoiceConfig.Greeting"/> when a call starts) and <see cref="ReadAloudMiddleware"/> (reads replies aloud
    /// outside calls, <see cref="VoiceConfig.ReadAloud"/>). Remove or replace either with the builder's
    /// <c>RemoveMiddleware&lt;T&gt;</c> or <c>ReplaceMiddleware&lt;T&gt;</c> after <c>AddVoice</c>. Spoken approvals
    /// (<see cref="VoiceConfig.Approvals"/>) are part of each call, not middleware.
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
    public static AgentRuntimeBuilder AddWebRtcCalls(this AgentRuntimeBuilder builder, WebRtcAudioCallOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Feature(builder).AddRoute(host => new WebRtcAudioCallEndpoint(host, options));
        return builder;
    }

    /// <summary>
    /// Answers and places phone calls over SIP, on a call host the runtime owns. The endpoint starts with the runtime and
    /// is the runtime's dialer for <see cref="DialAsync(AgentRuntime, string, ChannelBinding?, CancellationToken)"/>.
    /// </summary>
    public static AgentRuntimeBuilder AddSipCalls(this AgentRuntimeBuilder builder, SipEndpointOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        Feature(builder).AddRoute(host => new SipEndpoint(host, options));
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
        AudioCall call,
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
    public static Task<AudioCall> DialAsync(
        this AgentRuntime runtime,
        string to,
        ChannelBinding? binding = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(to);
        return runtime.DialAsync(new AudioCallDialRequest { To = to }, binding, cancellationToken);
    }

    /// <summary>Places the call <paramref name="request"/> describes; see <see cref="DialAsync(AgentRuntime, string, ChannelBinding?, CancellationToken)"/>.</summary>
    public static async Task<AudioCall> DialAsync(
        this AgentRuntime runtime,
        AudioCallDialRequest request,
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
        }
        return feature;
    }

    private static WebRtcAudioCallEndpoint? WebRtcOf(AgentRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        try
        {
            return runtime.GetFeature<VoiceFeature>().WebRtc;
        }
        catch (InvalidOperationException)
        {
            return null; // built without voice
        }
    }
}
