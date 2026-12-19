using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HPD.Calls;
using HPD.Audio.Rtp;
using HPD.Media.LiveKit;
using HPD.Media.Rtp.Audio;
using HPD.Media.WebRTC;
using Microsoft.Extensions.Logging;

namespace HPD.Calls.LiveKit;

/// <summary>
/// A conversation with one participant of a LiveKit room (<see cref="Participant"/>), joined by this side
/// (<see cref="Room"/>). The call's inbound audio is the participant's microphone track; its outbound audio goes out on a
/// track the call publishes, which only that participant (and recorders) may subscribe to by default
/// (<see cref="LiveKitTrackVisibility"/>). <see cref="Call.Route"/> is the configured route name (<c>livekit</c>);
/// <see cref="Call.From"/> is the participant (<see cref="CallParty.UserId"/> the identity, and for a phone
/// participant bridged by LiveKit SIP <see cref="CallParty.Number"/> the caller's number); <see cref="Call.To"/> is
/// this side (<c>livekit:{room}</c>).
/// </summary>
/// <remarks>
/// <para>
/// The call is connected once its track is published and permitted. The participant's audio starts when their microphone
/// track arrives; before that, and while they are muted or unpublished, <see cref="CallAudio.ReadAsync"/> yields
/// nothing: no silence is made up. The first microphone track is used; screen-share audio is not received.
/// </para>
/// <para>
/// Outbound audio is Opus at 48 kHz in 20 ms packets, paced in real time; <see cref="CallAudio.Playback"/> reports what was
/// sent (<see cref="AudioPlaybackAccuracy.Sent"/>) and <see cref="CallAudio.ClearAsync"/> clears only this call.
/// Each packet carries its audio level (RFC 6464), measured before encoding, which the server uses for active speakers.
/// </para>
/// <para>
/// Hanging up unpublishes the call's track and unsubscribes the participant's; the participant stays in the room. While the
/// room recovers a lost session the call is <see cref="CallState.Disconnected"/>, then connected again: after a resume
/// on the same track, after a full rejoin on the track published again with the same client track id. While the room's
/// media is down the call's playbacks (<see cref="CallAudio.PlayAsync(HPD.Audio.Primitives.IAudioSource, CancellationToken)"/>) pause as with
/// <see cref="CallAudio.PauseAsync"/>: what they had queued and not sent is kept, nothing counts as played, and
/// they go on from there once the media is back (a playback started meanwhile waits). This pause is separate from the
/// application's own: playback goes on once neither holds it. Frames written straight to <see cref="CallAudio.Outbound"/>
/// while the media is down are dropped, and <see cref="CallAudio.Playback"/> reports them as not played (cleared); the
/// participant's audio has a gap.
/// </para>
/// <para>
/// <b>Phone participants.</b> A SIP participant is a phone leg LiveKit SIP bridges into the room. When its call ends on this
/// side (the handler returns, the call is hung up, fails here, or the host stops) while the participant is still in the
/// room, the participant is removed through the server API, which hangs up the phone leg
/// (<see cref="LiveKitOptions.RemoveSipOnHangUp"/>, on by default; it needs the API key and secret). A SIP participant's call
/// can be transferred (<see cref="TransferAsync"/>). A call placed by <see cref="LiveKitDialer"/> is
/// <see cref="CallDirection.Outbound"/>: it connects when the phone answers (<c>sip.callStatus</c> <c>active</c>), and
/// fails with <see cref="CallFailure.NoAnswer"/>, <see cref="CallFailure.RemoteBusy"/> or
/// <see cref="CallFailure.Unreachable"/> when LiveKit SIP reports so.
/// </para>
/// <para>
/// <b>Data and DTMF.</b> When the room carries data (<see cref="LiveKitRoom.DataEnabled"/>), <see cref="SendDataAsync"/> sends
/// messages to the participant and <see cref="ReadDataAsync"/> reads theirs. A phone participant's key presses arrive as
/// LiveKit SIP <c>sip_dtmf</c> packets and are read with <see cref="CallDtmf.ReadAsync"/>
/// (<see cref="DtmfSource.DataChannel"/>, each packet once, and once with the same key found in the audio when
/// <see cref="CallAudioOptions.DetectInBandDtmf"/> is on); <see cref="CallDtmf.SendAsync"/> sends one <c>sip_dtmf</c>
/// packet per digit to the participant, which LiveKit SIP plays to the phone as RFC 4733 events.
/// </para>
/// </remarks>
public sealed class LiveKitCall : RtpCall
{
    private const int InputCapacity = 256;
    private const int DataReaderCapacity = 256;

    /// <summary>The pause after each digit's tone before the next <c>sip_dtmf</c> packet, so LiveKit SIP plays them apart.</summary>
    private static readonly TimeSpan DtmfPause = TimeSpan.FromMilliseconds(50);

    private readonly LiveKitRoom room;
    private readonly LiveKitCallOptions options;
    private readonly ILogger logger;
    private readonly CancellationTokenSource lifetime = new();
    private readonly CancellationToken ending;
    private readonly Channel<CallInput> inputs = Channel.CreateBounded<CallInput>(new BoundedChannelOptions(InputCapacity)
    {
        FullMode = BoundedChannelFullMode.Wait,
        SingleReader = true
    });
    private Task setup = Task.CompletedTask;
    private Task worker = Task.CompletedTask;
    private volatile LiveKitParticipant participant;
    private volatile LiveKitLocalAudioTrack? publishedTrack;
    private volatile bool speaking;
    private volatile bool recovering;
    private volatile bool mediaUp = true;
    private int quality = -1;
    private int trackRefusal = -1;

    // ---- data readers: touched under dataGate ----
    private readonly object dataGate = new();
    private readonly List<Channel<LiveKitDataMessage>> dataReaders = [];
    private bool dataEnded;
    private long droppedData;

    // ---- the SIP leg and transfers: touched under legGate ----
    private readonly object legGate = new();
    private bool legPresent;
    private bool legGone;
    private bool legRemovalClaimed;
    private bool closed;
    private int transferState;
    private LiveKitCallEnding? pendingEnding;
    private string? pendingMessage;

    private const int NoTransfer = 0;
    private const int Transferring = 1;
    private const int Transferred = 2;

    // ---- an outbound call's answer: answered is set by the worker, sendReady under the outbound gate ----
    private volatile bool answered;
    private bool sendReady;
    private string? dialStatus;

    // ---- outbound state: touched under the outbound gate (setup and the worker) ----
    private readonly SemaphoreSlim outboundGate = new(1, 1);
    private LiveKitOutboundGap? gap;
    private WebRtcTransceiver? sendingOn;
    private bool awaitingRepublish;
    private long droppedOutboundTicks;

    // ---- worker state: touched only by the input worker ----
    private RtpAudioSession? inbound;
    private LiveKitRemoteAudioTrack? inboundTrack;
    private long receivedBefore;
    private long droppedBefore;
    private long lostBefore;

    internal LiveKitCall(
        string id,
        CallDirection direction,
        LiveKitRoom room,
        LiveKitParticipant participant,
        CallIdentity identity,
        LiveKitCallOptions options,
        ILogger logger)
        : base(id, direction, identity, options)
    {
        this.room = room;
        this.options = options;
        this.logger = logger;
        this.participant = participant;

        // An inbound call's participant is in the room; a dialed call's phone leg exists once LiveKit SIP created it.
        legPresent = direction == CallDirection.Inbound;
        Cid = LiveKitMedia.TrackCid(id);
        LogScope = new LiveKitCallScope(id, identity.Route, direction);
        ending = lifetime.Token;
        CreateAudioEndpoints(LiveKitMedia.EndpointFormat, canReceive: true, canSend: true);
    }

    /// <summary>Gets the room the call is in.</summary>
    public LiveKitRoom Room => room;

    /// <summary>
    /// Gets the participant as they are now: their name, attributes and metadata follow the room
    /// (<see cref="ParticipantChanged"/>), and <see cref="LiveKitParticipant.Sid"/> changes when they rejoin.
    /// </summary>
    public LiveKitParticipant Participant => participant;

    /// <summary>Gets a value indicating whether the participant is speaking, as the server's active speaker detection says.</summary>
    public bool Speaking => speaking;

    /// <summary>Gets the participant's connection quality as the server last measured it, or null before the first report.</summary>
    public LiveKitConnectionQuality? Quality
    {
        get
        {
            int value = Volatile.Read(ref quality);
            return value < 0 ? null : (LiveKitConnectionQuality)value;
        }
    }

    /// <summary>
    /// Gets why the participant's microphone track is not received, or null. A track that is end-to-end encrypted
    /// (<see cref="LiveKitTrackRefusal.Encrypted"/>) cannot be decoded and is never subscribed.
    /// </summary>
    public LiveKitTrackRefusal? TrackRefusal
    {
        get
        {
            int value = Volatile.Read(ref trackRefusal);
            return value < 0 ? null : (LiveKitTrackRefusal)value;
        }
    }

    /// <summary>
    /// Raised when the participant's name, attributes or metadata change, or they rejoin, with the participant as they are
    /// now. Handlers run in order on the call's own worker, never on the room's loop; an exception is logged and ignored.
    /// </summary>
    public event Action<LiveKitParticipant>? ParticipantChanged;

    /// <summary>
    /// Gets a value indicating whether the call can send DTMF (<see cref="CallDtmf.CanSend"/>): the participant is a phone participant (a SIP participant, or
    /// the phone leg of a dialed call) and the room carries data, on which LiveKit SIP takes DTMF (<c>sip_dtmf</c> packets).
    /// </summary>
    protected override bool CanSendDtmfCore => room.DataEnabled && IsPhoneCall;

    /// <summary>Gets the data messages from the participant dropped so far because a <see cref="ReadDataAsync"/> reader fell behind.</summary>
    public long DroppedDataMessages => Interlocked.Read(ref droppedData);

    /// <summary>
    /// Sends a data message to the participant only (LiveKit <c>UserPacket</c> addressed to their identity).
    /// <see cref="LiveKitRoom.SendDataAsync"/> sends to the whole room.
    /// </summary>
    /// <param name="payload">The message bytes, copied before the call returns.</param>
    /// <param name="topic">A topic the participant can filter on, or null.</param>
    /// <param name="reliable">
    /// Whether to send reliably (the default: ordered, retransmitted, and replayed after the room resumes a lost session;
    /// the call returns once the message is in the send buffer) or lossily (sent once, and dropped when it cannot be sent).
    /// </param>
    /// <param name="cancellationToken">Stops waiting; a reliable message not yet in the send buffer is not sent.</param>
    /// <exception cref="ArgumentException">The message is larger than the server accepts.</exception>
    /// <exception cref="InvalidOperationException">The room carries no data (<see cref="LiveKitRoom.DataEnabled"/>), or its data channels could not be opened.</exception>
    /// <exception cref="CallException">The call has ended (<see cref="CallFailure.InvalidState"/>).</exception>
    public async ValueTask SendDataAsync(ReadOnlyMemory<byte> payload, string? topic = null, bool reliable = true, CancellationToken cancellationToken = default)
    {
        if (IsClosing)
        {
            throw new CallException(CallFailure.InvalidState, "Data can be sent only while the call lasts.");
        }

        try
        {
            await room.SendDataAsync(payload, topic, [participant.Identity], reliable, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new CallException(CallFailure.InvalidState, "The room was left while the data was being sent.");
        }
    }

    /// <summary>
    /// Reads the data messages the participant sends (to this side or to the whole room), from the moment of the call on,
    /// until the call ends. Any number of readers may read at once; each sees every message received while it reads, with
    /// its topic and channel. Messages arrive in order on the reliable channel.
    /// </summary>
    /// <remarks>
    /// Messages received before the call are not replayed. Each reader holds up to 256 unread messages; beyond that its
    /// oldest unread message is dropped and counted (<see cref="DroppedDataMessages"/>). A reader that starts after the call
    /// ended ends at once. Without data in the room (<see cref="LiveKitRoom.DataEnabled"/>) nothing arrives.
    /// </remarks>
    /// <param name="cancellationToken">Stops reading.</param>
    public async IAsyncEnumerable<LiveKitDataMessage> ReadDataAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Channel<LiveKitDataMessage> reader = Channel.CreateBounded<LiveKitDataMessage>(new BoundedChannelOptions(DataReaderCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true
        });
        lock (dataGate)
        {
            if (dataEnded)
            {
                reader.Writer.TryComplete();
            }
            else
            {
                dataReaders.Add(reader);
            }
        }

        try
        {
            await foreach (LiveKitDataMessage message in reader.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return message;
            }
        }
        finally
        {
            lock (dataGate)
            {
                dataReaders.Remove(reader);
            }
        }
    }

    /// <summary>Gets a value indicating whether the participant is a phone (a SIP participant, or a dialed call's phone leg).</summary>
    internal bool IsPhoneCall => participant.Kind == LiveKitParticipantKind.Sip || Direction == CallDirection.Outbound;

    /// <summary>A data message from the participant (from the room's loop: never blocks).</summary>
    internal void OnData(LiveKitDataMessage message)
    {
        long dropped = 0;
        lock (dataGate)
        {
            foreach (Channel<LiveKitDataMessage> reader in dataReaders)
            {
                if (!reader.Writer.TryWrite(message))
                {
                    // The reader is behind by a full queue: its oldest unread message makes room.
                    reader.Reader.TryRead(out _);
                    reader.Writer.TryWrite(message);
                    dropped++;
                }
            }
        }

        if (dropped > 0)
        {
            long total = Interlocked.Add(ref droppedData, dropped);
            if (total == dropped || total / 256 != (total - dropped) / 256)
            {
                using (logger.BeginScope(LogScope))
                {
                    LiveKitAudioLog.CallDataDropped(logger, Id, participant.Identity, total);
                }
            }
        }
    }

    /// <summary>
    /// A <c>sip_dtmf</c> packet from the phone participant (from the room's loop): the digit is read with
    /// <see cref="CallDtmf.ReadAsync"/>. LiveKit SIP names the key in <paramref name="digit"/>; the event code is the
    /// fallback.
    /// </summary>
    internal void OnSipDtmf(int code, string digit)
    {
        DtmfDigit key;
        if (digit.Length == 1 && DtmfDigits.TryParse(digit[0], out DtmfDigit named))
        {
            key = named;
        }
        else if (digit.Length == 0 && code is >= 0 and <= (int)DtmfDigit.D)
        {
            key = (DtmfDigit)code;
        }
        else
        {
            LiveKitAudioLog.CallDtmfIgnored(logger, participant.Identity, "the packet names no DTMF key.");
            return;
        }

        using (logger.BeginScope(LogScope))
        {
            LiveKitAudioLog.CallDtmfReceived(logger, Id, participant.Identity);
        }

        PublishOutOfBandDtmf(new DtmfEvent(key, DtmfSource.DataChannel, DateTimeOffset.UtcNow, null));
    }

    /// <summary>
    /// Sends the digits to the phone participant as <c>sip_dtmf</c> packets on the reliable data channel, one per digit with
    /// its RFC 4733 code and key, each followed by the tone duration plus 50 ms, so LiveKit SIP plays them as separate key
    /// presses (it plays each as an RFC 4733 event).
    /// </summary>
    protected override async ValueTask SendDtmfCoreAsync(ReadOnlyMemory<DtmfDigit> digits, TimeSpan toneDuration, CancellationToken cancellationToken)
    {
        string identity = participant.Identity;
        string[] to = [identity];
        TimeSpan spacing = toneDuration + DtmfPause;
        try
        {
            for (int i = 0; i < digits.Length; i++)
            {
                DtmfDigit key = digits.Span[i];
                await room.Membership.SendSipDtmfAsync((int)key, DtmfDigits.ToChar(key).ToString(), to, cancellationToken).ConfigureAwait(false);
                await Task.Delay(spacing, room.TimeProvider, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (InvalidOperationException exception) when (exception is not ObjectDisposedException)
        {
            throw new CallException(CallFailure.InvalidState, "DTMF could not be sent: " + exception.Message);
        }

        using (logger.BeginScope(LogScope))
        {
            LiveKitAudioLog.CallDtmfSent(logger, Id, digits.Length, identity);
        }
    }

    /// <summary>Ends every data reader (the call is closing).</summary>
    private void EndDataReaders()
    {
        lock (dataGate)
        {
            dataEnded = true;
            foreach (Channel<LiveKitDataMessage> reader in dataReaders)
            {
                reader.Writer.TryComplete();
            }
        }
    }

    /// <summary>
    /// Gets a value indicating whether the call can be transferred (<see cref="TransferAsync"/>): the participant is a SIP
    /// participant (a phone leg of LiveKit SIP) and the route has the server API (the API key and secret).
    /// </summary>
    public bool CanTransfer => (participant.Kind == LiveKitParticipantKind.Sip || Direction == CallDirection.Outbound) && room.Server is not null;

    /// <summary>
    /// Gets the round-trip time to the server from the RTCP of the call's published track.
    /// </summary>
    public override CallStatistics Statistics
    {
        get
        {
            RtpAudioSession? receiving = Volatile.Read(ref inbound);
            RtpAudioSession? sending = Session;
            return new CallStatistics(sending?.RoundTripTime ?? receiving?.RoundTripTime);
        }
    }

    /// <summary>
    /// Gets the audio counters: packets received, dropped and lost from the participant's track (across track changes).
    /// </summary>
    protected override AudioStatistics ReadAudioStatistics()
    {
        RtpAudioSession? receiving = Volatile.Read(ref inbound);
        long received = Interlocked.Read(ref receivedBefore) + (receiving?.ReceivedRtpPackets ?? 0);
        long dropped = Interlocked.Read(ref droppedBefore) + (receiving?.DroppedRtpPackets ?? 0);
        long lost = Interlocked.Read(ref lostBefore) + (receiving?.LostRtpPackets ?? 0);
        return new AudioStatistics(received, dropped, lost);
    }

    /// <summary>
    /// Transfers a SIP participant's call (a blind SIP transfer: LiveKit SIP sends the phone leg a REFER), and returns once
    /// the transfer completed and the call ended with <see cref="CallEnd.Transferred"/>: LiveKit reports the
    /// participant leaving after the transfer target answered (the call ends anyway a few seconds after a completed transfer
    /// if the leg lingers). On a failure the call goes on, as a SIP call's transfer does. The transfer target may ring for
    /// <see cref="LiveKitSipOptions.RingingTimeout"/> when the route dials, else LiveKit's default (30 seconds).
    /// </summary>
    /// <param name="target">
    /// Where to transfer the call: a telephone number (<c>+15557654321</c>, sent as <c>tel:+15557654321</c>), or a
    /// <c>tel:</c>, <c>sip:</c> or <c>sips:</c> URI, used as given.
    /// </param>
    /// <param name="cancellationToken">Stops waiting for the transfer; it may still happen.</param>
    /// <exception cref="ArgumentException"><paramref name="target"/> is neither a number nor a <c>tel:</c>, <c>sip:</c> or <c>sips:</c> URI.</exception>
    /// <exception cref="InvalidOperationException">The route has no server API (no API key and secret).</exception>
    /// <exception cref="CallException">
    /// The call is not a SIP participant's, is not connected, or is already being transferred
    /// (<see cref="CallFailure.InvalidState"/>); or the transfer failed: the target was busy
    /// (<see cref="CallFailure.RemoteBusy"/>), did not answer (<see cref="CallFailure.NoAnswer"/>), does not exist
    /// (<see cref="CallFailure.NotFound"/>), refused it (<see cref="CallFailure.Declined"/>), or LiveKit could not
    /// place it (<see cref="CallFailure.Unreachable"/>, <see cref="CallFailure.AuthenticationFailed"/>,
    /// <see cref="CallFailure.InvalidRequest"/>).
    /// </exception>
    public async ValueTask TransferAsync(string target, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        string referTo = TransferTarget(target.Trim());
        if (participant.Kind != LiveKitParticipantKind.Sip && Direction != CallDirection.Outbound)
        {
            throw new CallException(CallFailure.InvalidState, $"Only a SIP participant's call can be transferred; {participant.Identity} is a {participant.Kind} participant.");
        }

        LiveKitServerClient server = room.Server ?? throw new InvalidOperationException(
            "Transferring a SIP participant needs the LiveKit server API: configure the route's API key and secret.");
        if (IsClosing || State != CallState.Connected)
        {
            throw new CallException(CallFailure.InvalidState, "A call is transferred once it is connected.");
        }

        lock (legGate)
        {
            if (transferState != NoTransfer)
            {
                throw new CallException(CallFailure.InvalidState, "Another transfer of this call is in progress.");
            }

            transferState = Transferring;
        }

        string identity = participant.Identity;
        LiveKitSipTransfer completed;
        using (logger.BeginScope(LogScope))
        {
            LiveKitAudioLog.TransferStarted(logger, Id, identity, referTo);
            try
            {
                completed = await server.TransferSipParticipantAsync(new LiveKitTransferSipParticipant
                {
                    Room = room.Name,
                    Identity = identity,
                    TransferTo = referTo,
                    RingingTimeout = room.TransferRingingTimeout
                }, cancellationToken).ConfigureAwait(false);
            }
            catch (LiveKitServerException exception)
            {
                CallFailure failure = LiveKitSipFailures.ForTransfer(exception);
                LiveKitAudioLog.TransferFailed(logger, Id, identity, failure, LiveKitServerException.CodeName(exception.Code), exception.ServerMessage);
                EndTransferAttempt();
                throw new CallException(failure, $"The transfer to {referTo} failed ({LiveKitServerException.CodeName(exception.Code)}): {exception.ServerMessage}");
            }
            catch
            {
                EndTransferAttempt();
                throw;
            }

            LiveKitAudioLog.TransferCompleted(logger, Id, identity, completed.Reason);
        }

        bool leftAlready;
        lock (legGate)
        {
            transferState = Transferred;
            leftAlready = legGone;
            pendingEnding = null;
            pendingMessage = null;
        }

        if (!leftAlready)
        {
            // LiveKit SIP ends the phone leg once the target answered (the peer's BYE, or its own after a second).
            TimeSpan wait = room.TransferHangUpWait;
            Task ended = WaitForEndAsync(CancellationToken.None);
            if (await Task.WhenAny(ended, Task.Delay(wait, room.TimeProvider, CancellationToken.None)).ConfigureAwait(false) != ended)
            {
                using (logger.BeginScope(LogScope))
                {
                    LiveKitAudioLog.TransferLegLingered(logger, Id, identity, wait.TotalMilliseconds);
                }
            }
        }

        await HangUpAsync(CallEnd.Transferred, CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Gets the client track id of the call's published track.</summary>
    internal string Cid { get; }

    /// <summary>
    /// Gets the outbound audio dropped because the room's media was down (sessions being recovered), across every gap so
    /// far; the playback timeline reports it as not played.
    /// </summary>
    internal TimeSpan OutboundAudioDropped => TimeSpan.FromTicks(Interlocked.Read(ref droppedOutboundTicks) + (Volatile.Read(ref gap)?.Dropped.Ticks ?? 0));

    /// <summary>Gets the call's published track, or null before the server published it.</summary>
    internal LiveKitLocalAudioTrack? PublishedTrack => publishedTrack;

    /// <summary>Gets the log scope of the call's lines.</summary>
    internal LiveKitCallScope LogScope { get; }

    /// <summary>Checks the media options the call shares with every RTP call kind.</summary>
    internal static void ValidateMedia(LiveKitCallOptions options) => ValidateMediaOptions(options);

    /// <summary>Starts the call: publishes its track, and once the room's media is connected, sends on it.</summary>
    internal void Start()
    {
        Transition(CallState.Connecting);
        using (logger.BeginScope(LogScope))
        {
            setup = SetupAsync(ending);
            worker = RunWorkerAsync(ending);
        }
    }

    // ---- from the room's loop: never block ----

    internal void OnTrackSubscribed(LiveKitRemoteAudioTrack track) => Post(new TrackSubscribedInput(track));

    internal void OnTrackUnsubscribed(LiveKitRemoteAudioTrack track, LiveKitTrackEndReason reason) => Post(new TrackUnsubscribedInput(track, reason));

    internal void OnParticipantChanged(LiveKitParticipant changed)
    {
        participant = changed;
        lock (legGate)
        {
            legPresent = true;
        }

        Post(new ParticipantChangedInput(changed));
    }

    internal void OnTrackRefused(LiveKitTrackInfo track, LiveKitTrackRefusal refusal)
    {
        Volatile.Write(ref trackRefusal, (int)refusal);
        using (logger.BeginScope(LogScope))
        {
            LiveKitAudioLog.CallTrackRefused(logger, Id, track.Sid, track.Encryption);
        }
    }

    internal void OnSubscriptionFailed(string trackSid, LiveKitSubscriptionError error)
    {
        using (logger.BeginScope(LogScope))
        {
            LiveKitAudioLog.CallSubscriptionFailed(logger, Id, trackSid, error);
        }
    }

    internal void SetSpeaking(bool active) => speaking = active;

    internal void SetQuality(LiveKitConnectionQuality value) => Volatile.Write(ref quality, (int)value);

    internal void OnRoomRecovering()
    {
        recovering = true;
        if (State == CallState.Connected)
        {
            Transition(CallState.Disconnected);
        }
    }

    /// <summary>The room's media went down (outbound audio is dropped and counted) or came back (it flows again).</summary>
    internal void OnMediaStateChanged(bool up)
    {
        mediaUp = up;
        Post(new MediaChangedInput(up));
    }

    /// <summary>The room rejoined and published the call's track again on a new m-line: sending moves to it.</summary>
    internal void OnTrackRepublished(LiveKitLocalAudioTrack track) => Post(new TrackRepublishedInput(track));

    /// <summary>
    /// The room recovered its session. The call is connected again on its worker, after the inputs posted before this one:
    /// after a full rejoin the room reports the call's track published again first, so the call already sends on the new
    /// m-line when it says it is connected.
    /// </summary>
    internal void OnRoomRecovered() => Post(new RecoveredInput());

    private void ConnectAfterRecovery()
    {
        recovering = false;
        if (State == CallState.Disconnected)
        {
            Transition(CallState.Connected);
        }
    }

    /// <summary>
    /// The participant left the room: the call ends as the ending table says, or as transferred after a completed transfer;
    /// while a transfer is in progress the ending waits for its outcome.
    /// </summary>
    internal void OnParticipantLeft(LiveKitCallEnding ending, string message)
    {
        bool transferred;
        lock (legGate)
        {
            legGone = true;
            switch (transferState)
            {
                case Transferred:
                    transferred = true;
                    break;
                case Transferring:
                    pendingEnding = ending;
                    pendingMessage = message;
                    return;
                default:
                    transferred = false;
                    break;
            }
        }

        if (transferred)
        {
            _ = HangUpAsync(CallEnd.Transferred);
        }
        else
        {
            EndWith(ending, message);
        }
    }

    /// <summary>The room was deleted or closed: the participant is gone with it, so nothing is left to remove.</summary>
    internal void OnRoomGone()
    {
        lock (legGate)
        {
            legGone = true;
        }
    }

    /// <summary>
    /// LiveKit SIP created this dialed call's phone leg. When the call already ended on this side, the leg is removed at once
    /// (the call was hung up while it was being placed).
    /// </summary>
    internal void OnLegCreated()
    {
        bool remove;
        lock (legGate)
        {
            legPresent = true;
            remove = closed && ClaimLegRemoval();
        }

        if (remove)
        {
            _ = RemoveLegAsync();
        }
    }

    /// <summary>Gets a value indicating whether the call has ended on this side (its closing started).</summary>
    internal bool HasEnded
    {
        get
        {
            lock (legGate)
            {
                return closed;
            }
        }
    }

    /// <summary>Fails a dialed call that LiveKit could not place, or that was not answered in time.</summary>
    internal void FailDial(CallFailure failure, string message) => Fail(failure, message);

    /// <summary>Ends the call as the room says: a failure, or a hang-up with the given end.</summary>
    internal void EndWith(LiveKitCallEnding ending, string message)
    {
        if (ending.Failure is { } failure)
        {
            Fail(failure, message);
        }
        else
        {
            _ = HangUpAsync(ending.End);
        }
    }

    /// <summary>Stops the call's media, then releases it from the room: its track is unpublished and the participant unsubscribed.</summary>
    protected override async ValueTask OnClosingAsync()
    {
        using IDisposable? scope = logger.BeginScope(LogScope);
        EndDataReaders();
        await lifetime.CancelAsync().ConfigureAwait(false);
        inputs.Writer.TryComplete();
        await setup.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await worker.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        if (DetachSession() is { } sending)
        {
            await sending.DisposeAsync().ConfigureAwait(false);
        }

        await StopInboundAsync().ConfigureAwait(false);
        bool remove;
        lock (legGate)
        {
            closed = true;
            remove = ClaimLegRemoval();
        }

        if (remove)
        {
            await RemoveLegAsync().ConfigureAwait(false);
        }

        await room.ReleaseAsync(this).ConfigureAwait(false);
        lifetime.Dispose();
    }

    /// <summary>
    /// Claims removing the phone leg when the call ended on this side while the SIP participant is still in the room (caller
    /// holds the leg gate): not after it left, the room went away, or a transfer took the call.
    /// </summary>
    private bool ClaimLegRemoval()
    {
        if (legRemovalClaimed || !legPresent || legGone || End == CallEnd.Transferred || transferState == Transferred ||
            !room.RemovesSipLegs || (participant.Kind != LiveKitParticipantKind.Sip && Direction != CallDirection.Outbound))
        {
            return false;
        }

        legRemovalClaimed = true;
        return true;
    }

    /// <summary>Removes the SIP participant through the server API, which hangs up its phone leg. Never throws.</summary>
    private async Task RemoveLegAsync()
    {
        string identity = participant.Identity;
        using IDisposable? scope = logger.BeginScope(LogScope);
        try
        {
            await room.Server!.RemoveParticipantAsync(room.Name, identity, CancellationToken.None).ConfigureAwait(false);
            LiveKitAudioLog.SipLegRemoved(logger, Id, identity);
        }
        catch (LiveKitServerException exception) when (exception.IsNotFound)
        {
            // The participant left on its own meanwhile.
        }
        catch (LiveKitServerException exception)
        {
            LiveKitAudioLog.SipLegRemoveFailed(logger, Id, identity, LiveKitServerException.CodeName(exception.Code), exception.ServerMessage);
        }
        catch (ObjectDisposedException exception)
        {
            LiveKitAudioLog.SipLegRemoveFailed(logger, Id, identity, "disposed", exception.Message);
        }
    }

    /// <summary>A transfer failed or was abandoned: a leave that arrived meanwhile ends the call now.</summary>
    private void EndTransferAttempt()
    {
        LiveKitCallEnding? ending;
        string? message;
        lock (legGate)
        {
            transferState = NoTransfer;
            ending = pendingEnding;
            message = pendingMessage;
            pendingEnding = null;
            pendingMessage = null;
        }

        if (ending is { } left)
        {
            EndWith(left, message ?? "The participant left the room.");
        }
    }

    /// <summary>The REFER target of a transfer: a URI as given, or a telephone number as a <c>tel:</c> URI.</summary>
    internal static string TransferTarget(string target)
    {
        if (target.StartsWith("tel:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("sip:", StringComparison.OrdinalIgnoreCase) ||
            target.StartsWith("sips:", StringComparison.OrdinalIgnoreCase))
        {
            if (target.Length <= target.IndexOf(':') + 1 || target.Any(char.IsWhiteSpace))
            {
                throw new ArgumentException($"'{target}' is not a usable transfer target.", nameof(target));
            }

            return target;
        }

        if (LiveKitMedia.E164(target) is { } number)
        {
            return "tel:" + number;
        }

        throw new ArgumentException($"'{target}' is neither a telephone number nor a tel:, sip: or sips: URI.", nameof(target));
    }

    private void Post(CallInput input)
    {
        if (!inputs.Writer.TryWrite(input) && !IsClosing)
        {
            // The worker is behind by a full queue; the input waits for room rather than being lost.
            _ = inputs.Writer.WriteAsync(input).AsTask().ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
        }
    }

    /// <summary>Publishes the call's track, waits for the room's media, and starts sending: the call is then connected.</summary>
    private async Task SetupAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        LiveKitParticipant who = participant;
        try
        {
            LiveKitLocalAudioTrack track;
            using (Activity? activity = StartPublishActivity())
            {
                track = await room.Membership.PublishAudioTrackAsync(new LiveKitAudioTrackOptions
                {
                    Cid = Cid,
                    Name = LiveKitMedia.TrackName(who.Identity),
                    Source = LiveKitTrackSource.Microphone,
                    Dtx = options.Dtx
                }, cancellationToken).ConfigureAwait(false);
                activity?.SetTag("livekit.track.sid", track.Sid);
            }

            publishedTrack = track;
            LiveKitAudioLog.CallTrackPublished(logger, Id, track.Cid, track.Sid, track.Mid);
            await room.Membership.WaitForMediaConnectedAsync(cancellationToken).ConfigureAwait(false);
            await outboundGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // A rejoin may be publishing the track again on a new m-line: it then starts sending once that is negotiated.
                if (track.Transceiver.Negotiation is null)
                {
                    awaitingRepublish = true;
                    return;
                }

                await StartSendingOnAsync(track, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                outboundGate.Release();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (room.Membership.Disconnect is not null)
        {
            // The membership ended under the call; the room ends every call as the ending table says.
        }
        catch (Exception exception) when (!IsClosing)
        {
            CallFailure failure = exception switch
            {
                CallException call => call.Reason,
                LiveKitRequestException => CallFailure.NotAcceptable,
                TimeoutException => CallFailure.ConnectionLost,
                _ => CallFailure.InvalidState
            };
            LiveKitAudioLog.CallSetupFailed(logger, Id, failure, exception);
            Fail(failure, "The call's track could not start: " + exception.Message);
        }
        catch (Exception)
        {
            // The call is closing; its closing releases whatever was published.
        }
    }

    /// <summary>Starts the RTP session that sends the call's outbound audio on a send-only m-line of the room.</summary>
    private async Task<RtpAudioSession> StartSendingAsync(WebRtcTransceiver transceiver, CancellationToken cancellationToken) =>
        await RtpAudioSession.StartAsync(new RtpAudioSessionOptions
        {
            Path = transceiver.Stream,
            Keying = RtpKeying.ProtectedByPath,
            LocalSsrc = transceiver.LocalSsrc,
            MediaMap = CreateMap(transceiver),
            Codecs = room.Codecs,
            RtcpInterval = options.RtcpInterval,
            Pacing = options.Pacing,
            SendPacketTime = LiveKitMedia.PacketTime,
            Dtmf = options.Dtmf,
            Alert = SessionAlertHandler,
            LoggerFactory = room.LoggerFactory
        }, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Starts sending on the track's current m-line and connects the call: the first time from the setup, or after a rejoin
    /// published the track again before the setup could send (caller holds the gate).
    /// </summary>
    private async Task StartSendingOnAsync(LiveKitLocalAudioTrack track, CancellationToken cancellationToken)
    {
        WebRtcTransceiver transceiver = track.Transceiver;
        RtpAudioSession sending = await StartSendingAsync(transceiver, cancellationToken).ConfigureAwait(false);
        if (cancellationToken.IsCancellationRequested)
        {
            await sending.DisposeAsync().ConfigureAwait(false);
            return;
        }

        awaitingRepublish = false;
        SetSession(sending);
        sendingOn = transceiver;
        if (!mediaUp)
        {
            await PauseOutboundAsync(cancellationToken).ConfigureAwait(false);
        }

        sendReady = true;
        TryConnect();
    }

    /// <summary>
    /// Connects the call once it can send (caller holds the gate): an inbound call at once, a dialed call once the phone
    /// answered. The application is heard from then on.
    /// </summary>
    private void TryConnect()
    {
        if (!sendReady || (Direction == CallDirection.Outbound && !answered) || State is not CallState.Connecting)
        {
            return;
        }

        OpenOutbound();
        SetConnected();
        LiveKitAudioLog.CallConnected(logger, Id, participant.Identity);
        if (recovering)
        {
            Transition(CallState.Disconnected);
        }
    }

    /// <summary>Follows a dialed call's <c>sip.callStatus</c>: <c>dialing</c>, <c>ringing</c> and <c>automation</c> keep it connecting; <c>active</c> connects it.</summary>
    private async Task OnDialProgressAsync(LiveKitParticipant changed, CancellationToken cancellationToken)
    {
        string? status = changed.Attribute(LiveKitSipAttributes.CallStatus);
        if (status is null || string.Equals(status, dialStatus, StringComparison.Ordinal))
        {
            return;
        }

        dialStatus = status;
        LiveKitAudioLog.DialStatus(logger, Id, status);
        if (!string.Equals(status, LiveKitSipCallStatus.Active, StringComparison.Ordinal) || answered)
        {
            return;
        }

        answered = true;
        LiveKitAudioLog.DialAnswered(logger, Id);
        await outboundGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TryConnect();
        }
        finally
        {
            outboundGate.Release();
        }
    }

    /// <summary>
    /// Stops the outbound audio while the room's media is down (caller holds the gate): the playbacks pause first, taking
    /// back what the session had queued and not sent, so none of it counts as played; then frames written straight to the
    /// outbound path go to the gap, which drops and counts them.
    /// </summary>
    private async Task PauseOutboundAsync(CancellationToken cancellationToken)
    {
        if (gap is not null)
        {
            return;
        }

        await PauseOutboundAudioForCallKindAsync(cancellationToken).ConfigureAwait(false);
        var next = new LiveKitOutboundGap();
        AttachOutbound(next, next);
        Volatile.Write(ref gap, next);
        LiveKitAudioLog.CallOutboundPaused(logger, Id);
    }

    /// <summary>
    /// Ends the gap once a session sends again (caller holds the gate, the session attached): what was written straight to
    /// the outbound path meanwhile is counted as dropped, and the paused playbacks go on.
    /// </summary>
    private void EndGap()
    {
        if (Volatile.Read(ref gap) is not { } ended)
        {
            return;
        }

        Volatile.Write(ref gap, null);
        ResumeOutboundAudioForCallKind();
        Interlocked.Add(ref droppedOutboundTicks, ended.Dropped.Ticks);
        LiveKitAudioLog.CallOutboundResumed(logger, Id, ended.Dropped.TotalMilliseconds, ended.DroppedFrames);
    }

    private async Task OnMediaChangedAsync(bool up, CancellationToken cancellationToken)
    {
        await outboundGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (Session is not { } running)
            {
                return;
            }

            if (!up)
            {
                await PauseOutboundAsync(cancellationToken).ConfigureAwait(false);
            }
            else if (gap is not null && publishedTrack is { } track && ReferenceEquals(sendingOn, track.Transceiver))
            {
                // The same m-line (a resume): the running session sends again.
                SetSession(running);
                EndGap();
            }
        }
        finally
        {
            outboundGate.Release();
        }
    }

    private async Task OnTrackRepublishedAsync(LiveKitLocalAudioTrack track, CancellationToken cancellationToken)
    {
        await outboundGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            publishedTrack = track;
            if (awaitingRepublish)
            {
                await StartSendingOnAsync(track, cancellationToken).ConfigureAwait(false);
                return;
            }

            if (Session is not { } old || ReferenceEquals(sendingOn, track.Transceiver))
            {
                // Not sending yet: the setup sends on the track's current m-line.
                return;
            }

            RtpAudioSession sending = await StartSendingAsync(track.Transceiver, cancellationToken).ConfigureAwait(false);
            SetSession(sending);
            sendingOn = track.Transceiver;
            EndGap();
            LiveKitAudioLog.CallTrackRepublished(logger, Id, track.Cid, track.Sid, track.Mid);
            await old.DisposeAsync().ConfigureAwait(false);
        }
        catch (CallException exception)
        {
            LiveKitAudioLog.CallSetupFailed(logger, Id, exception.Reason, exception);
            Fail(exception.Reason, "The call's track could not be sent again after the room rejoined: " + exception.Message);
        }
        finally
        {
            outboundGate.Release();
        }
    }

    private Activity? StartPublishActivity()
    {
        ActivityContext setupContext = SetupActivityContext;
        Activity? activity = CallDiagnostics.ActivitySource.StartActivity(
            "livekit.publish",
            ActivityKind.Client,
            parentContext: default,
            links: setupContext == default ? null : [new ActivityLink(setupContext)]);
        if (activity is not null)
        {
            activity.SetTag("hpd.call.id", Id);
            activity.SetTag("hpd.call.route", Route);
            activity.SetTag("livekit.room", room.Name);
            activity.SetTag("livekit.track.cid", Cid);
        }

        return activity;
    }

    /// <summary>Processes the room's inputs in order: the participant's tracks and changes.</summary>
    private async Task RunWorkerAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        try
        {
            await foreach (CallInput input in inputs.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                switch (input)
                {
                    case TrackSubscribedInput subscribed:
                        await AttachAsync(subscribed.Track, cancellationToken).ConfigureAwait(false);
                        break;
                    case TrackUnsubscribedInput unsubscribed:
                        await DetachAsync(unsubscribed.Track, unsubscribed.Reason, cancellationToken).ConfigureAwait(false);
                        break;
                    case ParticipantChangedInput changed:
                        if (Direction == CallDirection.Outbound)
                        {
                            await OnDialProgressAsync(changed.Participant, cancellationToken).ConfigureAwait(false);
                        }

                        RaiseParticipantChanged(changed.Participant);
                        break;
                    case MediaChangedInput media:
                        await OnMediaChangedAsync(media.Up, cancellationToken).ConfigureAwait(false);
                        break;
                    case TrackRepublishedInput republished:
                        await OnTrackRepublishedAsync(republished.Track, cancellationToken).ConfigureAwait(false);
                        break;
                    case RecoveredInput:
                        ConnectAfterRecovery();
                        break;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Starts receiving the participant's microphone track, unless one is already received (the first one is used).</summary>
    private async Task AttachAsync(LiveKitRemoteAudioTrack track, CancellationToken cancellationToken)
    {
        if (inboundTrack is not null || track.Info.Source != LiveKitTrackSource.Microphone || track.Transceiver.IsStopped)
        {
            return;
        }

        RtpAudioMediaMap map;
        try
        {
            map = CreateMap(track.Transceiver);
        }
        catch (CallException exception)
        {
            LiveKitAudioLog.CallSetupFailed(logger, Id, exception.Reason, exception);
            return;
        }

        RtpAudioSession receiving;
        try
        {
            receiving = await RtpAudioSession.StartAsync(new RtpAudioSessionOptions
            {
                Path = track.Stream,
                Keying = RtpKeying.ProtectedByPath,
                LocalSsrc = track.Transceiver.LocalSsrc,
                MediaMap = map,
                Codecs = room.Codecs,
                RtcpInterval = options.RtcpInterval,
                InboundAudioSink = SessionInboundAudioSink,
                JitterBuffer = options.JitterBuffer,
                Dtmf = options.Dtmf,
                LoggerFactory = room.LoggerFactory
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }

        if (cancellationToken.IsCancellationRequested)
        {
            await receiving.DisposeAsync().ConfigureAwait(false);
            return;
        }

        Volatile.Write(ref inbound, receiving);
        inboundTrack = track;
        LiveKitAudioLog.CallAudioStarted(logger, Id, track.TrackSid, track.Mid);
    }

    /// <summary>Stops receiving a track that stopped arriving, and receives another microphone track of the participant if one arrives.</summary>
    private async Task DetachAsync(LiveKitRemoteAudioTrack track, LiveKitTrackEndReason reason, CancellationToken cancellationToken)
    {
        if (inboundTrack is not { } current ||
            !string.Equals(current.TrackSid, track.TrackSid, StringComparison.Ordinal) ||
            !string.Equals(current.Mid, track.Mid, StringComparison.Ordinal))
        {
            return;
        }

        LiveKitAudioLog.CallAudioStopped(logger, Id, track.TrackSid, reason);
        await StopInboundAsync().ConfigureAwait(false);
        foreach (LiveKitRemoteAudioTrack other in room.RemoteTracksOf(participant.Identity))
        {
            if (!string.Equals(other.TrackSid, track.TrackSid, StringComparison.Ordinal) || !string.Equals(other.Mid, track.Mid, StringComparison.Ordinal))
            {
                await AttachAsync(other, cancellationToken).ConfigureAwait(false);
                if (inboundTrack is not null)
                {
                    break;
                }
            }
        }
    }

    private async Task StopInboundAsync()
    {
        RtpAudioSession? receiving = Interlocked.Exchange(ref inbound, null);
        inboundTrack = null;
        if (receiving is null)
        {
            return;
        }

        Interlocked.Add(ref receivedBefore, receiving.ReceivedRtpPackets);
        Interlocked.Add(ref droppedBefore, receiving.DroppedRtpPackets);
        Interlocked.Add(ref lostBefore, receiving.LostRtpPackets);
        await receiving.DisposeAsync().ConfigureAwait(false);
    }

    private void RaiseParticipantChanged(LiveKitParticipant changed)
    {
        if (ParticipantChanged is not { } handlers)
        {
            return;
        }

        foreach (Action<LiveKitParticipant> handler in handlers.GetInvocationList().Cast<Action<LiveKitParticipant>>())
        {
            try
            {
                handler(changed);
            }
            catch (Exception exception)
            {
                LiveKitAudioLog.ParticipantChangedHandlerFailed(logger, Id, exception);
            }
        }
    }

    /// <summary>The media map of a transceiver's latest negotiation (RFC 3264 section 6.1: receive with the local section, send with the remote one).</summary>
    private static RtpAudioMediaMap CreateMap(WebRtcTransceiver transceiver)
    {
        if (transceiver.Negotiation is not { } negotiated ||
            RtpAudioMediaMap.TryCreate(
                negotiated.LocalSection,
                negotiated.RemoteSection,
                negotiated.LocalRole == WebRtcNegotiationRole.Answerer ? RtpAudioNegotiationRole.Answerer : RtpAudioNegotiationRole.Offerer,
                negotiated.Direction,
                transceiver.Mid,
                negotiated.Generation,
                null,
                out RtpAudioMediaMap? created) != RtpAudioMediaMapStatus.Success ||
            created is null)
        {
            throw new CallException(CallFailure.NoCommonCodec, $"The negotiated audio of m-line {transceiver.Mid} has no usable codec.");
        }

        return created;
    }

    private abstract record CallInput;

    private sealed record TrackSubscribedInput(LiveKitRemoteAudioTrack Track) : CallInput;

    private sealed record TrackUnsubscribedInput(LiveKitRemoteAudioTrack Track, LiveKitTrackEndReason Reason) : CallInput;

    private sealed record ParticipantChangedInput(LiveKitParticipant Participant) : CallInput;

    private sealed record MediaChangedInput(bool Up) : CallInput;

    private sealed record TrackRepublishedInput(LiveKitLocalAudioTrack Track) : CallInput;

    private sealed record RecoveredInput : CallInput;
}
