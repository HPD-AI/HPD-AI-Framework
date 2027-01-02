using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using HPD.Calls;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.RtpTransport;
using HPD.Media.Congestion;
using HPD.Media.LiveKit;
using HPD.Media.Rtp.Audio;
using HPD.Video.Pipeline;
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
/// nothing: no silence is made up. The first microphone track is used.
/// </para>
/// <para>
/// <b>The screen's sound</b> (<see cref="Call.ScreenAudio"/>) goes with video, unless
/// <see cref="RtpVideoOptions.ScreenAudio"/> turns it off: 48 kHz stereo, encoded as music. The participant's screen-share
/// audio track is received into it, apart from the voice. It is published with the first write, up to 1 s being held until
/// the server has the track. A server that does not allow it, or takes it back, ends
/// <see cref="CallAudioState.CanSend"/> of that audio and nothing else. It shares a stream with the screen, which a browser
/// holds in step under the same condition as voice and camera.
/// </para>
/// <para>
/// <b>Video</b> (<see cref="LiveKitCallOptions.Video"/>). <see cref="Call.Video"/> receives the participant's camera and
/// <see cref="Call.Screen"/> their screen share, the first track of each; while the participant has muted it,
/// <see cref="CallVideoState.CanReceive"/> is false. What <see cref="CallVideo.ReceiveRequest"/> asks for, and whether
/// anyone reads, goes to the server as the track's settings. A picture the call sends is published when its first frame is
/// written, and never before, in the sizes of that frame (up to three; a screen up to two), and is published again as a new
/// track when what is written has outgrown them for 2 s. The sizes nobody watches are not sent, and
/// <see cref="CallVideoState.SendPause"/> is <see cref="VideoPause.NotWatched"/> when nobody watches any. Voice and camera
/// have the same stream name. A browser keeps them in
/// step only when the room was created with <c>sync_streams</c> (<see cref="LiveKitCreateRoom.SyncStreams"/>), which is off
/// by default, holds for those who join later, is not used for Firefox, and makes the server negotiate for each new track.
/// The received voice and picture have <c>CaptureTime</c> on one line in such a room only, since the server otherwise gives
/// each track a CNAME of its own.
/// </para>
/// <para>
/// Outbound audio is Opus at 48 kHz in 20 ms packets, paced in real time; <see cref="CallAudio.Playback"/> reports what was
/// sent (<see cref="AudioPlaybackAccuracy.Sent"/>) and <see cref="CallAudio.ClearAsync"/> clears only this call.
/// Each packet carries its audio level (RFC 6464), measured before encoding, which the server uses for active speakers.
/// </para>
/// <para>
/// Hanging up unpublishes the call's tracks and unsubscribes the participant's; the participant stays in the room. While the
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
public sealed class LiveKitCall : RtpCall, ILiveKitPublisherHost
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
    private readonly LiveKitPublisher publisher;
    private readonly LiveKitPublisher.LiveKitAudioPublication voice;
    private readonly LiveKitCallVideo? camera;
    private readonly LiveKitCallVideo? screen;
    private readonly LiveKitPublisher.LiveKitScreenAudio? screenSound;

    // A timeline takes the sources of one canonical name, and a screen and its sound have their own: they are a stream
    // apart from voice and camera. Both timelines count from when the call connected.
    private readonly RtpCaptureTimeline screenTimeline;
    private volatile bool speaking;
    private volatile bool recovering;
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

    // ---- worker state: touched only by the input worker ----
    private readonly InboundAudio voiceIn;
    private readonly InboundAudio? screenSoundIn;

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
        Voice.Route.CreateEndpoints(LiveKitMedia.EndpointFormat, canReceive: true, canSend: true);
        publisher = new LiveKitPublisher(room, options, this, ending, logger);
        voice = publisher.CreateAudio(Voice, Cid, options.Audio.Encoding, options.Dtmf, OnSendReady, FailPublishing);
        screenTimeline = new RtpCaptureTimeline(TimeProvider);
        voiceIn = new InboundAudio(Voice, LiveKitTrackSource.Microphone);
        if (LiveKitMedia.VideoOf(options) is { } video)
        {
            var budget = new RtpVideoBudget(video.MaxBitrate);
            string name = LiveKitMedia.TrackName(participant.Identity);
            camera = publisher.CreateVideo(
                SupportVideo(Video, video.InboundFrameCapacity), video, RtpVideoRole.Camera, budget,
                (LiveKitMedia.TrackCid("camera:" + id), LiveKitMedia.TrackCid("camera2:" + id)), name, Cid,
                changed => Post(new WantedChangedInput(changed)));

            // A screen has a stream of its own: it is not held in step with the voice.
            string screenCid = LiveKitMedia.TrackCid("screen:" + id);
            screen = publisher.CreateVideo(
                SupportVideo(Screen, video.InboundFrameCapacity), video, RtpVideoRole.Screen, budget,
                (screenCid, LiveKitMedia.TrackCid("screen2:" + id)), name, screenCid,
                changed => Post(new WantedChangedInput(changed)));

            if (video.ScreenAudio is { } sound)
            {
                // Nothing of it passes the voice's sink or its detector of phone keys.
                RtpAudioChannel channel = CreateAudioChannel(ScreenAudio);
                channel.Route.SetInboundOptions(sound.InboundAudioSink, sound.InboundFrameCapacity);
                channel.Route.CreateEndpoints(LiveKitMedia.ScreenEndpointFormat, canReceive: false, canSend: false);
                screenSound = publisher.CreateScreenAudio(channel, LiveKitMedia.TrackCid("screenaudio:" + id), sound.Encoding, name, screenCid);
                screenSoundIn = new InboundAudio(channel, LiveKitTrackSource.ScreenShareAudio);
            }
        }
    }

    /// <inheritdoc />
    protected override TimeProvider TimeProvider => room.TimeProvider;

    /// <summary>
    /// Gets the kinds of media the call carries: <see cref="CallMediaKinds.Audio"/>, and <see cref="CallMediaKinds.Video"/>
    /// when the room's calls have <see cref="LiveKitCallOptions.Video"/>.
    /// </summary>
    public override CallMediaKinds Media => LiveKitMedia.KindsOf(options);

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
    /// Gets the round-trip time to the server from the RTCP of the call's published track, and the room's bandwidth estimate.
    /// </summary>
    public override CallStatistics Statistics
    {
        get
        {
            AudioPipeline? receiving = Voice.ReceivingPipeline;
            AudioPipeline? sending = Voice.Pipeline;

            // The estimate is the room's: one peer connection carries every call in the room, so every call reports the same one. LiveKit
            // negotiates congestion feedback for video only, so on an audio-only room the state stays NoFeedback and the target is only the
            // start rate: the available rate is then null.
            RtpBandwidthEstimate? bandwidth = room.Membership.Bandwidth;
            return new CallStatistics
            {
                RoundTripTime = sending?.RoundTripTime ?? receiving?.RoundTripTime,
                TargetBitrate = bandwidth?.TargetBitrate,
                AvailableBitrate = bandwidth is { State: not BandwidthState.NoFeedback } measured ? measured.TargetBitrate : null
            };
        }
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

    /// <summary>Gets the client track id of the call's sound.</summary>
    internal string Cid { get; }

    /// <summary>Gets the client track ids of every track the call may publish: its sound and, with video, its pictures.</summary>
    internal IReadOnlyList<string> Cids => publisher.Cids;

    /// <summary>
    /// Gets the outbound audio dropped because the room's media was down (sessions being recovered), across every gap so
    /// far; the playback timeline reports it as not played.
    /// </summary>
    internal TimeSpan OutboundAudioDropped => voice.OutboundDropped;

    /// <summary>Gets the call's published sound track, or null before the server published it.</summary>
    internal LiveKitLocalTrack? PublishedTrack => voice.Track;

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

    internal void OnTrackSubscribed(LiveKitRemoteTrack track) => Post(new TrackSubscribedInput(track));

    internal void OnTrackUnsubscribed(LiveKitRemoteTrack track, LiveKitTrackEndReason reason) => Post(new TrackUnsubscribedInput(track, reason));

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
        if (track.Type == LiveKitTrackType.Audio && track.Source != LiveKitTrackSource.ScreenShareAudio)
        {
            Volatile.Write(ref trackRefusal, (int)refusal);
        }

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
        publisher.SetMediaUp(up);
        Post(new MediaChangedInput(up));
    }

    /// <summary>The participant muted or unmuted a track.</summary>
    internal void OnTrackMuted(LiveKitRemoteTrack track) => Post(new TrackMutedInput(track));

    /// <summary>The server holds a track back, or sends it again.</summary>
    internal void OnStreamState(string trackSid, bool paused) => Post(new StreamStateInput(trackSid, paused));

    /// <summary>The server took back one of the call's tracks: a picture or the screen's sound stops being sent, the voice ends the call.</summary>
    internal void OnTrackUnpublishedByServer(LiveKitLocalTrack track)
    {
        if (!publisher.OnUnpublished(track.Cid))
        {
            _ = HangUpAsync(CallEnd.RemoteHungUp);
        }
    }

    /// <summary>The server asks for something of one of the call's published tracks, or for nothing.</summary>
    internal void OnTrackWatchedChanged(LiveKitLocalTrack track) => publisher.OnWatchedChanged(track);

    /// <summary>The room rejoined and published one of the call's tracks again on a new m-line: sending moves to it.</summary>
    internal void OnTrackRepublished(LiveKitLocalTrack track) => Post(new TrackRepublishedInput(track));

    /// <summary>A viewer needs a picture of the call in its backup codec: it is sent in that as well.</summary>
    internal void OnBackupStarted(LiveKitLocalTrack track) => Post(new BackupStartedInput(track));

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
        await publisher.DisposeLaterPublicationsAsync().ConfigureAwait(false);

        if (Voice.DetachPipeline() is { } sending)
        {
            await sending.DisposeAsync().ConfigureAwait(false);
        }

        await StopInboundAsync(voiceIn).ConfigureAwait(false);
        if (screenSoundIn is not null)
        {
            await StopInboundAsync(screenSoundIn).ConfigureAwait(false);
        }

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

    /// <summary>Publishes the call's sound, waits for the room's media, and starts sending: the call is then connected.</summary>
    private async Task SetupAsync(CancellationToken cancellationToken)
    {
        await Task.Yield();
        LiveKitParticipant who = participant;
        try
        {
            using Activity? activity = StartPublishActivity();
            await voice.PublishAsync(new LiveKitTrackOptions
            {
                Cid = Cid,
                Name = LiveKitMedia.TrackName(who.Identity),
                Source = LiveKitTrackSource.Microphone,
                Dtx = options.Dtx,

                // With a camera the voice names its stream, which the picture shares.
                StreamId = camera is null ? null : Cid
            }, cancellationToken).ConfigureAwait(false);
            activity?.SetTag("livekit.track.sid", voice.Track?.Sid);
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

    LiveKitCallScope ILiveKitPublisherHost.LogScope => LogScope;

    bool ILiveKitPublisherHost.IsClosing => IsClosing;

    RtpCaptureTimeline ILiveKitPublisherHost.Timeline => CaptureTimeline;

    RtpCaptureTimeline ILiveKitPublisherHost.ScreenTimeline => screenTimeline;

    private void OnSendReady()
    {
        sendReady = true;
        TryConnect();
    }

    private void FailPublishing(CallFailure failure, string message) => Fail(failure, message);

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

        CaptureTimeline.Connected();
        screenTimeline.Connected();
        Voice.Route.OpenOutbound();
        screenSound?.Start();
        SetConnected();
        camera?.Channel.Start();
        screen?.Channel.Start();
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
        await publisher.UnderGateAsync(TryConnect, cancellationToken).ConfigureAwait(false);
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
                        camera?.Channel.SetMediaUp(media.Up);
                        screen?.Channel.SetMediaUp(media.Up);
                        await publisher.OnMediaChangedAsync(media.Up, cancellationToken).ConfigureAwait(false);
                        break;
                    case TrackMutedInput muted:
                        if (IsCurrent(muted.Track, out LiveKitCallVideo? silenced))
                        {
                            await ReceiveAsync(silenced, muted.Track).ConfigureAwait(false);
                        }

                        break;
                    case WantedChangedInput wish:
                        await SendSettingsAsync(wish.Video, cancellationToken).ConfigureAwait(false);
                        break;
                    case StreamStateInput stream:
                        foreach (LiveKitCallVideo? video in new[] { camera, screen })
                        {
                            if (string.Equals(video?.Track?.TrackSid, stream.TrackSid, StringComparison.Ordinal))
                            {
                                video!.SetServerHeld(stream.Paused);
                            }
                        }

                        break;
                    case TrackRepublishedInput republished:
                        await publisher.OnRepublishedAsync(republished.Track, cancellationToken).ConfigureAwait(false);
                        break;
                    case BackupStartedInput started:
                        await publisher.OnBackupStartedAsync(started.Track, cancellationToken).ConfigureAwait(false);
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

    /// <summary>Starts receiving a track of the participant, unless one of its source is already received (the first one is used).</summary>
    private async Task AttachAsync(LiveKitRemoteTrack track, CancellationToken cancellationToken)
    {
        if (track.Kind == LiveKitTrackType.Video)
        {
            if (VideoFor(track.Info.Source) is { Track: null } video && !track.Transceiver.IsStopped)
            {
                await ReceiveAsync(video, track).ConfigureAwait(false);
                await SendSettingsAsync(video, cancellationToken).ConfigureAwait(false);
            }

            return;
        }

        InboundAudio? inbound = InboundFor(track.Info.Source);
        if (inbound is null || inbound.Track is not null || track.Transceiver.IsStopped)
        {
            return;
        }

        RtpAudioMediaMap map;
        try
        {
            map = LiveKitMedia.CreateAudioMap(track.Transceiver);
        }
        catch (CallException exception)
        {
            LiveKitAudioLog.CallSetupFailed(logger, Id, exception.Reason, exception);
            return;
        }

        AudioPipeline receiving = AudioPipeline.Start(new AudioPipelineOptions
        {
            Receivers = [track.Receiver],
            MediaMap = map,
            Codecs = room.Codecs,
            InboundAudioSink = inbound.Channel.InboundSink,
            JitterBuffer = options.JitterBuffer,
            Dtmf = options.Dtmf,
            CaptureTimeline = inbound == screenSoundIn ? screenTimeline : CaptureTimeline,
            LoggerFactory = room.LoggerFactory
        });

        if (cancellationToken.IsCancellationRequested)
        {
            await receiving.DisposeAsync().ConfigureAwait(false);
            return;
        }

        inbound.Channel.SetReceivingPipeline(receiving);
        inbound.Track = track;
        if (inbound == screenSoundIn)
        {
            screenSound!.SetReceiving(true);
        }

        LiveKitAudioLog.CallAudioStarted(logger, Id, track.TrackSid, track.Mid);
    }

    /// <summary>Stops receiving a track that stopped arriving, and receives another of the participant's of the same source if one arrives.</summary>
    private async Task DetachAsync(LiveKitRemoteTrack track, LiveKitTrackEndReason reason, CancellationToken cancellationToken)
    {
        if (track.Kind == LiveKitTrackType.Video)
        {
            if (IsCurrent(track, out LiveKitCallVideo? video))
            {
                await video.ReceiveAsync(null, null).ConfigureAwait(false);
                foreach (LiveKitRemoteTrack other in room.RemoteTracksOf(participant.Identity))
                {
                    if (other.Info.Source == video.Source &&
                        (!string.Equals(other.TrackSid, track.TrackSid, StringComparison.Ordinal) || !string.Equals(other.Mid, track.Mid, StringComparison.Ordinal)))
                    {
                        await AttachAsync(other, cancellationToken).ConfigureAwait(false);
                    }
                }
            }

            return;
        }

        InboundAudio? inbound = voiceIn.Receives(track) ? voiceIn : screenSoundIn?.Receives(track) == true ? screenSoundIn : null;
        if (inbound is null)
        {
            return;
        }

        LiveKitAudioLog.CallAudioStopped(logger, Id, track.TrackSid, reason);
        await StopInboundAsync(inbound).ConfigureAwait(false);
        foreach (LiveKitRemoteTrack other in room.RemoteTracksOf(participant.Identity))
        {
            if (!string.Equals(other.TrackSid, track.TrackSid, StringComparison.Ordinal) || !string.Equals(other.Mid, track.Mid, StringComparison.Ordinal))
            {
                await AttachAsync(other, cancellationToken).ConfigureAwait(false);
                if (inbound.Track is not null)
                {
                    break;
                }
            }
        }

        if (inbound.Track is null && inbound == screenSoundIn)
        {
            screenSound!.SetReceiving(false);
        }
    }

    private async Task StopInboundAsync(InboundAudio inbound)
    {
        AudioPipeline? receiving = inbound.Channel.SetReceivingPipeline(null);
        inbound.Track = null;
        if (receiving is null)
        {
            return;
        }

        await receiving.DisposeAsync().ConfigureAwait(false);
    }

    private InboundAudio? InboundFor(LiveKitTrackSource source) =>
        source == voiceIn.Source ? voiceIn : source == screenSoundIn?.Source ? screenSoundIn : null;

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

    private LiveKitCallVideo? VideoFor(LiveKitTrackSource source) => source switch
    {
        LiveKitTrackSource.Camera => camera,
        LiveKitTrackSource.ScreenShare => screen,
        _ => null
    };

    private bool IsCurrent(LiveKitRemoteTrack track, [NotNullWhen(true)] out LiveKitCallVideo? video)
    {
        video = VideoFor(track.Info.Source);
        LiveKitRemoteTrack? current = video?.Track;
        return current is not null && string.Equals(current.TrackSid, track.TrackSid, StringComparison.Ordinal) &&
            string.Equals(current.Mid, track.Mid, StringComparison.Ordinal);
    }

    // Takes the track as it is now; a muted one keeps its place and receives nothing.
    private Task ReceiveAsync(LiveKitCallVideo video, LiveKitRemoteTrack track)
    {
        RtpVideoMediaMap? map = LiveKitMedia.CreateVideoMap(track.Transceiver, previous: null);
        if (map is null)
        {
            LiveKitAudioLog.CallVideoFailed(logger, Id, video.Source,
                new CallException(CallFailure.NoCommonCodec, $"The negotiated video of m-line {track.Mid} has no usable codec."));
            return Task.CompletedTask;
        }

        return video.ReceiveAsync(track, map);
    }

    // Always the newest wish: the room client sends it whole, and no more often than it may.
    private async Task SendSettingsAsync(LiveKitCallVideo video, CancellationToken cancellationToken)
    {
        if (video.Track is not { } track)
        {
            return;
        }

        try
        {
            await room.Membership.SetTrackSettingsAsync(track.TrackSid, video.Settings, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The membership ended; the room ends the call.
        }
    }

    private abstract record CallInput;

    private sealed record TrackSubscribedInput(LiveKitRemoteTrack Track) : CallInput;

    private sealed record TrackUnsubscribedInput(LiveKitRemoteTrack Track, LiveKitTrackEndReason Reason) : CallInput;

    private sealed record ParticipantChangedInput(LiveKitParticipant Participant) : CallInput;

    private sealed record MediaChangedInput(bool Up) : CallInput;

    private sealed record TrackRepublishedInput(LiveKitLocalTrack Track) : CallInput;

    private sealed record BackupStartedInput(LiveKitLocalTrack Track) : CallInput;

    private sealed record RecoveredInput : CallInput;

    private sealed record TrackMutedInput(LiveKitRemoteTrack Track) : CallInput;

    private sealed record WantedChangedInput(LiveKitCallVideo Video) : CallInput;

    private sealed record StreamStateInput(string TrackSid, bool Paused) : CallInput;

    // One audio of the call as it is received: the source it takes, and the participant's track received now.
    private sealed class InboundAudio(RtpAudioChannel channel, LiveKitTrackSource source)
    {
        public RtpAudioChannel Channel => channel;

        public LiveKitTrackSource Source => source;

        public LiveKitRemoteTrack? Track { get; set; }

        public bool Receives(LiveKitRemoteTrack other) =>
            Track is { } current && string.Equals(current.TrackSid, other.TrackSid, StringComparison.Ordinal) &&
            string.Equals(current.Mid, other.Mid, StringComparison.Ordinal);
    }
}
