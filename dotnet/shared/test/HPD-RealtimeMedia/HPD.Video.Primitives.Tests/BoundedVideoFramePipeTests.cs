#nullable enable

using HPD.Buffers;
using HPD.Video.Primitives;
using static HPD.Video.Primitives.Tests.TestPictures;

namespace HPD.Video.Primitives.Tests;

public sealed class BoundedVideoFramePipeTests
{
    private static readonly VideoFrameFormat Small = Format(VideoPixelFormat.I420, 16, 8);

    [Fact]
    public async Task OwnedFrames_PassThroughInOrderWithoutACopy()
    {
        var pool = new TrackingPool();
        await using var pipe = new BoundedVideoFramePipe(4, pool);
        OwnedVideoFrame first = pool.Rent(Small);
        OwnedVideoFrame second = pool.Rent(Small);

        Assert.True(pipe.TryWrite(first));
        Assert.True(pipe.TryWrite(second));

        Assert.Same(first.Lease, (await pipe.ReadAsync())!.Value.Lease);
        Assert.Same(second.Lease, (await pipe.ReadAsync())!.Value.Lease);
        Assert.Equal(2, pool.Rented);
        Assert.Equal(0, pool.Returned);
    }

    [Fact]
    public async Task BorrowedFrame_IsCopiedWithItsMetadata()
    {
        var random = new Random(1);
        await using var pipe = new BoundedVideoFramePipe(2);
        VideoFrame borrowed = Create(Format(VideoPixelFormat.Nv12, 33, 9), random, maxPadding: 5) with
        {
            Rotation = VideoRotation.Clockwise270,
            CaptureTime = TimeSpan.FromSeconds(3),
            RtpTimestamp = 1234u,
            ObservedAt = DateTimeOffset.UnixEpoch,
            Flags = VideoFrameFlags.Discontinuity,
        };
        byte[] y = Samples(borrowed, 0);
        byte[] u = Samples(borrowed, 1);

        Assert.True(pipe.TryWrite(borrowed));
        borrowed.Y.Data.Span.Clear();
        borrowed.U.Data.Span.Clear();
        using OwnedVideoFrame read = (await pipe.ReadAsync())!.Value;

        Assert.Equal(borrowed.Format, read.Frame.Format);
        Assert.Equal(y, Samples(read.Frame, 0));
        Assert.Equal(u, Samples(read.Frame, 1));
        Assert.Equal(VideoRotation.Clockwise270, read.Frame.Rotation);
        Assert.Equal(TimeSpan.FromSeconds(3), read.Frame.CaptureTime);
        Assert.Equal(1234u, read.Frame.RtpTimestamp);
        Assert.Equal(DateTimeOffset.UnixEpoch, read.Frame.ObservedAt);
        Assert.Equal(VideoFrameFlags.Discontinuity, read.Frame.Flags);
    }

    [Fact]
    public async Task InvalidBorrowedFrame_IsRefused()
    {
        var pool = new TrackingPool();
        await using var pipe = new BoundedVideoFramePipe(1, pool);

        Assert.False(pipe.TryWrite(default(VideoFrame)));

        Assert.Equal(0, pool.Rented);
        Assert.Throws<ArgumentException>(() => pipe.TryWrite(default(OwnedVideoFrame)));
    }

    [Fact]
    public async Task FullPipe_DropsTheOldestReturnsItAndCountsIt()
    {
        var pool = new TrackingPool();
        await using var pipe = new BoundedVideoFramePipe(2, pool);
        OwnedVideoFrame[] frames = [pool.Rent(Small), pool.Rent(Small), pool.Rent(Small), pool.Rent(Small)];

        foreach (OwnedVideoFrame frame in frames)
        {
            Assert.True(pipe.TryWrite(frame));
        }

        Assert.Equal(2, pipe.DroppedFrameCount);
        Assert.Equal(2, pipe.Count);
        Assert.Equal(2, pool.Returned);
        Assert.True(((TrackingLease)frames[0].Lease).IsReturned);
        Assert.True(((TrackingLease)frames[1].Lease).IsReturned);
        Assert.Same(frames[2].Lease, (await pipe.ReadAsync())!.Value.Lease);
        Assert.Same(frames[3].Lease, (await pipe.ReadAsync())!.Value.Lease);
    }

    [Fact]
    public async Task Complete_LeavesTheQueuedFramesReadableThenEndsAndRefusesWrites()
    {
        var pool = new TrackingPool();
        await using var pipe = new BoundedVideoFramePipe(2, pool);
        pipe.TryWrite(pool.Rent(Small));

        pipe.Complete();
        OwnedVideoFrame late = pool.Rent(Small);
        VideoFrame borrowed = Create(Small, new Random(2));

        Assert.False(pipe.TryWrite(late));
        Assert.False(pipe.TryWrite(borrowed));
        Assert.Equal(2, pool.Rented); // Nothing was rented for the borrowed frame.
        Assert.False(((TrackingLease)late.Lease).IsReturned); // A refused lease stays the caller's.
        late.Dispose();
        (await pipe.ReadAsync())!.Value.Dispose();
        Assert.Null(await pipe.ReadAsync());
        Assert.Null(await pipe.ReadAsync());
        Assert.Equal(pool.Rented, pool.Returned);
    }

    [Fact]
    public async Task Dispose_ReturnsTheUnreadFramesAndEnds()
    {
        var pool = new TrackingPool();
        var pipe = new BoundedVideoFramePipe(3, pool);
        pipe.TryWrite(pool.Rent(Small));
        pipe.TryWrite(pool.Rent(Small));
        OwnedVideoFrame read = (await pipe.ReadAsync())!.Value;

        await pipe.DisposeAsync();
        await pipe.DisposeAsync();

        Assert.Equal(1, pool.Returned);
        Assert.False(((TrackingLease)read.Lease).IsReturned);
        Assert.Null(await pipe.ReadAsync());
        Assert.False(pipe.TryWrite(read));
        read.Dispose();
        Assert.Equal(2, pool.Returned);
    }

    [Fact]
    public async Task WaitingRead_TakesTheNextFrame()
    {
        var pool = new TrackingPool();
        await using var pipe = new BoundedVideoFramePipe(1, pool);
        ValueTask<OwnedVideoFrame?> read = pipe.ReadAsync();
        Assert.False(read.IsCompleted);
        OwnedVideoFrame frame = pool.Rent(Small);

        pipe.TryWrite(frame);

        Assert.Same(frame.Lease, (await read)!.Value.Lease);
        Assert.Equal(0, pipe.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitingRead_GetsNullAtTheEnd(bool dispose)
    {
        var pipe = new BoundedVideoFramePipe(1);
        ValueTask<OwnedVideoFrame?> read = pipe.ReadAsync();

        if (dispose)
        {
            await pipe.DisposeAsync();
        }
        else
        {
            pipe.Complete();
        }

        Assert.Null(await read);
        await pipe.DisposeAsync();
    }

    [Fact]
    public async Task CancelledRead_TakesNoFrameAndTheNextReadGetsIt()
    {
        var pool = new TrackingPool();
        await using var pipe = new BoundedVideoFramePipe(1, pool);
        using var cancellation = new CancellationTokenSource();
        ValueTask<OwnedVideoFrame?> read = pipe.ReadAsync(cancellation.Token);

        cancellation.Cancel();
        OwnedVideoFrame frame = pool.Rent(Small);
        pipe.TryWrite(frame);

        OperationCanceledException thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await read);
        Assert.Equal(cancellation.Token, thrown.CancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pipe.ReadAsync(cancellation.Token));
        Assert.Equal(1, pipe.Count);
        Assert.Same(frame.Lease, (await pipe.ReadAsync())!.Value.Lease);
    }

    [Fact]
    public async Task ASecondReadWhileOneIsOutstanding_IsRefused()
    {
        await using var pipe = new BoundedVideoFramePipe(1);
        ValueTask<OwnedVideoFrame?> read = pipe.ReadAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(async () => await pipe.ReadAsync());

        pipe.Complete();
        Assert.Null(await read);
    }

    [Fact]
    public async Task ConcurrentWritersCancellationAndDispose_ReturnEveryFrameExactlyOnce()
    {
        var random = new Random(3);
        for (int round = 0; round < 200; round++)
        {
            var pool = new TrackingPool();
            var pipe = new BoundedVideoFramePipe(3, pool);
            VideoFrame borrowed = Create(Small, random);
            int disposeAfter = random.Next(0, 300);
            var written = 0;
            var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Task[] writers = [.. Enumerable.Range(0, 3).Select(writer => Task.Run(() =>
            {
                for (int i = 0; i < 100; i++)
                {
                    if (writer == 0)
                    {
                        pipe.TryWrite(borrowed);
                    }
                    else
                    {
                        OwnedVideoFrame frame = pool.Rent(Small);
                        if (!pipe.TryWrite(frame))
                        {
                            frame.Dispose();
                        }
                    }

                    if (Interlocked.Increment(ref written) > disposeAfter)
                    {
                        stop.TrySetResult();
                    }
                }
            }))];
            Task reader = Task.Run(async () =>
            {
                while (true)
                {
                    using var cancellation = new CancellationTokenSource();
                    ValueTask<OwnedVideoFrame?> read = pipe.ReadAsync(cancellation.Token);
                    Task cancel = Task.Run(cancellation.Cancel);
                    try
                    {
                        OwnedVideoFrame? frame = await read;
                        if (frame is null)
                        {
                            return;
                        }

                        frame.Value.Dispose(); // Throws if the pipe returned it too.
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    await cancel;
                }
            });

            await stop.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await pipe.DisposeAsync();
            await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(30));
            await reader.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(pool.Rented, pool.Returned);
        }
    }

    [Fact]
    public void SteadyState_AllocatesNothing()
    {
        var pipe = new BoundedVideoFramePipe(2);
        using var pool = new RecyclingVideoFramePool();
        VideoFrame borrowed = Create(Small, new Random(4));
        using var cancellation = new CancellationTokenSource();

        void Run()
        {
            // Queued, dropped and read back.
            for (int i = 0; i < 3; i++)
            {
                pipe.TryWrite(borrowed);
                pipe.TryWrite(pool.Rent(Small));
            }

            for (int i = 0; i < 2; i++)
            {
                pipe.ReadAsync(cancellation.Token).GetAwaiter().GetResult()!.Value.Dispose();
            }

            // A read that waits for its frame.
            ValueTask<OwnedVideoFrame?> read = pipe.ReadAsync(cancellation.Token);
            pipe.TryWrite(borrowed);
            read.GetAwaiter().GetResult()!.Value.Dispose();
        }

        for (int i = 0; i < 100; i++)
        {
            Run();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            Run();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public async Task WriteAsync_WaitsForRoom_AndServesWritersInOrder()
    {
        var pool = new TrackingPool();
        await using var pipe = new BoundedVideoFramePipe(1, pool);
        OwnedVideoFrame[] frames = [pool.Rent(Small), pool.Rent(Small), pool.Rent(Small)];

        Assert.True(await pipe.WriteAsync(frames[0]));
        ValueTask<bool> second = pipe.WriteAsync(frames[1]);
        ValueTask<bool> third = pipe.WriteAsync(frames[2]);
        Assert.False(second.IsCompleted);
        Assert.False(third.IsCompleted);

        Assert.Same(frames[0].Lease, (await pipe.ReadAsync())!.Value.Lease);
        Assert.True(await Soon(second));
        Assert.False(third.IsCompleted);
        Assert.Same(frames[1].Lease, (await pipe.ReadAsync())!.Value.Lease);
        Assert.True(await Soon(third));
        Assert.Same(frames[2].Lease, (await pipe.ReadAsync())!.Value.Lease);
        Assert.Equal(0, pipe.DroppedFrameCount);
        Assert.Equal(0, pool.Returned);
    }

    [Fact]
    public async Task WriteAsync_GivesAWaitingReaderItsFrame()
    {
        var pool = new TrackingPool();
        await using var pipe = new BoundedVideoFramePipe(1, pool);
        ValueTask<OwnedVideoFrame?> read = pipe.ReadAsync();
        OwnedVideoFrame frame = pool.Rent(Small);

        Assert.True(await pipe.WriteAsync(frame));
        Assert.Same(frame.Lease, (await read)!.Value.Lease);
        Assert.Equal(0, pipe.Count);
    }

    [Fact]
    public async Task TryWriteBesideAWaitingWriter_DropsTheOldestQueuedAndGoesFirst()
    {
        var pool = new TrackingPool();
        await using var pipe = new BoundedVideoFramePipe(1, pool);
        OwnedVideoFrame[] frames = [pool.Rent(Small), pool.Rent(Small), pool.Rent(Small)];
        Assert.True(pipe.TryWrite(frames[0]));
        ValueTask<bool> waiting = pipe.WriteAsync(frames[1]);

        Assert.True(pipe.TryWrite(frames[2]));

        Assert.False(waiting.IsCompleted);
        Assert.True(((TrackingLease)frames[0].Lease).IsReturned);
        Assert.Equal(1, pipe.DroppedFrameCount);
        Assert.Same(frames[2].Lease, (await pipe.ReadAsync())!.Value.Lease);
        Assert.True(await Soon(waiting));
        Assert.Same(frames[1].Lease, (await pipe.ReadAsync())!.Value.Lease);
    }

    [Fact]
    public async Task WriteAsync_Cancelled_LeavesTheFrameWithTheCaller_AndTheOthersInOrder()
    {
        var pool = new TrackingPool();
        await using var pipe = new BoundedVideoFramePipe(1, pool);
        OwnedVideoFrame[] frames = [pool.Rent(Small), pool.Rent(Small), pool.Rent(Small), pool.Rent(Small)];
        using var cancellation = new CancellationTokenSource();
        Assert.True(await pipe.WriteAsync(frames[0]));
        ValueTask<bool> first = pipe.WriteAsync(frames[1]);
        ValueTask<bool> cancelled = pipe.WriteAsync(frames[2], cancellation.Token);
        ValueTask<bool> last = pipe.WriteAsync(frames[3]);

        await cancellation.CancelAsync();
        OperationCanceledException thrown = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Soon(cancelled));
        Assert.Equal(cancellation.Token, thrown.CancellationToken);
        Assert.False(((TrackingLease)frames[2].Lease).IsReturned);

        Assert.Same(frames[0].Lease, (await pipe.ReadAsync())!.Value.Lease);
        Assert.Same(frames[1].Lease, (await pipe.ReadAsync())!.Value.Lease);
        Assert.Same(frames[3].Lease, (await pipe.ReadAsync())!.Value.Lease);
        Assert.True(await Soon(first));
        Assert.True(await Soon(last));

        // A token already cancelled takes nothing, even with room.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await pipe.WriteAsync(frames[2], cancellation.Token));
        Assert.Equal(0, pipe.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteAsync_AtTheEnd_IsRefusedAndTheFrameStaysTheCallers(bool dispose)
    {
        var pool = new TrackingPool();
        var pipe = new BoundedVideoFramePipe(1, pool);
        OwnedVideoFrame[] frames = [pool.Rent(Small), pool.Rent(Small), pool.Rent(Small)];
        Assert.True(await pipe.WriteAsync(frames[0]));
        ValueTask<bool> waiting = pipe.WriteAsync(frames[1]);

        if (dispose)
        {
            await pipe.DisposeAsync();
        }
        else
        {
            pipe.Complete();
        }

        Assert.False(await Soon(waiting));
        Assert.False(await pipe.WriteAsync(frames[2]));
        Assert.False(((TrackingLease)frames[1].Lease).IsReturned);
        Assert.False(((TrackingLease)frames[2].Lease).IsReturned);
        Assert.Equal(dispose ? 1 : 0, pool.Returned);

        // The frame the pipe had taken is read after Complete, and returned by disposal.
        OwnedVideoFrame? left = await pipe.ReadAsync();
        Assert.Equal(dispose ? null : frames[0].Lease, left?.Lease);
        await pipe.DisposeAsync();
    }

    [Fact]
    public async Task ConcurrentWaitingWritersCancellationAndDispose_ReturnEveryFrameExactlyOnce()
    {
        var random = new Random(5);
        for (int round = 0; round < 200; round++)
        {
            var pool = new TrackingPool();
            var pipe = new BoundedVideoFramePipe(2, pool);
            int disposeAfter = random.Next(0, 200);
            int written = 0;
            var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            Task[] writers = [.. Enumerable.Range(0, 3).Select(writer => Task.Run(async () =>
            {
                for (int i = 0; i < 100; i++)
                {
                    OwnedVideoFrame frame = pool.Rent(Small);
                    using var cancellation = new CancellationTokenSource();
                    ValueTask<bool> write = pipe.WriteAsync(frame, cancellation.Token);
                    Task cancel = i % 3 == writer ? Task.Run(cancellation.Cancel) : Task.CompletedTask;
                    try
                    {
                        if (!await write)
                        {
                            frame.Dispose();
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        frame.Dispose();
                    }

                    await cancel;
                    if (Interlocked.Increment(ref written) > disposeAfter)
                    {
                        stop.TrySetResult();
                    }
                }
            }))];
            Task reader = Task.Run(async () =>
            {
                while (await pipe.ReadAsync() is { } frame)
                {
                    frame.Dispose(); // Throws if the pipe returned it too.
                }
            });

            await stop.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await pipe.DisposeAsync();
            await Task.WhenAll(writers).WaitAsync(TimeSpan.FromSeconds(30));
            await reader.WaitAsync(TimeSpan.FromSeconds(30));

            Assert.Equal(pool.Rented, pool.Returned);
        }
    }

    [Fact]
    public void WriteAsync_ThatWaitsForEveryFrame_AllocatesNothing()
    {
        var pipe = new BoundedVideoFramePipe(1);
        using var pool = new RecyclingVideoFramePool();
        using var cancellation = new CancellationTokenSource();
        pipe.TryWrite(pool.Rent(Small));

        void Run()
        {
            ValueTask<bool> write = pipe.WriteAsync(pool.Rent(Small), cancellation.Token);
            pipe.ReadAsync(cancellation.Token).GetAwaiter().GetResult()!.Value.Dispose();
            if (!write.GetAwaiter().GetResult())
            {
                throw new InvalidOperationException("The frame was not taken.");
            }
        }

        for (int i = 0; i < 100; i++)
        {
            Run();
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1_000; i++)
        {
            Run();
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    // A write that should have ended: a broken pipe fails the test rather than hanging it.
    private static Task<bool> Soon(ValueTask<bool> write) => write.AsTask().WaitAsync(TimeSpan.FromSeconds(10));

    private sealed class TrackingPool : IVideoFramePool
    {
        private int rented;
        private int returned;

        public int Rented => Volatile.Read(ref rented);

        public int Returned => Volatile.Read(ref returned);

        public OwnedVideoFrame Rent(VideoFrameFormat format)
        {
            Interlocked.Increment(ref rented);
            var lease = new TrackingLease(this, new byte[format.ByteLength]);
            return new OwnedVideoFrame { Frame = VideoFrame.CreateContiguous(format, lease.Memory), Lease = lease };
        }

        public void Return() => Interlocked.Increment(ref returned);
    }

    private sealed class TrackingLease(TrackingPool pool, byte[] buffer) : IByteBufferLease
    {
        private int disposed;

        public bool IsReturned => Volatile.Read(ref disposed) != 0;

        public Memory<byte> Memory => buffer;

        public void Dispose()
        {
            ObjectDisposedException.ThrowIf(Interlocked.Exchange(ref disposed, 1) != 0, this);
            pool.Return();
        }
    }
}
