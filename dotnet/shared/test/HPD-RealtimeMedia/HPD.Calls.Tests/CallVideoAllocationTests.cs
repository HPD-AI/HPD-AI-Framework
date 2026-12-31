#nullable enable

using HPD.Buffers;
using HPD.Calls;
using HPD.Video.Primitives;

namespace HPD.Calls.Tests;

/// <summary>A frame through <see cref="CallVideo"/> allocates nothing in steady state, either way.</summary>
[Collection(nameof(PlaybackAllocationTests))]
public sealed class CallVideoAllocationTests
{
    private const int Frames = 1000;

    private static readonly VideoFrameFormat Format = new() { PixelFormat = VideoPixelFormat.I420, Width = 64, Height = 48 };

    [Fact]
    public async Task Receive_AllocatesNothingPerFrame()
    {
        await using var call = new TestCall("alloc");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, false);
        await call.Video.ReadOnceAsync();
        using var pool = new RecyclingVideoFramePool();
        await using IAsyncEnumerator<OwnedVideoFrame> reader = call.Video.ReadAsync().GetAsyncEnumerator();

        Smallest(() =>
        {
            // The frame waits when it is read, so the read completes here and the thread's counter sees all of it.
            Require(route.InboundSink.TryWrite(pool.Rent(Format)));
            ValueTask<bool> next = reader.MoveNextAsync();
            Require(next.IsCompletedSuccessfully && next.Result);
            reader.Current.Dispose();
        });
    }

    [Fact]
    public async Task ReceiveThroughInbound_AllocatesNothingPerFrame()
    {
        await using var call = new TestCall("alloc");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, false);
        await call.Video.ReadOnceAsync();
        using var pool = new RecyclingVideoFramePool();

        Smallest(() =>
        {
            Require(route.InboundSink.TryWrite(pool.Rent(Format)));
            ValueTask<OwnedVideoFrame?> next = call.Video.Inbound.ReadAsync();
            Require(next.IsCompletedSuccessfully);
            next.Result!.Value.Dispose();
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Write_AllocatesNothingPerFrame(bool sending)
    {
        await using var call = new TestCall("alloc");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(false, sending);
        route.AttachSender(new Discarding(), static () => { });
        using var pool = new RecyclingVideoFramePool();
        using OwnedVideoFrame borrowed = pool.Rent(Format);

        Smallest(() =>
        {
            Require(call.Video.Outbound.TryWrite(borrowed.Frame));
            Require(call.Video.Outbound.TryWrite(pool.Rent(Format)));
        });
    }

    private static void Require(bool condition)
    {
        if (!condition)
        {
            throw new InvalidOperationException("The frame did not go through.");
        }
    }

    // The smallest of several windows: the runtime allocates now and then on its own.
    private static void Smallest(Action frame)
    {
        for (int i = 0; i < 100; i++)
        {
            frame();
        }

        long allocated = long.MaxValue;
        for (int window = 0; window < 5; window++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < Frames; i++)
            {
                frame();
            }

            allocated = Math.Min(allocated, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        Assert.Equal(0, allocated);
    }

    private sealed class Discarding : IVideoSink
    {
        public bool TryWrite(in VideoFrame frame) => true;

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            frame.Dispose();
            return true;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
