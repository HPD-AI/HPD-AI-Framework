using HPD.Agent.Voice.Pipeline.Inbound;
using HPD.Agent.Voice.Pipeline.Outbound;
using HPD.Agent.Voice.Pipeline.Realtime;
using HPD.Agent.Voice.Pipeline.SpeechToText;
using HPD.Agent.Voice.Pipeline.Turns;
using Microsoft.Extensions.Logging;

namespace HPD.Agent.Voice.Pipeline;

/// <summary>
/// The pipeline voice uses for every call unless replaced: the parts built in tracker items 2 to 9, over the answering
/// agent's clients (<see cref="VoiceCallSetup.Clients"/>, decision D15).
/// </summary>
/// <remarks>
/// <para>
/// Chat transport: the <see cref="InboundAudioPump"/> fans the caller's audio out to the turn evidence (the agent's
/// voice activity and end-of-turn detectors, or Silero and Smart Turn) and to the <see cref="StreamingSpeechToTextLeg"/>
/// (the agent's speech-to-text client); the <see cref="EndOfTurnReducer"/> decides when the turn ends; replies are
/// spoken by <see cref="OutboundSpeech"/> with the agent's text-to-speech client. An agent with no speech-to-text client
/// gets no leg (the session reports it); one with no text-to-speech client gets no outbound speech.
/// </para>
/// <para>
/// Realtime transport (decision D6): the pump feeds the <see cref="RealtimeCallLeg"/>, with its own turn evidence and
/// reducer, which plays the model's audio through <see cref="RealtimeSpeechOutput"/>. No speech-to-text leg and no
/// outbound speech; when the agent also has a text-to-speech client, the leg speaks with it the text the model does not
/// (a greeting, <c>SayAsync</c>) and announcements such as approval prompts.
/// </para>
/// </remarks>
/// <param name="timeProvider">The clock of the reducer, the STT leg's commit timeout, speech progress and the realtime leg's false-interruption timeout.</param>
internal sealed class DefaultVoicePipeline(Func<TimeProvider> timeProvider) : IVoicePipeline
{
    public ValueTask<IInboundAudioPump?> CreatePumpAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IInboundAudioPump?>(new InboundAudioPump(call.Call, Logger(call)));

    public async ValueTask<ITurnEvidenceSource?> CreateTurnEvidenceAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        await TurnDetectors.CreateEvidenceAsync(call, Logger(call), cancellationToken).ConfigureAwait(false);

    public ValueTask<IEndOfTurnReducer?> CreateReducerAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<IEndOfTurnReducer?>(new EndOfTurnReducer(call.Voice.Turn, timeProvider()));

    public ValueTask<ISpeechToTextLeg?> CreateSpeechToTextAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        ValueTask.FromResult<ISpeechToTextLeg?>(StreamingSpeechToTextLeg.Create(
            call, options: new StreamingSpeechToTextLegOptions { TimeProvider = timeProvider() }));

    public async ValueTask<IOutboundSpeech?> CreateOutboundSpeechAsync(VoiceCallSetup call, CancellationToken cancellationToken) =>
        await OutboundSpeech.CreateAsync(call, timeProvider(), cancellationToken).ConfigureAwait(false);

    public async ValueTask<IRealtimeCallLeg?> CreateRealtimeAsync(VoiceCallSetup call, CancellationToken cancellationToken)
    {
        var evidence = await CreateTurnEvidenceAsync(call, cancellationToken).ConfigureAwait(false);
        // The model transcribes the committed audio itself: the turn ends on voice activity and end of turn alone.
        var reducer = new EndOfTurnReducer(call.Voice.Turn, timeProvider(), transcribed: false);
        var textSpeech = await OutboundSpeech.CreateTextSpeechAsync(call, cancellationToken).ConfigureAwait(false);
        return new RealtimeCallLeg(
            evidence, reducer, player: null, Logger(call), ownsEvidence: true, timeProvider: timeProvider(), textSpeech: textSpeech);
    }

    private static ILogger? Logger(VoiceCallSetup call) => call.LoggerFactory?.CreateLogger("HPD.Agent.Voice");
}
