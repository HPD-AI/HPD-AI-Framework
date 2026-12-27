#nullable enable

using HPD.Buffers;

namespace HPD.Buffers.Tests.Ownership;

public sealed class ArrayPoolByteBufferPoolTests
{
    [Fact]
    public void Rent_ReturnsAtLeastRequestedLength()
    {
        var pool = new ArrayPoolByteBufferPool();

        using IByteBufferLease lease = pool.Rent(1024);

        Assert.True(lease.Memory.Length >= 1024);
    }

    [Fact]
    public void Rent_AllowsZeroLengthRequest()
    {
        var pool = new ArrayPoolByteBufferPool();

        using IByteBufferLease lease = pool.Rent(0);

        Assert.True(lease.Memory.Length >= 0);
    }

    [Fact]
    public void Rent_RejectsNegativeLength()
    {
        var pool = new ArrayPoolByteBufferPool();

        Assert.Throws<ArgumentOutOfRangeException>(() => pool.Rent(-1));
    }

    [Fact]
    public void Lease_SecondDisposeThrows()
    {
        var pool = new ArrayPoolByteBufferPool();
        IByteBufferLease lease = pool.Rent(16);

        lease.Dispose();

        Assert.Throws<ObjectDisposedException>(lease.Dispose);
    }

    [Fact]
    public void Lease_UseAfterDisposeThrows()
    {
        var pool = new ArrayPoolByteBufferPool();
        IByteBufferLease lease = pool.Rent(16);

        lease.Dispose();

        Assert.Throws<ObjectDisposedException>(() => lease.Memory);
    }

    [Fact]
    public void Lease_IsRecycledAndResetForTheNextRent()
    {
        var backingPool = new RecordingArrayPool();
        var pool = new ArrayPoolByteBufferPool(backingPool);
        IByteBufferLease first = pool.Rent(8);
        first.Dispose();

        using IByteBufferLease second = pool.Rent(8);

        Assert.Same(first, second);
        Assert.Equal(backingPool.Buffer.Length, second.Memory.Length);
    }

    [Fact]
    public void Lease_OutstandingLeasesAreDistinct()
    {
        var pool = new ArrayPoolByteBufferPool();

        using IByteBufferLease first = pool.Rent(8);
        using IByteBufferLease second = pool.Rent(8);

        Assert.NotSame(first, second);
    }

    [Fact]
    public async Task Lease_RentAndReturnAreThreadSafe()
    {
        var pool = new ArrayPoolByteBufferPool();

        Task[] workers = [.. Enumerable.Range(1, 8).Select(worker => Task.Run(() =>
        {
            for (int i = 0; i < 5_000; i++)
            {
                IByteBufferLease lease = pool.Rent(64);
                lease.Memory.Span[..64].Fill((byte)worker);
                Thread.SpinWait(5);

                // Another owner of the same array or lease object would have overwritten the fill.
                Assert.Equal(-1, lease.Memory.Span[..64].IndexOfAnyExcept((byte)worker));
                lease.Dispose();
            }
        }))];

        await Task.WhenAll(workers);
    }

    [Fact]
    public async Task Lease_ConcurrentDisposeReturnsOnce()
    {
        for (int round = 0; round < 200; round++)
        {
            var backingPool = new RecordingArrayPool();
            var pool = new ArrayPoolByteBufferPool(backingPool);
            IByteBufferLease lease = pool.Rent(8);
            int refused = 0;

            await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            {
                try
                {
                    lease.Dispose();
                }
                catch (ObjectDisposedException)
                {
                    Interlocked.Increment(ref refused);
                }
            })));

            Assert.Equal(1, refused);
            Assert.Equal(1, backingPool.ReturnCount);
        }
    }

    [Fact]
    public void RentAndReturn_InSteadyStateAllocateNothing()
    {
        var pool = new ArrayPoolByteBufferPool();
        for (int i = 0; i < 100; i++)
        {
            RentTwoAndReturn(pool);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 10_000; i++)
        {
            RentTwoAndReturn(pool);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        static void RentTwoAndReturn(ArrayPoolByteBufferPool pool)
        {
            IByteBufferLease small = pool.Rent(1_200);
            IByteBufferLease large = pool.Rent(1_400_000);
            small.Dispose();
            large.Dispose();
        }
    }

    [Fact]
    public void Lease_MemoryCanCarryRetainedPayloadUntilDisposed()
    {
        var pool = new ArrayPoolByteBufferPool();
        using IByteBufferLease lease = pool.Rent(4);

        ReadOnlySpan<byte> payload = [1, 2, 3, 4];
        payload.CopyTo(lease.Memory.Span[..4]);

        Assert.Equal([1, 2, 3, 4], lease.Memory[..4].ToArray());
    }

    [Fact]
    public void Lease_DisposeReturnsBufferWithConfiguredClearPolicy()
    {
        var backingPool = new RecordingArrayPool();
        var pool = new ArrayPoolByteBufferPool(backingPool, clearOnReturn: true);

        using (IByteBufferLease lease = pool.Rent(8))
        {
            lease.Memory.Span[0] = 0x5A;
        }

        Assert.Equal(8, backingPool.LastMinimumLength);
        Assert.Same(backingPool.Buffer, backingPool.LastReturnedArray);
        Assert.True(backingPool.LastClearArray);
    }

    private sealed class RecordingArrayPool : System.Buffers.ArrayPool<byte>
    {
        public byte[] Buffer { get; } = new byte[16];

        public int LastMinimumLength { get; private set; }

        public byte[]? LastReturnedArray { get; private set; }

        public bool LastClearArray { get; private set; }

        public int ReturnCount { get; private set; }

        public override byte[] Rent(int minimumLength)
        {
            LastMinimumLength = minimumLength;
            return Buffer;
        }

        public override void Return(byte[] array, bool clearArray = false)
        {
            ReturnCount++;
            LastReturnedArray = array;
            LastClearArray = clearArray;
        }
    }
}
