#nullable enable

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using HPD.Audio.Primitives;
using HPD.Video.Primitives;

namespace HPD.Calls;

/// <summary>The state of a call, named as <c>RTCPeerConnectionState</c> names it.</summary>
public enum CallState
{
    New,
    Connecting,
    Connected,
    Disconnected,
    Failed,
    Closed
}

/// <summary>Which side placed a call.</summary>
public enum CallDirection
{
    /// <summary>The peer placed the call and this side answered it.</summary>
    Inbound,

    /// <summary>This side placed the call.</summary>
    Outbound
}

/// <summary>Why a call operation failed. On the wire each reason is a snake_case string, such as <c>unknown_call</c>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CallFailure>))]
public enum CallFailure
{
    /// <summary>The remote offer could not be parsed or applied.</summary>
    [JsonStringEnumMemberName("offer_rejected")]
    OfferRejected,

    /// <summary>The remote answer could not be parsed or applied.</summary>
    [JsonStringEnumMemberName("answer_rejected")]
    AnswerRejected,

    /// <summary>The peer offered no codec this call accepts.</summary>
    [JsonStringEnumMemberName("no_common_codec")]
    NoCommonCodec,

    /// <summary>ICE found no working candidate pair.</summary>
    [JsonStringEnumMemberName("ice_failed")]
    IceFailed,

    /// <summary>The DTLS-SRTP handshake or the certificate fingerprint check failed.</summary>
    [JsonStringEnumMemberName("dtls_failed")]
    DtlsFailed,

    /// <summary>A renegotiation asked for something a running call cannot change, such as the sending codec.</summary>
    [JsonStringEnumMemberName("renegotiation_rejected")]
    RenegotiationRejected,

    /// <summary>The operation does not fit the call's current state.</summary>
    [JsonStringEnumMemberName("invalid_state")]
    InvalidState,

    /// <summary>A request named a call the host does not have.</summary>
    [JsonStringEnumMemberName("unknown_call")]
    UnknownCall,

    /// <summary>The host already runs as many calls as it allows.</summary>
    [JsonStringEnumMemberName("busy")]
    Busy,

    /// <summary>A signaling request was not valid JSON or lacked a required member.</summary>
    [JsonStringEnumMemberName("invalid_request")]
    InvalidRequest,

    /// <summary>No media arrived from the peer for the call's media timeout; the peer is presumably gone.</summary>
    [JsonStringEnumMemberName("media_timeout")]
    MediaTimeout,

    /// <summary>The called party is busy, as opposed to <see cref="Busy"/>, which means this host is full.</summary>
    [JsonStringEnumMemberName("remote_busy")]
    RemoteBusy,

    /// <summary>Nobody answered before the ringing timeout, or the far end reported that nobody answered.</summary>
    [JsonStringEnumMemberName("no_answer")]
    NoAnswer,

    /// <summary>The called party or its network refused the call.</summary>
    [JsonStringEnumMemberName("declined")]
    Declined,

    /// <summary>The called number or address does not exist.</summary>
    [JsonStringEnumMemberName("not_found")]
    NotFound,

    /// <summary>The call could not be delivered: the destination did not resolve, did not respond, or failed on its side.</summary>
    [JsonStringEnumMemberName("unreachable")]
    Unreachable,

    /// <summary>The peer refused this side's credentials, or asked for credentials this side does not have.</summary>
    [JsonStringEnumMemberName("authentication_failed")]
    AuthenticationFailed,

    /// <summary>The two sides share no media they both accept, including the media encryption.</summary>
    [JsonStringEnumMemberName("not_acceptable")]
    NotAcceptable,

    /// <summary>
    /// The connection to the service that carries the call was lost and could not be recovered, such as a media room
    /// membership that ended because its signaling connection dropped, another client took over the same identity, or the
    /// service disconnected this side. The far end may still be there; the call cannot continue on this side.
    /// </summary>
    [JsonStringEnumMemberName("connection_lost")]
    ConnectionLost,

    /// <summary>The route does not carry a kind of media the call asked for, such as a dial request for video on a route that carries audio only.</summary>
    [JsonStringEnumMemberName("media_not_supported")]
    MediaNotSupported,

    /// <summary>
    /// The RFC 8083 circuit breaker stopped the call's media: the peer's RTCP stopped, the peer received nothing, or the reported loss said the sending rate
    /// was far beyond what a TCP flow would get on the path. The call ends; a new call on the same 5-tuple waits at least the breaker's triggering interval.
    /// </summary>
    [JsonStringEnumMemberName("media_congested")]
    MediaCongested
}

/// <summary>A failed call operation, with the reason.</summary>
public sealed class CallException(CallFailure reason, string message) : Exception(message)
{
    /// <summary>Gets why the operation failed.</summary>
    public CallFailure Reason { get; } = reason;
}

/// <summary>Why a call ended.</summary>
public enum CallEnd
{
    /// <summary>This side hung up: the handler returned, or the call was disposed or hung up.</summary>
    HungUp,

    /// <summary>The peer hung up.</summary>
    RemoteHungUp,

    /// <summary>The call failed; <see cref="Call.Failure"/> says why.</summary>
    Failed,

    /// <summary>The handler threw.</summary>
    HandlerFaulted,

    /// <summary>The host stopped.</summary>
    HostStopped,

    /// <summary>This side refused an incoming call before answering it.</summary>
    Rejected,

    /// <summary>The call left this side through a transfer.</summary>
    Transferred
}

/// <summary>A snapshot of a call's counters that do not belong to one kind of media.</summary>
public readonly record struct CallStatistics
{
    /// <summary>Gets the round-trip time to the peer, or null before it is known.</summary>
    public TimeSpan? RoundTripTime { get; init; }

    /// <summary>
    /// Gets the bit rate the path can carry, for all media together, in bit/s over RTP header, payload and SRTP tag (W3C
    /// <c>availableOutgoingBitrate</c>), or null while it is not measured: before the first congestion feedback arrives, on a
    /// route that negotiates none (SIP, and LiveKit audio, which negotiates it for video only), and on routes with no RTP path.
    /// </summary>
    public long? AvailableBitrate { get; init; }

    /// <summary>
    /// Gets the target bit rate of the call's RTP transport, in bit/s, or null on routes with no RTP transport of the call's
    /// own. Before congestion feedback arrives it is only the transport's start rate (300 kbit/s by default), which measures
    /// nothing: <see cref="AvailableBitrate"/> is null then. A LiveKit call reports the target of its room's one peer
    /// connection, which every call in that room shares, and null while the room has no connected peer.
    /// </summary>
    public long? TargetBitrate { get; init; }

    /// <summary>
    /// Gets the packets the call's transport refused before any media got them: failed authentication, an address latching
    /// does not take media from, no section for the payload type or SSRC. Zero on routes with no transport of the call's own.
    /// </summary>
    public long RefusedPackets { get; init; }
}

/// <summary>A snapshot of a call's audio counters, as <see cref="CallAudio.Statistics"/> returns them.</summary>
public readonly record struct AudioStatistics
{
    /// <summary>Gets the audio packets received and decoded.</summary>
    public long ReceivedPackets { get; init; }

    /// <summary>Gets the audio packets dropped. What the transport refused is in <see cref="CallStatistics.RefusedPackets"/>.</summary>
    public long DroppedPackets { get; init; }

    /// <summary>Gets the packets the network lost, as the receiver's sequence numbers show; zero on routes that carry audio over a reliable connection.</summary>
    public long LostPackets { get; init; }
}

/// <summary>The kinds of media a call or a route carries.</summary>
[Flags]
public enum CallMediaKinds
{
    /// <summary>No media.</summary>
    None = 0,

    /// <summary>Audio.</summary>
    Audio = 1,

    /// <summary>Video.</summary>
    Video = 2
}

/// <summary>The options that apply to the audio of a call.</summary>
public sealed record CallAudioOptions
{
    /// <summary>
    /// Gets a sink that receives decoded inbound frames directly, with no copy and no queue, on the
    /// call's media loop; frames are valid only during the call. When set, <see cref="CallAudio.Inbound"/> is a source
    /// that is already completed and <see cref="CallAudio.ReadAsync"/> throws.
    /// </summary>
    public IAudioFrameViewSink? InboundAudioSink { get; init; }

    /// <summary>Gets how many decoded frames <see cref="CallAudio.Inbound"/> buffers before dropping.</summary>
    public int InboundFrameCapacity { get; init; } = 50;

    /// <summary>
    /// Gets a value indicating whether the call runs a <see cref="DtmfToneDetector"/> on its decoded
    /// inbound audio and delivers the digits it finds to <see cref="CallDtmf.ReadAsync"/> with
    /// <see cref="DtmfSource.InBand"/>. The default is false.
    /// </summary>
    /// <remarks>
    /// Turn it on for peers that send digits only as tones in the audio, such as a PBX trunk with
    /// in-band DTMF. The detector costs CPU on every inbound frame (Goertzel filters on 10 ms
    /// blocks). Many peers send a digit both ways, as tones and as an out-of-band event (RFC 4733
    /// telephone-event or the carrier's own signaling), so an in-band digit is suppressed when the
    /// same digit arrives out-of-band within 200 ms of it (<see cref="DtmfDeduplicator"/>); to give
    /// the out-of-band event that chance, an in-band digit is delivered 200 ms after its tone ends.
    /// Call kinds that carry no decoded inbound audio ignore the setting.
    /// </remarks>
    public bool DetectInBandDtmf { get; init; }
}

/// <summary>
/// Options every call kind shares. Records, so ready-made defaults can be adjusted with
/// <c>with { ... }</c>.
/// </summary>
public abstract record CallOptions
{
    /// <summary>Gets the options of the call's audio. Never null.</summary>
    public CallAudioOptions Audio { get; init; } = new();
}

/// <summary>
/// One call of any kind. <see cref="Audio"/> carries the audio, <see cref="Video"/> and <see cref="Screen"/> the video, and <see cref="Dtmf"/> the DTMF digits;
/// <see cref="State"/> follows the connection; <see cref="HangUpAsync"/> or disposal ends it.
/// <see cref="From"/>, <see cref="To"/>, and <see cref="Route"/> say who the call is between and how it arrived.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="Media"/> says what the call carries. The audio endpoints (<see cref="CallAudio.Inbound"/> and
/// <see cref="CallAudio.Outbound"/>) exist before the call is admitted and stay the same for the whole call, so audio can be
/// wired up front, and so do the video endpoints (<see cref="Video"/>, <see cref="Screen"/>). Await <see cref="WaitForConnectedAsync"/> to know the outcome and <see cref="WaitForEndAsync"/> to know
/// when the call is over.
/// </para>
/// <para>
/// <see cref="ReadStateChangesAsync"/> can be read by any number of readers at once; each starts at
/// the current state and ends after <see cref="CallState.Closed"/>.
/// </para>
/// <para>
/// DTMF travels as RFC 4733 events, in-band tones, SIP INFO, or LiveKit data, so it belongs to the call and not to its audio:
/// <see cref="CallDtmf.ReadAsync"/> delivers the digits the peer presses, to any number of readers, and
/// <see cref="CallDtmf.SendAsync"/> sends digits when the call kind can (<see cref="CallDtmf.CanSend"/>).
/// </para>
/// </remarks>
public abstract partial class Call : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly List<Channel<CallState>> subscribers = [];
    private readonly List<Channel<DtmfEvent>> dtmfSubscribers = [];
    private readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource endedSource = new();
    private CallState current = CallState.New;
    private CallException? failure;
    private CallEnd? end;
    private Task? closing;

    /// <summary>Initializes the call.</summary>
    /// <param name="id">The call id.</param>
    /// <param name="direction">Which side placed the call.</param>
    /// <param name="identity">Who the call is between and the route that carries it; fixed for the life of the call.</param>
    /// <param name="options">The call options.</param>
    /// <exception cref="ArgumentException"><paramref name="id"/> or the identity's route is empty.</exception>
    protected Call(string id, CallDirection direction, CallIdentity identity, CallOptions options)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentException.ThrowIfNullOrEmpty(identity.Route, "identity.Route");
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.Audio);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.Audio.InboundFrameCapacity);
        if (direction is not (CallDirection.Inbound or CallDirection.Outbound))
        {
            throw new ArgumentOutOfRangeException(nameof(direction), direction, "The direction must be Inbound or Outbound.");
        }

        Id = id;
        Direction = direction;
        Route = identity.Route;
        From = identity.From;
        To = identity.To;
        Options = options;
        Audio = new CallAudio(this, options);
        Video = new CallVideo(this);
        Screen = new CallVideo(this);
        Dtmf = new CallDtmf(this);
    }

    /// <summary>Gets the call id.</summary>
    public string Id { get; }

    /// <summary>Gets which side placed the call: <see cref="CallDirection.Inbound"/> when the peer called and this side answered.</summary>
    public CallDirection Direction { get; }

    /// <summary>Gets the caller, whatever the direction, or null when the route does not know it.</summary>
    public CallParty? From { get; }

    /// <summary>Gets the called party, or null when the route does not know it.</summary>
    public CallParty? To { get; }

    /// <summary>
    /// Gets the route that carries the call: <c>webrtc</c>, a carrier name such as <c>twilio</c>, <c>sip:</c> and a trunk name,
    /// or <c>sip</c>.
    /// </summary>
    public string Route { get; }

    /// <summary>
    /// Gets the kinds of media the call carries. Every route carries <see cref="CallMediaKinds.Audio"/>, which is the default;
    /// a route that carries more overrides it.
    /// </summary>
    public virtual CallMediaKinds Media => CallMediaKinds.Audio;

    /// <summary>Gets the audio of the call: its endpoints, playback, and counters. Never null.</summary>
    public CallAudio Audio { get; }

    /// <summary>Gets the camera (or avatar) video of the call. Never null; <see cref="CallVideo.IsSupported"/> says whether the route carries it.</summary>
    public CallVideo Video { get; }

    /// <summary>Gets the screen-share video of the call. Never null; <see cref="CallVideo.IsSupported"/> says whether the route carries it.</summary>
    public CallVideo Screen { get; }

    /// <summary>
    /// Plays a voice and its picture, such as an avatar's, in step: <paramref name="audio"/> to <see cref="Audio"/> as
    /// <see cref="CallAudio.PlayAsync(IAudioSource, CancellationToken)"/> plays it, and the frames of
    /// <paramref name="video"/> to <see cref="Video"/>, each as the audio it belongs to leaves.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A frame's <see cref="VideoFrame.CaptureTime"/> counts from the first audio sample of this call to the method, so every
    /// utterance starts at zero. The frame leaves when that sample does, and its <see cref="VideoFrame.CaptureTime"/> is then
    /// set to the time it leaves, on the machine's monotonic clock. Frames are taken from the source in order as their time
    /// comes; of several that are already due and waiting, only the newest is sent. A later frame without a capture time is
    /// skipped. The audio never waits for the video.
    /// </para>
    /// <para>
    /// When a sample leaves is what the call's <see cref="AudioPlayback.Accuracy"/> says. With
    /// <see cref="AudioPlaybackAccuracy.Sent"/> on RTP (WebRTC) it is when its packet goes to the network, and the receiver
    /// gets voice and picture together. A path that only counts audio as played once it is handed over, or that confirms it
    /// late, gives an estimate: the picture then runs ahead of the voice by what that path still queues, or behind it by what
    /// the confirmation lags.
    /// </para>
    /// <list type="bullet">
    /// <item>A call that cannot send video (no video on its route, or nobody watching): the audio plays and the frames are
    /// read in step and disposed.</item>
    /// <item>A call that cannot send audio but can send video: the picture plays by the machine's clock, the audio is read in
    /// step and dropped, and the result reports that nothing was sent. The same while the outbound path is not open yet.</item>
    /// <item>Video that ends first leaves the last picture; audio that ends first ends the playback, and later frames are not
    /// sent.</item>
    /// <item><see cref="CallAudio.ClearAsync"/>, cancellation and the call's end stop both.
    /// <see cref="CallAudio.PauseAsync"/> holds the picture until <see cref="CallAudio.Resume"/>.</item>
    /// <item>Writes to <see cref="CallVideo.Outbound"/> of <see cref="Video"/> are taken and dropped meanwhile.</item>
    /// </list>
    /// <para>
    /// Every frame read is disposed exactly once; neither source is disposed. The end of the playback cancels the pending
    /// video read and waits up to 100 ms for it. A source that ignores the token is left with that read pending, and a frame
    /// it yields later is disposed. <see cref="IVideoSource.ReadAsync"/> must not block the calling thread: the first read is
    /// made on it. A failure of the video source is thrown once the audio has played. Two playbacks at once are as two of
    /// <see cref="CallAudio.PlayAsync(IAudioSource, CancellationToken)"/>: their audio and frames interleave, so play one at
    /// a time.
    /// </para>
    /// </remarks>
    /// <param name="audio">The voice.</param>
    /// <param name="video">The picture; its frames are read, and disposed, by the playback.</param>
    /// <param name="cancellationToken">Stops both, with <see cref="AudioPlaybackOutcome.Canceled"/>.</param>
    /// <returns>How far the audio got.</returns>
    /// <exception cref="ArgumentException">The first frame has no capture time. No audio was queued when the frame was there at the start; the
    /// audio never waits for one that comes later, and has then played.</exception>
    /// <exception cref="NotSupportedException">The audio's format cannot be converted to the call's.</exception>
    /// <exception cref="CallException">The call has ended, or sends neither audio nor video.</exception>
    public Task<AudioPlaybackResult> PlayAsync(IAudioSource audio, IVideoSource video, CancellationToken cancellationToken = default) =>
        Audio.PlayWithVideoAsync(audio, video, cancellationToken);

    /// <summary>Gets the DTMF of the call: the digits the peer presses and the digits this side sends. Never null.</summary>
    public CallDtmf Dtmf { get; }

    /// <summary>
    /// Gets the context of the call's <c>call.setup</c> span (<see cref="CallDiagnostics.CallSetupActivityName"/>), for
    /// linking the application's own spans to it; default when nothing listened to the span or the call was not admitted
    /// to a host.
    /// </summary>
    public ActivityContext SetupActivityContext { get; internal set; }

    /// <summary>Gets the call state.</summary>
    public CallState State
    {
        get
        {
            lock (gate)
            {
                return current;
            }
        }
    }

    /// <summary>Gets why the call failed, or null.</summary>
    public CallFailure? Failure
    {
        get
        {
            lock (gate)
            {
                return failure?.Reason;
            }
        }
    }

    /// <summary>Gets why the call ended, or null while it runs.</summary>
    public CallEnd? End
    {
        get
        {
            lock (gate)
            {
                return end;
            }
        }
    }

    /// <summary>Gets the counters that do not belong to one kind of media. <see cref="CallAudio.Statistics"/> has the audio counters.</summary>
    public abstract CallStatistics Statistics { get; }

    /// <summary>
    /// Gets the clock <see cref="CallAudio.PlayAsync(IAudioSource, CancellationToken)"/> paces with. <see cref="TimeProvider.System"/> by
    /// default; call kinds with a configurable clock return theirs.
    /// </summary>
    protected virtual TimeProvider TimeProvider => TimeProvider.System;

    /// <summary>Gets a value indicating whether the call kind can send DTMF digits; <see cref="CallDtmf.CanSend"/> returns it.</summary>
    /// <remarks>Call kinds that return true override <see cref="SendDtmfCoreAsync"/> too.</remarks>
    protected virtual bool CanSendDtmfCore => false;

    /// <summary>Gets the options the call was created with.</summary>
    protected CallOptions Options { get; }

    /// <summary>Gets the PCM format of <see cref="CallAudio.Inbound"/> and <see cref="CallAudio.Outbound"/>, or null before <see cref="CreateAudioEndpoints"/>.</summary>
    protected AudioFormat? AudioEndpointFormat => Audio.EndpointFormat;

    /// <summary>
    /// Gets the sink decoded inbound frames go to: the configured sink, or a copy into <see cref="CallAudio.Inbound"/>; either
    /// takes nothing while the call does not receive. Null before <see cref="CreateAudioEndpoints"/>.
    /// </summary>
    protected IAudioFrameViewSink? InboundFrameSink => Audio.InboundFrameSink;

    /// <summary>Gets a value indicating whether the call is ending or has ended.</summary>
    protected bool IsClosing
    {
        get
        {
            lock (gate)
            {
                return closing is not null;
            }
        }
    }

    /// <summary>Gets the audio counters; <see cref="CallAudio.Statistics"/> returns them.</summary>
    /// <returns>The audio counters of the call so far.</returns>
    protected abstract AudioStatistics ReadAudioStatistics();

    // Reached by CallAudio and CallDtmf, which share the call's lock, clock and end signal.
    internal object Gate => gate;

    internal List<Channel<DtmfEvent>> DtmfSubscribers => dtmfSubscribers;

    internal CallState CurrentState => current;

    internal bool IsEnding => IsClosing;

    internal TimeProvider Clock => TimeProvider;

    internal CancellationToken EndedToken => endedSource.Token;

    internal bool DtmfCanSend => CanSendDtmfCore;

    internal ValueTask SendDtmfCoreInternalAsync(ReadOnlyMemory<DtmfDigit> digits, TimeSpan toneDuration, CancellationToken cancellationToken) =>
        SendDtmfCoreAsync(digits, toneDuration, cancellationToken);

    internal AudioStatistics ReadAudioStatisticsInternal() => ReadAudioStatistics();

    /// <summary>
    /// Reads state changes, starting with the current state, until the call closes. Any number of
    /// readers may read at once; each sees every change.
    /// </summary>
    public async IAsyncEnumerable<CallState> ReadStateChangesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Channel<CallState> channel = Channel.CreateUnbounded<CallState>(new UnboundedChannelOptions { SingleReader = true });
        lock (gate)
        {
            channel.Writer.TryWrite(current);
            if (current == CallState.Closed)
            {
                channel.Writer.TryComplete();
            }
            else
            {
                subscribers.Add(channel);
            }
        }

        try
        {
            await foreach (CallState state in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return state;
            }
        }
        finally
        {
            lock (gate)
            {
                subscribers.Remove(channel);
            }
        }
    }


    /// <summary>Waits until the call has connected, or throws a <see cref="CallException"/> saying why it could not.</summary>
    public Task WaitForConnectedAsync(CancellationToken cancellationToken = default) =>
        connected.Task.WaitAsync(cancellationToken);

    /// <summary>Waits until the call has failed or closed.</summary>
    public Task WaitForEndAsync(CancellationToken cancellationToken = default) =>
        ended.Task.WaitAsync(cancellationToken);

    /// <summary>Ends the call: stops media and releases its network resources. Later calls return the same task.</summary>
    /// <param name="reason">
    /// Why the call ends; kept only when the call has no reason yet, and the far side has not ended it already
    /// (<see cref="RemoteEnd"/>).
    /// </param>
    /// <param name="cancellationToken">Not used to stop the teardown, which always completes.</param>
    public ValueTask HangUpAsync(CallEnd reason = CallEnd.HungUp, CancellationToken cancellationToken = default)
    {
        Task task;
        lock (gate)
        {
            end ??= RemoteEnd ?? reason;
            closing ??= CloseAsync();
            task = closing;
        }

        SignalEnding();
        return new ValueTask(task);
    }

    /// <summary>Hangs up with <see cref="CallEnd.HungUp"/>.</summary>
    public ValueTask DisposeAsync() => HangUpAsync();

    /// <summary>
    /// Gets why the far side has ended the call, when it has and the call kind has not yet acted on it; otherwise null. A
    /// hang-up that arrives in that gap, such as the host stopping just after the peer hung up, keeps this reason rather than
    /// its own. It is read under the call's lock: a call kind returns what it has already recorded, and calls nothing else.
    /// </summary>
    protected virtual CallEnd? RemoteEnd => null;

    /// <summary>Stops the kind's media and signaling. Runs once, when the call ends.</summary>
    protected abstract ValueTask OnClosingAsync();

    /// <summary>
    /// Pauses the outbound playbacks for the call kind itself, as <see cref="CallAudio.PauseAsync"/> does, such as
    /// while the call kind's media does not carry the application's audio (a SIP hold). The call kind's pause is separate
    /// from the application's: the playbacks go on once neither holds them. Unlike the application's pause it holds even
    /// with nothing playing, so a playback started meanwhile waits.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting for the outbound path to clear.</param>
    protected ValueTask<AudioPlaybackPause> PauseOutboundAudioForCallKindAsync(CancellationToken cancellationToken = default) =>
        Audio.PauseForCallKindAsync(cancellationToken);

    /// <summary>Ends the call kind's pause (<see cref="PauseOutboundAudioForCallKindAsync"/>).</summary>
    /// <returns>True when the call kind's pause was in effect.</returns>
    protected bool ResumeOutboundAudioForCallKind() => Audio.ResumeForCallKind();

    /// <summary>
    /// Creates <see cref="CallAudio.Inbound"/> and <see cref="CallAudio.Outbound"/> in one PCM format, before the call is admitted.
    /// A call kind calls it from its constructor or factory, before any media is negotiated if need be; the endpoints then
    /// stay for the whole call, whatever media sessions come and go beneath them, and whichever directions run
    /// (<see cref="SetAudioDirections"/>).
    /// </summary>
    /// <param name="pcm">The format both endpoints carry.</param>
    /// <param name="canReceive">Whether the call receives audio at first (<see cref="CallAudio.State"/>).</param>
    /// <param name="canSend">Whether the call sends audio at first.</param>
    /// <exception cref="InvalidOperationException">The endpoints already exist.</exception>
    protected void CreateAudioEndpoints(AudioFormat pcm, bool canReceive, bool canSend) =>
        Audio.CreateEndpoints(pcm, canReceive, canSend);

    /// <summary>
    /// Sets the audio directions the call carries now, as its latest negotiation says (<see cref="CallAudio.State"/>). The
    /// endpoints stay the same objects and stay open. While the call does not receive, the frames that waited are dropped and
    /// a reader waits; while it does not send, what is written is dropped.
    /// </summary>
    /// <param name="canReceive">Whether the peer sends audio now.</param>
    /// <param name="canSend">Whether the peer receives audio now.</param>
    /// <exception cref="InvalidOperationException">The endpoints do not exist yet.</exception>
    protected void SetAudioDirections(bool canReceive, bool canSend) =>
        Audio.SetDirections(canReceive, canSend);

    /// <summary>
    /// Enables one video of the call (<see cref="Video"/> or <see cref="Screen"/>) for a route that carries it and an
    /// application that asked for it, from the call kind's constructor or factory. Both directions are off until
    /// <see cref="CallVideoRoute.SetDirections"/> says otherwise.
    /// </summary>
    /// <param name="video">This call's <see cref="Video"/> or <see cref="Screen"/>.</param>
    /// <param name="inboundFrameCapacity">How many received frames wait for the reader before the oldest is dropped.</param>
    /// <returns>What the call kind drives the video with.</returns>
    /// <exception cref="ArgumentException"><paramref name="video"/> is not a video of this call.</exception>
    /// <exception cref="InvalidOperationException">The video is enabled already, or the call has started.</exception>
    protected CallVideoRoute SupportVideo(CallVideo video, int inboundFrameCapacity = 3)
    {
        ArgumentNullException.ThrowIfNull(video);
        if (!ReferenceEquals(video, Video) && !ReferenceEquals(video, Screen))
        {
            throw new ArgumentException("The video belongs to another call.", nameof(video));
        }

        return video.Support(inboundFrameCapacity);
    }

    /// <summary>
    /// Sets where <see cref="CallAudio.Outbound"/> frames go once the outbound path is open (<see cref="OpenOutbound"/>), or
    /// null to send them nowhere. A later call replaces the target, such as a replacement media session; the gate keeps
    /// its state. While the call does not send, the sink is kept and attached again once it does.
    /// </summary>
    /// <remarks>
    /// <see cref="CallAudio.Playback"/> follows the sink's own playback timeline when it tracks one (<see cref="IAudioPlaybackTracker"/>):
    /// the sink itself, or <paramref name="playback"/> when the sink wraps the tracking sink in a conversion, such as a
    /// resampler. Otherwise audio counts as played once it is handed to the sink. Replacing or detaching the sink resolves
    /// pending marks as <see cref="AudioPlaybackMarkOutcome.Cleared"/>; the timeline continues from what had played.
    /// </remarks>
    /// <param name="sink">The sink, or null.</param>
    /// <param name="playback">The sink that tracks playback behind <paramref name="sink"/>, or null to use <paramref name="sink"/> itself when it tracks playback.</param>
    protected void AttachOutbound(IAudioSink? sink, IAudioPlaybackTracker? playback = null) =>
        Audio.AttachOutbound(sink, playback);

    /// <summary>
    /// Opens the outbound path: from now on <see cref="CallAudio.Outbound"/> frames go to the attached sink. Before it is
    /// called they are dropped, even with a sink attached, so a call kind attaches its media early (for example to
    /// receive early media) and opens the path when the application may be heard: on connect, or when it starts early
    /// media on purpose. Opening an open path does nothing.
    /// </summary>
    protected void OpenOutbound() => Audio.OpenOutbound();

    /// <summary>Marks the call connected and completes <see cref="WaitForConnectedAsync"/>.</summary>
    protected void SetConnected()
    {
        Transition(CallState.Connected);
        connected.TrySetResult();
    }

    /// <summary>Records a failure, moves to <see cref="CallState.Failed"/>, and fails <see cref="WaitForConnectedAsync"/>.</summary>
    protected void Fail(CallFailure reason, string message)
    {
        CallException recorded;
        lock (gate)
        {
            recorded = failure ??= new CallException(reason, message);
            end ??= CallEnd.Failed;
        }

        Transition(CallState.Failed);
        connected.TrySetException(recorded);
        _ = connected.Task.Exception;
    }

    /// <summary>Moves to a new state. Nothing leaves <see cref="CallState.Closed"/>, and <see cref="CallState.Failed"/> leads only there.</summary>
    protected void Transition(CallState next)
    {
        Channel<CallState>[] targets;
        Channel<DtmfEvent>[] dtmfTargets = [];
        lock (gate)
        {
            if (current == next || current is CallState.Closed ||
                (current is CallState.Failed && next is not CallState.Closed))
            {
                return;
            }

            current = next;
            targets = [.. subscribers];
            if (next == CallState.Closed)
            {
                subscribers.Clear();
                dtmfTargets = [.. dtmfSubscribers];
                dtmfSubscribers.Clear();
            }
        }

        foreach (Channel<DtmfEvent> target in dtmfTargets)
        {
            target.Writer.TryComplete();
        }

        foreach (Channel<CallState> target in targets)
        {
            target.Writer.TryWrite(next);
            if (next == CallState.Closed)
            {
                target.Writer.TryComplete();
            }
        }

        if (next is CallState.Failed or CallState.Closed)
        {
            Audio.Playback.OnCallEnded();
            ended.TrySetResult();
            SignalEnding();
        }
    }

    /// <summary>
    /// Delivers a received DTMF digit to every <see cref="CallDtmf.ReadAsync"/> reader. Does nothing once
    /// the call has closed.
    /// </summary>
    protected void PublishDtmf(in DtmfEvent dtmf)
    {
        lock (gate)
        {
            foreach (Channel<DtmfEvent> subscriber in dtmfSubscribers)
            {
                subscriber.Writer.TryWrite(dtmf);
            }
        }
    }

    /// <summary>
    /// Sends validated DTMF digits. <see cref="CallDtmf.SendAsync"/> calls it only while the call is
    /// connected and <see cref="CallDtmf.CanSend"/> is true. Call kinds that override
    /// <see cref="CanSendDtmfCore"/> override this; the default throws <see cref="NotSupportedException"/>.
    /// </summary>
    /// <param name="digits">The digits, in order; at least one.</param>
    /// <param name="toneDuration">How long each tone lasts, from 40 ms to 5 s.</param>
    /// <param name="cancellationToken">Stops sending the remaining digits.</param>
    protected virtual ValueTask SendDtmfCoreAsync(ReadOnlyMemory<DtmfDigit> digits, TimeSpan toneDuration, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This call cannot send DTMF.");

    /// <summary>Throws <see cref="ObjectDisposedException"/> once the call is ending.</summary>
    protected void ThrowIfClosing() => ObjectDisposedException.ThrowIf(IsClosing, this);

    // Cancels the token waits on the call's audio observe (PlayAsync); callbacks run off this thread.
    private void SignalEnding()
    {
        if (!endedSource.IsCancellationRequested)
        {
            _ = endedSource.CancelAsync();
        }
    }

    private async Task CloseAsync()
    {
        // Run the teardown off the caller's lock and stack.
        await Task.Yield();
        try
        {
            await OnClosingAsync().ConfigureAwait(false);
        }
        finally
        {
            // Completion lets a reader take what already arrived and then see the end; the
            // call does not wait for that reader, which may never come back for the rest.
            await Audio.CompleteAsync().ConfigureAwait(false);
            Video.Complete();
            Screen.Complete();

            // A call that failed can be closed before Fail has told the waiters why.
            CallException? failed;
            lock (gate)
            {
                failed = failure;
            }

            connected.TrySetException(failed ?? new CallException(CallFailure.InvalidState, "The call was closed before it connected."));
            _ = connected.Task.Exception;
            Transition(CallState.Closed);
        }
    }
}
