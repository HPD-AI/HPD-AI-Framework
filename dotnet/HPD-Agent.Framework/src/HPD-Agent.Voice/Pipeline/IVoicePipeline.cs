using HPD.Agent.Channels;
using HPD.Calls;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Voice.Pipeline;

/// <summary>
/// Creates the parts of one call's pipeline. A part that is null is left out: without a pump the call is not heard,
/// without outbound speech nothing is spoken. <see cref="DefaultVoicePipeline"/> is the one voice uses; tests and hosts
/// replace it through <c>VoiceFeature.Pipeline</c>.
/// </summary>
/// <remarks>
/// Each part is created once per call, after the answering agent's clients are acquired
/// (<see cref="VoiceCallSetup.Clients"/>), and disposed by the session when the call ends. The session asks for the
/// realtime leg only when the resolved transport is realtime, and for the chat parts (turn evidence, reducer, speech to
/// text, outbound speech) only when it is chat.
/// </remarks>
internal interface IVoicePipeline
{
    ValueTask<IInboundAudioPump?> CreatePumpAsync(VoiceCallSetup call, CancellationToken cancellationToken);

    ValueTask<ITurnEvidenceSource?> CreateTurnEvidenceAsync(VoiceCallSetup call, CancellationToken cancellationToken);

    ValueTask<IEndOfTurnReducer?> CreateReducerAsync(VoiceCallSetup call, CancellationToken cancellationToken);

    ValueTask<ISpeechToTextLeg?> CreateSpeechToTextAsync(VoiceCallSetup call, CancellationToken cancellationToken);

    ValueTask<IOutboundSpeech?> CreateOutboundSpeechAsync(VoiceCallSetup call, CancellationToken cancellationToken);

    /// <summary>Only asked when the answering agent's resolved transport is realtime.</summary>
    ValueTask<IRealtimeCallLeg?> CreateRealtimeAsync(VoiceCallSetup call, CancellationToken cancellationToken);
}

/// <summary>One call as its pipeline parts see it.</summary>
/// <param name="Call">The call.</param>
/// <param name="Channel">The caller's channel.</param>
/// <param name="Caller">The caller.</param>
/// <param name="AgentId">The agent answering with no input (the channel's binding), or null for a package binding.</param>
/// <param name="Agent">That agent's configuration, or null.</param>
/// <param name="Voice">The voice behaviour in effect: the agent's <see cref="AgentConfig.Voice"/> or the defaults.</param>
/// <param name="Transport">The answering agent's resolved transport.</param>
/// <param name="Events">Publishes on the conversation thread.</param>
/// <param name="LoggerFactory">The runtime's logger factory.</param>
/// <param name="Clients">
/// The answering agent's provider clients for this call (decision D15), acquired when the call starts and released when
/// it ends; null for a package binding (no agent). Parts resolve speech to text, text to speech, voice activity and end
/// of turn from it.
/// </param>
internal sealed record VoiceCallSetup(
    Call Call,
    AgentChannel Channel,
    ChannelParticipant Caller,
    string? AgentId,
    AgentConfig? Agent,
    VoiceSettings Voice,
    AgentModelTransportMode Transport,
    IVoiceEventSink Events,
    ILoggerFactory? LoggerFactory,
    AgentClientSet? Clients = null)
{
    /// <summary>
    /// True while the caller's turns are held: an approval waits for the caller's answer, so their speech answers it
    /// instead of becoming a turn (which would interrupt the turn that waits). Parts that send turns check it.
    /// </summary>
    public Func<bool> TurnsHeld { get; init; } = static () => false;

    /// <summary>
    /// Hears the caller's speech while their turns are held (<see cref="TurnsHeld"/>), for a part that has its text only
    /// after the turn ended (the realtime leg): the text answers the request that waits, and an empty text (nothing heard)
    /// is an unclear answer. Before the answer is given, the second argument, when not null, is called. False when no
    /// request waits any more: the speech is an ordinary turn. Null: speech answers nothing.
    /// </summary>
    public Func<string, Func<ValueTask>?, CancellationToken, ValueTask<bool>>? HearAnswer { get; init; }

    /// <summary>
    /// Given the call's announcer by a part that speaks outside the outbound speech (the realtime leg, when the agent has
    /// text to speech), once it exists.
    /// </summary>
    public Action<ICallAnnouncer>? AnnouncerReady { get; init; }

    /// <summary>
    /// Called by a part that reads the channel's output itself (the realtime leg) once it reads, so output written from
    /// then on (the greeting) reaches it. The session starts the call-started hooks after it.
    /// </summary>
    public Action? ReadingOutput { get; init; }

    /// <summary>
    /// Called by a part that sends the caller's turns itself (the realtime leg) for each turn it sends, so the call
    /// counts it (<see cref="CallEndedEvent"/>).
    /// </summary>
    public Action? CallerTurnSent { get; init; }

    /// <summary>
    /// Called by a part that cuts the agent's speech itself (the realtime leg) each time the caller cuts it short, so the
    /// call counts it.
    /// </summary>
    public Action? Interrupted { get; init; }

    /// <summary>
    /// The call's one speech player, shared by whatever speaks on it (outbound speech or the realtime leg): it holds the
    /// agent off the call while bridged and taps the agent's audio for the call recording. Null: a part plays through a
    /// player of its own.
    /// </summary>
    public ISpeechPlayer? Player { get; init; }

    /// <summary>
    /// Given the provider's key and the rest of its close by a part that stops waiting for a provider's session to close. The
    /// call then ends without it, and holds the call's clients (<see cref="Clients"/>) until that task ends; it must not fail.
    /// </summary>
    public Action<string, Task>? StillClosing { get; init; }

    /// <summary>Keeps the audio of each spoken reply (<see cref="VoiceRecordingSettings.ReplyAudio"/>); null when off.</summary>
    public Recording.ReplyAudioRecorder? ReplyAudio { get; init; }
}

/// <summary>A pipeline with no part: a call is connected, hooked and closed but not heard or spoken to.</summary>
internal sealed class EmptyVoicePipeline : IVoicePipeline
{
    public static readonly EmptyVoicePipeline Instance = new();

    public ValueTask<IInboundAudioPump?> CreatePumpAsync(VoiceCallSetup call, CancellationToken cancellationToken) => default;

    public ValueTask<ITurnEvidenceSource?> CreateTurnEvidenceAsync(VoiceCallSetup call, CancellationToken cancellationToken) => default;

    public ValueTask<IEndOfTurnReducer?> CreateReducerAsync(VoiceCallSetup call, CancellationToken cancellationToken) => default;

    public ValueTask<ISpeechToTextLeg?> CreateSpeechToTextAsync(VoiceCallSetup call, CancellationToken cancellationToken) => default;

    public ValueTask<IOutboundSpeech?> CreateOutboundSpeechAsync(VoiceCallSetup call, CancellationToken cancellationToken) => default;

    public ValueTask<IRealtimeCallLeg?> CreateRealtimeAsync(VoiceCallSetup call, CancellationToken cancellationToken) => default;
}
