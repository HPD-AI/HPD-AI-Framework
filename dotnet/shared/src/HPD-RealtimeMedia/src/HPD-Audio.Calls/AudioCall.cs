#nullable enable

using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using HPD.Audio.Primitives;

namespace HPD.Audio.Calls;

/// <summary>The state of a call, named as <c>RTCPeerConnectionState</c> names it.</summary>
public enum AudioCallState
{
    New,
    Connecting,
    Connected,
    Disconnected,
    Failed,
    Closed
}

/// <summary>Which side placed a call.</summary>
public enum AudioCallDirection
{
    /// <summary>The peer placed the call and this side answered it.</summary>
    Inbound,

    /// <summary>This side placed the call.</summary>
    Outbound
}

/// <summary>Why a call operation failed. On the wire each reason is a snake_case string, such as <c>unknown_call</c>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AudioCallFailure>))]
public enum AudioCallFailure
{
    /// <summary>The remote offer could not be parsed or applied.</summary>
    [JsonStringEnumMemberName("offer_rejected")]
    OfferRejected,

    /// <summary>The remote answer could not be parsed or applied.</summary>
    [JsonStringEnumMemberName("answer_rejected")]
    AnswerRejected,

    /// <summary>The peer offered no audio codec this call accepts.</summary>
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
    ConnectionLost
}

/// <summary>A failed call operation, with the reason.</summary>
public sealed class AudioCallException(AudioCallFailure reason, string message) : Exception(message)
{
    /// <summary>Gets why the operation failed.</summary>
    public AudioCallFailure Reason { get; } = reason;
}

/// <summary>Why a call ended.</summary>
public enum AudioCallEnd
{
    /// <summary>This side hung up: the handler returned, or the call was disposed or hung up.</summary>
    HungUp,

    /// <summary>The peer hung up.</summary>
    RemoteHungUp,

    /// <summary>The call failed; <see cref="AudioCall.Failure"/> says why.</summary>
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

/// <summary>A snapshot of a call's media counters.</summary>
/// <param name="ReceivedPackets">The packets received and decoded.</param>
/// <param name="DroppedPackets">The packets dropped.</param>
/// <param name="RoundTripTime">The round-trip time to the peer, or null before it is known.</param>
public readonly record struct AudioCallStatistics(long ReceivedPackets, long DroppedPackets, TimeSpan? RoundTripTime);

/// <summary>
/// Options every call kind shares. Records, so ready-made defaults can be adjusted with
/// <c>with { ... }</c>.
/// </summary>
public abstract record AudioCallOptions
{
    /// <summary>
    /// Gets a sink that receives decoded inbound frames directly, with no copy and no queue, on the
    /// call's media loop; frames are valid only during the call. When set, <see cref="AudioCall.InboundAudio"/> is a source
    /// that is already completed and <see cref="AudioCall.ReadAudioAsync"/> throws.
    /// </summary>
    public IAudioFrameViewSink? InboundAudioSink { get; init; }

    /// <summary>Gets how many decoded frames <see cref="AudioCall.InboundAudio"/> buffers before dropping.</summary>
    public int InboundFrameCapacity { get; init; } = 50;

    /// <summary>
    /// Gets a value indicating whether the call runs a <see cref="DtmfToneDetector"/> on its decoded
    /// inbound audio and delivers the digits it finds to <see cref="AudioCall.ReadDtmfAsync"/> with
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
/// One audio call of any kind. <see cref="InboundAudio"/> and <see cref="OutboundAudio"/> carry the
/// audio; <see cref="State"/> follows the connection; <see cref="HangUpAsync"/> or disposal ends it.
/// <see cref="From"/>, <see cref="To"/>, and <see cref="Route"/> say who the call is between and how it arrived.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="InboundAudio"/> and <see cref="OutboundAudio"/> exist before the call is admitted and stay
/// the same for the whole call, so audio can be wired up front. Inbound audio arrives once media
/// flows, and outbound frames are dropped until the call kind opens its outbound path: on connect,
/// or earlier for early media the call kind starts on purpose. A direction the call does not carry
/// (<see cref="CanReceiveAudio"/>, <see cref="CanSendAudio"/>) has an endpoint that is completed: reads end
/// and writes are dropped. Await <see cref="WaitForConnectedAsync"/> to know the outcome and <see cref="WaitForEndAsync"/>
/// to know when the call is over.
/// </para>
/// <para>
/// <see cref="ReadAudioAsync"/> reads the inbound audio until the call ends, and <see cref="PlayAsync(IAudioSource, CancellationToken)"/>
/// plays a source in real time, converted to the call's format. <see cref="Playback"/> says how much of the outbound audio
/// the listener has heard, and <see cref="ClearOutboundAudioAsync"/> reports where a clear cut it off.
/// </para>
/// <para>
/// <see cref="ReadStateChangesAsync"/> can be read by any number of readers at once; each starts at
/// the current state and ends after <see cref="AudioCallState.Closed"/>.
/// </para>
/// <para>
/// <see cref="ReadDtmfAsync"/> delivers the DTMF digits the peer presses, to any number of readers.
/// <see cref="SendDtmfAsync"/> sends digits when the call kind can (<see cref="CanSendDtmf"/>).
/// </para>
/// </remarks>
public abstract partial class AudioCall : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly List<Channel<AudioCallState>> subscribers = [];
    private readonly List<Channel<DtmfEvent>> dtmfSubscribers = [];
    private readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource endedSource = new();
    private readonly AudioCallPlayback playback = new();
    private AudioCallState current = AudioCallState.New;
    private AudioCallFailure? failure;
    private AudioCallEnd? end;
    private BoundedAudioFramePipe? inbound;
    private IAudioSource? inboundSource;
    private IAudioFrameViewSink? inboundSink;
    private OutboundProxy? outbound;
    private AudioFormat endpointFormat;
    private volatile bool endpointsCreated;
    private volatile bool canReceiveAudio;
    private volatile bool canSendAudio;
    private Task? closing;

    private const int DtmfReaderCapacity = 64;
    private static readonly TimeSpan DefaultDtmfToneDuration = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MinDtmfToneDuration = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan MaxDtmfToneDuration = TimeSpan.FromSeconds(5);

    /// <summary>Initializes the call.</summary>
    /// <param name="id">The call id.</param>
    /// <param name="direction">Which side placed the call.</param>
    /// <param name="identity">Who the call is between and the route that carries it; fixed for the life of the call.</param>
    /// <param name="options">The call options.</param>
    /// <exception cref="ArgumentException"><paramref name="id"/> or the identity's route is empty.</exception>
    protected AudioCall(string id, AudioCallDirection direction, AudioCallIdentity identity, AudioCallOptions options)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentException.ThrowIfNullOrEmpty(identity.Route, "identity.Route");
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.InboundFrameCapacity);
        if (direction is not (AudioCallDirection.Inbound or AudioCallDirection.Outbound))
        {
            throw new ArgumentOutOfRangeException(nameof(direction), direction, "The direction must be Inbound or Outbound.");
        }

        Id = id;
        Direction = direction;
        Route = identity.Route;
        From = identity.From;
        To = identity.To;
        Options = options;
    }

    /// <summary>Gets the call id.</summary>
    public string Id { get; }

    /// <summary>Gets which side placed the call: <see cref="AudioCallDirection.Inbound"/> when the peer called and this side answered.</summary>
    public AudioCallDirection Direction { get; }

    /// <summary>Gets the caller, whatever the direction, or null when the route does not know it.</summary>
    public AudioCallParty? From { get; }

    /// <summary>Gets the called party, or null when the route does not know it.</summary>
    public AudioCallParty? To { get; }

    /// <summary>
    /// Gets the route that carries the call: <c>webrtc</c>, a carrier name such as <c>twilio</c>, <c>sip:</c> and a trunk name,
    /// or <c>sip</c>.
    /// </summary>
    public string Route { get; }

    /// <summary>
    /// Gets the context of the call's <c>call.setup</c> span (<see cref="AudioCallDiagnostics.CallSetupActivityName"/>), for
    /// linking the application's own spans to it; default when nothing listened to the span or the call was not admitted
    /// to a host.
    /// </summary>
    public ActivityContext SetupActivityContext { get; internal set; }

    /// <summary>Gets the call state.</summary>
    public AudioCallState State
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
    public AudioCallFailure? Failure
    {
        get
        {
            lock (gate)
            {
                return failure;
            }
        }
    }

    /// <summary>Gets why the call ended, or null while it runs.</summary>
    public AudioCallEnd? End
    {
        get
        {
            lock (gate)
            {
                return end;
            }
        }
    }

    /// <summary>
    /// Gets decoded audio from the peer. It is a source that is already completed when the call does not receive
    /// (<see cref="CanReceiveAudio"/>) or when <see cref="AudioCallOptions.InboundAudioSink"/> receives the frames instead.
    /// </summary>
    /// <exception cref="InvalidOperationException">The call kind has not created its audio endpoints; every call kind creates them before the call is admitted.</exception>
    public IAudioSource InboundAudio => Volatile.Read(ref inboundSource) ?? throw NoEndpoints();

    /// <summary>
    /// Gets the sink for audio to send, in the call's format (<see cref="IAudioSink.PreferredFormat"/>). When the call does
    /// not send (<see cref="CanSendAudio"/>) it is completed and drops what is written.
    /// </summary>
    /// <exception cref="InvalidOperationException">The call kind has not created its audio endpoints; every call kind creates them before the call is admitted.</exception>
    public IAudioSink OutboundAudio => Volatile.Read(ref outbound) ?? throw NoEndpoints();

    /// <summary>Gets a value indicating whether the call receives audio from the peer, as negotiated.</summary>
    public bool CanReceiveAudio => canReceiveAudio;

    /// <summary>Gets a value indicating whether the call sends audio to the peer, as negotiated.</summary>
    public bool CanSendAudio => canSendAudio;

    /// <summary>Gets the media counters.</summary>
    public abstract AudioCallStatistics Statistics { get; }

    /// <summary>
    /// Gets what the listener has heard of <see cref="OutboundAudio"/>: the audio played and still queued, marks in the
    /// audio, and the playback changes, with the accuracy the call's route allows.
    /// </summary>
    public AudioCallPlayback Playback => playback;

    /// <summary>
    /// Gets the clock <see cref="PlayAsync(IAudioSource, CancellationToken)"/> paces with. <see cref="TimeProvider.System"/> by
    /// default; call kinds with a configurable clock return theirs.
    /// </summary>
    protected virtual TimeProvider TimeProvider => TimeProvider.System;

    /// <summary>Gets a value indicating whether <see cref="SendDtmfAsync"/> can send digits on this call.</summary>
    public virtual bool CanSendDtmf => false;

    /// <summary>Gets the options the call was created with.</summary>
    protected AudioCallOptions Options { get; }

    /// <summary>Gets the PCM format of <see cref="InboundAudio"/> and <see cref="OutboundAudio"/>, or null before <see cref="CreateAudioEndpoints"/>.</summary>
    protected AudioFormat? AudioEndpointFormat => endpointsCreated ? endpointFormat : null;

    /// <summary>Gets the sink decoded inbound frames go to: the configured sink, or a copy into <see cref="InboundAudio"/>.</summary>
    protected IAudioFrameViewSink? InboundFrameSink => Volatile.Read(ref inboundSink);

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

    /// <summary>
    /// Reads state changes, starting with the current state, until the call closes. Any number of
    /// readers may read at once; each sees every change.
    /// </summary>
    public async IAsyncEnumerable<AudioCallState> ReadStateChangesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Channel<AudioCallState> channel = Channel.CreateUnbounded<AudioCallState>(new UnboundedChannelOptions { SingleReader = true });
        lock (gate)
        {
            channel.Writer.TryWrite(current);
            if (current == AudioCallState.Closed)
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
            await foreach (AudioCallState state in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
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

    /// <summary>
    /// Reads the DTMF digits received from the peer, from the moment of the call on, until the call
    /// closes. Any number of readers may read at once; each sees every digit received while it reads.
    /// </summary>
    /// <remarks>
    /// Digits received before the call are not replayed. Each reader holds up to 64 unread digits;
    /// beyond that its oldest unread digit is dropped. A reader that starts after the call closed ends
    /// at once.
    /// </remarks>
    public async IAsyncEnumerable<DtmfEvent> ReadDtmfAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Channel<DtmfEvent> channel = Channel.CreateBounded<DtmfEvent>(new BoundedChannelOptions(DtmfReaderCapacity)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });
        lock (gate)
        {
            if (current == AudioCallState.Closed)
            {
                channel.Writer.TryComplete();
            }
            else
            {
                dtmfSubscribers.Add(channel);
            }
        }

        try
        {
            await foreach (DtmfEvent dtmf in channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                yield return dtmf;
            }
        }
        finally
        {
            lock (gate)
            {
                dtmfSubscribers.Remove(channel);
            }
        }
    }

    /// <summary>Sends DTMF digits to the peer, one tone per digit, in order.</summary>
    /// <param name="digits">The keypad characters to send: <c>0</c>-<c>9</c>, <c>*</c>, <c>#</c>, or <c>A</c>-<c>D</c> in either case.</param>
    /// <param name="toneDuration">How long each tone lasts, from 40 ms to 5 s; 100 ms when null.</param>
    /// <param name="cancellationToken">Stops sending the remaining digits.</param>
    /// <exception cref="ArgumentNullException"><paramref name="digits"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="digits"/> is empty or holds a character that is not a keypad character.</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="toneDuration"/> is shorter than 40 ms or longer than 5 s.</exception>
    /// <exception cref="NotSupportedException">The call kind cannot send DTMF (<see cref="CanSendDtmf"/> is false).</exception>
    /// <exception cref="AudioCallException">The call is not connected; the reason is <see cref="AudioCallFailure.InvalidState"/>.</exception>
    public ValueTask SendDtmfAsync(string digits, TimeSpan? toneDuration = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(digits);
        if (digits.Length == 0)
        {
            throw new ArgumentException("At least one DTMF digit is required.", nameof(digits));
        }

        var parsed = new DtmfDigit[digits.Length];
        for (int i = 0; i < digits.Length; i++)
        {
            if (!DtmfDigits.TryParse(digits[i], out parsed[i]))
            {
                throw new ArgumentException($"'{digits[i]}' at index {i} is not a DTMF digit; use 0-9, *, #, or A-D.", nameof(digits));
            }
        }

        TimeSpan tone = toneDuration ?? DefaultDtmfToneDuration;
        if (tone < MinDtmfToneDuration || tone > MaxDtmfToneDuration)
        {
            throw new ArgumentOutOfRangeException(nameof(toneDuration), tone, "A DTMF tone lasts from 40 ms to 5 s.");
        }

        if (!CanSendDtmf)
        {
            throw new NotSupportedException("This call cannot send DTMF.");
        }

        if (State != AudioCallState.Connected)
        {
            throw new AudioCallException(AudioCallFailure.InvalidState, "DTMF can be sent only while the call is connected.");
        }

        return SendDtmfGuardedAsync(parsed, tone, cancellationToken);
    }

    // The call can end while digits are still going out; its media is then disposed under the send. That surfaces as the
    // documented InvalidState, never as the media layer's ObjectDisposedException.
    private async ValueTask SendDtmfGuardedAsync(DtmfDigit[] digits, TimeSpan tone, CancellationToken cancellationToken)
    {
        try
        {
            await SendDtmfCoreAsync(digits, tone, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            throw new AudioCallException(AudioCallFailure.InvalidState, "The call ended while DTMF was being sent.");
        }
    }

    /// <summary>
    /// Drops the outbound audio written but not yet played, such as speech the listener interrupted, and returns where the
    /// cut fell on the playback timeline (<see cref="Playback"/>). A running <see cref="PlayAsync(IAudioSource, CancellationToken)"/>
    /// stops with <see cref="AudioPlaybackOutcome.Cleared"/>, and pending marks resolve as <see cref="AudioPlaybackMarkOutcome.Cleared"/>.
    /// </summary>
    /// <remarks>
    /// On a carrier the call also tells the carrier to drop the audio it buffered; <see cref="AudioPlaybackClear.PlayedAt"/>
    /// is then the last position the carrier confirmed plus the time since, at most what was sent. On RTP it is the exact
    /// position sent. Completes at once, with nothing discarded, when the call does not send or keeps no queue. While the
    /// playbacks are paused (<see cref="PauseOutboundAudioAsync"/>) the clear ends them at the pause point, counts the audio
    /// they kept as discarded, and ends the application's pause.
    /// </remarks>
    /// <param name="cancellationToken">Stops waiting for the clear.</param>
    public ValueTask<AudioPlaybackClear> ClearOutboundAudioAsync(CancellationToken cancellationToken = default) =>
        Volatile.Read(ref outbound) is { } proxy
            ? playback.ClearAsync(proxy, cancellationToken)
            : new ValueTask<AudioPlaybackClear>(new AudioPlaybackClear(playback.Played, TimeSpan.Zero));

    /// <summary>
    /// Pauses the running playbacks (<see cref="PlayAsync(IAudioSource, CancellationToken)"/>) and returns where the pause
    /// fell on the playback timeline (<see cref="Playback"/>): they stop writing, the outbound path (and a carrier's buffer)
    /// drops what they queued, and each keeps the audio of its own that had not played, so nothing is lost. The running
    /// playbacks stay open, paused, until <see cref="ResumeOutboundAudio"/> sends the kept audio first and goes on with the
    /// same playback; the timeline stays continuous, so what played is still exact.
    /// </summary>
    /// <remarks>
    /// <para>
    /// While paused: <see cref="ClearOutboundAudioAsync"/> ends the playbacks as <see cref="AudioPlaybackOutcome.Cleared"/>
    /// at the pause point and discards the kept audio; the call ending ends them as <see cref="AudioPlaybackOutcome.CallEnded"/>
    /// with the pause point as what played; a playback's own cancellation ends it as <see cref="AudioPlaybackOutcome.Canceled"/>
    /// the same way. A <see cref="PlayAsync(IAudioSource, CancellationToken)"/> started while paused starts paused: it writes
    /// nothing until the pause ends, and a clear ends it at once. Marks placed in the paused audio stay pending and are
    /// reached when the audio plays after the resume. Frames written straight to <see cref="OutboundAudio"/> are not paused.
    /// <see cref="AudioCallPlayback.IsPaused"/> says whether a pause is in effect, and <see cref="AudioCallPlayback.ReadEventsAsync"/>
    /// reports <see cref="AudioPlaybackEventKind.Paused"/> and <see cref="AudioPlaybackEventKind.Resumed"/>.
    /// </para>
    /// <para>
    /// The pause point is as exact as the call's <see cref="AudioCallPlayback.Accuracy"/>: on RTP (WebRTC, SIP) and LiveKit
    /// it is what was sent and the kept audio is exactly what was not; on a carrier with marks it is the carrier's
    /// confirmed position plus the time since, and the carrier is told to drop its buffer. A carrier that cannot clear
    /// plays what it buffered, which counts as played. A call kind whose outbound path does not track playback counts
    /// audio as played once handed over: its queue is not cleared, it plays out, and the pause falls after it.
    /// </para>
    /// <para>
    /// Idempotent: pausing while paused returns the pause in effect. With nothing playing it does nothing and returns
    /// <see cref="AudioPlaybackPause.Paused"/> false with the played position. A SIP call this side holds pauses its
    /// playbacks the same way, independently of this pause: playback resumes once neither holds it.
    /// </para>
    /// </remarks>
    /// <param name="cancellationToken">Stops waiting for the outbound path to clear; the playbacks then pause after what was already queued.</param>
    public ValueTask<AudioPlaybackPause> PauseOutboundAudioAsync(CancellationToken cancellationToken = default) =>
        new(playback.PauseAsync(Volatile.Read(ref outbound), PlaybackPauseOwners.Application, cancellationToken));

    /// <summary>
    /// Ends the pause <see cref="PauseOutboundAudioAsync"/> made: each paused playback sends the audio it kept, then goes on
    /// reading its source, paced as at its start (its first 100 ms at once). Does nothing when not paused.
    /// </summary>
    /// <remarks>
    /// It is synchronous because there is nothing to wait for: the paused playbacks do the sending on their own schedule,
    /// and any failure surfaces from their <see cref="PlayAsync(IAudioSource, CancellationToken)"/>. Called while the pause
    /// is still clearing, the playbacks resume as soon as it has. While the call kind holds its own pause (a held SIP call)
    /// they wait for that too.
    /// </remarks>
    /// <returns>True when a pause by <see cref="PauseOutboundAudioAsync"/> was in effect and has ended.</returns>
    public bool ResumeOutboundAudio() => playback.Resume(PlaybackPauseOwners.Application);

    /// <summary>
    /// Pauses the outbound playbacks for the call kind itself, as <see cref="PauseOutboundAudioAsync"/> does, such as
    /// while the call kind's media does not carry the application's audio (a SIP hold). The call kind's pause is separate
    /// from the application's: the playbacks go on once neither holds them. Unlike the application's pause it holds even
    /// with nothing playing, so a playback started meanwhile waits.
    /// </summary>
    /// <param name="cancellationToken">Stops waiting for the outbound path to clear.</param>
    protected ValueTask<AudioPlaybackPause> PauseOutboundAudioForCallKindAsync(CancellationToken cancellationToken = default) =>
        new(playback.PauseAsync(Volatile.Read(ref outbound), PlaybackPauseOwners.CallKind, cancellationToken));

    /// <summary>Ends the call kind's pause (<see cref="PauseOutboundAudioForCallKindAsync"/>).</summary>
    /// <returns>True when the call kind's pause was in effect.</returns>
    protected bool ResumeOutboundAudioForCallKind() => playback.Resume(PlaybackPauseOwners.CallKind);

    /// <summary>Waits until the call has connected, or throws an <see cref="AudioCallException"/> saying why it could not.</summary>
    public Task WaitForConnectedAsync(CancellationToken cancellationToken = default) =>
        connected.Task.WaitAsync(cancellationToken);

    /// <summary>Waits until the call has failed or closed.</summary>
    public Task WaitForEndAsync(CancellationToken cancellationToken = default) =>
        ended.Task.WaitAsync(cancellationToken);

    /// <summary>Ends the call: stops media and releases its network resources. Later calls return the same task.</summary>
    /// <param name="reason">Why the call ends; kept only when the call has no reason yet.</param>
    /// <param name="cancellationToken">Not used to stop the teardown, which always completes.</param>
    public ValueTask HangUpAsync(AudioCallEnd reason = AudioCallEnd.HungUp, CancellationToken cancellationToken = default)
    {
        Task task;
        lock (gate)
        {
            end ??= reason;
            closing ??= CloseAsync();
            task = closing;
        }

        SignalEnding();
        return new ValueTask(task);
    }

    /// <summary>Hangs up with <see cref="AudioCallEnd.HungUp"/>.</summary>
    public ValueTask DisposeAsync() => HangUpAsync();

    /// <summary>Stops the kind's media and signaling. Runs once, when the call ends.</summary>
    protected abstract ValueTask OnClosingAsync();

    /// <summary>
    /// Creates <see cref="InboundAudio"/> and <see cref="OutboundAudio"/> in one PCM format, before the call is admitted.
    /// A call kind calls it from its constructor or factory, before any media is negotiated if need be; the endpoints then
    /// stay for the whole call, whatever media sessions come and go beneath them. Both endpoints always exist: a
    /// direction the call does not carry gets an endpoint that is completed.
    /// </summary>
    /// <param name="pcm">The format both endpoints carry.</param>
    /// <param name="canReceive">Whether the call receives audio (<see cref="CanReceiveAudio"/>).</param>
    /// <param name="canSend">Whether the call sends audio (<see cref="CanSendAudio"/>).</param>
    /// <exception cref="InvalidOperationException">The endpoints already exist.</exception>
    protected void CreateAudioEndpoints(AudioFormat pcm, bool canReceive, bool canSend)
    {
        lock (gate)
        {
            if (endpointsCreated)
            {
                throw new InvalidOperationException("The call's audio endpoints already exist; they are created once per call.");
            }

            endpointFormat = pcm;
            canReceiveAudio = canReceive;
            canSendAudio = canSend;
            if (canReceive && Options.InboundAudioSink is { } direct)
            {
                Volatile.Write(ref inboundSink, direct);
                Volatile.Write(ref inboundSource, new CompletedAudioSource(pcm));
            }
            else if (canReceive)
            {
                inbound = new BoundedAudioFramePipe(pcm, Options.InboundFrameCapacity);
                Volatile.Write(ref inboundSink, new CopyingSink(inbound));
                Volatile.Write(ref inboundSource, inbound);
            }
            else
            {
                Volatile.Write(ref inboundSource, new CompletedAudioSource(pcm));
            }

            Volatile.Write(ref outbound, new OutboundProxy(this, pcm, discard: !canSend));
            endpointsCreated = true;
        }
    }

    /// <summary>
    /// Narrows the directions the call carries once negotiation shows fewer than the endpoints were created for, such as an
    /// answer to this side's offer that only receives. A direction that stops gets a completed endpoint: the inbound
    /// audio ends after what already arrived, and outbound writes are dropped. The endpoints stay the same objects. A
    /// direction cannot be widened again.
    /// </summary>
    /// <param name="canReceive">Whether the call still receives audio.</param>
    /// <param name="canSend">Whether the call still sends audio.</param>
    /// <exception cref="InvalidOperationException">The endpoints do not exist yet.</exception>
    protected void RestrictAudioDirections(bool canReceive, bool canSend)
    {
        BoundedAudioFramePipe? stopInbound = null;
        OutboundProxy? stopOutbound = null;
        lock (gate)
        {
            if (!endpointsCreated)
            {
                throw new InvalidOperationException("The call's audio endpoints do not exist yet.");
            }

            if (!canReceive && canReceiveAudio)
            {
                canReceiveAudio = false;
                Volatile.Write(ref inboundSink, null);
                stopInbound = inbound;
            }

            if (!canSend && canSendAudio)
            {
                canSendAudio = false;
                stopOutbound = outbound;
            }
        }

        if (stopInbound is not null)
        {
            _ = stopInbound.CompleteAsync().AsTask().ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
        }

        stopOutbound?.Discard();
    }

    /// <summary>
    /// Sets where <see cref="OutboundAudio"/> frames go once the outbound path is open (<see cref="OpenOutbound"/>), or
    /// null to send them nowhere. A later call replaces the target, such as a replacement media session; the gate keeps
    /// its state. Does nothing when the call does not send.
    /// </summary>
    /// <remarks>
    /// <see cref="Playback"/> follows the sink's own playback timeline when it tracks one (<see cref="IAudioPlaybackTracker"/>):
    /// the sink itself, or <paramref name="playback"/> when the sink wraps the tracking sink in a conversion, such as a
    /// resampler. Otherwise audio counts as played once it is handed to the sink. Replacing or detaching the sink resolves
    /// pending marks as <see cref="AudioPlaybackMarkOutcome.Cleared"/>; the timeline continues from what had played.
    /// </remarks>
    /// <param name="sink">The sink, or null.</param>
    /// <param name="playback">The sink that tracks playback behind <paramref name="sink"/>, or null to use <paramref name="sink"/> itself when it tracks playback.</param>
    protected void AttachOutbound(IAudioSink? sink, IAudioPlaybackTracker? playback = null) =>
        outbound?.Attach(sink, playback ?? sink as IAudioPlaybackTracker);

    /// <summary>
    /// Opens the outbound path: from now on <see cref="OutboundAudio"/> frames go to the attached sink. Before it is
    /// called they are dropped, even with a sink attached, so a call kind attaches its media early (for example to
    /// receive early media) and opens the path when the application may be heard: on connect, or when it starts early
    /// media on purpose. Opening an open path does nothing.
    /// </summary>
    protected void OpenOutbound() => outbound?.Open();

    /// <summary>Marks the call connected and completes <see cref="WaitForConnectedAsync"/>.</summary>
    protected void SetConnected()
    {
        Transition(AudioCallState.Connected);
        connected.TrySetResult();
    }

    /// <summary>Records a failure, moves to <see cref="AudioCallState.Failed"/>, and fails <see cref="WaitForConnectedAsync"/>.</summary>
    protected void Fail(AudioCallFailure reason, string message)
    {
        lock (gate)
        {
            failure ??= reason;
            end ??= AudioCallEnd.Failed;
        }

        Transition(AudioCallState.Failed);
        connected.TrySetException(new AudioCallException(reason, message));
        _ = connected.Task.Exception;
    }

    /// <summary>Moves to a new state. Nothing leaves <see cref="AudioCallState.Closed"/>, and <see cref="AudioCallState.Failed"/> leads only there.</summary>
    protected void Transition(AudioCallState next)
    {
        Channel<AudioCallState>[] targets;
        Channel<DtmfEvent>[] dtmfTargets = [];
        lock (gate)
        {
            if (current == next || current is AudioCallState.Closed ||
                (current is AudioCallState.Failed && next is not AudioCallState.Closed))
            {
                return;
            }

            current = next;
            targets = [.. subscribers];
            if (next == AudioCallState.Closed)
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

        foreach (Channel<AudioCallState> target in targets)
        {
            target.Writer.TryWrite(next);
            if (next == AudioCallState.Closed)
            {
                target.Writer.TryComplete();
            }
        }

        if (next is AudioCallState.Failed or AudioCallState.Closed)
        {
            playback.OnCallEnded();
            ended.TrySetResult();
            SignalEnding();
        }
    }

    /// <summary>
    /// Delivers a received DTMF digit to every <see cref="ReadDtmfAsync"/> reader. Does nothing once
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
    /// Sends validated DTMF digits. <see cref="SendDtmfAsync"/> calls it only while the call is
    /// connected and <see cref="CanSendDtmf"/> is true. Call kinds that override
    /// <see cref="CanSendDtmf"/> override this; the default throws <see cref="NotSupportedException"/>.
    /// </summary>
    /// <param name="digits">The digits, in order; at least one.</param>
    /// <param name="toneDuration">How long each tone lasts, from 40 ms to 5 s.</param>
    /// <param name="cancellationToken">Stops sending the remaining digits.</param>
    protected virtual ValueTask SendDtmfCoreAsync(ReadOnlyMemory<DtmfDigit> digits, TimeSpan toneDuration, CancellationToken cancellationToken) =>
        throw new NotSupportedException("This call cannot send DTMF.");

    /// <summary>Throws <see cref="ObjectDisposedException"/> once the call is ending.</summary>
    protected void ThrowIfClosing() => ObjectDisposedException.ThrowIf(IsClosing, this);

    private static InvalidOperationException NoEndpoints() =>
        new("The call kind has not created its audio endpoints; a call kind creates them before the call is admitted.");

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
            if (inbound is not null)
            {
                // Completion lets a reader take what already arrived and then see the end; the
                // call does not wait for that reader, which may never come back for the rest.
                _ = inbound.CompleteAsync().AsTask().ContinueWith(static task => _ = task.Exception, TaskScheduler.Default);
            }

            if (outbound is not null)
            {
                await outbound.CompleteAsync().ConfigureAwait(false);
            }

            connected.TrySetException(new AudioCallException(AudioCallFailure.InvalidState, "The call was closed before it connected."));
            _ = connected.Task.Exception;
            Transition(AudioCallState.Closed);
        }
    }

    /// <summary>Copies decoded views into the call's inbound pipe.</summary>
    private sealed class CopyingSink(BoundedAudioFramePipe pipe) : IAudioFrameViewSink
    {
        public bool TryWrite(in AudioFrameView frame) => pipe.TryWrite(new AudioFrame
        {
            Data = frame.Data.ToArray(),
            Format = frame.Format,
            SamplesPerChannel = frame.SamplesPerChannel,
            RecoveryKind = frame.RecoveryKind,
            Flags = frame.Flags,
            ObservedAt = DateTimeOffset.UtcNow
        });
    }

    /// <summary>
    /// The call's outbound sink: frames go to the attached sink once the path is open and are dropped before.
    /// Queue reporting, clearing, and backpressure come from the attached sink; the playback timeline comes from the
    /// sink's tracker, or from the frames handed to a sink that tracks none.
    /// </summary>
    private sealed class OutboundProxy(AudioCall owner, AudioFormat format, bool discard) : IClearableAudioSink
    {
        private readonly object attachGate = new();
        private IAudioSink? target;
        private ForwardedPlaybackTracker? forwarded;
        private volatile bool open;
        private volatile bool completed;
        private volatile bool disposed;
        private volatile bool discarding = discard;

        public AudioFormat? PreferredFormat => format;

        public AudioSinkState State => disposed ? AudioSinkState.Disposed : completed || discarding ? AudioSinkState.Completed : AudioSinkState.Open;

        public TimeSpan QueuedDuration => Volatile.Read(ref target) is IClearableAudioSink clearable ? clearable.QueuedDuration : TimeSpan.Zero;

        public void Attach(IAudioSink? sink, IAudioPlaybackTracker? tracker)
        {
            ForwardedPlaybackTracker? replaced;
            IAudioPlaybackTracker? timeline;
            lock (attachGate)
            {
                if (discarding)
                {
                    return;
                }

                // The same sink again keeps its timeline; a tracker given for it is checked by reference below.
                if (ReferenceEquals(Volatile.Read(ref target), sink) && (sink is null || (tracker is null && forwarded is not null)))
                {
                    return;
                }

                replaced = forwarded;
                forwarded = sink is not null && tracker is null ? new ForwardedPlaybackTracker(owner.TimeProvider) : null;
                timeline = tracker ?? forwarded;
                Volatile.Write(ref target, sink);
                owner.playback.Attach(timeline);
            }

            replaced?.Dispose();
        }

        public void Open() => open = true;

        /// <summary>Stops sending for good: the call does not send, and writes are dropped from now on.</summary>
        public void Discard()
        {
            ForwardedPlaybackTracker? replaced;
            lock (attachGate)
            {
                discarding = true;
                Volatile.Write(ref target, null);
                replaced = forwarded;
                forwarded = null;
                owner.playback.Attach(null);
            }

            replaced?.Dispose();
        }

        /// <summary>Gets the sink to forward to: the attached one once the path is open, else null.</summary>
        private IAudioSink? Forward => open ? Volatile.Read(ref target) : null;

        public bool TryWrite(in AudioFrame frame)
        {
            if (completed || disposed || discarding)
            {
                return false;
            }

            // Before the path opens there is nowhere to send; real-time audio is dropped, not queued.
            if (Forward is not { } sink)
            {
                return true;
            }

            bool accepted = sink.TryWrite(frame);
            if (accepted)
            {
                Volatile.Read(ref forwarded)?.OnForwarded(frame.Duration);
            }

            return accepted;
        }

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (completed || disposed)
            {
                throw new InvalidOperationException("The outbound audio cannot be written because the call has ended.");
            }

            if (discarding)
            {
                // The call does not send; the frame is dropped.
                return ValueTask.CompletedTask;
            }

            // Before the path opens the frame is dropped; after, the attached sink applies backpressure.
            if (Forward is not { } sink)
            {
                return ValueTask.CompletedTask;
            }

            ValueTask write = sink.WriteAsync(frame, cancellationToken);
            if (Volatile.Read(ref forwarded) is not { } counter)
            {
                return write;
            }

            if (write.IsCompletedSuccessfully)
            {
                counter.OnForwarded(frame.Duration);
                return ValueTask.CompletedTask;
            }

            return CountWhenWrittenAsync(write, counter, frame.Duration);
        }

        public ValueTask ClearAsync(CancellationToken cancellationToken = default)
        {
            if (Volatile.Read(ref target) is not IClearableAudioSink clearable)
            {
                return ValueTask.CompletedTask;
            }

            if (Volatile.Read(ref forwarded) is not { } counter)
            {
                return clearable.ClearAsync(cancellationToken);
            }

            return ClearForwardedAsync(clearable, counter, cancellationToken);
        }

        // Waits until the attached sink has sent what it queued; before the path opens nothing is queued.
        public ValueTask FlushAsync(CancellationToken cancellationToken = default) =>
            Forward is { } sink ? sink.FlushAsync(cancellationToken) : ValueTask.CompletedTask;

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default)
        {
            completed = true;
            ReleaseForwarded();
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            disposed = true;
            ReleaseForwarded();
            return ValueTask.CompletedTask;
        }

        // Nothing more is written once the call ends: the drain timer of a sink without a tracker goes.
        private void ReleaseForwarded()
        {
            ForwardedPlaybackTracker? replaced;
            lock (attachGate)
            {
                replaced = forwarded;
            }

            replaced?.Dispose();
        }

        private static async ValueTask CountWhenWrittenAsync(ValueTask write, ForwardedPlaybackTracker counter, TimeSpan duration)
        {
            await write.ConfigureAwait(false);
            counter.OnForwarded(duration);
        }

        private static async ValueTask ClearForwardedAsync(IClearableAudioSink clearable, ForwardedPlaybackTracker counter, CancellationToken cancellationToken)
        {
            TimeSpan queued = clearable.QueuedDuration;
            await clearable.ClearAsync(cancellationToken).ConfigureAwait(false);
            counter.OnCleared(queued);
        }
    }
}
