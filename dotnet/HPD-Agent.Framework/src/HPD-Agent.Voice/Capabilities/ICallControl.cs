namespace HPD.Agent.Voice;

/// <summary>
/// The live call behind a channel, as tools and middleware reach it:
/// <c>context.Channel?.GetCapability&lt;ICallControl&gt;()</c>. It is there only while a call is connected; a chat, a
/// plain run, a test or a scheduled job gets null.
/// </summary>
/// <remarks>
/// Voice adds it to the call's channel with <see cref="Channels.AgentChannel.AddCapability{T}"/> when the call starts,
/// and removes it when the call ends.
/// </remarks>
public interface ICallControl
{
    /// <summary>The call's id, as its route assigned it.</summary>
    string CallId { get; }

    /// <summary>The route the call came in or went out on, such as <c>webrtc</c> or <c>sip</c>.</summary>
    string Route { get; }

    /// <summary>
    /// Whether <see cref="TransferAsync"/> can work on this call: a connected SIP call. Browser (WebRTC) calls cannot be
    /// transferred.
    /// </summary>
    bool CanTransfer { get; }

    /// <summary>
    /// Whether <see cref="BridgeAsync"/> can work on this call: the call is connected, sends and receives audio, and the
    /// runtime can place calls (a SIP route, <c>VoiceOptions.Dialer</c>, or a dialer in the services).
    /// </summary>
    bool CanBridge { get; }

    /// <summary>Whether the call is joined with another party by <see cref="BridgeAsync"/> now.</summary>
    bool IsBridged { get; }

    /// <summary>
    /// Hands the call to <paramref name="target"/> (a blind SIP transfer, REFER), such as
    /// <c>sip:queue@pbx.example.com</c> or a phone number, and returns once the far end accepted it. The call then ends on
    /// this side with <see cref="CallEndReason.Transferred"/>: what the caller heard is kept, <see cref="CallTransferredEvent"/>
    /// and <see cref="CallEndedEvent"/> are written, and the call-ended hooks run.
    /// </summary>
    /// <exception cref="NotSupportedException">The call is not a SIP call (<see cref="CanTransfer"/> is false).</exception>
    /// <exception cref="CallTransferException">The far end refused the transfer, or it did not complete; the call goes on.</exception>
    ValueTask TransferAsync(string target, CancellationToken cancellationToken = default);

    /// <summary>Sends DTMF digits (<c>0-9</c>, <c>*</c>, <c>#</c>, <c>A-D</c>) to the far end.</summary>
    /// <exception cref="NotSupportedException">The call's route cannot send digits.</exception>
    ValueTask SendDtmfAsync(string digits, CancellationToken cancellationToken = default);

    /// <summary>
    /// Dials <paramref name="to"/> and, once they answer, joins the caller with them, and returns. While joined the agent
    /// neither hears nor speaks: its speech is cut (history keeps what the caller heard) and what it says meanwhile is
    /// written but not spoken. When the other party hangs up, the agent hears and speaks again; when the caller hangs up,
    /// the other party is hung up and the call ends. <see cref="CallBridgedEvent"/> and <see cref="CallBridgeEndedEvent"/>
    /// mark it.
    /// </summary>
    /// <exception cref="NotSupportedException">The runtime cannot dial, or the call cannot be bridged (<see cref="CanBridge"/>).</exception>
    /// <exception cref="InvalidOperationException">The call is bridged already.</exception>
    /// <exception cref="CallBridgeException">The other party could not be reached (busy, no answer, failed); the agent goes on.</exception>
    ValueTask BridgeAsync(string to, CancellationToken cancellationToken = default);

    /// <summary>Ends the call with <see cref="CallEndReason.HungUp"/>.</summary>
    ValueTask HangUpAsync(CancellationToken cancellationToken = default);
}

/// <summary>A transfer by <see cref="ICallControl.TransferAsync"/> did not happen; the call goes on.</summary>
public sealed class CallTransferException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="target">Where the call was to go.</param>
    /// <param name="outcome">What happened, such as <c>Failed</c>, <c>Rejected</c> or <c>TimedOut</c>.</param>
    /// <param name="statusCode">The far end's status for it, when it gave one.</param>
    /// <param name="message">What happened, safe to show.</param>
    /// <param name="innerException">The cause, when there is one.</param>
    public CallTransferException(string target, string outcome, int? statusCode, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        Target = target;
        Outcome = outcome;
        StatusCode = statusCode;
    }

    /// <summary>Where the call was to go.</summary>
    public string Target { get; }

    /// <summary>What happened, such as <c>Failed</c>, <c>Rejected</c>, <c>TimedOut</c> or <c>NotConnected</c>.</summary>
    public string Outcome { get; }

    /// <summary>The far end's status (a SIP status code), when it gave one.</summary>
    public int? StatusCode { get; }
}

/// <summary>A bridge by <see cref="ICallControl.BridgeAsync"/> did not start: the other party was not reached.</summary>
public sealed class CallBridgeException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="to">Who was dialled.</param>
    /// <param name="message">What happened, safe to show.</param>
    /// <param name="innerException">The cause, when there is one.</param>
    public CallBridgeException(string to, string message, Exception? innerException = null)
        : base(message, innerException) => To = to;

    /// <summary>Who was dialled.</summary>
    public string To { get; }
}
