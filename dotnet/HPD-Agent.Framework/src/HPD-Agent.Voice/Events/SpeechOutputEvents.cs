using HPD.Agent.ErrorHandling;
using HPD.Agent.Serialization;

namespace HPD.Agent.Voice;

/// <summary>Speech of an assistant message started playing. Live only.</summary>
/// <param name="MessageId">The assistant message spoken.</param>
/// <param name="CallId">The call it plays on; null when read aloud outside a call.</param>
[EventType("SPEECH_OUTPUT_STARTED")]
public sealed record SpeechOutputStartedEvent(string MessageId, string? CallId) : AgentSpeechOutputEvent;

/// <summary>
/// The text of a message spoken so far: on a call, the agent's live transcript (decision D20 (a)). Published as the
/// speech plays, each time the caller has heard more of it: a word counts once half of it has played (by the provider's
/// word timings when it gives them, else by the estimated speaking rate). The text appears when its audio starts
/// playing and grows with it, not when the model wrote it; the message in history keeps the text generated. With
/// <see cref="VoiceOutputSettings.TranscriptTiming"/> set to <see cref="VoiceTranscriptTiming.Generated"/> the same event is
/// instead published as the model writes the text, before its audio. Live only.
/// </summary>
/// <remarks>
/// Each event carries the whole text spoken so far, from the start of the message, so a reader shows the latest one.
/// When the speech plays to the end, a last progress event carries the whole message before
/// <see cref="SpeechOutputCompletedEvent"/>. When it is cut, <see cref="SpeechOutputInterruptedEvent.HeardText"/> is what
/// the caller heard, the text to show from then on.
/// </remarks>
/// <param name="MessageId">The assistant message spoken.</param>
/// <param name="CallId">The call it plays on; null outside a call.</param>
/// <param name="Played">How long it has played.</param>
/// <param name="Text">The message's text heard so far, from its start.</param>
[EventType("SPEECH_OUTPUT_PROGRESS")]
public sealed record SpeechOutputProgressEvent(
    string MessageId,
    string? CallId,
    TimeSpan Played,
    string Text) : AgentSpeechOutputEvent;

/// <summary>
/// A message's speech paused: the caller spoke over it, and it resumes if that turns out to be no interruption (a cough,
/// a word to someone else). Live only.
/// </summary>
/// <param name="MessageId">The assistant message spoken.</param>
/// <param name="CallId">The call it plays on; null outside a call.</param>
/// <param name="Played">How long it had played at the pause point.</param>
/// <param name="HeardTextLength">How many characters of the message's text that covers.</param>
[EventType("SPEECH_OUTPUT_PAUSED")]
public sealed record SpeechOutputPausedEvent(
    string MessageId,
    string? CallId,
    TimeSpan Played,
    int HeardTextLength) : AgentSpeechOutputEvent;

/// <summary>A paused message's speech resumed from its pause point: the caller's speech was no interruption. Live only.</summary>
/// <param name="MessageId">The assistant message spoken.</param>
/// <param name="CallId">The call it plays on; null outside a call.</param>
/// <param name="Played">How long it had played when it resumed (the pause point).</param>
[EventType("SPEECH_OUTPUT_RESUMED")]
public sealed record SpeechOutputResumedEvent(string MessageId, string? CallId, TimeSpan Played) : AgentSpeechOutputEvent;

/// <summary>A message's speech played to the end. Live only.</summary>
/// <param name="MessageId">The assistant message spoken.</param>
/// <param name="CallId">The call it played on; null outside a call.</param>
/// <param name="Played">How long it played.</param>
[EventType("SPEECH_OUTPUT_COMPLETED")]
public sealed record SpeechOutputCompletedEvent(string MessageId, string? CallId, TimeSpan Played) : AgentSpeechOutputEvent;

/// <summary>A message's speech was cut short, by the caller speaking or the call ending. Live only.</summary>
/// <param name="MessageId">The assistant message spoken.</param>
/// <param name="CallId">The call it played on; null outside a call.</param>
/// <param name="Played">How long it played.</param>
/// <param name="HeardText">
/// The text the caller heard, from the start of the message: what history keeps for it, and what a live transcript shows
/// for it from now on.
/// </param>
[EventType("SPEECH_OUTPUT_INTERRUPTED")]
public sealed record SpeechOutputInterruptedEvent(
    string MessageId,
    string? CallId,
    TimeSpan Played,
    string HeardText) : AgentSpeechOutputEvent;

/// <summary>A message could not be spoken: synthesis or playback failed. Live only.</summary>
/// <param name="MessageId">The assistant message.</param>
/// <param name="CallId">The call; null outside a call.</param>
/// <param name="Error">
/// Why, as the text-to-speech provider reported it and classified by the provider's error handler: its code, message,
/// category, HTTP status and request id (for example ElevenLabs' <c>paid_plan_required</c> with HTTP 402). Failures that
/// are not the provider's carry a framework code: <c>tts.not_configured</c>, <c>tts.no_audio</c>,
/// <c>tts.format_unplayable</c>, <c>tts.synthesis_failed</c>, <c>speech.playback_failed</c>,
/// <c>read_aloud.no_content_store</c>.
/// </param>
[EventType("SPEECH_OUTPUT_FAILED")]
public sealed record SpeechOutputFailedEvent(string MessageId, string? CallId, ProviderErrorInfo Error) : AgentSpeechOutputEvent, IErrorEvent
{
    /// <inheritdoc />
    [System.Text.Json.Serialization.JsonIgnore]
    public string ErrorMessage => Error.Message;

    /// <summary>The error's stable code, <see cref="ProviderErrorInfo.Code"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ErrorCode => Error.Code;

    Exception? IErrorEvent.Exception => null;
}

/// <summary>
/// The audio of a spoken message was kept, such as a read-aloud attachment or a recorded reply. Durable: the thread
/// keeps the reference.
/// </summary>
/// <param name="MessageId">The assistant message.</param>
/// <param name="CallId">The call; null outside a call.</param>
/// <param name="ContentId">The id of the audio in the runtime's content store.</param>
/// <param name="MediaType">The audio's media type, such as <c>audio/wav</c>.</param>
/// <param name="Duration">The audio's length, when known.</param>
[DurableEvent]
[EventType("SPEECH_OUTPUT_ARTIFACT_CAPTURED")]
public sealed record SpeechOutputArtifactCapturedEvent(
    string MessageId,
    string? CallId,
    string ContentId,
    string MediaType,
    TimeSpan? Duration) : AgentSpeechOutputEvent;
