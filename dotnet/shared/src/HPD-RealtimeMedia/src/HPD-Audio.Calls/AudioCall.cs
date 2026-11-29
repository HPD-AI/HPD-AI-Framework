#nullable enable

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
    NotAcceptable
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
    /// call's media loop; frames are valid only during the call. When set, <see cref="AudioCall.InboundAudio"/> is null.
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
/// </summary>
/// <remarks>
/// <para>
/// <see cref="InboundAudio"/> and <see cref="OutboundAudio"/> exist before the call connects and stay
/// the same for the whole call, so audio can be wired up front. Inbound audio arrives once media
/// flows, and outbound frames are dropped until the call kind opens its outbound path: on connect,
/// or earlier for early media the call kind starts on purpose. Await <see cref="WaitForConnectedAsync"/> to know the outcome and <see cref="WaitForEndAsync"/>
/// to know when the call is over.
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
public abstract class AudioCall : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly List<Channel<AudioCallState>> subscribers = [];
    private readonly List<Channel<DtmfEvent>> dtmfSubscribers = [];
    private readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private AudioCallState current = AudioCallState.New;
    private AudioCallFailure? failure;
    private AudioCallEnd? end;
    private BoundedAudioFramePipe? inbound;
    private IAudioFrameViewSink? inboundSink;
    private OutboundProxy? outbound;
    private AudioFormat endpointFormat;
    private bool endpointsCreated;
    private Task? closing;

    private const int DtmfReaderCapacity = 64;
    private static readonly TimeSpan DefaultDtmfToneDuration = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan MinDtmfToneDuration = TimeSpan.FromMilliseconds(40);
    private static readonly TimeSpan MaxDtmfToneDuration = TimeSpan.FromSeconds(5);

    /// <summary>Initializes the call.</summary>
    /// <param name="id">The call id.</param>
    /// <param name="direction">Which side placed the call.</param>
    /// <param name="options">The call options.</param>
    protected AudioCall(string id, AudioCallDirection direction, AudioCallOptions options)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.InboundFrameCapacity);
        if (direction is not (AudioCallDirection.Inbound or AudioCallDirection.Outbound))
        {
            throw new ArgumentOutOfRangeException(nameof(direction), direction, "The direction must be Inbound or Outbound.");
        }

        Id = id;
        Direction = direction;
        Options = options;
    }

    /// <summary>Gets the call id.</summary>
    public string Id { get; }

    /// <summary>Gets which side placed the call: <see cref="AudioCallDirection.Inbound"/> when the peer called and this side answered.</summary>
    public AudioCallDirection Direction { get; }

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

    /// <summary>Gets decoded audio from the peer, or null with <see cref="AudioCallOptions.InboundAudioSink"/> or when the call does not receive.</summary>
    public IAudioSource? InboundAudio => inbound;

    /// <summary>Gets the sink for audio to send, or null when the call does not send.</summary>
    public IAudioSink? OutboundAudio => outbound;

    /// <summary>Gets the media counters.</summary>
    public abstract AudioCallStatistics Statistics { get; }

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
    /// Drops the outbound audio written but not yet sent, such as speech the listener interrupted.
    /// Completes at once when the call does not send or its outbound path keeps no queue.
    /// </summary>
    public ValueTask ClearOutboundAudioAsync(CancellationToken cancellationToken = default) =>
        outbound?.ClearAsync(cancellationToken) ?? ValueTask.CompletedTask;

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

        return new ValueTask(task);
    }

    /// <summary>Hangs up with <see cref="AudioCallEnd.HungUp"/>.</summary>
    public ValueTask DisposeAsync() => HangUpAsync();

    /// <summary>Stops the kind's media and signaling. Runs once, when the call ends.</summary>
    protected abstract ValueTask OnClosingAsync();

    /// <summary>
    /// Creates <see cref="InboundAudio"/> and <see cref="OutboundAudio"/> in one PCM format, before the call connects.
    /// A call kind may call it from its constructor, before any media is negotiated; the endpoints then stay for the
    /// whole call, whatever media sessions come and go beneath them.
    /// </summary>
    /// <param name="pcm">The format both endpoints carry.</param>
    /// <param name="canReceive">Whether to create the inbound endpoint.</param>
    /// <param name="canSend">Whether to create the outbound endpoint.</param>
    /// <exception cref="InvalidOperationException">The endpoints already exist.</exception>
    protected void CreateAudioEndpoints(AudioFormat pcm, bool canReceive, bool canSend)
    {
        if (endpointsCreated)
        {
            throw new InvalidOperationException("The call's audio endpoints already exist; they are created once per call.");
        }

        endpointsCreated = true;
        endpointFormat = pcm;
        if (canReceive)
        {
            if (Options.InboundAudioSink is { } direct)
            {
                Volatile.Write(ref inboundSink, direct);
            }
            else
            {
                inbound = new BoundedAudioFramePipe(pcm, Options.InboundFrameCapacity);
                Volatile.Write(ref inboundSink, new CopyingSink(inbound));
            }
        }

        if (canSend)
        {
            outbound = new OutboundProxy(pcm);
        }
    }

    /// <summary>
    /// Sets where <see cref="OutboundAudio"/> frames go once the outbound path is open (<see cref="OpenOutbound"/>), or
    /// null to send them nowhere. A later call replaces the target, such as a replacement media session; the gate keeps
    /// its state.
    /// </summary>
    protected void AttachOutbound(IAudioSink? sink) => outbound?.Attach(sink);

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
            ended.TrySetResult();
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
    /// Queue reporting, clearing, and backpressure come from the attached sink.
    /// </summary>
    private sealed class OutboundProxy(AudioFormat format) : IClearableAudioSink
    {
        private IAudioSink? target;
        private volatile bool open;
        private volatile bool completed;
        private volatile bool disposed;

        public AudioFormat? PreferredFormat => format;

        public AudioSinkState State => disposed ? AudioSinkState.Disposed : completed ? AudioSinkState.Completed : AudioSinkState.Open;

        public TimeSpan QueuedDuration => Volatile.Read(ref target) is IClearableAudioSink clearable ? clearable.QueuedDuration : TimeSpan.Zero;

        public void Attach(IAudioSink? sink) => Volatile.Write(ref target, sink);

        public void Open() => open = true;

        /// <summary>Gets the sink to forward to: the attached one once the path is open, else null.</summary>
        private IAudioSink? Forward => open ? Volatile.Read(ref target) : null;

        public bool TryWrite(in AudioFrame frame)
        {
            if (completed || disposed)
            {
                return false;
            }

            // Before the path opens there is nowhere to send; real-time audio is dropped, not queued.
            return Forward is not { } sink || sink.TryWrite(frame);
        }

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (completed || disposed)
            {
                throw new InvalidOperationException("The outbound audio cannot be written because the call has ended.");
            }

            // Before the path opens the frame is dropped; after, the attached sink applies backpressure.
            return Forward is { } sink ? sink.WriteAsync(frame, cancellationToken) : ValueTask.CompletedTask;
        }

        public ValueTask ClearAsync(CancellationToken cancellationToken = default) =>
            Volatile.Read(ref target) is IClearableAudioSink clearable ? clearable.ClearAsync(cancellationToken) : ValueTask.CompletedTask;

        // Waits until the attached sink has sent what it queued; before the path opens nothing is queued.
        public ValueTask FlushAsync(CancellationToken cancellationToken = default) =>
            Forward is { } sink ? sink.FlushAsync(cancellationToken) : ValueTask.CompletedTask;

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default)
        {
            completed = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync()
        {
            disposed = true;
            return ValueTask.CompletedTask;
        }
    }
}
