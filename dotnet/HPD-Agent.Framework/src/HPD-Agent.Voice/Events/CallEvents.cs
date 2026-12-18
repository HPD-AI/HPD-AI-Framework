using HPD.Agent.ErrorHandling;
using HPD.Agent.Serialization;

namespace HPD.Agent.Voice;

/// <summary>
/// A call started on a channel. Written to the conversation thread, so history shows each call; a "welcome back" that
/// must survive restarts reads it there.
/// </summary>
/// <param name="CallId">The call's id.</param>
/// <param name="Route">The route the call is on, such as <c>webrtc</c> or <c>sip</c>.</param>
/// <param name="CallDirection"><c>inbound</c> or <c>outbound</c>.</param>
/// <param name="CallerId">The other party's id: the channel key's value.</param>
/// <param name="CallerName">The other party's display name, when the route gives one.</param>
/// <param name="IsFirstCall">True when this call opened the channel.</param>
[DurableEvent(Required = true)]
[EventType("CALL_STARTED")]
public sealed record CallStartedEvent(
    string CallId,
    string Route,
    string CallDirection,
    string CallerId,
    string? CallerName,
    bool IsFirstCall) : AgentCallEvent;

/// <summary>A call ended, with its totals. Written to the conversation thread.</summary>
/// <param name="CallId">The call's id.</param>
/// <param name="Reason">Why it ended.</param>
/// <param name="Duration">How long it lasted.</param>
/// <param name="CallerTurns">The caller's turns sent to the channel.</param>
/// <param name="AgentTurns">The turns that answered on the conversation during the call.</param>
/// <param name="Interruptions">The times the caller cut the agent's speech short.</param>
/// <param name="Agents">The agents that answered, in the order they first did.</param>
[DurableEvent(Required = true)]
[EventType("CALL_ENDED")]
public sealed record CallEndedEvent(
    string CallId,
    CallEndReason Reason,
    TimeSpan Duration,
    int CallerTurns,
    int AgentTurns,
    int Interruptions,
    IReadOnlyList<string> Agents) : AgentCallEvent;

/// <summary>
/// A call could not be set up or failed, and was hung up: the reason, written to the conversation thread so the
/// failure is visible where the call would have been. A failing client resolution, such as a text-to-speech provider
/// whose credentials or configuration are refused, reports its client setup diagnostic here.
/// </summary>
/// <param name="CallId">The call's id.</param>
/// <param name="Error">
/// Why, safe to show. A client that did not resolve gives its setup diagnostic (code such as
/// <c>provider.configuration_invalid</c>, message with guidance); a provider failure gives the provider's error as its
/// error handler classified it (code, message, category, HTTP status, request id); <c>tts.format_unplayable</c> when the
/// text-to-speech output cannot play on a call; otherwise <c>call.failed</c>.
/// </param>
[DurableEvent(Required = true)]
[EventType("CALL_FAILED")]
public sealed record CallFailedEvent(
    string CallId,
    ProviderErrorInfo Error,
    HPD.Agent.Providers.ProviderClientFamily? Family = null) : AgentCallEvent, IErrorEvent
{
    /// <inheritdoc />
    [System.Text.Json.Serialization.JsonIgnore]
    public string ErrorMessage => Error.Message;

    /// <summary>The error's stable code, <see cref="ProviderErrorInfo.Code"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ErrorCode => Error.Code;

    Exception? IErrorEvent.Exception => null;
}

/// <summary>The caller started speaking. Live only.</summary>
/// <param name="CallId">The call's id.</param>
/// <param name="Position">Where in the call's inbound audio the speech started.</param>
[EventType("CALLER_SPEECH_STARTED")]
public sealed record CallerSpeechStartedEvent(string CallId, TimeSpan Position) : AgentCallEvent;

/// <summary>The caller stopped speaking. Live only; whether the turn ended is decided separately.</summary>
/// <param name="CallId">The call's id.</param>
/// <param name="Position">Where in the call's inbound audio the speech stopped.</param>
/// <param name="Duration">How long the caller spoke.</param>
[EventType("CALLER_SPEECH_ENDED")]
public sealed record CallerSpeechEndedEvent(string CallId, TimeSpan Position, TimeSpan Duration) : AgentCallEvent;

/// <summary>
/// The call was handed to another party with <see cref="ICallControl.TransferAsync"/> and left this side. Written to the
/// conversation thread before <see cref="CallEndedEvent"/>, whose reason is <see cref="CallEndReason.Transferred"/>.
/// </summary>
/// <param name="CallId">The call's id.</param>
/// <param name="Target">Where it went, as given to <see cref="ICallControl.TransferAsync"/>.</param>
[DurableEvent(Required = true)]
[EventType("CALL_TRANSFERRED")]
public sealed record CallTransferredEvent(string CallId, string Target) : AgentCallEvent;

/// <summary>
/// The caller was joined with another party by <see cref="ICallControl.BridgeAsync"/>: they hear each other, and the agent
/// neither hears nor speaks until <see cref="CallBridgeEndedEvent"/>. Written to the conversation thread.
/// </summary>
/// <param name="CallId">The caller's call.</param>
/// <param name="To">Who was dialled, as given to <see cref="ICallControl.BridgeAsync"/>.</param>
/// <param name="BridgedCallId">The call placed to them.</param>
[DurableEvent(Required = true)]
[EventType("CALL_BRIDGED")]
public sealed record CallBridgedEvent(string CallId, string To, string BridgedCallId) : AgentCallEvent;

/// <summary>A bridge ended. When the other party left first, the agent hears and speaks again. Written to the conversation thread.</summary>
/// <param name="CallId">The caller's call.</param>
/// <param name="BridgedCallId">The call placed for the bridge, now hung up.</param>
/// <param name="EndedBy">
/// Who ended it: <c>bridged-party</c> (the agent takes the caller back), <c>caller</c> (the call ends), or
/// <c>call-ended</c> (this side ended the call, such as a hang-up from a tool or the runtime stopping).
/// </param>
/// <param name="Duration">How long the two parties were joined.</param>
[DurableEvent(Required = true)]
[EventType("CALL_BRIDGE_ENDED")]
public sealed record CallBridgeEndedEvent(string CallId, string BridgedCallId, string EndedBy, TimeSpan Duration) : AgentCallEvent;

/// <summary>
/// The call's audio was recorded (<c>VoiceSettings.Recording.CallAudio</c>) and stored in the session's content store when
/// the call ended. Written to the conversation thread before <see cref="CallEndedEvent"/>.
/// </summary>
/// <param name="CallId">The call's id.</param>
/// <param name="ContentId">The recording's id in the runtime's content store, in the conversation's session.</param>
/// <param name="MediaType">The recording's media type: <c>audio/wav</c>, 16 kHz PCM16.</param>
/// <param name="Duration">The recording's length.</param>
/// <param name="Channels">What each channel of the file holds, in order: <c>caller</c>, then <c>agent</c>.</param>
[DurableEvent(Required = true)]
[EventType("CALL_RECORDING_CAPTURED")]
public sealed record CallRecordingCapturedEvent(
    string CallId,
    string ContentId,
    string MediaType,
    TimeSpan Duration,
    IReadOnlyList<string> Channels) : AgentCallEvent;

/// <summary>
/// How long one caller turn took to be answered (decision D20 (f)), for tuning and diagnostics. Published once per
/// caller turn sent, when the reply's first audio starts playing, or when the reply's turn ends without any. Every time is
/// measured from the end of the caller's last speech in the turn, on the call's clock; a time before it is negative (a
/// commit of earlier speech, or a preemptive reply started before the caller stopped). A part that did not happen is
/// null. Live only: it is a trace, not history.
/// </summary>
/// <param name="CallId">The call's id.</param>
/// <param name="MessageId">The caller's message the turn sent.</param>
/// <param name="TranscriptCommits">When each final transcript of the turn's speech arrived (D16 commits), in order.</param>
/// <param name="EndOfTurn">When the end of the turn was confirmed and the turn sent.</param>
/// <param name="Preemptive">
/// What became of the turn's preemptive replies: <c>none</c> (none started), <c>adopted</c> (the turn used one),
/// <c>discarded</c> (the turn's request differed, so it called the model), <c>withdrawn</c> (more words, or held past
/// its time) or <c>failed</c>.
/// </param>
/// <param name="PreemptiveAttempts">How many preemptive replies the turn started.</param>
/// <param name="ReplyStarted">
/// When the reply started: the adopted preemptive reply's start, or else the reply turn's start.
/// </param>
/// <param name="FirstText">When the reply's first text arrived.</param>
/// <param name="FirstPiece">When its first piece of text went to synthesis.</param>
/// <param name="FirstAudio">When its first audio started playing.</param>
[EventType("CALL_TURN_LATENCY")]
public sealed record CallTurnLatencyEvent(
    string CallId,
    string MessageId,
    IReadOnlyList<TimeSpan> TranscriptCommits,
    TimeSpan EndOfTurn,
    string Preemptive,
    int PreemptiveAttempts,
    TimeSpan? ReplyStarted,
    TimeSpan? FirstText,
    TimeSpan? FirstPiece,
    TimeSpan? FirstAudio) : AgentCallEvent;
