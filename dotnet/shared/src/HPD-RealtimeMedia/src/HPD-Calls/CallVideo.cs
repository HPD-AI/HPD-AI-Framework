#nullable enable

using System.Runtime.CompilerServices;
using HPD.Video.Primitives;

namespace HPD.Calls;

/// <summary>
/// One video of a call: <see cref="Call.Video"/> (a camera, or an avatar) or <see cref="Call.Screen"/> (a screen share).
/// It is never null, and its endpoints stay the same for the whole call, whatever is turned on and off.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="IsSupported"/> says whether the route carries this video and the application enabled it. When it is false,
/// <see cref="Inbound"/> has ended, <see cref="Outbound"/> refuses writes and <see cref="ReadStatesAsync"/> ends at once, so
/// one handler serves every route. It says nothing about the peer: a peer that refuses video, or offers it later, shows in
/// <see cref="State"/>.
/// </para>
/// <para>
/// While <see cref="CallVideoState.CanReceive"/> is false the frames that waited are disposed and a reader waits. The first
/// frame after it returns has <see cref="VideoFrameFlags.Discontinuity"/>.
/// </para>
/// <para>
/// A write is taken whether or not the peer is receiving. While it is not (or while nothing sends yet) only the newest
/// frame is kept, and it is sent, as a keyframe, once the peer receives. A write is refused only when video is unsupported
/// or over: the call has ended, or sending failed for good. A refused owned frame stays the writer's to dispose:
/// <c>if (!call.Video.Outbound.TryWrite(frame)) frame.Dispose();</c>
/// </para>
/// <para>
/// While <see cref="Call.PlayAsync"/> plays a picture on <see cref="Call.Video"/>, a write to <see cref="Outbound"/> is taken
/// and dropped, so an idle animation may keep writing; it shows again when the playback ends.
/// </para>
/// <para>
/// Disposing <see cref="Inbound"/> or <see cref="Outbound"/> does nothing: the call owns them, and disposes the frames nobody
/// read when it closes.
/// </para>
/// </remarks>
public sealed class CallVideo
{
    private readonly Call call;
    private readonly Lock gate = new();
    private readonly StateBroadcast<CallVideoState> states;
    private readonly Source source;
    private readonly Sink sink;
    private Inbox? inbox;
    private int capacity;
    private int reader;
    private bool completed;
    private bool receiveFailed;
    private bool sendFailed;

    // The newest frame written while nothing could be sent. A pipe of one does the copying, replacing and disposing.
    private BoundedVideoFramePipe? kept;
    private IVideoSink? sender;
    private Action? forceKeyFrame;
    private Action? askKeyFrame;
    private TaskCompletionSource<bool>? frameToSend;
    private Func<VideoStatistics>? statisticsSource;
    private VideoStatistics retired = new() { Outbound = new VideoOutboundStatistics { Encodings = [] } };
    private long retiredInboxDrops;
    private long framesWritten;
    private long framesDiscarded;

    // Runs of Call.PlayAsync that play now; while there is one, the application's own writes are taken and dropped.
    private int playing;
    private int lastWidth;
    private int lastHeight;

    internal CallVideo(Call call)
    {
        this.call = call;
        states = new StateBroadcast<CallVideoState>(call, new CallVideoState { IsSendPaused = true }, completed: true);
        source = new Source(this);
        sink = new Sink(this);
    }

    /// <summary>Gets a value indicating whether the route carries this video and the application enabled it; fixed for the call.</summary>
    public bool IsSupported { get; private set; }

    /// <summary>Gets which directions run now.</summary>
    public CallVideoState State => states.Current;

    /// <summary>
    /// Gets the peer's frames. Each is the reader's to dispose. It has one reader, shared with <see cref="ReadAsync"/>: a
    /// second read while one runs throws <see cref="InvalidOperationException"/>. It ends when the call ends.
    /// </summary>
    public IVideoSource Inbound => source;

    /// <summary>Gets where the frames to send are written.</summary>
    public IVideoSink Outbound => sink;

    /// <summary>Gets the counters of this video.</summary>
    public VideoStatistics Statistics
    {
        get
        {
            lock (gate)
            {
                VideoStatistics total = VideoStatisticsTotals.Add(retired, statisticsSource?.Invoke());
                VideoSourceStatistics written = total.Outbound.Source;
                return new VideoStatistics
                {
                    Inbound = total.Inbound with
                    {
                        DroppedFrames = total.Inbound.DroppedFrames + retiredInboxDrops + (inbox?.Pipe.DroppedFrameCount ?? 0)
                    },
                    Outbound = new VideoOutboundStatistics
                    {
                        Source = written with
                        {
                            Frames = framesWritten,
                            SkippedFrames = written.SkippedFrames + framesDiscarded + (kept?.DroppedFrameCount ?? 0),
                            Width = lastWidth,
                            Height = lastHeight
                        },
                        Encodings = total.Outbound.Encodings.Count > 0 ? total.Outbound.Encodings : [new VideoEncodingStatistics()]
                    }
                };
            }
        }
    }

    /// <summary>
    /// Reads the state, starting with the current one, until the call closes; when <see cref="IsSupported"/> is false it ends
    /// after the current one. Any number of readers may read at once.
    /// </summary>
    /// <param name="cancellationToken">Stops reading. When it fires because the call ended, the enumeration ends without an exception.</param>
    public IAsyncEnumerable<CallVideoState> ReadStatesAsync(CancellationToken cancellationToken = default) =>
        states.ReadAsync(cancellationToken);

    /// <summary>
    /// Reads the peer's frames until the call ends. Unlike audio, each frame is the reader's: dispose it exactly once. One
    /// reader at a time.
    /// </summary>
    /// <param name="cancellationToken">
    /// Stops reading. When it fires because the call ended, the enumeration ends without an exception; otherwise it throws
    /// <see cref="OperationCanceledException"/>.
    /// </param>
    /// <exception cref="InvalidOperationException">Another read of this video is running; thrown when the enumeration starts.</exception>
    public async IAsyncEnumerable<OwnedVideoFrame> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ClaimReader();
        try
        {
            while (true)
            {
                OwnedVideoFrame? frame;
                try
                {
                    frame = await NextAsync(cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested && call.End is not null)
                {
                    yield break;
                }

                if (frame is not { } next)
                {
                    yield break;
                }

                yield return next;
            }
        }
        finally
        {
            Volatile.Write(ref reader, 0);
        }
    }

    /// <summary>Asks the peer for a keyframe, for a reader that lost its place. Does nothing when nothing is being received.</summary>
    public void RequestKeyFrame()
    {
        lock (gate)
        {
            if (!State.CanReceive)
            {
                return;
            }

            try
            {
                askKeyFrame?.Invoke();
            }
            catch (ObjectDisposedException)
            {
                // The receiving end stopped as this was asked: there is nothing to ask any more.
            }
        }
    }

    internal CallVideoRoute Support(int inboundFrameCapacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(inboundFrameCapacity);
        lock (gate)
        {
            if (IsSupported || completed || call.CurrentState != CallState.New)
            {
                throw new InvalidOperationException("Video is enabled once, before the call starts connecting.");
            }

            IsSupported = true;
            capacity = inboundFrameCapacity;
            inbox = new Inbox(new BoundedVideoFramePipe(capacity), discontinuity: false);
            kept = new BoundedVideoFramePipe(1);
            states.Open();
        }

        return new CallVideoRoute(this);
    }

    internal void SetState(CallVideoState next)
    {
        lock (gate)
        {
            if (!IsSupported || completed)
            {
                return;
            }

            bool canReceive = next.CanReceive && !receiveFailed;
            bool canSend = next.CanSend && !sendFailed;
            var applied = new CallVideoState
            {
                CanReceive = canReceive,
                CanSend = canSend,
                IsReceivePaused = canReceive && next.IsReceivePaused,
                IsSendPaused = !canSend || next.IsSendPaused
            };
            CallVideoState previous = State;
            if (previous.CanReceive && !canReceive && !receiveFailed)
            {
                // What waited is from before the camera went off. A reader waiting on the old pipe moves to the new one.
                Inbox old = inbox!;
                retiredInboxDrops += old.Pipe.DroppedFrameCount;
                inbox = new Inbox(new BoundedVideoFramePipe(capacity), discontinuity: true);
                Dispose(old.Pipe);
            }

            states.Set(applied);
            if (!previous.CanSend && canSend)
            {
                StartForwardingLocked();
            }

            SignalFrameToSendLocked();
        }
    }

    internal bool Receive(in OwnedVideoFrame frame)
    {
        lock (gate)
        {
            return State.CanReceive && !completed && inbox!.Pipe.TryWrite(frame);
        }
    }

    internal void AttachReceiver(Action? requestKeyFrame)
    {
        lock (gate)
        {
            askKeyFrame = requestKeyFrame;
        }
    }

    internal void AttachSender(IVideoSink? sink, Action? keyFrame)
    {
        lock (gate)
        {
            if (completed || sendFailed)
            {
                return;
            }

            sender = sink;
            forceKeyFrame = keyFrame;
            if (State.CanSend)
            {
                StartForwardingLocked();
            }

            SignalFrameToSendLocked();
        }
    }

    internal Task<bool> WaitForFrameToSendAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!IsSupported || completed || sendFailed)
            {
                return Task.FromResult(false);
            }

            frameToSend ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<bool> waiting = frameToSend.Task;
            SignalFrameToSendLocked();
            return waiting.WaitAsync(cancellationToken);
        }
    }

    internal void FailReceive()
    {
        lock (gate)
        {
            if (!IsSupported || completed || receiveFailed)
            {
                return;
            }

            receiveFailed = true;
            askKeyFrame = null;
            Dispose(inbox!.Pipe);
            states.Set(State with { CanReceive = false, IsReceivePaused = false });
        }
    }

    internal void FailSend()
    {
        lock (gate)
        {
            if (!IsSupported || completed || sendFailed)
            {
                return;
            }

            sendFailed = true;
            EndSendingLocked();
            states.Set(State with { CanSend = false, IsSendPaused = true });
        }
    }

    internal void SetStatisticsSource(Func<VideoStatistics>? read)
    {
        lock (gate)
        {
            if (statisticsSource?.Invoke() is { } last)
            {
                retired = VideoStatisticsTotals.Add(retired, last);
            }

            statisticsSource = read;
        }
    }

    // The call has closed: what nobody read or sent goes back to its pool, and readers see the end.
    internal void Complete()
    {
        lock (gate)
        {
            if (completed)
            {
                return;
            }

            completed = true;
            askKeyFrame = null;
            if (IsSupported)
            {
                Dispose(inbox!.Pipe);
                EndSendingLocked();
            }
        }

        states.Complete();
    }

    private static void Dispose(BoundedVideoFramePipe pipe)
    {
        ValueTask done = pipe.DisposeAsync();
        System.Diagnostics.Debug.Assert(done.IsCompleted);
    }

    private bool IsOver => !IsSupported || completed || sendFailed || call.CurrentState is CallState.Failed or CallState.Closed;

    internal void BeginPlayback()
    {
        lock (gate)
        {
            playing++;
        }
    }

    internal void EndPlayback()
    {
        lock (gate)
        {
            playing--;
        }
    }

    // A frame of a playback's picture: it takes the frame and disposes it unless the sending end does.
    internal void WritePlayback(in OwnedVideoFrame frame, PicturePlayback run)
    {
        if (!frame.Frame.TryValidate(out string? reason))
        {
            frame.Dispose();
            throw new ArgumentException(reason, nameof(frame));
        }

        lock (gate)
        {
            // Asked under the gate, so that a frame of a run that was cut off cannot follow one of the next run.
            if (!run.Stopped && !IsOver)
            {
                if (!State.CanSend)
                {
                    Wrote(frame.Frame);
                    framesDiscarded++;
                }
                else if (SendLocked(frame))
                {
                    return;
                }
            }
        }

        frame.Dispose();
    }

    private bool Write(in VideoFrame frame)
    {
        if (!frame.TryValidate(out string? reason))
        {
            throw new ArgumentException(reason, nameof(frame));
        }

        lock (gate)
        {
            if (IsOver)
            {
                return false;
            }

            if (playing > 0)
            {
                Wrote(frame);
                framesDiscarded++;
                return true;
            }

            if (State.CanSend && sender is not null && sender.TryWrite(frame))
            {
                DiscardKeptLocked();
            }
            else if (!kept!.TryWrite(frame))
            {
                return false;
            }

            Wrote(frame);
            return true;
        }
    }

    private bool Write(in OwnedVideoFrame frame)
    {
        if (frame.Lease is null)
        {
            throw new ArgumentException("An owned frame has a lease.", nameof(frame));
        }

        if (!frame.Frame.TryValidate(out string? reason))
        {
            throw new ArgumentException(reason, nameof(frame));
        }

        lock (gate)
        {
            if (IsOver)
            {
                return false;
            }

            if (playing == 0)
            {
                return SendLocked(frame);
            }

            Wrote(frame.Frame);
            framesDiscarded++;
        }

        frame.Dispose();
        return true;
    }

    // Gives the frame to the sending end, or keeps it as the newest; false leaves it with the caller.
    private bool SendLocked(in OwnedVideoFrame frame)
    {
        VideoFrame written = frame.Frame;
        if (State.CanSend && sender is not null && sender.TryWrite(frame))
        {
            DiscardKeptLocked();
        }
        else if (!kept!.TryWrite(frame))
        {
            return false;
        }

        Wrote(written);
        return true;
    }

    private void Wrote(in VideoFrame frame)
    {
        framesWritten++;
        lastWidth = frame.Format.Width;
        lastHeight = frame.Format.Height;
        SignalFrameToSendLocked();
    }

    // The sending end takes writes from now on: the picture that waited goes first, as a keyframe.
    private void StartForwardingLocked()
    {
        if (sender is null || completed)
        {
            return;
        }

        forceKeyFrame?.Invoke();
        if (TakeKept() is { } waiting && !sender.TryWrite(waiting))
        {
            if (!kept!.TryWrite(waiting))
            {
                waiting.Dispose();
            }
        }
    }

    private OwnedVideoFrame? TakeKept()
    {
        if (kept is null || kept.Count == 0)
        {
            return null;
        }

        // A frame is queued and only this class reads, under its lock: the read has completed.
        ValueTask<OwnedVideoFrame?> read = kept.ReadAsync();
        return read.GetAwaiter().GetResult();
    }

    private void DiscardKeptLocked()
    {
        if (TakeKept() is { } older)
        {
            older.Dispose();
            framesDiscarded++;
        }
    }

    private void EndSendingLocked()
    {
        sender = null;
        forceKeyFrame = null;
        if (kept!.Count > 0)
        {
            framesDiscarded += kept.Count;
        }

        Dispose(kept);
        frameToSend?.TrySetResult(false);
        frameToSend = null;
    }

    private void SignalFrameToSendLocked()
    {
        if (frameToSend is { } waiting && sender is null && State.CanSend && kept is { Count: > 0 })
        {
            frameToSend = null;
            waiting.TrySetResult(true);
        }
    }

    private void ClaimReader()
    {
        if (Interlocked.CompareExchange(ref reader, 1, 0) != 0)
        {
            throw new InvalidOperationException("A call's video has one reader, and another read of it is running.");
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OwnedVideoFrame?> NextAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            Inbox? current;
            lock (gate)
            {
                current = inbox;
            }

            if (current is null)
            {
                return null;
            }

            if (await current.Pipe.ReadAsync(cancellationToken).ConfigureAwait(false) is { } frame)
            {
                if (!current.Discontinuity)
                {
                    return frame;
                }

                current.Discontinuity = false;
                return new OwnedVideoFrame
                {
                    Frame = frame.Frame with { Flags = frame.Frame.Flags | VideoFrameFlags.Discontinuity },
                    Lease = frame.Lease
                };
            }

            lock (gate)
            {
                // The pipe of a direction that went off ends; the reader waits on its successor.
                if (ReferenceEquals(current, inbox))
                {
                    return null;
                }
            }
        }
    }

    [AsyncMethodBuilder(typeof(PoolingAsyncValueTaskMethodBuilder<>))]
    private async ValueTask<OwnedVideoFrame?> ReadOnceAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await NextAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            Volatile.Write(ref reader, 0);
        }
    }

    // The frames received since the direction last came on. Only the reader touches Discontinuity.
    private sealed class Inbox(BoundedVideoFramePipe pipe, bool discontinuity)
    {
        public BoundedVideoFramePipe Pipe { get; } = pipe;

        public bool Discontinuity = discontinuity;
    }

    private sealed class Source(CallVideo owner) : IVideoSource
    {
        public ValueTask<OwnedVideoFrame?> ReadAsync(CancellationToken cancellationToken = default)
        {
            owner.ClaimReader();
            return owner.ReadOnceAsync(cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Sink(CallVideo owner) : IVideoSink
    {
        public bool TryWrite(in VideoFrame frame) => owner.Write(frame);

        public bool TryWrite(in OwnedVideoFrame frame) => owner.Write(frame);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
