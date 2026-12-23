#nullable enable

using System.Threading.Tasks.Sources;

namespace HPD.Video.Primitives;

/// <summary>
/// A bounded in-memory video source and sink over a preallocated ring, for any number of writers and one reader.
/// </summary>
/// <remarks>
/// <para>
/// A write never waits. When the pipe is full the oldest frame is dropped, returned to its pool and counted in
/// <see cref="DroppedFrameCount"/>. An owned frame is kept as it is; a borrowed one is copied into a frame of the pipe's pool.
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
                    oldest = Dequeue();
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

    // Called with the lock held and a frame queued.
    private OwnedVideoFrame Dequeue()
    {
        OwnedVideoFrame frame = frames[head];
        frames[head] = default;
        head = (head + 1) % frames.Length;
        count--;
        return frame;
    }
}
