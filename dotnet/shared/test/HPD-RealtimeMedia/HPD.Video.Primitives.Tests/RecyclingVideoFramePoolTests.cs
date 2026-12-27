#nullable enable

using HPD.Buffers;
using HPD.Video.Primitives;

namespace HPD.Video.Primitives.Tests;

public sealed class RecyclingVideoFramePoolTests
{
    private static readonly VideoFrameFormat Small = new() { PixelFormat = VideoPixelFormat.I420, Width = 64, Height = 36 };
    private static readonly VideoFrameFormat Odd = new() { PixelFormat = VideoPixelFormat.Nv12, Width = 33, Height = 17 };

    [Fact]
    public void Rent_GivesAContiguousValidFrame()
    {
        using var pool = new RecyclingVideoFramePool();

        using OwnedVideoFrame frame = pool.Rent(Odd);

        Assert.Equal(Odd, frame.Frame.Format);
        Assert.True(frame.Frame.TryValidate(out string? reason), reason);
        Assert.Equal(Odd.ByteLength, frame.Lease.Memory.Length);
    }

    [Fact]
    public void Dispose_RecyclesTheFrameAndItsLease()
    {
        using var pool = new RecyclingVideoFramePool();
        OwnedVideoFrame first = pool.Rent(Small);
        first.Frame.Y.Data.Span[0] = 42;
        first.Dispose();

        using OwnedVideoFrame second = pool.Rent(Small);

        Assert.Same(first.Lease, second.Lease);
        Assert.Equal(42, second.Frame.Y.Data.Span[0]);
    }

    [Fact]
    public void Lease_IsPoisonedAfterDispose()
    {
        using var pool = new RecyclingVideoFramePool();
        OwnedVideoFrame frame = pool.Rent(Small);

        frame.Dispose();

        Assert.Throws<ObjectDisposedException>(() => frame.Lease.Memory);
        Assert.Throws<ObjectDisposedException>(frame.Dispose);
    }

    [Fact]
    public void Frames_OfDifferentFormatsAreShelvedApart()
    {
        using var pool = new RecyclingVideoFramePool();
        pool.Rent(Small).Dispose();

        using OwnedVideoFrame odd = pool.Rent(Odd);

        Assert.Equal(Odd, odd.Frame.Format);
    }

    [Fact]
    public void Reserve_BuildsFramesAheadOfTime()
    {
        var buffers = new CountingBufferPool();
        using var pool = new RecyclingVideoFramePool(buffers);

        pool.Reserve(Small, 3);
        Assert.Equal(3, buffers.Rented);
        OwnedVideoFrame[] frames = [pool.Rent(Small), pool.Rent(Small), pool.Rent(Small)];

        Assert.Equal(3, buffers.Rented);
        foreach (OwnedVideoFrame frame in frames)
        {
            frame.Dispose();
        }

        Assert.Equal(0, buffers.Returned);
    }

    [Fact]
    public void Return_BeyondTheRetentionReleasesTheBuffer()
    {
        var buffers = new CountingBufferPool();
        using var pool = new RecyclingVideoFramePool(buffers, maxRetainedPerFormat: 1);
        OwnedVideoFrame first = pool.Rent(Small);
        OwnedVideoFrame second = pool.Rent(Small);

        first.Dispose();
        second.Dispose();

        Assert.Equal(1, buffers.Returned);
    }

    [Fact]
    public void NewFormat_BeyondTheLimitReleasesTheFormatRentedLongestAgo()
    {
        var buffers = new CountingBufferPool();
        using var pool = new RecyclingVideoFramePool(buffers, maxRetainedFormats: 1);
        pool.Rent(Small).Dispose();
        OwnedVideoFrame outstanding = pool.Rent(Small);

        using OwnedVideoFrame odd = pool.Rent(Odd);
        outstanding.Dispose();

        // The shelved Small frame went at once, the outstanding one when it came back.
        Assert.Equal(1, buffers.Returned);
        Assert.Equal(2, buffers.Rented);
    }

    [Fact]
    public void DisposedPool_ReleasesEveryBufferAndRefusesToRent()
    {
        var buffers = new CountingBufferPool();
        var pool = new RecyclingVideoFramePool(buffers);
        OwnedVideoFrame outstanding = pool.Rent(Small);
        pool.Rent(Small).Dispose();

        pool.Dispose();
        outstanding.Dispose();

        Assert.Equal(2, buffers.Returned);
        Assert.Throws<ObjectDisposedException>(() => pool.Rent(Small));
    }

    [Fact]
    public async Task RentAndDispose_AreThreadSafe()
    {
        using var pool = new RecyclingVideoFramePool();

        Task[] workers = [.. Enumerable.Range(1, 8).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 2_000; i++)
            {
                OwnedVideoFrame frame = pool.Rent(Odd);
                frame.Frame.Y.Data.Span.Fill((byte)worker);
                Thread.SpinWait(5);
                Assert.Equal(-1, frame.Frame.Y.Data.Span.IndexOfAnyExcept((byte)worker));
                frame.Dispose();
            }
        }))];

        await Task.WhenAll(workers);
    }

    [Fact]
    public void OwnedSink_TakesTheLeaseOnlyWhenItAccepts()
    {
        using var pool = new RecyclingVideoFramePool();
        var sink = new KeepingSink(capacity: 1);
        OwnedVideoFrame first = pool.Rent(Small);
        first.Frame.Y.Data.Span[0] = 7;
        OwnedVideoFrame second = pool.Rent(Small);

        Assert.True(((IOwnedVideoFrameSink)sink).TryWrite(first));
        Assert.False(((IOwnedVideoFrameSink)sink).TryWrite(second));
        second.Dispose(); // refused, so still the caller's

        OwnedVideoFrame kept = sink.Kept.Single();
        Assert.Equal(7, kept.Frame.Y.Data.Span[0]);
        Assert.Equal(Small.ByteLength, kept.Lease.Memory.Length);
        using (OwnedVideoFrame other = pool.Rent(Small))
        {
            Assert.NotSame(kept.Lease, other.Lease);
        }

        kept.Dispose();
    }

    [Fact]
    public void RentAndReturn_AfterReservingAllocateNothing()
    {
        using var pool = new RecyclingVideoFramePool();
        pool.Reserve(Small, 2);
        RentTwoAndReturn(pool);

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            RentTwoAndReturn(pool);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        static void RentTwoAndReturn(RecyclingVideoFramePool pool)
        {
            OwnedVideoFrame first = pool.Rent(Small);
            OwnedVideoFrame second = pool.Rent(Small);
            first.Dispose();
            second.Dispose();
        }
    }

    private sealed class KeepingSink(int capacity) : IOwnedVideoFrameSink
    {
        public List<OwnedVideoFrame> Kept { get; } = [];

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            if (Kept.Count == capacity)
            {
                return false;
            }

            Kept.Add(frame);
            return true;
        }
    }

    private sealed class CountingBufferPool : IByteBufferPool
    {
        public int Rented { get; private set; }

        public int Returned { get; private set; }

        public IByteBufferLease Rent(int minimumLength)
        {
            Rented++;
            return new Lease(this, new byte[minimumLength]);
        }

        private sealed class Lease(CountingBufferPool owner, byte[] buffer) : IByteBufferLease
        {
            public Memory<byte> Memory => buffer;

            public void Dispose() => owner.Returned++;
        }
    }
}
