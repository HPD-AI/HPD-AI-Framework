#nullable enable

using HPD.Buffers;
using HPD.Calls;
using HPD.Video.Primitives;

namespace HPD.Calls.Tests;

/// <summary><see cref="CallVideo"/>, driven as a call kind drives it (V-S5 design sections 2.1 to 2.4).</summary>
public sealed class CallVideoTests
{
    private static readonly VideoFrameFormat Small = new() { PixelFormat = VideoPixelFormat.I420, Width = 4, Height = 4 };

    private static readonly CallVideoState Both = new() { CanReceive = true, CanSend = true };

    // What a video shows while nothing runs.
    private static readonly CallVideoState Idle = new() { ReceivePause = VideoPause.Off, SendPause = VideoPause.Off };

    [Fact]
    public async Task Unsupported_HasEnded_RefusesWrites_AndItsStatesEndAtOnce()
    {
        await using var call = new TestCall("audio-only");
        var leases = new Leases();

        foreach (CallVideo video in new[] { call.Video, call.Screen })
        {
            Assert.False(video.IsSupported);
            Assert.Equal(Idle, video.State);
            Assert.Equal([Idle], await ReadStatesAsync(video).WaitAsync(Wait.Timeout));
            Assert.Null(await video.Inbound.ReadAsync());
            Assert.Empty(await ReadFramesAsync(video).WaitAsync(Wait.Timeout));
            video.RequestKeyFrame();

            OwnedVideoFrame frame = leases.Frame(1);
            Assert.False(video.Outbound.TryWrite(frame));
            Assert.False(video.Outbound.TryWrite(frame.Frame));
            frame.Dispose();
            Assert.Equal(0, video.Statistics.Outbound.Source.Frames);
        }

        leases.AssertAllReturned();
    }

    [Fact]
    public async Task Support_IsForThisCallsVideos_Once_BeforeItStarts()
    {
        await using var call = new TestCall("support");
        await using var other = new TestCall("other");

        call.SupportCamera();
        Assert.True(call.Video.IsSupported);
        Assert.False(call.Screen.IsSupported);
        Assert.Throws<InvalidOperationException>(() => call.SupportCamera());
        Assert.Throws<ArgumentException>(() => call.Support(other.Video));
        call.Connect();
        Assert.Throws<InvalidOperationException>(() => call.SupportScreen());
    }

    [Fact]
    public async Task State_IsNormalized_AndReadByAnyNumber_UntilTheCallEnds()
    {
        var call = new TestCall("states");
        CallVideoRoute route = call.SupportCamera();
        Assert.Equal(Idle, call.Video.State);
        Task<List<CallVideoState>> first = ReadStatesAsync(call.Video);
        var unread = Both with { ReceivePause = VideoPause.NotRead };

        route.SetDirections(true, true);
        route.SetDirections(true, true);
        Task<List<CallVideoState>> second = ReadStatesAsync(call.Video);
        await call.Video.ReadOnceAsync();
        route.SetSendPaused(VideoPause.Bandwidth, true);
        route.SetReceivePaused(VideoPause.Bandwidth, true);
        route.SetDirections(false, false);
        await call.HangUpAsync();

        var running = Both;
        var sendHeld = Both with { SendPause = VideoPause.Bandwidth };
        var held = sendHeld with { ReceivePause = VideoPause.Bandwidth };
        Assert.Equal([Idle, unread, running, sendHeld, held, Idle], await first.WaitAsync(Wait.Timeout));
        Assert.Equal([unread, running, sendHeld, held, Idle], await second.WaitAsync(Wait.Timeout));
    }

    [Fact]
    public async Task ReadStates_OnACancelledToken_EndsQuietlyOnceTheCallEnded_AndThrowsBefore()
    {
        var call = new TestCall("cancel");
        call.SupportCamera();
        using var early = new CancellationTokenSource();
        early.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (CallVideoState _ in call.Video.ReadStatesAsync(early.Token))
            {
            }
        });
        await call.HangUpAsync();
    }

    [Fact]
    public async Task Receive_GivesTheReaderTheFramesAndTheirLeases()
    {
        var leases = new Leases();
        var call = new TestCall("receive");
        CallVideoRoute route = call.SupportCamera();
        Assert.False(Deliver(route, leases, 1));
        route.SetDirections(true, false);
        await call.Video.ReadOnceAsync();

        Assert.True(Deliver(route, leases, 2));
        OwnedVideoFrame frame = (await call.Video.Inbound.ReadAsync())!.Value;
        Assert.Equal(2, Marker(frame));
        Assert.Equal(VideoFrameFlags.None, frame.Frame.Flags);
        frame.Dispose();

        await call.HangUpAsync();
        Assert.False(Deliver(route, leases, 3));
        Assert.Null(await call.Video.Inbound.ReadAsync());
        leases.AssertAllReturned();
    }

    [Fact]
    public async Task Receive_Off_DisposesWhatWaited_AndAWaitingReaderGetsTheNext_MarkedAsADiscontinuity()
    {
        var leases = new Leases();
        var call = new TestCall("off");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, true);
        await call.Video.ReadOnceAsync();
        Assert.True(Deliver(route, leases, 1));
        Assert.True(Deliver(route, leases, 2));

        route.SetDirections(false, true);
        Assert.Equal(2, leases.Returned);
        Assert.False(Deliver(route, leases, 3));
        await using IAsyncEnumerator<OwnedVideoFrame> reader = call.Video.ReadAsync().GetAsyncEnumerator();
        ValueTask<bool> waiting = reader.MoveNextAsync();
        Assert.False(waiting.IsCompleted);

        // Off again while it waits, and on: still the same reader.
        route.SetDirections(true, true);
        route.SetDirections(false, true);
        route.SetDirections(true, true);
        Assert.False(waiting.IsCompleted);
        Assert.True(Deliver(route, leases, 4));
        Assert.True(await waiting.AsTask().WaitAsync(Wait.Timeout));
        Assert.Equal(4, Marker(reader.Current));
        Assert.Equal(VideoFrameFlags.Discontinuity, reader.Current.Frame.Flags);
        reader.Current.Dispose();

        Assert.True(Deliver(route, leases, 5));
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(VideoFrameFlags.None, reader.Current.Frame.Flags);
        reader.Current.Dispose();
        await call.HangUpAsync();
        Assert.False(await reader.MoveNextAsync());
        leases.AssertAllReturned();
    }

    [Fact]
    public async Task Receive_APauseByTheServer_KeepsWhatWaits()
    {
        var leases = new Leases();
        var call = new TestCall("paused");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, true);
        await call.Video.ReadOnceAsync();
        Assert.True(Deliver(route, leases, 1));

        route.SetReceivePaused(VideoPause.Bandwidth, true);

        Assert.Equal(0, leases.Returned);
        OwnedVideoFrame frame = (await call.Video.Inbound.ReadAsync())!.Value;
        Assert.Equal(1, Marker(frame));
        frame.Dispose();
        await call.HangUpAsync();
        leases.AssertAllReturned();
    }

    [Fact]
    public async Task OneReader_ASecondReadThrowsAtOnce()
    {
        var leases = new Leases();
        var call = new TestCall("one");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, true);
        await call.Video.ReadOnceAsync();
        Assert.True(Deliver(route, leases, 1));
        IAsyncEnumerator<OwnedVideoFrame> reader = call.Video.ReadAsync().GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        reader.Current.Dispose();

        // Between two reads of the first reader, too: it still reads.
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using IAsyncEnumerator<OwnedVideoFrame> second = call.Video.ReadAsync().GetAsyncEnumerator();
            await second.MoveNextAsync().AsTask().WaitAsync(Wait.Timeout);
        });
        Assert.Throws<InvalidOperationException>(() => { _ = call.Video.Inbound.ReadAsync(); });
        await reader.DisposeAsync();

        ValueTask<OwnedVideoFrame?> direct = call.Video.Inbound.ReadAsync();
        Assert.Throws<InvalidOperationException>(() => { _ = call.Video.Inbound.ReadAsync(); });
        await call.HangUpAsync();
        Assert.Null(await direct);
        leases.AssertAllReturned();
    }

    [Fact]
    public async Task AReaderThatStopsHalfWay_LeavesNoLeaseBehind()
    {
        var leases = new Leases();
        var call = new TestCall("half");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, true);
        await call.Video.ReadOnceAsync();
        Assert.True(Deliver(route, leases, 1));
        Assert.True(Deliver(route, leases, 2));
        Assert.True(Deliver(route, leases, 3));

        await foreach (OwnedVideoFrame frame in call.Video.ReadAsync())
        {
            frame.Dispose();
            break;
        }

        // A later reader goes on; what it leaves is disposed with the call.
        OwnedVideoFrame next = (await call.Video.Inbound.ReadAsync())!.Value;
        Assert.Equal(2, Marker(next));
        next.Dispose();
        await call.HangUpAsync();
        leases.AssertAllReturned();
    }

    [Fact]
    public async Task ASlowReader_LosesTheOldest_AndTheyAreCounted()
    {
        var leases = new Leases();
        var call = new TestCall("slow");
        CallVideoRoute route = call.SupportCamera(capacity: 2);
        route.SetDirections(true, true);
        await call.Video.ReadOnceAsync();
        for (byte i = 1; i <= 5; i++)
        {
            Assert.True(Deliver(route, leases, i));
        }

        Assert.Equal(3, call.Video.Statistics.Inbound.DroppedFrames);
        route.SetDirections(false, true);
        route.SetDirections(true, true);
        Assert.Equal(3, call.Video.Statistics.Inbound.DroppedFrames);
        await call.HangUpAsync();
        leases.AssertAllReturned();
    }

    [Fact]
    public async Task ReadAsync_EndsWithoutAnException_WhenTheCallsTokenIsCancelled()
    {
        var call = new TestCall("ended");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, true);
        using var cancel = new CancellationTokenSource();
        Task<List<byte>> reading = ReadFramesAsync(call.Video, cancel.Token);

        ValueTask hangUp = call.HangUpAsync();
        cancel.Cancel();
        await hangUp;

        Assert.Empty(await reading.WaitAsync(Wait.Timeout));
    }

    [Fact]
    public async Task ReadAsync_ThrowsWhenCancelledWhileTheCallRuns()
    {
        await using var call = new TestCall("running");
        call.SupportCamera();
        using var cancel = new CancellationTokenSource();
        Task<List<byte>> reading = ReadFramesAsync(call.Video, cancel.Token);

        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(Wait.Timeout));
    }

    [Fact]
    public async Task Write_WhileNotSending_KeepsOnlyTheNewest_AndSendsItAsAKeyFrame()
    {
        var leases = new Leases();
        var call = new TestCall("send");
        CallVideoRoute route = call.SupportCamera();
        var sink = new SendingEnd();
        route.AttachSender(sink, sink.ForceKeyFrame);

        Assert.True(call.Video.Outbound.TryWrite(leases.Frame(1)));
        Assert.True(call.Video.Outbound.TryWrite(leases.Frame(2)));
        Assert.Equal(1, leases.Returned);
        Assert.Empty(sink.Log);

        route.SetDirections(true, true);
        Assert.Equal(["key", "2"], sink.Log);
        Assert.True(call.Video.Outbound.TryWrite(leases.Frame(3)));
        Assert.Equal(["key", "2", "3"], sink.Log);

        route.SetDirections(true, false);
        Assert.True(call.Video.Outbound.TryWrite(leases.Frame(4)));
        using (OwnedVideoFrame borrowed = leases.Frame(5))
        {
            Assert.True(call.Video.Outbound.TryWrite(borrowed.Frame));
        }

        Assert.Equal(["key", "2", "3"], sink.Log);
        route.SetDirections(true, true);
        Assert.Equal(["key", "2", "3", "key", "5"], sink.Log);

        VideoOutboundStatistics sent = call.Video.Statistics.Outbound;
        Assert.Equal(5, sent.Source.Frames);
        Assert.Equal(2, sent.Source.SkippedFrames);
        Assert.Equal(4, sent.Source.Width);
        await call.HangUpAsync();
        leases.AssertAllReturned();
    }

    [Fact]
    public async Task Write_APauseForBandwidth_StillReachesTheSendingEnd()
    {
        var leases = new Leases();
        await using var call = new TestCall("bandwidth");
        CallVideoRoute route = call.SupportCamera();
        var sink = new SendingEnd();
        route.AttachSender(sink, sink.ForceKeyFrame);
        route.SetSendPaused(VideoPause.Bandwidth, true);
        route.SetDirections(true, true);

        Assert.True(call.Video.Outbound.TryWrite(leases.Frame(1)));

        Assert.Equal(["key", "1"], sink.Log);
    }

    [Fact]
    public async Task Write_TheSendingEndIsAskedForWithTheFirstFrameTheCallCanSend()
    {
        var leases = new Leases();
        var call = new TestCall("first");
        CallVideoRoute route = call.SupportCamera();
        Task<(int Width, int Height)?> wanted = route.WaitForFrameToSendAsync();
        route.SetDirections(true, true);
        Assert.False(wanted.IsCompleted);

        route.SetDirections(true, false);
        Assert.True(call.Video.Outbound.TryWrite(leases.Frame(1)));
        Assert.False(wanted.IsCompleted);
        route.SetDirections(true, true);
        // The wait ends with the size of the picture that waits, which a call kind publishes with.
        Assert.Equal((Small.Width, Small.Height), await wanted.WaitAsync(Wait.Timeout));

        var sink = new SendingEnd();
        route.AttachSender(sink, sink.ForceKeyFrame);
        Assert.Equal(["key", "1"], sink.Log);
        Task<(int Width, int Height)?> again = route.WaitForFrameToSendAsync();
        Assert.False(again.IsCompleted);
        await call.HangUpAsync();
        Assert.Null(await again.WaitAsync(Wait.Timeout));
        leases.AssertAllReturned();
    }

    [Fact]
    public async Task Write_ASendingEndThatRefuses_KeepsTheFrame()
    {
        var leases = new Leases();
        var call = new TestCall("refusing");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, true);
        var closed = new SendingEnd { Refuse = true };
        route.AttachSender(closed, closed.ForceKeyFrame);

        Assert.True(call.Video.Outbound.TryWrite(leases.Frame(1)));
        Assert.Equal(0, leases.Returned);
        var next = new SendingEnd();
        route.AttachSender(next, next.ForceKeyFrame);
        Assert.Equal(["key", "1"], next.Log);
        await call.HangUpAsync();
        leases.AssertAllReturned();
    }

    [Fact]
    public async Task Write_AfterTheCallEnds_IsRefused_AndTheKeptFrameGoesBack()
    {
        var leases = new Leases();
        var call = new TestCall("over");
        call.SupportCamera().SetDirections(true, true);
        Assert.True(call.Video.Outbound.TryWrite(leases.Frame(1)));

        await call.HangUpAsync();

        Assert.Equal(1, leases.Returned);
        OwnedVideoFrame refused = leases.Frame(2);
        Assert.False(call.Video.Outbound.TryWrite(refused));
        Assert.False(call.Video.Outbound.TryWrite(refused.Frame));
        refused.Dispose();
        leases.AssertAllReturned();
    }

    [Fact]
    public async Task Write_OnAFailedCallNotYetClosed_IsRefused()
    {
        var leases = new Leases();
        var call = new TestCall("failed");
        call.SupportCamera().SetDirections(true, true);

        call.FailWith(CallFailure.IceFailed);

        OwnedVideoFrame refused = leases.Frame(1);
        Assert.False(call.Video.Outbound.TryWrite(refused));
        refused.Dispose();
        await call.DisposeAsync();
        leases.AssertAllReturned();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CarryPicture_GivesItToTheNextSendingEnd_AsAKeyFrame_AndCountsNoWrite(bool sent)
    {
        var leases = new Leases();
        var call = new TestCall("carry");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, true);
        var first = new SendingEnd();
        route.AttachSender(first, first.ForceKeyFrame);
        Assert.True(call.Video.Outbound.TryWrite(leases.Frame(1)));

        route.AttachSender(null, null);
        route.CarryPicture(leases.Frame(1), sent, route.PictureMark);
        Task<(int Width, int Height)?> waiting = route.WaitForFrameToSendAsync();
        Assert.Equal((Small.Width, Small.Height), await waiting.WaitAsync(Wait.Timeout));
        var next = new SendingEnd();
        var again = new SendingEnd();
        route.AttachSender(next, next.ForceKeyFrame, picture => again.TryWrite(picture));

        // One that had been sent goes the way of a repeat; one that still waited is written as any frame.
        Assert.Equal(sent ? ["key"] : ["key", "1"], next.Log);
        Assert.Equal(sent ? ["1"] : [], again.Log);
        Assert.Equal(1, call.Video.Statistics.Outbound.Source.Frames);
        Assert.Equal(0, call.Video.Statistics.Outbound.Source.SkippedFrames);
        await call.HangUpAsync();
        leases.AssertAllReturned();
    }

    [Theory]
    [InlineData(true, "written since")]
    [InlineData(true, "written before, and waits")]
    [InlineData(true, "forgotten after")]
    [InlineData(true, "forgotten before")]
    [InlineData(true, "failed")]
    [InlineData(true, "hung up")]
    [InlineData(false, "written since")]
    public async Task CarryPicture_IsNotShown_WhenItIsNoLongerTheNewestOrNothingSendsIt(bool sent, string why)
    {
        var leases = new Leases();
        var call = new TestCall("refused");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, true);
        long mark = route.PictureMark;
        switch (why)
        {
            case "written before, and waits":
                Assert.True(call.Video.Outbound.TryWrite(leases.Frame(2)));
                mark = route.PictureMark;
                break;
            case "forgotten before":
                route.CarryPicture(leases.Frame(1), sent, mark);
                route.ForgetPicture();
                break;
        }

        if (why == "written since")
        {
            Assert.True(call.Video.Outbound.TryWrite(leases.Frame(2)));
        }
        else if (why == "forgotten after")
        {
            route.ForgetPicture();
        }
        else if (why == "failed")
        {
            route.FailSend();
        }
        else if (why == "hung up")
        {
            await call.HangUpAsync();
        }

        if (why != "forgotten before")
        {
            route.CarryPicture(leases.Frame(1), sent, mark);
        }

        var next = new SendingEnd();
        route.AttachSender(next, next.ForceKeyFrame);

        Assert.DoesNotContain("1", next.Log);
        Assert.Equal(why.StartsWith("written", StringComparison.Ordinal), next.Log.Contains("2"));

        // A written picture that was never sent counts as skipped.
        Assert.Equal(sent ? 0 : 1, call.Video.Statistics.Outbound.Source.SkippedFrames);

        // Not kept for a later end either.
        route.AttachSender(null, null);
        var later = new SendingEnd();
        route.AttachSender(later, later.ForceKeyFrame);
        Assert.DoesNotContain("1", later.Log);
        await call.DisposeAsync();
        leases.AssertAllReturned();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CarryPicture_AfterANewerFrameReachedTheNextEnd_IsNotShown(bool borrowed)
    {
        var leases = new Leases();
        var call = new TestCall("overtaken");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, true);
        long mark = route.PictureMark;
        var next = new SendingEnd();
        route.AttachSender(next, next.ForceKeyFrame);
        OwnedVideoFrame newer = leases.Frame(2);
        if (borrowed)
        {
            Assert.True(call.Video.Outbound.TryWrite(newer.Frame));
            newer.Dispose();
        }
        else
        {
            Assert.True(call.Video.Outbound.TryWrite(newer));
        }

        route.CarryPicture(leases.Frame(1), sent: true, mark);

        Assert.Equal(["key", "2"], next.Log);
        leases.AssertAllReturned();
        await call.DisposeAsync();
    }

    [Theory]
    [InlineData("forgotten")]
    [InlineData("failed")]
    [InlineData("hung up")]
    public async Task ACarriedPicture_GoesBackAtOnce_WhenNothingIsToSendItAnyMore(string why)
    {
        var leases = new Leases();
        var call = new TestCall("dropped");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, true);
        route.CarryPicture(leases.Frame(1), sent: true, route.PictureMark);
        Assert.Equal(0, leases.Returned);

        if (why == "forgotten")
        {
            route.ForgetPicture();
        }
        else if (why == "failed")
        {
            route.FailSend();
        }
        else
        {
            await call.HangUpAsync();
        }

        leases.AssertAllReturned();
        await call.DisposeAsync();
    }

    [Fact]
    public async Task ACarriedPicture_GivesWayToTheNextWrite_AndGoesBack()
    {
        var leases = new Leases();
        var call = new TestCall("newer");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, true);
        route.CarryPicture(leases.Frame(1), sent: true, route.PictureMark);

        Assert.True(call.Video.Outbound.TryWrite(leases.Frame(2)));
        Assert.Equal(1, leases.Returned);
        var next = new SendingEnd();
        route.AttachSender(next, next.ForceKeyFrame);

        Assert.Equal(["key", "2"], next.Log);
        Assert.Equal(0, call.Video.Statistics.Outbound.Source.SkippedFrames);
        await call.HangUpAsync();
        leases.AssertAllReturned();
    }

    [Fact]
    public async Task DisposingTheEndpoints_DoesNothing()
    {
        var leases = new Leases();
        var call = new TestCall("dispose");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, true);
        await call.Video.ReadOnceAsync();

        await call.Video.Inbound.DisposeAsync();
        await call.Video.Outbound.DisposeAsync();

        Assert.True(Deliver(route, leases, 1));
        Assert.True(call.Video.Outbound.TryWrite(leases.Frame(2)));
        await call.HangUpAsync();
        leases.AssertAllReturned();
    }

    [Fact]
    public async Task RequestKeyFrame_AsksOnlyWhileSomethingIsReceived()
    {
        await using var call = new TestCall("ask");
        CallVideoRoute route = call.SupportCamera();
        int asked = 0;
        call.Video.RequestKeyFrame();
        route.AttachReceiver(() => asked++);
        call.Video.RequestKeyFrame();
        Assert.Equal(0, asked);

        route.SetDirections(true, true);
        await call.Video.ReadOnceAsync();
        call.Video.RequestKeyFrame();
        Assert.Equal(1, asked);

        route.AttachReceiver(() => throw new ObjectDisposedException("pipeline"));
        call.Video.RequestKeyFrame();
        route.AttachReceiver(null);
        call.Video.RequestKeyFrame();
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task FailReceive_EndsTheReader_ForGood()
    {
        var leases = new Leases();
        var call = new TestCall("fail-in");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, true);
        await call.Video.ReadOnceAsync();
        Assert.True(Deliver(route, leases, 1));

        route.FailReceive();
        route.SetDirections(true, true);

        Assert.False(call.Video.State.CanReceive);
        Assert.True(call.Video.State.CanSend);
        Assert.Equal(1, leases.Returned);
        Assert.False(Deliver(route, leases, 2));
        Assert.Empty(await ReadFramesAsync(call.Video).WaitAsync(Wait.Timeout));
        Assert.True(call.Video.Outbound.TryWrite(leases.Frame(3)));
        await call.HangUpAsync();
        leases.AssertAllReturned();
    }

    [Fact]
    public async Task FailSend_RefusesWrites_ForGood()
    {
        var leases = new Leases();
        var call = new TestCall("fail-out");
        CallVideoRoute route = call.SupportCamera();
        Assert.True(call.Video.Outbound.TryWrite(leases.Frame(1)));
        Task<(int Width, int Height)?> wanted = route.WaitForFrameToSendAsync();

        route.FailSend();
        route.SetDirections(true, true);

        Assert.Null(await wanted.WaitAsync(Wait.Timeout));
        Assert.Null(await route.WaitForFrameToSendAsync());
        Assert.Equal(new CallVideoState { CanReceive = true, ReceivePause = VideoPause.NotRead, SendPause = VideoPause.Off }, call.Video.State);
        Assert.Equal(1, leases.Returned);
        OwnedVideoFrame refused = leases.Frame(2);
        Assert.False(call.Video.Outbound.TryWrite(refused));
        refused.Dispose();
        await call.HangUpAsync();
        leases.AssertAllReturned();
    }

    [Fact]
    public async Task Statistics_NeverGoBack_WhenASourceIsReplacedOrRemoved()
    {
        await using var call = new TestCall("totals");
        CallVideoRoute route = call.SupportCamera();
        Assert.Single(call.Video.Statistics.Outbound.Encodings);

        route.SetStatisticsSource(() => Counters(10, ssrc: 1));
        Assert.Equal(10, call.Video.Statistics.Inbound.Frames);
        route.SetStatisticsSource(() => Counters(4, ssrc: 2));

        VideoStatistics total = call.Video.Statistics;
        Assert.Equal(14, total.Inbound.Frames);
        Assert.Equal(14, total.Inbound.DroppedFrames);
        Assert.Equal(14, total.Inbound.KeyFrames);
        Assert.Equal(14, total.Inbound.FreezeCount);
        Assert.Equal(TimeSpan.FromSeconds(14), total.Inbound.TotalFreezesDuration);
        Assert.Equal(14, total.Outbound.Source.SkippedFrames);
        VideoEncodingStatistics encoding = Assert.Single(total.Outbound.Encodings);
        Assert.Equal((2u, true, 14L, 14L), (encoding.Ssrc, encoding.Active, encoding.Frames, encoding.KeyFrames));

        route.SetStatisticsSource(null);
        total = call.Video.Statistics;
        Assert.Equal(14, total.Inbound.Frames);
        Assert.Equal(0, total.Inbound.Width);
        encoding = Assert.Single(total.Outbound.Encodings);
        Assert.Equal((false, 14L, (long?)null), (encoding.Active, encoding.Frames, encoding.Bitrate));
    }

    // A sender of several sizes: its entries are matched by rid, and the entry that stood for no encoding before there was one is
    // no fourth size beside them.
    [Fact]
    public async Task Statistics_OfSeveralSizes_HaveOneEntryForEach_AcrossSources()
    {
        await using var call = new TestCall("sizes");
        CallVideoRoute route = call.SupportCamera();

        // A first source that never had an encoding.
        route.SetStatisticsSource(() => new VideoStatistics());
        route.SetStatisticsSource(() => Sizes(5, ssrc: 1));
        Assert.Equal(["q", "h", "f"], call.Video.Statistics.Outbound.Encodings.Select(static encoding => encoding.Rid));

        route.SetStatisticsSource(() => Sizes(2, ssrc: 10));
        VideoStatistics total = call.Video.Statistics;
        Assert.Equal(["q", "h", "f"], total.Outbound.Encodings.Select(static encoding => encoding.Rid));
        Assert.All(total.Outbound.Encodings, static encoding => Assert.Equal(7, encoding.Frames));

        static VideoStatistics Sizes(long n, uint ssrc) => new()
        {
            Outbound = new VideoOutboundStatistics
            {
                Encodings = [.. new[] { "q", "h", "f" }.Select((rid, i) => new VideoEncodingStatistics { Rid = rid, Ssrc = ssrc + (uint)i, Active = true, Frames = n })]
            }
        };
    }

    [Fact]
    public async Task CameraAndScreen_AreApart()
    {
        var leases = new Leases();
        var call = new TestCall("both");
        CallVideoRoute camera = call.SupportCamera();
        CallVideoRoute screen = call.SupportScreen();
        camera.SetDirections(true, true);
        screen.SetDirections(true, true);
        await call.Video.ReadOnceAsync();
        await call.Screen.ReadOnceAsync();

        Assert.True(Deliver(camera, leases, 1));
        Assert.True(Deliver(screen, leases, 2));

        using (OwnedVideoFrame fromScreen = (await call.Screen.Inbound.ReadAsync())!.Value)
        using (OwnedVideoFrame fromCamera = (await call.Video.Inbound.ReadAsync())!.Value)
        {
            Assert.Equal((byte)2, Marker(fromScreen));
            Assert.Equal((byte)1, Marker(fromCamera));
        }

        await call.HangUpAsync();
        leases.AssertAllReturned();
    }

    private static VideoStatistics Counters(long n, uint ssrc) => new()
    {
        Inbound = new VideoInboundStatistics
        {
            Frames = n, DroppedFrames = n, KeyFrames = n, FreezeCount = n, TotalFreezesDuration = TimeSpan.FromSeconds(n), Width = 4
        },
        Outbound = new VideoOutboundStatistics
        {
            Source = new VideoSourceStatistics { SkippedFrames = n },
            Encodings = [new VideoEncodingStatistics { Ssrc = ssrc, Active = true, Frames = n, KeyFrames = n, Bitrate = 1000 }]
        }
    };

    private static bool Deliver(CallVideoRoute route, Leases leases, byte marker)
    {
        OwnedVideoFrame frame = leases.Frame(marker);
        if (route.InboundSink.TryWrite(frame))
        {
            return true;
        }

        frame.Dispose(); // Refused: still the writer's.
        return false;
    }

    private static byte Marker(in OwnedVideoFrame frame) => frame.Frame.Y.Data.Span[0];

    private static async Task<List<CallVideoState>> ReadStatesAsync(CallVideo video)
    {
        var states = new List<CallVideoState>();
        await foreach (CallVideoState state in video.ReadStatesAsync())
        {
            states.Add(state);
        }

        return states;
    }

    private static async Task<List<byte>> ReadFramesAsync(CallVideo video, CancellationToken cancellationToken = default)
    {
        var markers = new List<byte>();
        await foreach (OwnedVideoFrame frame in video.ReadAsync(cancellationToken))
        {
            markers.Add(Marker(frame));
            frame.Dispose();
        }

        return markers;
    }

    /// <summary>Frames whose leases are counted: each must be returned exactly once.</summary>
    private sealed class Leases
    {
        private int rented;
        private int returned;

        public int Returned => Volatile.Read(ref returned);

        public OwnedVideoFrame Frame(byte marker)
        {
            var lease = new Lease(this, new byte[Small.ByteLength]);
            lease.Memory.Span[0] = marker;
            rented++;
            return new OwnedVideoFrame { Frame = VideoFrame.CreateContiguous(Small, lease.Memory), Lease = lease };
        }

        public void AssertAllReturned() => Assert.Equal(rented, Returned);

        private sealed class Lease(Leases owner, byte[] buffer) : IByteBufferLease
        {
            private int disposed;

            public Memory<byte> Memory => buffer;

            public void Dispose()
            {
                Assert.Equal(0, Interlocked.Exchange(ref disposed, 1));
                Interlocked.Increment(ref owner.returned);
            }
        }
    }

    /// <summary>A sending end: it takes frames and their leases, and logs them and the keyframes asked of it.</summary>
    private sealed class SendingEnd : IVideoSink
    {
        public List<string> Log { get; } = [];

        public bool Refuse { get; init; }

        public void ForceKeyFrame() => Log.Add("key");

        public bool TryWrite(in VideoFrame frame)
        {
            if (Refuse)
            {
                return false;
            }

            Log.Add(frame.Y.Data.Span[0].ToString(System.Globalization.CultureInfo.InvariantCulture));
            return true;
        }

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            if (!TryWrite(frame.Frame))
            {
                return false;
            }

            frame.Dispose();
            return true;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
