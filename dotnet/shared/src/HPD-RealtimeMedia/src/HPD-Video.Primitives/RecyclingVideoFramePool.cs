#nullable enable

using HPD.Buffers;

namespace HPD.Video.Primitives;

/// <summary>
/// The default <see cref="IVideoFramePool"/>: it keeps a fixed-size buffer and a reusable lease for every frame it hands out,
/// shelved by format, so that renting and returning allocate nothing once a format has as many frames as are ever
/// outstanding at once.
/// </summary>
/// <remarks>
/// <para>
/// Renting and disposing frames are safe from any thread. <see cref="Reserve"/> builds the frames of a format ahead of time.
/// </para>
/// <para>
/// A disposed frame's lease is poisoned until the pool hands it out again, so each frame is disposed exactly once and dropped:
/// a frame or lease kept past its disposal is the next owner's.
/// </para>
/// </remarks>
public sealed class RecyclingVideoFramePool : IVideoFramePool, IDisposable
{
    private readonly IByteBufferPool buffers;
    private readonly int maxRetainedPerFormat;
    private readonly int maxRetainedFormats;
    private readonly Lock sync = new();
    private readonly Dictionary<VideoFrameFormat, Shelf> shelves = [];
    private long clock;
    private bool disposed;

    /// <summary>Initializes a new instance of the <see cref="RecyclingVideoFramePool"/> class.</summary>
    /// <param name="buffers">Where the frames' buffers come from; an <see cref="ArrayPoolByteBufferPool"/> by default.</param>
    /// <param name="maxRetainedPerFormat">The most returned frames of one format the pool keeps.</param>
    /// <param name="maxRetainedFormats">
    /// The most formats the pool keeps frames of. A new format beyond this releases the frames of the format rented longest
    /// ago, so that a stream that changes resolution does not keep every size it has had.
    /// </param>
    public RecyclingVideoFramePool(IByteBufferPool? buffers = null, int maxRetainedPerFormat = 16, int maxRetainedFormats = 4)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRetainedPerFormat);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxRetainedFormats);
        this.buffers = buffers ?? new ArrayPoolByteBufferPool();
        this.maxRetainedPerFormat = maxRetainedPerFormat;
        this.maxRetainedFormats = maxRetainedFormats;
    }

    /// <summary>Builds frames of a format until the pool keeps at least <paramref name="count"/> of them ready.</summary>
    /// <param name="format">The format.</param>
    /// <param name="count">The frames to have ready, at most the pool's retention per format.</param>
    /// <exception cref="InvalidOperationException">The format is not valid.</exception>
    public void Reserve(VideoFrameFormat format, int count)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(count);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(count, maxRetainedPerFormat);
        int length = format.ByteLength;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Shelf shelf = GetShelf(format);
            while (shelf.Free.Count < count)
            {
                shelf.Free.Push(Create(format, length));
            }
        }
    }

    /// <inheritdoc />
    /// <exception cref="InvalidOperationException">The format is not valid.</exception>
    /// <exception cref="ObjectDisposedException">The pool was disposed.</exception>
    public OwnedVideoFrame Rent(VideoFrameFormat format)
    {
        int length = format.ByteLength;
        Slot? slot;
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            GetShelf(format).Free.TryPop(out slot);
        }

        slot ??= Create(format, length);
        slot.MarkRented();
        return new OwnedVideoFrame { Frame = slot.Frame, Lease = slot };
    }

    /// <summary>Releases the frames the pool keeps. A frame still rented is released when it is disposed.</summary>
    public void Dispose()
    {
        lock (sync)
        {
            disposed = true;
            foreach (Shelf shelf in shelves.Values)
            {
                Release(shelf);
            }

            shelves.Clear();
        }
    }

    private Slot Create(VideoFrameFormat format, int length) => new(this, buffers.Rent(length), format, length);

    private Shelf GetShelf(VideoFrameFormat format)
    {
        if (!shelves.TryGetValue(format, out Shelf? shelf))
        {
            if (shelves.Count >= maxRetainedFormats)
            {
                EvictOldest();
            }

            shelf = new Shelf();
            shelves.Add(format, shelf);
        }

        shelf.LastRented = ++clock;
        return shelf;
    }

    private void EvictOldest()
    {
        VideoFrameFormat oldest = default;
        Shelf? found = null;
        foreach ((VideoFrameFormat format, Shelf shelf) in shelves)
        {
            if (found is null || shelf.LastRented < found.LastRented)
            {
                oldest = format;
                found = shelf;
            }
        }

        shelves.Remove(oldest);
        Release(found!);
    }

    private static void Release(Shelf shelf)
    {
        while (shelf.Free.TryPop(out Slot? slot))
        {
            slot.Release();
        }
    }

    private void Return(Slot slot)
    {
        lock (sync)
        {
            if (!disposed && shelves.TryGetValue(slot.Frame.Format, out Shelf? shelf) && shelf.Free.Count < maxRetainedPerFormat)
            {
                shelf.Free.Push(slot);
                return;
            }
        }

        slot.Release();
    }

    private sealed class Shelf
    {
        public Stack<Slot> Free { get; } = new();

        public long LastRented { get; set; }
    }

    // One frame's buffer and the lease handed out with it, recycled together.
    private sealed class Slot(RecyclingVideoFramePool owner, IByteBufferLease buffer, VideoFrameFormat format, int length) : IByteBufferLease
    {
        private int rented;

        public VideoFrame Frame { get; } = VideoFrame.CreateContiguous(format, buffer.Memory[..length]);

        public Memory<byte> Memory
        {
            get
            {
                ObjectDisposedException.ThrowIf(Volatile.Read(ref rented) == 0, this);
                return buffer.Memory[..length];
            }
        }

        public void MarkRented() => Volatile.Write(ref rented, 1);

        public void Dispose()
        {
            ObjectDisposedException.ThrowIf(Interlocked.Exchange(ref rented, 0) == 0, this);
            owner.Return(this);
        }

        public void Release() => buffer.Dispose();
    }
}
