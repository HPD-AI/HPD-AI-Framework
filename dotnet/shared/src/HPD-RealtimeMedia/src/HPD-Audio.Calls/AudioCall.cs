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
    InvalidRequest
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
    HostStopped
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
    /// receive loop; frames are valid only during the call. When set, <see cref="AudioCall.InboundAudio"/> is null.
    /// </summary>
    public IAudioFrameViewSink? InboundAudioSink { get; init; }

    /// <summary>Gets how many decoded frames <see cref="AudioCall.InboundAudio"/> buffers before dropping.</summary>
    public int InboundFrameCapacity { get; init; } = 50;
}

/// <summary>
/// One audio call of any kind. <see cref="InboundAudio"/> and <see cref="OutboundAudio"/> carry the
/// audio; <see cref="State"/> follows the connection; <see cref="HangUpAsync"/> or disposal ends it.
/// </summary>
/// <remarks>
/// <para>
/// Inbound audio arrives once connected, and outbound frames written before that are dropped.
/// Await <see cref="WaitForConnectedAsync"/> to know the outcome and <see cref="WaitForEndAsync"/>
/// to know when the call is over.
/// </para>
/// <para>
/// <see cref="ReadStateChangesAsync"/> can be read by any number of readers at once; each starts at
/// the current state and ends after <see cref="AudioCallState.Closed"/>.
/// </para>
/// </remarks>
public abstract class AudioCall : IAsyncDisposable
{
    private readonly object gate = new();
    private readonly List<Channel<AudioCallState>> subscribers = [];
    private readonly TaskCompletionSource connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private AudioCallState current = AudioCallState.New;
    private AudioCallFailure? failure;
    private AudioCallEnd? end;
    private BoundedAudioFramePipe? inbound;
    private IAudioFrameViewSink? inboundSink;
    private OutboundProxy? outbound;
    private Task? closing;

    /// <summary>Initializes the call.</summary>
    protected AudioCall(string id, AudioCallOptions options)
    {
        ArgumentException.ThrowIfNullOrEmpty(id);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.InboundFrameCapacity);
        Id = id;
        Options = options;
    }

    /// <summary>Gets the call id.</summary>
    public string Id { get; }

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

    /// <summary>Gets the options the call was created with.</summary>
    protected AudioCallOptions Options { get; }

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

    /// <summary>Creates <see cref="InboundAudio"/> and <see cref="OutboundAudio"/> for the negotiated format, before the call connects.</summary>
    protected void CreateAudioEndpoints(AudioFormat pcm, bool canReceive, bool canSend)
    {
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

    /// <summary>Sends <see cref="OutboundAudio"/> frames to <paramref name="sink"/>; until then they are dropped.</summary>
    protected void AttachOutbound(IAudioSink? sink) => outbound?.Attach(sink);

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
            }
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
            ObservedAt = DateTimeOffset.UtcNow
        });
    }

    /// <summary>The call's outbound sink: frames go to the attached sink once connected and are dropped before.</summary>
    private sealed class OutboundProxy(AudioFormat format) : IAudioSink
    {
        private IAudioSink? target;
        private volatile bool completed;
        private volatile bool disposed;

        public AudioFormat? PreferredFormat => format;

        public AudioSinkState State => disposed ? AudioSinkState.Disposed : completed ? AudioSinkState.Completed : AudioSinkState.Open;

        public void Attach(IAudioSink? sink) => Volatile.Write(ref target, sink);

        public bool TryWrite(in AudioFrame frame)
        {
            if (completed || disposed)
            {
                return false;
            }

            // Before the call connects there is nowhere to send; real-time audio is dropped, not queued.
            return Volatile.Read(ref target) is not { } sink || sink.TryWrite(frame);
        }

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryWrite(frame))
            {
                throw new InvalidOperationException("The outbound audio frame could not be encoded and sent; check its format and frame size, and that the call is still running.");
            }

            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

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
