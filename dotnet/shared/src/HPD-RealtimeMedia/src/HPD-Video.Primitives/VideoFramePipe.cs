#nullable enable

using System.Threading.Tasks.Sources;

namespace HPD.Video.Primitives;

/// <summary>
/// A bounded in-memory video source and sink over a preallocated ring, for any number of writers and one reader.
/// </summary>
/// <remarks>
/// <para>
/// <see cref="TryWrite(in OwnedVideoFrame)"/> never waits. When the pipe is full the oldest frame is dropped, returned to its
/// pool and counted in <see cref="DroppedFrameCount"/>. An owned frame is kept as it is; a borrowed one is copied into a frame of
/// the pipe's pool.
/// </para>
/// <para>
/// <see cref="WriteAsync"/> waits for room instead and drops nothing, for a producer faster than its reader, such as a
/// renderer. Writers that wait are served in the order they came, each as a read makes room. Both may be used together: a
/// <see cref="TryWrite(in OwnedVideoFrame)"/> into a full pipe does not wait behind them, it drops the oldest frame queued and
/// takes its place, ahead of every frame still waiting.
/// </para>
/// <para>
/// The pipe owns every frame it has accepted until a read hands it over, and disposes each one it does not hand over exactly
/// once. After <see cref="Complete"/> or disposal a write is refused: an owned frame then stays the caller's.
/// </para>
/// <para>
/// All members are safe to call concurrently. In steady state, writing and reading allocate nothing.
/// </para>
/// </remarks>
public sealed class BoundedVideoFramePipe : IVideoSource, IVideoSink, IValueTaskSource<OwnedVideoFrame?>
{
    private readonly Lock gate = new();
    private readonly OwnedVideoFrame[] frames;
    private readonly IVideoFramePool pool;
    private readonly RecyclingVideoFramePool? ownedPool;
    private ManualResetValueTaskSourceCore<OwnedVideoFrame?> pendingRead = new() { RunContinuationsAsynchronously = true };
    private CancellationToken readToken;
    private CancellationTokenRegistration readRegistration;
    private bool readWaiting;    // A read is waiting for a writer, the end or its token.
    private bool readInProgress; // Its result has not been taken yet, so the source cannot serve another read.
    private int head;
    private int count;
    private long dropped;

    // Writers waiting for room, in order; there are some only while the ring is full. The nodes are reused, so that a writer
    // that waits for every frame allocates nothing.
    private readonly Stack<WaitingWriter> spare = new();
    private WaitingWriter? firstWaiting;
    private WaitingWriter? lastWaiting;
    private bool completed;
    private bool disposed;

    /// <summary>Initializes a new instance of the <see cref="BoundedVideoFramePipe"/> class.</summary>
    /// <param name="capacity">The most frames held for the reader.</param>
    /// <param name="pool">
    /// Where the copies of borrowed frames come from. By default the pipe has its own
    /// <see cref="RecyclingVideoFramePool"/>, which it disposes with itself; a pool that is passed in stays the caller's.
    /// </param>
    public BoundedVideoFramePipe(int capacity, IVideoFramePool? pool = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        frames = new OwnedVideoFrame[capacity];
        if (pool is null)
        {
            // Beyond what is queued: the frame the reader holds and the ones writers are copying into.
            ownedPool = new RecyclingVideoFramePool(maxRetainedPerFormat: (int)Math.Min(capacity + 4L, int.MaxValue));
            this.pool = ownedPool;
        }
        else
        {
            this.pool = pool;
        }
    }

    /// <summary>Gets the most frames the pipe holds.</summary>
    public int Capacity => frames.Length;

    /// <summary>Gets the number of frames waiting to be read.</summary>
    public int Count
    {
        get
        {
            lock (gate)
            {
                return count;
            }
        }
    }

    /// <summary>Gets the number of frames dropped because the pipe was full.</summary>
    public long DroppedFrameCount => Interlocked.Read(ref dropped);

    /// <summary>Copies a borrowed frame into the pipe.</summary>
    /// <returns>
    /// False, with nothing kept, when the pipe is completed or disposed, or the frame is not valid
    /// (<see cref="VideoFrame.TryValidate"/>). A full pipe is not a reason: it drops its oldest frame.
    /// </returns>
    public bool TryWrite(in VideoFrame frame)
    {
        var source = new VideoFrameView(frame);
        if (!source.TryValidate(out _))
        {
            return false;
        }

        OwnedVideoFrame rented;
        lock (gate)
        {
            if (completed)
            {
                return false;
            }

            // Rented under the lock, so that nothing rents from the pipe's own pool once it is disposed.
            rented = pool.Rent(frame.Format);
        }

        VideoFrame copy = rented.Frame with
        {
            Rotation = frame.Rotation,
            CaptureTime = frame.CaptureTime,
            RtpTimestamp = frame.RtpTimestamp,
            ObservedAt = frame.ObservedAt,
            Flags = frame.Flags,
        };
        VideoFrameTransform.Scale(source, copy); // Same size and format: the rows are copied.

        var owned = new OwnedVideoFrame { Frame = copy, Lease = rented.Lease };
        if (TryWrite(owned))
        {
            return true;
        }

        owned.Dispose();
        return false;
    }

    /// <summary>Takes a frame and its lease, without copying.</summary>
    /// <returns>False when the pipe is completed or disposed; the lease then stays with the caller.</returns>
    /// <exception cref="ArgumentException">The frame has no lease.</exception>
    public bool TryWrite(in OwnedVideoFrame frame)
    {
        if (frame.Lease is null)
        {
            throw new ArgumentException("An owned frame has a lease.", nameof(frame));
        }

        OwnedVideoFrame oldest = default;
        bool handOff = false;
        lock (gate)
        {
            if (completed)
            {
                return false;
            }

            if (readWaiting)
            {
                // A read waits only while the ring is empty.
                readWaiting = false;
                readRegistration.Unregister();
                handOff = true;
            }
            else
            {
                if (count == frames.Length)
                {
                    oldest = Take();
                    Interlocked.Increment(ref dropped);
                }

                frames[(head + count) % frames.Length] = frame;
                count++;
            }
        }

        if (handOff)
        {
            pendingRead.SetResult(frame);
        }
        else if (oldest.Lease is not null)
        {
            oldest.Dispose();
        }

        return true;
    }

    /// <summary>Takes a frame and its lease, without copying, waiting while the pipe is full.</summary>
    /// <param name="frame">The frame.</param>
    /// <param name="cancellationToken">Stops waiting.</param>
    /// <returns>
    /// True once the pipe has taken the frame, which it then owns. False, when the pipe is completed or disposed before there was
    /// room; the lease then stays with the caller.
    /// </returns>
    /// <remarks>
    /// Await each call once. When the token stops it, it throws <see cref="OperationCanceledException"/> and the lease stays with
    /// the caller; a token already cancelled does so even with room. Once the pipe has taken the frame, a later cancellation
    /// changes nothing.
    /// </remarks>
    /// <exception cref="ArgumentException">The frame has no lease.</exception>
    /// <exception cref="OperationCanceledException">The token stopped the wait; the frame was not taken.</exception>
    public ValueTask<bool> WriteAsync(OwnedVideoFrame frame, CancellationToken cancellationToken = default)
    {
        if (frame.Lease is null)
        {
            throw new ArgumentException("An owned frame has a lease.", nameof(frame));
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<bool>(cancellationToken);
        }

        lock (gate)
        {
            if (completed)
            {
                return new ValueTask<bool>(false);
            }

            if (count == frames.Length)
            {
                WaitingWriter writer = spare.TryPop(out WaitingWriter? reused) ? reused : new WaitingWriter(this);
                return writer.Wait(frame, cancellationToken);
            }

            // There is room, so nobody waits, and nothing is dropped. The lock is reentrant.
            TryWrite(frame);
            return new ValueTask<bool>(true);
        }
    }

    /// <summary>
    /// Ends the stream: later writes are refused, the frames already accepted can still be read, and then
    /// <see cref="ReadAsync"/> returns null. Calling it again does nothing.
    /// </summary>
    public void Complete()
    {
        bool end;
        lock (gate)
        {
            completed = true;
            RefuseWaitingLocked();
            end = readWaiting;
            if (end)
            {
                readWaiting = false;
                readRegistration.Unregister();
            }
        }

        if (end)
        {
            pendingRead.SetResult(null);
        }
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">Another read has not finished: the pipe has one reader.</exception>
    public ValueTask<OwnedVideoFrame?> ReadAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return ValueTask.FromCanceled<OwnedVideoFrame?>(cancellationToken);
        }

        short version;
        lock (gate)
        {
            if (readInProgress)
            {
                throw new InvalidOperationException("The pipe has one reader, and its earlier read has not finished.");
            }

            if (count > 0)
            {
                return new ValueTask<OwnedVideoFrame?>(Dequeue());
            }

            if (completed)
            {
                return new ValueTask<OwnedVideoFrame?>((OwnedVideoFrame?)null);
            }

            pendingRead.Reset();
            version = pendingRead.Version;
            readInProgress = true;
            readWaiting = true;
            readToken = cancellationToken;

            // The lock is reentrant, so a token cancelled by now runs the callback here and is handled like any other.
            if (cancellationToken.CanBeCanceled)
            {
                CancellationTokenRegistration registration = cancellationToken.UnsafeRegister(
                    static (state, token) => ((BoundedVideoFramePipe)state!).CancelRead(token),
                    this);
                readRegistration = registration;
            }
        }

        return new ValueTask<OwnedVideoFrame?>(this, version);
    }

    /// <summary>
    /// Completes the pipe and returns the unread frames to their pools; a waiting or later read gets null. Frames already read
    /// stay the reader's.
    /// </summary>
    public ValueTask DisposeAsync()
    {
        lock (gate)
        {
            if (disposed)
            {
                return ValueTask.CompletedTask;
            }

            disposed = true;
            completed = true;

            // Before the ring is drained, so that the room made admits nobody.
            RefuseWaitingLocked();
        }

        // Nothing is queued once the pipe is completed, so the ring only shrinks from here.
        while (true)
        {
            OwnedVideoFrame frame;
            lock (gate)
            {
                if (count == 0)
                {
                    break;
                }

                frame = Dequeue();
            }

            frame.Dispose();
        }

        Complete();
        ownedPool?.Dispose();
        return ValueTask.CompletedTask;
    }

    OwnedVideoFrame? IValueTaskSource<OwnedVideoFrame?>.GetResult(short token)
    {
        // Throws for a stale version or a read that has not finished, and leaves the read in progress in both cases.
        if (pendingRead.GetStatus(token) == ValueTaskSourceStatus.Pending)
        {
            throw new InvalidOperationException("The read has not finished.");
        }

        try
        {
            return pendingRead.GetResult(token);
        }
        finally
        {
            lock (gate)
            {
                readInProgress = false;
            }
        }
    }

    ValueTaskSourceStatus IValueTaskSource<OwnedVideoFrame?>.GetStatus(short token) => pendingRead.GetStatus(token);

    void IValueTaskSource<OwnedVideoFrame?>.OnCompleted(
        Action<object?> continuation,
        object? state,
        short token,
        ValueTaskSourceOnCompletedFlags flags) => pendingRead.OnCompleted(continuation, state, token, flags);

    private void CancelRead(CancellationToken token)
    {
        lock (gate)
        {
            // A callback that outlived its read finds no read waiting, or one of another token, which it leaves alone.
            if (!readWaiting || readToken != token)
            {
                return;
            }

            readWaiting = false;
        }

        pendingRead.SetException(new OperationCanceledException(token));
    }

    // Called with the lock held: the oldest frame leaves, and the first waiting writer takes the room.
    private OwnedVideoFrame Dequeue()
    {
        OwnedVideoFrame frame = Take();
        if (firstWaiting is { } writer)
        {
            Remove(writer);
            frames[(head + count) % frames.Length] = writer.Frame;
            count++;
            writer.Complete(true);
        }

        return frame;
    }

    // Called with the lock held and a frame queued.
    private OwnedVideoFrame Take()
    {
        OwnedVideoFrame frame = frames[head];
        frames[head] = default;
        head = (head + 1) % frames.Length;
        count--;
        return frame;
    }

    // Called with the lock held.
    private void RefuseWaitingLocked()
    {
        while (firstWaiting is { } writer)
        {
            Remove(writer);
            writer.Complete(false);
        }
    }

    // Called with the lock held, for a writer in the list.
    private void Remove(WaitingWriter writer)
    {
        if (writer.Previous is { } previous)
        {
            previous.Next = writer.Next;
        }
        else
        {
            firstWaiting = writer.Next;
        }

        if (writer.Next is { } next)
        {
            next.Previous = writer.Previous;
        }
        else
        {
            lastWaiting = writer.Previous;
        }

        writer.Previous = writer.Next = null;
        writer.Queued = false;
    }

    // One waiting write. Its continuation runs off the lock, so completing it under the lock is safe.
    private sealed class WaitingWriter(BoundedVideoFramePipe pipe) : IValueTaskSource<bool>
    {
        private ManualResetValueTaskSourceCore<bool> core = new() { RunContinuationsAsynchronously = true };
        private CancellationTokenRegistration registration;
        private CancellationToken token;

        public WaitingWriter? Previous { get; set; }

        public WaitingWriter? Next { get; set; }

        public bool Queued { get; set; }

        public OwnedVideoFrame Frame { get; private set; }

        // Called with the lock held.
        public ValueTask<bool> Wait(in OwnedVideoFrame frame, CancellationToken cancellationToken)
        {
            Frame = frame;
            token = cancellationToken;
            Queued = true;
            Previous = pipe.lastWaiting;
            if (pipe.lastWaiting is { } last)
            {
                last.Next = this;
            }
            else
            {
                pipe.firstWaiting = this;
            }

            pipe.lastWaiting = this;
            var task = new ValueTask<bool>(this, core.Version);

            // A token cancelled by now runs the callback here, under the reentrant lock.
            registration = cancellationToken.UnsafeRegister(static state => ((WaitingWriter)state!).Cancel(), this);
            return task;
        }

        // Called with the lock held, once the writer is out of the list.
        public void Complete(bool taken)
        {
            registration.Unregister();
            Frame = default;
            core.SetResult(taken);
        }

        bool IValueTaskSource<bool>.GetResult(short version)
        {
            // Throws for a stale version or a write that has not finished, and keeps the node out of reuse in both cases.
            if (core.GetStatus(version) == ValueTaskSourceStatus.Pending)
            {
                throw new InvalidOperationException("The write has not finished.");
            }

            try
            {
                return core.GetResult(version);
            }
            finally
            {
                lock (pipe.gate)
                {
                    core.Reset();
                    registration = default;
                    pipe.spare.Push(this);
                }
            }
        }

        ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short version) => core.GetStatus(version);

        void IValueTaskSource<bool>.OnCompleted(
            Action<object?> continuation,
            object? state,
            short version,
            ValueTaskSourceOnCompletedFlags flags) => core.OnCompleted(continuation, state, version, flags);

        private void Cancel()
        {
            lock (pipe.gate)
            {
                // A callback that outlived its write finds the node idle, or waiting with another token, and leaves it.
                if (!Queued || !token.IsCancellationRequested)
                {
                    return;
                }

                pipe.Remove(this);
                Frame = default;
                core.SetException(new OperationCanceledException(token));
            }
        }
    }
}
