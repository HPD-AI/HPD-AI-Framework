using HPD.Agent.Channels;
using HPD.Audio.Calls;

namespace HPD.Agent.Voice;

/// <summary>
/// How a runtime answers calls, set with <see cref="VoiceRuntimeExtensions.AddVoice"/>. Each caller gets one channel,
/// keyed <c>("call", caller)</c>, and so one conversation across their calls.
/// </summary>
/// <remarks>
/// Who answers and in which session are the channel's options (<see cref="ChannelOptions"/>): <see cref="Binding"/>,
/// <see cref="Route"/> and <see cref="Session"/> become the channel's. A call's agent is fixed for the whole call: the
/// binding, or what <see cref="Route"/> picks when the call opens, answers every turn of that call. How the agent sounds
/// and behaves on a call is the agent's <see cref="AgentConfig.Voice"/>.
/// </remarks>
public sealed class VoiceOptions
{
    /// <summary>Who answers callers; null for the runtime's default agent on thread <c>main</c>.</summary>
    public ChannelBinding? Binding { get; set; }

    /// <summary>
    /// Chooses who answers a call, by lookup; takes the place of <see cref="Binding"/>. It runs once per call, when the call
    /// opens, with no input (<see cref="ChannelRouteContext.Input"/> is null): the agent it picks greets, hears and speaks,
    /// and answers every turn of that call. The next call of the same caller runs it again.
    /// </summary>
    public Func<ChannelRouteContext, ValueTask<ChannelBinding>>? Route { get; set; }

    /// <summary>Picks the session of a caller's first call; null starts a new one.</summary>
    public Func<ChannelKey, ValueTask<string?>>? Session { get; set; }

    /// <summary>What the caller's speech does while the agent is still answering: by default it interrupts.</summary>
    public AgentBusyBehavior WhenBusy { get; set; } = AgentBusyBehavior.Interrupt;

    /// <summary>
    /// Keeps each caller's channel key, so their next call continues the conversation. False starts a new session for
    /// every call.
    /// </summary>
    public bool Persist { get; set; } = true;

    /// <summary>
    /// How long the caller's first turn waits for <see cref="IVoiceCallMiddleware.OnCallStartedAsync"/> to return. After
    /// it, the turn is sent anyway.
    /// </summary>
    public TimeSpan CallStartedTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The options of the call host the runtime owns for routes added with
    /// <see cref="VoiceRuntimeExtensions.AddWebRtcCalls"/> or <see cref="VoiceRuntimeExtensions.AddSipCalls"/>; null for
    /// the defaults. Not used when an ASP.NET application hosts the calls.
    /// </summary>
    public AudioCallHostOptions? Host { get; set; }

    /// <summary>
    /// Places <see cref="VoiceRuntimeExtensions.DialAsync(AgentRuntime, string, ChannelBinding?, CancellationToken)"/>
    /// calls. Null uses the first route added that dials (SIP, Twilio, LiveKit with a SIP trunk), else the dialer in the runtime's services.
    /// </summary>
    public IAudioCallDialer? Dialer { get; set; }

    /// <summary>The options of one call's channel; a route is pinned to its first choice (<see cref="PinOnce"/>).</summary>
    internal ChannelOptions ToChannelOptions(ChannelBinding? binding) => new()
    {
        Binding = binding ?? Binding,
        Route = binding is null && Route is { } route ? PinOnce(route) : null,
        Session = Session,
        WhenBusy = WhenBusy,
        Persist = Persist
    };

    /// <summary>
    /// A route that runs <paramref name="route"/> once, with no input, and returns that binding to every later ask: the
    /// channel asks on each send, and a call keeps the agent it opened with. The speech pipeline (speech to text, voice,
    /// detectors, transport) and the client set are that agent's, acquired once per call, so a turn sent to another agent
    /// would be heard and spoken with the wrong agent's settings.
    /// </summary>
    internal static Func<ChannelRouteContext, ValueTask<ChannelBinding>> PinOnce(
        Func<ChannelRouteContext, ValueTask<ChannelBinding>> route)
    {
        var gate = new object();
        Task<ChannelBinding>? chosen = null;
        return context =>
        {
            lock (gate)
                chosen ??= route(context with { Input = null }).AsTask();
            return new ValueTask<ChannelBinding>(chosen);
        };
    }
}
