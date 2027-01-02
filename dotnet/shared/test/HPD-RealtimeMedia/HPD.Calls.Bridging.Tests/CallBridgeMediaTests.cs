#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using HPD.Audio.Primitives;
using HPD.Calls.Tests;
using HPD.Video.Primitives;

namespace HPD.Calls.Bridging.Tests;

/// <summary>What a bridge does with the four media of its two calls (V-S8 design section 4).</summary>
public sealed class CallBridgeMediaTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    // --- what passes ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task AllFourMedia_Pass_BothWays_AndEveryPictureGoesBackOnce()
    {
        var leases = new Leases();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases);
        await using CallBridge bridge = await StartAsync(a, b);

        foreach ((MediaCall from, MediaCall to) in new[] { (a, b), (b, a) })
        {
            from.Voice.Say(1000);
            from.ScreenSound!.Say(1000);
            Assert.True(from.Camera.Show(1, 1000));
            Assert.True(from.Shared.Show(2, 1000));
        }

        await UntilAsync(() => a.Camera.Count == 1 && b.Camera.Count == 1 && a.Shared.Count == 1 && b.Shared.Count == 1);
        await UntilAsync(() => bridge.Statistics is
        {
            FirstToSecond: { Voice.Frames: 1, ScreenAudio.Frames: 1, Camera.Frames: 1, Screen.Frames: 1 },
            SecondToFirst: { Voice.Frames: 1, ScreenAudio.Frames: 1, Camera.Frames: 1, Screen.Frames: 1 }
        });
        Assert.Equal(["1"], b.Camera.Log);
        Assert.Equal(["2"], b.Shared.Log);
        Assert.Equal((1, 1), (b.Voice.Sent.Frames, b.ScreenSound!.Sent.Frames));
        Assert.Equal((1, 1), (a.Voice.Sent.Frames, a.ScreenSound!.Sent.Frames));

        // Stamped with the time it left, on the machine's clock, not with the other call's capture time.
        Assert.True(b.Camera.SentCaptureTimes.TryPeek(out TimeSpan? stamped));
        Assert.NotEqual(TimeSpan.FromSeconds(1), stamped);
        await bridge.StopAsync().AsTask().WaitAsync(Timeout);
        AssertAllBack(leases);
    }

    [Fact]
    public async Task AMedium_PassesOnlyWhenBothCallsCarryIt_AndIsNotReadOtherwise()
    {
        var leases = new Leases();
        await using var browser = new MediaCall("browser", leases);
        await using var phone = new MediaCall("phone", leases, camera: false, screen: false, screenAudio: false);
        await using CallBridge bridge = await StartAsync(browser, phone);

        browser.Voice.Say(1000);
        await UntilAsync(() => phone.Voice.Sent.Frames == 1);

        // Nobody reads the camera or the screen, so nothing is asked for and nothing decoded.
        Assert.False(browser.Camera.Wanted.IsRead);
        Assert.False(browser.Shared.Wanted.IsRead);
        browser.Camera.Show(1);
        Assert.Equal(default, bridge.Statistics.FirstToSecond.Camera);
    }

    [Fact]
    public async Task Media_SaysWhatIsPassed()
    {
        var leases = new Leases();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases);
        await using CallBridge bridge = await StartAsync(a, b, new CallBridgeOptions { Media = CallBridgeMedia.Voice });

        a.Voice.Say(1000);
        a.ScreenSound!.Say(1000);
        a.Camera.Show(1);
        await UntilAsync(() => b.Voice.Sent.Frames == 1);
        Assert.False(a.Camera.Wanted.IsRead);
        Assert.False(a.Shared.Wanted.IsRead);
        Assert.Equal(0, b.ScreenSound!.Sent.Frames);
        Assert.Equal(0, b.ScreenSound.Sent.Clears);
        await bridge.StopAsync();
        await a.DisposeAsync();
        AssertAllBack(leases);
    }

    [Fact]
    public async Task TwoCallsWithoutVoice_AreJoined_AndAVoiceThatComesLaterPasses()
    {
        var leases = new Leases();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases);
        a.Voice.SetDirections(false, false);
        b.Voice.SetDirections(false, false);
        a.Connect();
        b.Connect();

        // No voice to clear: the outbound paths take nothing.
        await using CallBridge bridge = CallBridge.Start(a, b);
        await UntilAsync(() => a.Camera.Wanted.IsRead && !a.Camera.Wanted.IsPaused);

        a.Camera.Show(1);
        await UntilAsync(() => b.Camera.Count == 1);

        a.Voice.SetDirections(true, true);
        b.Voice.SetDirections(true, true);
        a.Voice.Say(1000);
        await UntilAsync(() => b.Voice.Sent.Frames == 1);
        Assert.False(bridge.Completion.IsCompleted);
    }

    [Fact]
    public async Task ACameraTurnedOnAndOff_PassesFromThen_AndEndsOnTheOtherSide()
    {
        var leases = new Leases();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases);
        a.Camera.SetDirections(false, true);
        await using CallBridge bridge = await StartAsync(a, b);

        a.Camera.SetDirections(true, true);
        Assert.True(a.Camera.Show(1));
        await UntilAsync(() => b.Camera.Count == 1);

        a.Camera.SetDirections(false, true);
        await UntilAsync(() => b.Camera.Log is ["1", "ended"]);

        a.Camera.SetDirections(true, true);
        a.Camera.Show(2);
        await UntilAsync(() => b.Camera.Log is ["1", "ended", "2", "began"]);

        // The bridge's own end: for the screen too, and only where it had handed a picture over.
        a.Shared.Show(3);
        await UntilAsync(() => b.Shared.Count == 1);
        await bridge.StopAsync();
        Assert.Equal(["1", "ended", "2", "began", "ended"], b.Camera.Log);
        Assert.Equal(["3", "ended"], b.Shared.Log);
        Assert.Empty(a.Camera.Log);
        Assert.Empty(a.Shared.Log);
    }

    [Fact]
    public async Task ALegThatReconnects_IsWaitedFor_AndTheBridgeGoesOn()
    {
        var leases = new Leases();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases);
        await using CallBridge bridge = await StartAsync(a, b);
        a.Camera.Show(1);
        await UntilAsync(() => b.Camera.Count == 1);

        // As while a new network path is looked for: nothing is sent to it, and it says so.
        b.Degrade();
        b.Voice.SetDirections(false, false);
        b.Camera.Pause(VideoPause.Off, true);
        await UntilAsync(() => a.Camera.Wanted.IsPaused);

        b.Restore();
        b.Voice.SetDirections(true, true);
        b.Camera.Pause(VideoPause.Off, false);
        await UntilAsync(() => !a.Camera.Wanted.IsPaused);
        a.Camera.Show(2);
        a.Voice.Say(1000);
        await UntilAsync(() => b.Camera.Count == 2 && b.Voice.Sent.Frames == 1);
        Assert.False(bridge.Completion.IsCompleted);
    }

    [Fact]
    public async Task APersonWhoIsAway_LeavesNoPictureStanding_AndItComesBackWithThem()
    {
        var leases = new Leases();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases);
        await using CallBridge bridge = await StartAsync(a, b);
        a.Camera.Show(1);
        a.Shared.Show(2);
        b.Camera.Show(3);
        await UntilAsync(() => b.Camera.Count == 1 && b.Shared.Count == 1 && a.Camera.Count == 1);

        a.Degrade();
        await UntilAsync(() => b.Camera.Log is ["1", "ended"] && b.Shared.Log is ["2", "ended"]);
        Assert.Equal(["3"], a.Camera.Log);
        Assert.False(bridge.Completion.IsCompleted);
        Assert.Null(b.End);

        a.Restore();
        a.Camera.Show(4);
        a.Shared.Show(5);
        await UntilAsync(() => b.Camera.Log is ["1", "ended", "4", "began"] && b.Shared.Log is ["2", "ended", "5", "began"]);
    }

    // --- no more than is watched ----------------------------------------------------------------------------------

    [Fact]
    public async Task WhatTheViewerAsksFor_IsAskedOfTheSender_BesideTheApplicationsOwnWish()
    {
        var leases = new Leases();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases);
        var application = new VideoReceiveRequest { MaxWidth = 640, MaxFrameRate = 10 };
        a.Video.ReceiveRequest = application;
        await using CallBridge bridge = await StartAsync(a, b);
        await UntilAsync(() => a.Camera.Wanted.IsRead);
        Assert.Equal(application, a.Camera.Wanted.Request);
        Assert.Empty(b.Camera.Reduced);

        b.Camera.Ask(new VideoReceiveRequest { MaxWidth = 320, MaxHeight = 180, MaxFrameRate = 30 });
        await UntilAsync(() => a.Camera.Wanted.Request == new VideoReceiveRequest { MaxWidth = 320, MaxHeight = 180, MaxFrameRate = 10 });
        Assert.Equal(application, a.Video.ReceiveRequest);
        await UntilAsync(() => b.Camera.Reduced.SequenceEqual([true]));

        b.Camera.Ask(VideoReceiveRequest.Paused);
        await UntilAsync(() => a.Camera.Wanted.IsPaused);
        Assert.False(a.Camera.Show(1));

        b.Camera.Ask(VideoReceiveRequest.Full);
        await UntilAsync(() => a.Camera.Wanted.Request == application);
        await UntilAsync(() => b.Camera.Reduced.SequenceEqual([true, false]));

        // The bridge's wish is taken off when it stops.
        b.Camera.Ask(VideoReceiveRequest.Paused);
        await UntilAsync(() => a.Camera.Wanted.IsPaused);
        await bridge.StopAsync();
        Assert.Equal(application, a.Camera.Wanted.Request);
        Assert.Equal([true, false, true, false], b.Camera.Reduced);
    }

    [Theory]
    [InlineData(VideoPause.Off, true)]
    [InlineData(VideoPause.Requested, true)]
    [InlineData(VideoPause.NotWatched, true)]
    [InlineData(VideoPause.Bandwidth, false)]
    public async Task ThePictureIsPaused_WhileTheViewerTakesNone_ButNotForBandwidth(VideoPause reason, bool pauses)
    {
        var leases = new Leases();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases);
        await using CallBridge bridge = await StartAsync(a, b);
        await UntilAsync(() => a.Camera.Wanted.IsRead);

        b.Camera.Pause(reason, true);
        if (pauses)
        {
            await UntilAsync(() => a.Camera.Wanted.IsPaused);
            b.Camera.Pause(reason, false);
            await UntilAsync(() => !a.Camera.Wanted.IsPaused);
        }
        else
        {
            // The voice and a picture go round once: the state was seen, and asked nothing of the sender.
            a.Camera.Show(1);
            await UntilAsync(() => b.Camera.Count == 1);
            Assert.False(a.Camera.Wanted.IsPaused);
        }
    }

    [Fact]
    public async Task APageThatReceivesNoVideo_HasNoneDecodedForIt()
    {
        var leases = new Leases();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases);
        b.Camera.SetDirections(true, false);
        await using CallBridge bridge = await StartAsync(a, b);
        await UntilAsync(() => a.Camera.Wanted.IsRead);

        Assert.True(a.Camera.Wanted.IsPaused);
        Assert.False(a.Camera.Show(1));
        AssertAllBack(leases);
    }

    // --- one owner of what is sent --------------------------------------------------------------------------------

    [Fact]
    public async Task APlayback_GoesFirst_OnItsSideAndInItsMedia_AndAPausedOneHoldsNothingBack()
    {
        var leases = new Leases();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases);
        await using CallBridge bridge = await StartAsync(a, b);

        using var cancel = new CancellationTokenSource();
        Task playing = b.Audio.PlayAsync(new Silence(), cancel.Token);
        a.Voice.Say(1000);
        a.ScreenSound!.Say(1000);
        a.Camera.Show(1);
        b.Voice.Say(1000);

        // Only the voice to b is the playback's: its camera and screen sound, and the other direction, go on.
        await UntilAsync(() => bridge.Statistics.FirstToSecond.Voice.DroppedForPlayback == 1 &&
            b.ScreenSound!.Sent.Frames == 1 && b.Camera.Count == 1 && a.Voice.Sent.Frames == 1);
        Assert.Equal(0, b.Voice.Sent.Frames);

        await b.Audio.PauseAsync();
        a.Voice.Say(1020);
        await UntilAsync(() => bridge.Statistics.FirstToSecond.Voice.Frames == 1);
        await cancel.CancelAsync();
        await playing.WaitAsync(Timeout);

        // A playback with a picture takes the picture too.
        using var both = new CancellationTokenSource();
        b.Audio.Resume();
        playing = b.PlayAsync(new Silence(), new BoundedVideoFramePipe(1), both.Token);
        a.Camera.Show(2);
        await UntilAsync(() => bridge.Statistics.FirstToSecond.Camera.DroppedForPlayback == 1);
        await both.CancelAsync();
        await playing.WaitAsync(Timeout);
        a.Camera.Show(3);
        await UntilAsync(() => b.Camera.Log[^1] == "3");
        await bridge.StopAsync();
        await a.DisposeAsync();
        AssertAllBack(leases);
    }

    [Fact]
    public async Task APlaybackThatRunsAsTheBridgeStarts_IsNotCleared()
    {
        var leases = new Leases();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases);
        a.Connect();
        b.Connect();
        Task<AudioPlaybackResult> playing = b.Audio.PlayAsync(new Silence());
        await using CallBridge bridge = CallBridge.Start(a, b);
        await UntilAsync(() => a.Voice.Sent.Clears == 1 && a.Camera.Wanted.IsRead);
        Assert.Equal(0, b.Voice.Sent.Clears);
        Assert.False(playing.IsCompleted);
    }

    [Fact]
    public async Task ASecondBridge_OnEitherCall_IsRefused_AndARefusalTakesNeither()
    {
        var leases = new Leases();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases);
        await using var c = new MediaCall("c", leases);
        CallBridge bridge = await StartAsync(a, b);

        Assert.Throws<InvalidOperationException>(() => CallBridge.Start(a, c));
        Assert.Throws<InvalidOperationException>(() => CallBridge.Start(c, b));
        await Assert.ThrowsAsync<InvalidOperationException>(() => CallBridge.RunAsync(c, a));

        await bridge.StopAsync();
        await using CallBridge next = CallBridge.Start(c, a);
    }

    [Fact]
    public async Task ASoundThatGoesToAnInboundSink_IsRefused_UnlessItIsNotPassed()
    {
        var leases = new Leases();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases, screenInboundSink: new NullViewSink());

        Assert.Equal("second", Assert.Throws<ArgumentException>(() => CallBridge.Start(a, b)).ParamName);
        await using CallBridge bridge = CallBridge.Start(a, b, new CallBridgeOptions { Media = CallBridgeMedia.Voice | CallBridgeMedia.Camera });
    }

    // --- in step --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task APicture_WaitsUntilTheVoiceOfItsMomentHasLeft()
    {
        var time = new TestTimeProvider();
        var leases = new Leases();
        await using var a = new MediaCall("a", leases, time);
        await using var b = new MediaCall("b", leases, time);
        b.Voice.Sent.Hold = true;
        await using CallBridge bridge = await StartAsync(a, b);

        a.Voice.Say(1000);
        a.Voice.Say(1020);
        await UntilAsync(() => b.Voice.Sent.Frames == 2);
        a.Camera.Show(1, 1030);
        await TickAsync(time, bridge);
        Assert.Equal(0, b.Camera.Count);

        b.Voice.Sent.Send();
        await TickAsync(time, bridge);
        Assert.Equal(0, b.Camera.Count);

        b.Voice.Sent.Send();
        await UntilAsync(() => b.Camera.Count == 1, () => time.Advance(PairClock.Tick));

        // Later than its voice: at once, with no clock moving.
        a.Camera.Show(2, 900);
        await UntilAsync(() => b.Camera.Count == 2);
    }

    [Fact]
    public async Task PicturesThatLeaveAtOnce_KeepTheSpacingTheyWereCapturedWith()
    {
        var time = new TestTimeProvider();
        var leases = new Leases();
        await using var a = new MediaCall("a", leases, time);
        await using var b = new MediaCall("b", leases, time);
        b.Voice.Sent.Hold = true;
        await using CallBridge bridge = await StartAsync(a, b);

        a.Voice.Say(1000);
        a.Camera.Show(1, 1005);
        await TickAsync(time, bridge);
        b.Voice.Sent.Send();
        await UntilAsync(() => b.Camera.Count == 1, () => time.Advance(PairClock.Tick));

        // Two more are held for a sound that leaves late: they leave together.
        a.Voice.Say(1020);
        a.Voice.Say(1040);
        a.Voice.Say(1060);
        await UntilAsync(() => b.Voice.Sent.Frames == 4);
        a.Camera.Show(2, 1038);
        a.Camera.Show(3, 1071);
        await TickAsync(time, bridge);
        Assert.Equal(1, b.Camera.Count);
        for (int i = 0; i < 3; i++)
        {
            time.Advance(TimeSpan.FromMilliseconds(20));
            b.Voice.Sent.Send();
        }

        await UntilAsync(() => b.Camera.Count == 3, () => time.Advance(PairClock.Tick));
        TimeSpan[] stamps = [.. b.Camera.SentCaptureTimes.Select(stamp => stamp!.Value)];
        Assert.InRange((stamps[2] - stamps[1]).TotalMilliseconds, 30, 40);
    }

    [Fact]
    public void Spacing_FollowsADelayThatGrows_AndBeginsAnewAfterAPause()
    {
        var spacing = new CallBridgeLane.PictureSpacing();
        static TimeSpan Ms(double value) => TimeSpan.FromMilliseconds(value);
        Assert.Equal(Ms(3000), spacing.Place(Ms(1000), Ms(3000)));

        // Three that were held up leave together, the last one on time.
        Assert.InRange(spacing.Place(Ms(1033), Ms(3100)), Ms(3033), Ms(3038));
        Assert.InRange(spacing.Place(Ms(1067), Ms(3100)), Ms(3067), Ms(3073));
        Assert.Equal(Ms(3100), spacing.Place(Ms(1100), Ms(3100)));

        // 100 ms more from here on: followed within two seconds, and never stamped later than it leaves.
        for (int i = 1; i <= 60; i++)
        {
            TimeSpan now = Ms(3200 + (33 * i)), stamp = spacing.Place(Ms(1100 + (33 * i)), now);
            Assert.InRange(now - stamp, TimeSpan.Zero, Ms(100));
            Assert.True(i < 60 || now - stamp < Ms(5));
        }

        Assert.Equal(Ms(9000), spacing.Place(Ms(3200), Ms(9000)));
    }

    [Fact]
    public void Turn_LetsPicturesThatAreDueTogetherLeaveOneByOne_AtTwiceTheirPace_AndHoldsUpNoOther()
    {
        var time = new TestTimeProvider();
        var turn = new CallBridgeLane.PictureTurn();
        static TimeSpan Ms(double value) => TimeSpan.FromMilliseconds(value);
        Assert.True(turn.Comes(Ms(1000), time));
        Assert.False(turn.Comes(Ms(1032), time));
        time.Advance(Ms(15));
        Assert.False(turn.Comes(Ms(1032), time));
        time.Advance(Ms(1));
        Assert.True(turn.Comes(Ms(1032), time));

        // After a pause of the source, 20 ms at most; a clock that went back, at once.
        Assert.False(turn.Comes(Ms(4000), time));
        time.Advance(Ms(20));
        Assert.True(turn.Comes(Ms(4000), time));
        Assert.True(turn.Comes(Ms(500), time));

        // One that comes in its own time never waits.
        time.Advance(Ms(33));
        Assert.True(turn.Comes(Ms(533), time));
    }

    [Fact]
    public async Task APicture_WaitsNeitherForASoundThatIsDroppedNorForOneThatPaused_AndHalfASecondAtMost()
    {
        var time = new TestTimeProvider();
        var leases = new Leases();
        await using var a = new MediaCall("a", leases, time);
        await using var b = new MediaCall("b", leases, time);
        b.Voice.Sent.Hold = true;
        await using CallBridge bridge = await StartAsync(a, b);

        // No voice yet: nothing to wait for.
        a.Camera.Show(1, 1000);
        await UntilAsync(() => b.Camera.Count == 1);

        // Voice dropped for latency counts as left.
        b.Voice.Sent.ReportedQueue = TimeSpan.FromSeconds(1);
        a.Voice.Say(1000);
        await UntilAsync(() => bridge.Statistics.FirstToSecond.Voice.DroppedForLatency == 1);
        a.Camera.Show(2, 1010);
        await UntilAsync(() => b.Camera.Count == 2, () => time.Advance(PairClock.Tick));

        // Only for the picture before it, half the 10 ms between the two.
        Assert.True(time.Elapsed < PairClock.SoundPause);

        // Voice that stays queued is waited for half a second.
        b.Voice.Sent.ReportedQueue = null;
        a.Voice.Say(1020);
        await UntilAsync(() => b.Voice.Sent.Frames == 1);
        a.Camera.Show(3, 1030);
        await TickAsync(time, bridge);
        time.Advance(TimeSpan.FromMilliseconds(400));
        await TickAsync(time, bridge);
        Assert.Equal(2, b.Camera.Count);
        await UntilAsync(() => b.Camera.Count == 3, () => time.Advance(PairClock.Tick));
        Assert.True(time.Elapsed >= PairClock.MaxWait);

        // A voice that has left and then pauses is not waited for.
        b.Voice.Sent.Send();
        time.Advance(PairClock.SoundPause + PairClock.Tick);
        a.Camera.Show(4, 2000);
        await UntilAsync(() => b.Camera.Count == 4);
    }

    [Fact]
    public async Task TheScreenWaitsForItsOwnSound_AndTheCameraDoesNot()
    {
        var time = new TestTimeProvider();
        var leases = new Leases();
        await using var a = new MediaCall("a", leases, time);
        await using var b = new MediaCall("b", leases, time);
        b.ScreenSound!.Sent.Hold = true;
        await using CallBridge bridge = await StartAsync(a, b);

        a.ScreenSound!.Say(1000);
        await UntilAsync(() => b.ScreenSound.Sent.Frames == 1);
        a.Shared.Show(1, 1010);
        a.Camera.Show(2, 1010);
        await UntilAsync(() => b.Camera.Count == 1, () => time.Advance(PairClock.Tick));
        Assert.Equal(0, b.Shared.Count);
        b.ScreenSound.Sent.Send();
        await UntilAsync(() => b.Shared.Count == 1, () => time.Advance(PairClock.Tick));
    }

    [Fact]
    public async Task TheBridgesQueue_HoldsSixteenPictures_AndDropsTheOldest()
    {
        var time = new TestTimeProvider();
        var leases = new Leases();
        await using var a = new MediaCall("a", leases, time, pictureCapacity: 32);
        await using var b = new MediaCall("b", leases, time);
        b.Voice.Sent.Hold = true;
        await using CallBridge bridge = await StartAsync(a, b);
        a.Voice.Say(0);
        await UntilAsync(() => b.Voice.Sent.Frames == 1);

        // 20 pictures that wait, all there at once: the call's own queue is made wide enough to drop none of them.
        for (int i = 1; i <= 20; i++)
        {
            Assert.True(a.Camera.Show(i, 10 + i));
        }

        await UntilAsync(() => bridge.Statistics.FirstToSecond.Camera.DroppedFrames == 4, () => time.Advance(TimeSpan.FromMilliseconds(1)));
        Assert.Equal(4, bridge.Statistics.FirstToSecond.Camera.DroppedFrames);
        Assert.Equal(0, b.Camera.Count);
        b.Voice.Sent.Send();
        a.Voice.Say(20_000);
        await UntilAsync(() => b.Camera.Count == 16, () => time.Advance(PairClock.Tick));
        Assert.Equal("5", b.Camera.Log[0]);
        Assert.Equal(0, leases.Outstanding);
    }

    // --- the tap --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task TheTap_IsLentWhatPasses_WithItsCallAndMedium()
    {
        var leases = new Leases();
        var tap = new Tap();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases);
        await using CallBridge bridge = await StartAsync(a, b, new CallBridgeOptions { Tap = tap });

        a.Voice.Say(1000);
        a.ScreenSound!.Say(1000);
        a.Camera.Show(7, 1000);
        a.Shared.Show(8, 1000);
        await UntilAsync(() => tap.Lent.Count == 4);
        Assert.Equal(
            ["a Camera 7 00:00:01", "a Screen 8 00:00:01", "a ScreenAudio 1 00:00:01", "a Voice 1 00:00:01"],
            tap.Lent.Order());

        // What the bridge drops is not lent.
        b.Voice.Sent.ReportedQueue = TimeSpan.FromSeconds(1);
        a.Voice.Say(1020);
        await UntilAsync(() => bridge.Statistics.FirstToSecond.Voice.DroppedForLatency == 1);
        Assert.Equal(4, tap.Lent.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnExceptionOfTheTap_StopsTheBridge_HangsUpNobody_AndKeepsNoPicture(bool onPicture)
    {
        var leases = new Leases();
        await using var a = new MediaCall("a", leases);
        await using var b = new MediaCall("b", leases);
        CallBridge bridge = await StartAsync(a, b, new CallBridgeOptions { Tap = new Tap { Fails = true } });

        if (onPicture)
        {
            a.Camera.Show(1);
        }
        else
        {
            a.Voice.Say(1000);
        }

        await Assert.ThrowsAsync<InvalidDataException>(() => bridge.Completion.WaitAsync(Timeout));
        Assert.Null(a.End);
        Assert.Null(b.End);
        Assert.Null(bridge.EndedBy);
        AssertAllBack(leases);
        await using CallBridge again = CallBridge.Start(a, b);
    }

    // --- ending ---------------------------------------------------------------------------------------------------

    public enum Ending
    {
        StoppedBeforeConnected,
        StoppedAtOnce,
        StoppedWithPicturesWaiting,
        StoppedWhilePaused,
        ALegEndsWithPicturesWaiting,
        BothLegsEndTogether
    }

    [Theory]
    [InlineData(Ending.StoppedBeforeConnected)]
    [InlineData(Ending.StoppedAtOnce)]
    [InlineData(Ending.StoppedWithPicturesWaiting)]
    [InlineData(Ending.StoppedWhilePaused)]
    [InlineData(Ending.ALegEndsWithPicturesWaiting)]
    [InlineData(Ending.BothLegsEndTogether)]
    public async Task Ending_InAnyState_LeavesNoPictureAndNoLoop(Ending ending)
    {
        var time = new TestTimeProvider();
        var leases = new Leases();
        var a = new MediaCall("a", leases, time);
        var b = new MediaCall("b", leases, time);
        b.Voice.Sent.Hold = true;
        CallBridge bridge;
        if (ending == Ending.StoppedBeforeConnected)
        {
            bridge = CallBridge.Start(a, b);
        }
        else if (ending == Ending.StoppedAtOnce)
        {
            a.Connect();
            b.Connect();
            bridge = CallBridge.Start(a, b);
        }
        else
        {
            bridge = await StartAsync(a, b);
            a.Voice.Say(0);
            await UntilAsync(() => b.Voice.Sent.Frames == 1);
            for (int i = 1; i <= 5; i++)
            {
                a.Camera.Show(i, 100 + i);
                a.Shared.Show(i);
            }

            if (ending == Ending.StoppedWhilePaused)
            {
                b.Camera.Ask(VideoReceiveRequest.Paused);
                await UntilAsync(() => a.Camera.Wanted.IsPaused);
            }
        }

        ValueTask hangingUp = default;
        ValueTask other = default;
        if (ending == Ending.ALegEndsWithPicturesWaiting)
        {
            hangingUp = a.HangUpAsync(CallEnd.RemoteHungUp);
        }
        else if (ending == Ending.BothLegsEndTogether)
        {
            hangingUp = a.HangUpAsync(CallEnd.RemoteHungUp);
            other = b.HangUpAsync(CallEnd.RemoteHungUp);
        }
        else
        {
            await bridge.StopAsync().AsTask().WaitAsync(Timeout);
        }

        // Completion waits for every loop of the bridge.
        await bridge.Completion.WaitAsync(Timeout);
        await hangingUp;
        await other;
        if (ending == Ending.ALegEndsWithPicturesWaiting)
        {
            Assert.Same(a, bridge.EndedBy);
            Assert.Equal(CallEnd.HungUp, b.End);
        }

        await a.DisposeAsync();
        await b.DisposeAsync();
        AssertAllBack(leases);
        Assert.Equal(0, time.ArmedTimers);
    }

    private static void AssertAllBack(Leases leases)
    {
        Assert.Equal(0, leases.Outstanding);
        Assert.Equal(0, leases.DisposedTwice);
    }

    private static async Task<CallBridge> StartAsync(MediaCall a, MediaCall b, CallBridgeOptions? options = null)
    {
        a.Connect();
        b.Connect();
        CallBridge bridge = CallBridge.Start(a, b, options);

        // Both voices are cleared before anything is carried, and a picture is taken only once it is read.
        CallBridgeMedia media = options?.Media ?? CallBridgeMedia.All;
        bool camera = (media & CallBridgeMedia.Camera) != 0 && a.Video.IsSupported && b.Video.IsSupported;
        bool screen = (media & CallBridgeMedia.Screen) != 0 && a.Screen.IsSupported && b.Screen.IsSupported;
        await UntilAsync(() => a.Voice.Sent.Clears == 1 && b.Voice.Sent.Clears == 1 &&
            (!camera || (a.Camera.Wanted.IsRead && b.Camera.Wanted.IsRead)) &&
            (!screen || (a.Shared.Wanted.IsRead && b.Shared.Wanted.IsRead)));
        return bridge;
    }

    // Moves the test's clock by one tick of the pair's clock, and gives the loop that waits for it the time to look.
    private static async Task TickAsync(TestTimeProvider time, CallBridge bridge)
    {
        for (int i = 0; i < 3; i++)
        {
            time.Advance(PairClock.Tick);
            await Task.Delay(10);
        }

        Assert.False(bridge.Completion.IsCompleted);
    }

    private static async Task UntilAsync(Func<bool> condition, Action? meanwhile = null)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < Timeout, "The condition did not become true in time.");
            meanwhile?.Invoke();
            await Task.Delay(5);
        }
    }

    private sealed class Tap : ICallBridgeTap
    {
        public bool Fails { get; init; }

        public ConcurrentBag<string> Lent { get; } = [];

        public void OnAudio(Call from, CallBridgeMedia medium, in AudioFrameView frame)
        {
            if (Fails)
            {
                throw new InvalidDataException("The tap failed.");
            }

            Lent.Add($"{from.Id} {medium} {frame.Data[0]} {frame.CaptureTime}");
        }

        public void OnPicture(Call from, CallBridgeMedia medium, in VideoFrameView frame)
        {
            if (Fails)
            {
                throw new InvalidDataException("The tap failed.");
            }

            Lent.Add($"{from.Id} {medium} {frame.Y[0]} {frame.CaptureTime}");
        }
    }

    private sealed class Silence : IAudioSource
    {
        public AudioFormat Format => TestCall.Pcm8k;

        public bool CanChangeFormat => false;

        public AudioSourceState State => AudioSourceState.Open;

        public bool TryRead(out AudioFrame frame)
        {
            frame = default;
            return false;
        }

        public async ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(System.Threading.Timeout.Infinite, cancellationToken);
            return default;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
