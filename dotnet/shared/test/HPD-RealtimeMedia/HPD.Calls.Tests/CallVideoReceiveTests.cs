#nullable enable

using HPD.Buffers;
using HPD.Calls;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;

namespace HPD.Calls.Tests;

/// <summary>
/// What an application wants of a video, who reads it, and why a picture stands still (V-S6 design sections 2.1, 2.2 and 8),
/// on fake time.
/// </summary>
public sealed class CallVideoReceiveTests
{
    private static readonly VideoFrameFormat Small = new() { PixelFormat = VideoPixelFormat.I420, Width = 4, Height = 4 };

    [Fact]
    public async Task UntilTheFirstRead_TheVideoIsNotAskedFor_AndTakesNoFrame()
    {
        using var stage = new Stage();

        Assert.Equal(new VideoReceiveWanted(VideoReceiveRequest.Full, IsRead: false), stage.Route.ReceiveWanted);
        Assert.Equal(VideoPause.NotRead, stage.Video.State.ReceivePause);
        Assert.False(stage.Deliver(1));
        Assert.Equal(0, stage.Changes);

        await stage.Video.ReadOnceAsync();

        Assert.True(stage.Route.ReceiveWanted.IsRead);
        Assert.Equal(VideoPause.None, stage.Video.State.ReceivePause);
        Assert.Equal(1, stage.Changes);
        Assert.True(stage.Deliver(2));
        Assert.Equal((2, VideoFrameFlags.None), await stage.ReadAsync());
    }

    [Fact]
    public async Task AnAgentThatReadsEveryThirtySeconds_IsNeverPaused()
    {
        using var stage = new Stage();
        await stage.Video.ReadOnceAsync();
        for (byte i = 1; i <= 20; i++)
        {
            stage.Time.Advance(TimeSpan.FromSeconds(30));
            Assert.True(stage.Deliver(i));
            Assert.Equal(i, (await stage.ReadAsync()).Mark);
        }

        Assert.Equal(1, stage.Changes);
    }

    [Theory]
    [InlineData(60)]
    [InlineData(5)]
    public async Task AReaderThatStops_IsPausedAfterTheTimeout_WhichAReadThatEndsStarts(int seconds)
    {
        using var stage = new Stage(TimeSpan.FromSeconds(seconds));
        await stage.Video.ReadOnceAsync();
        IAsyncEnumerator<OwnedVideoFrame> reader = stage.Video.ReadAsync().GetAsyncEnumerator();
        Assert.True(stage.Deliver(1));
        Assert.True(await reader.MoveNextAsync());
        reader.Current.Dispose();

        // The enumeration goes on, and reads nothing: that is no reader. Ending it changes nothing.
        stage.Time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromMilliseconds(1));
        Assert.Equal(VideoPause.None, stage.Video.State.ReceivePause);
        await reader.DisposeAsync();
        Assert.Equal(VideoPause.None, stage.Video.State.ReceivePause);
        stage.Time.Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal(VideoPause.NotRead, stage.Video.State.ReceivePause);
        Assert.False(stage.Route.ReceiveWanted.IsRead);
        Assert.False(stage.Deliver(2));
    }

    [Fact]
    public async Task APendingRead_CountsAsReading_HoweverLongItWaits()
    {
        using var stage = new Stage();

        // A read that ended has started the timeout's timer, which fires while the next one waits.
        await stage.Video.ReadOnceAsync();
        ValueTask<OwnedVideoFrame?> pending = stage.Video.Inbound.ReadAsync();

        stage.Time.Advance(TimeSpan.FromMinutes(10));

        Assert.Equal(VideoPause.None, stage.Video.State.ReceivePause);
        Assert.True(stage.Deliver(1));
        using (OwnedVideoFrame frame = (await pending)!.Value)
        {
            Assert.Equal(1, frame.Frame.Y.Data.Span[0]);
        }

        stage.Time.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal(VideoPause.NotRead, stage.Video.State.ReceivePause);
    }

    [Fact]
    public async Task ANullTimeout_NeverPauses_ButTheFirstReadIsStillNeeded()
    {
        using var stage = new Stage(timeout: null);
        Assert.Equal(VideoPause.NotRead, stage.Video.State.ReceivePause);
        await stage.Video.ReadOnceAsync();

        stage.Time.Advance(TimeSpan.FromDays(1));

        Assert.Equal(VideoPause.None, stage.Video.State.ReceivePause);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AfterAPause_NoFrameFromBeforeItIsRead_AndTheNextIsADiscontinuity(bool requested)
    {
        using var stage = new Stage();
        await stage.Video.ReadOnceAsync();
        IOwnedVideoFrameSink before = stage.Route.InboundSink;
        Assert.True(stage.Deliver(1));
        Assert.True(stage.Deliver(2));

        if (requested)
        {
            stage.Video.ReceiveRequest = VideoReceiveRequest.Paused;
            Assert.Equal(VideoPause.Requested, stage.Video.State.ReceivePause);
        }
        else
        {
            stage.Time.Advance(TimeSpan.FromSeconds(60));
        }

        // What waited is gone, and nothing is taken meanwhile.
        Assert.Equal(2, stage.Returned);
        Assert.False(stage.Deliver(3));
        ValueTask<OwnedVideoFrame?> next = stage.Video.Inbound.ReadAsync();
        stage.Video.ReceiveRequest = VideoReceiveRequest.Full;
        Assert.False(next.IsCompleted);

        // A frame decoded before the pause reaches the call late: the sink of before takes nothing.
        using (OwnedVideoFrame late = stage.Frame(4))
        {
            Assert.False(before.TryWrite(late));
        }

        Assert.NotSame(before, stage.Route.InboundSink);
        Assert.True(stage.Deliver(5));
        using OwnedVideoFrame frame = (await next)!.Value;
        Assert.Equal(5, frame.Frame.Y.Data.Span[0]);
        Assert.Equal(VideoFrameFlags.Discontinuity, frame.Frame.Flags);
    }

    [Fact]
    public async Task AReadAfterTheTimeoutRanOut_FindsNothingFromBefore_ThoughTheTimerHasNotFired()
    {
        using var stage = new Stage(lateTimers: true);
        await stage.Video.ReadOnceAsync();
        Assert.True(stage.Deliver(1));
        stage.Time.Advance(TimeSpan.FromSeconds(60));

        ValueTask<OwnedVideoFrame?> next = stage.Video.Inbound.ReadAsync();

        Assert.False(next.IsCompleted);
        Assert.Equal(1, stage.Returned);
        Assert.True(stage.Deliver(2));
        using OwnedVideoFrame frame = (await next)!.Value;
        Assert.Equal(VideoFrameFlags.Discontinuity, frame.Frame.Flags);
    }

    [Fact]
    public async Task APauseByTheServer_EmptiesNothing()
    {
        using var stage = new Stage();
        await stage.Video.ReadOnceAsync();
        Assert.True(stage.Deliver(1));

        stage.Route.SetReceivePaused(VideoPause.Bandwidth, true);

        Assert.Equal(VideoPause.Bandwidth, stage.Video.State.ReceivePause);
        Assert.Equal((1, VideoFrameFlags.None), await stage.ReadAsync());
    }

    [Fact]
    public async Task ARequest_SetBeforeAnyPicture_Stays_AndTheOptionsGiveOnlyTheFirst()
    {
        await using var call = new TestCall("request");
        CallVideoRoute route = call.SupportCamera();
        var mine = new VideoReceiveRequest { MaxWidth = 320, MaxHeight = 180, MaxFrameRate = 5 };
        route.SetReceiveOptions(VideoReceiveRequest.Paused, TimeSpan.FromSeconds(60));
        Assert.Equal(VideoReceiveRequest.Paused, call.Video.ReceiveRequest);

        call.Video.ReceiveRequest = mine;
        route.SetReceiveOptions(VideoReceiveRequest.Paused, TimeSpan.FromSeconds(60));

        Assert.Equal(mine, call.Video.ReceiveRequest);
        Assert.Equal(new VideoReceiveWanted(mine, IsRead: false), route.ReceiveWanted);
        Assert.Throws<ArgumentNullException>(() => call.Video.ReceiveRequest = null!);
    }

    [Fact]
    public void ValuesOutOfBounds_AreIgnored_AndLoggedOnce()
    {
        using var logs = new CapturingLoggerProvider();
        using var factory = new LoggerFactory([logs]);
        using var stage = new Stage(logger: factory.CreateLogger("test"));

        foreach ((int size, double rate) in new[] { (16, 0.1), (8192, 120.0) })
        {
            var inside = new VideoReceiveRequest { MaxWidth = size, MaxHeight = size, MaxFrameRate = rate };
            stage.Video.ReceiveRequest = inside;
            Assert.Equal(inside, stage.Video.ReceiveRequest);
        }

        Assert.DoesNotContain(logs.Entries, static entry => entry.EventId.Id == 1100);
        foreach ((int size, double rate) in new[] { (15, 0.09), (8193, 120.1), (-1, double.NaN) })
        {
            stage.Video.ReceiveRequest = new VideoReceiveRequest { MaxWidth = size, MaxHeight = size, MaxFrameRate = rate, IsPaused = true };
            Assert.Equal(VideoReceiveRequest.Paused, stage.Video.ReceiveRequest);
        }

        Assert.Single(logs.Entries, static entry => entry.EventId.Id == 1100);
    }

    [Fact]
    public async Task RequestsFromTwoThreads_LeaveOneOfThem_AndTheCallbackRunsOutsideTheLock()
    {
        using var stage = new Stage();
        int insideLock = 0;
        stage.Route.AttachReceiveWanted(() =>
        {
            // Another thread reads through the video's lock: it would wait for ever under it.
            if (!Task.Run(() => stage.Route.ReceiveWanted).Wait(Wait.Timeout))
            {
                Interlocked.Increment(ref insideLock);
            }
        });
        var first = new VideoReceiveRequest { MaxWidth = 100 };
        var second = new VideoReceiveRequest { MaxWidth = 200 };

        await Task.WhenAll(
            Task.Run(() => { for (int i = 0; i < 100; i++) { stage.Video.ReceiveRequest = i % 2 == 0 ? first : second; } stage.Video.ReceiveRequest = first; }),
            Task.Run(() => { for (int i = 0; i < 100; i++) { stage.Video.ReceiveRequest = i % 2 == 0 ? second : first; } stage.Video.ReceiveRequest = second; }));

        Assert.Contains(stage.Video.ReceiveRequest, new[] { first, second });
        Assert.Equal(0, insideLock);
    }

    /// <summary>Every reason of each side, alone and in pairs: the state shows the first in the order of the table.</summary>
    [Fact]
    public async Task EveryReason_AloneAndInPairs_ShowsTheFirstOfTheTable_AndReadersSeeEachChange()
    {
        VideoPause[] receiving = [VideoPause.Off, VideoPause.Requested, VideoPause.NotRead, VideoPause.Bandwidth];
        VideoPause[] sending = [VideoPause.Off, VideoPause.Requested, VideoPause.NotWatched, VideoPause.Bandwidth];
        foreach (VideoPause one in receiving)
        {
            foreach (VideoPause other in receiving)
            {
                using var stage = new Stage();
                await stage.Video.ReadOnceAsync();
                Assert.Equal(VideoPause.None, stage.Video.State.ReceivePause);
                HoldReceiving(stage, one);
                HoldReceiving(stage, other);
                Assert.Equal((VideoPause)Math.Min((int)one, (int)other), stage.Video.State.ReceivePause);
            }
        }

        foreach (VideoPause one in sending)
        {
            foreach (VideoPause other in sending)
            {
                using var stage = new Stage();
                Assert.Equal(VideoPause.None, stage.Video.State.SendPause);
                stage.Route.SetSendPaused(one, true);
                stage.Route.SetSendPaused(other, true);
                Assert.Equal((VideoPause)Math.Min((int)one, (int)other), stage.Video.State.SendPause);

                // Each owner clears only its own.
                stage.Route.SetSendPaused(one, false);
                Assert.Equal(one == other ? VideoPause.None : other, stage.Video.State.SendPause);
            }
        }

        using var seen = new Stage();
        await using IAsyncEnumerator<CallVideoState> states = seen.Video.ReadStatesAsync().GetAsyncEnumerator();
        async Task<(VideoPause, VideoPause)> NextAsync()
        {
            Assert.True(await states.MoveNextAsync().AsTask().WaitAsync(Wait.Timeout));
            return (states.Current.ReceivePause, states.Current.SendPause);
        }

        Assert.Equal((VideoPause.NotRead, VideoPause.None), await NextAsync());
        seen.Route.SetSendPaused(VideoPause.NotWatched, true);
        Assert.Equal((VideoPause.NotRead, VideoPause.NotWatched), await NextAsync());
        seen.Video.ReceiveRequest = VideoReceiveRequest.Paused;
        Assert.Equal((VideoPause.Requested, VideoPause.NotWatched), await NextAsync());
        seen.Route.SetDirections(false, false);
        Assert.Equal((VideoPause.Off, VideoPause.Off), await NextAsync());
        Assert.Throws<ArgumentOutOfRangeException>(() => seen.Route.SetSendPaused(VideoPause.NotRead, true));
        Assert.Throws<ArgumentOutOfRangeException>(() => seen.Route.SetReceivePaused(VideoPause.Requested, true));
    }

    private static void HoldReceiving(Stage stage, VideoPause reason)
    {
        switch (reason)
        {
            case VideoPause.Off:
                stage.Route.SetDirections(false, true);
                break;
            case VideoPause.Requested:
                stage.Video.ReceiveRequest = VideoReceiveRequest.Paused;
                break;
            case VideoPause.NotRead:
                stage.Time.Advance(TimeSpan.FromSeconds(60));
                break;
            default:
                stage.Route.SetReceivePaused(reason, true);
                break;
        }
    }

    // A clock whose timers never fire: a read may come before the timer of a timeout that has run out.
    private sealed class NoTimers(TestTimeProvider inner) : TimeProvider
    {
        public override long GetTimestamp() => inner.GetTimestamp();

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            new Never();

        private sealed class Never : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    // A call with a camera that receives and sends, on fake time, and the frames it was given.
    private sealed class Stage : IDisposable
    {
        private readonly TestCall call;
        private readonly Pool pool = new();
        private int changes;

        public Stage(TimeSpan? timeout, bool lateTimers = false, ILogger? logger = null)
        {
            call = new TestCall("receive", clock: lateTimers ? new NoTimers(Time) : Time);
            Route = call.SupportCamera();
            Route.SetReceiveOptions(VideoReceiveRequest.Full, timeout, logger);
            Route.SetDirections(true, true);
            Route.AttachReceiveWanted(() => Interlocked.Increment(ref changes));
        }

        public Stage(bool lateTimers = false, ILogger? logger = null)
            : this(TimeSpan.FromSeconds(60), lateTimers, logger)
        {
        }

        public TestTimeProvider Time { get; } = new();

        public CallVideoRoute Route { get; }

        public CallVideo Video => call.Video;

        public int Changes => Volatile.Read(ref changes);

        public int Returned => pool.Returned;

        public OwnedVideoFrame Frame(byte mark) => pool.Rent(mark);

        public bool Deliver(byte mark)
        {
            OwnedVideoFrame frame = pool.Rent(mark);
            if (Route.InboundSink.TryWrite(frame))
            {
                return true;
            }

            frame.Dispose();
            pool.Refused();
            return false;
        }

        public async Task<(int Mark, VideoFrameFlags Flags)> ReadAsync()
        {
            using OwnedVideoFrame frame = (await Video.Inbound.ReadAsync())!.Value;
            return (frame.Frame.Y.Data.Span[0], frame.Frame.Flags);
        }

        public void Dispose()
        {
            call.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    // Frames whose leases are counted; a refused one is not counted as returned by the video.
    private sealed class Pool
    {
        private int returned;
        private int refused;

        public int Returned => Volatile.Read(ref returned) - Volatile.Read(ref refused);

        public void Refused() => Interlocked.Increment(ref refused);

        public OwnedVideoFrame Rent(byte mark)
        {
            var lease = new Lease(this, new byte[Small.ByteLength]);
            lease.Memory.Span[0] = mark;
            return new OwnedVideoFrame { Frame = VideoFrame.CreateContiguous(Small, lease.Memory), Lease = lease };
        }

        private sealed class Lease(Pool owner, byte[] buffer) : IByteBufferLease
        {
            public Memory<byte> Memory => buffer;

            public void Dispose() => Interlocked.Increment(ref owner.returned);
        }
    }
}
