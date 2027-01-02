#nullable enable

using HPD.Buffers;
using HPD.Video.Codecs;
using HPD.Video.Primitives;

namespace HPD.Video.Pipeline.Tests;

/// <summary>Capture, repeats and skipping (design sections 6.1 and 6.2), on fake time with the real sender and pacer.</summary>
public sealed class SendCaptureTests
{
    private static TimeSpan Ms(double value) => TimeSpan.FromMilliseconds(value);

    [Fact]
    public async Task TheFirstFrame_IsAKeyFrame_AndTheNextOnesAreNot()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.SourceAsync(0.5);

        Assert.Equal(15, rig.Frames.Count);
        Assert.True(rig.IsKeyFrame(rig.Frames[0]));
        Assert.All(rig.Frames.Skip(1), frame => Assert.False(rig.IsKeyFrame(frame)));
        Assert.Equal(15, rig.Half.Statistics.Encodings[0].FramesSent);
        Assert.Equal(1, rig.Half.Statistics.Encodings[0].KeyFramesEncoded);
    }

    [Fact]
    public async Task APictureSentAgain_IsAKeyFrameAtTheLinesPresent_AndIsNotCounted_AndTheNextFrameMapsAnew()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        var leases = new CountedPictures();

        TimeSpan given = rig.Now;
        Assert.True(rig.Half.TrySendAgain(leases.Frame(9, TimeSpan.FromSeconds(10))));
        await rig.RunAsync(5);

        WireFrame again = Assert.Single(rig.Frames);
        Assert.True(rig.IsKeyFrame(again));
        Assert.Equal(9, rig.Codecs.Inputs[^1].FirstSample);
        Assert.Equal((0, 1), ((int)rig.Half.Statistics.FramesCaptured, (int)rig.Half.Statistics.Encodings[0].FramesSent));
        Assert.InRange((again.At - given).TotalMilliseconds, 0, 5);

        // Its capture time is not a mapping of the source: a frame captured right after it, written 440 ms later, is stamped
        // by the line and not held to the 30 ms between the two capture times.
        await rig.RunAsync(440);
        await rig.WriteAsync(level: 11, capture: TimeSpan.FromSeconds(10.41));
        WireFrame next = rig.Frames[^1];
        Assert.Equal((next.At - given).TotalMilliseconds * 90, next.Timestamp - again.Timestamp);
    }

    [Fact]
    public async Task APictureSentAgain_GivesWayToAFrameThatWaits_AndOneThatReplacesItCountsNoSkip()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        var leases = new CountedPictures();
        Assert.True(rig.Write(level: 20));
        Assert.True(rig.Half.TrySendAgain(leases.Frame(9)));
        Assert.Equal(1, leases.Returned);
        await rig.RunAsync(5);
        Assert.Equal(20, Assert.Single(rig.Codecs.Inputs).FirstSample);

        await using SendRig other = await SendRig.CreateAsync();
        Assert.True(other.Half.TrySendAgain(leases.Frame(9)));
        Assert.True(other.Write(level: 30));
        Assert.Equal(2, leases.Returned);
        await other.RunAsync(5);
        Assert.Equal(30, Assert.Single(other.Codecs.Inputs).FirstSample);
        Assert.Equal(0, other.Half.Statistics.FramesSkippedReplaced);

        // Stopped, it takes nothing: the picture stays the caller's.
        other.Half.Stop();
        using OwnedVideoFrame refused = leases.Frame(9);
        Assert.False(other.Half.TrySendAgain(refused));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStoppedHalf_GivesThePictureItHolds_WhetherSentOrStillWaiting(bool sent)
    {
        await using SendRig rig = await SendRig.CreateAsync();
        Assert.True(rig.Write(level: 40));
        if (sent)
        {
            await rig.RunAsync(5);
        }

        rig.Half.HoldPicture();
        rig.Half.Stop();
        rig.Half.Close();

        VideoHeldPicture held = Assert.NotNull(rig.Half.TakeHeld());
        using OwnedVideoFrame picture = held.Picture;
        Assert.Equal((sent, 40), (held.Sent, picture.Frame.Y.Data.Span[0]));
        Assert.Null(rig.Half.TakeHeld());
    }

    [Fact]
    public async Task AHalfStoppedWhileItEncodes_StillGivesThatPicture()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        Assert.True(rig.Write(level: 50));
        rig.Codecs.BeforeEncode = () =>
        {
            rig.Half.HoldPicture();
            rig.Half.Stop();
        };

        // The step closes the half itself, as a stepped one stopped from its own step does.
        await rig.RunAsync(5);

        VideoHeldPicture held = Assert.NotNull(rig.Half.TakeHeld());
        using OwnedVideoFrame picture = held.Picture;
        Assert.Equal(50, picture.Frame.Y.Data.Span[0]);
    }

    private sealed class CountedPictures
    {
        private static readonly VideoFrameFormat Shape = new() { PixelFormat = VideoPixelFormat.I420, Width = 640, Height = 360 };

        public int Returned { get; private set; }

        public OwnedVideoFrame Frame(byte level, TimeSpan? capture = null)
        {
            var lease = new Lease(this, new byte[Shape.ByteLength]);
            lease.Memory.Span.Fill(level);
            return new OwnedVideoFrame { Frame = VideoFrame.CreateContiguous(Shape, lease.Memory) with { CaptureTime = capture }, Lease = lease };
        }

        private sealed class Lease(CountedPictures owner, byte[] buffer) : IByteBufferLease
        {
            private bool disposed;

            public Memory<byte> Memory => buffer;

            public void Dispose()
            {
                Assert.False(disposed);
                disposed = true;
                owner.Returned++;
            }
        }
    }

    [Fact]
    public async Task ANewerFrame_ReplacesTheWaitingOne()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.WriteAsync(level: 1);
        await rig.RunAsync(40);

        // Three writes before the half runs: only the last is encoded.
        rig.Write(level: 10);
        rig.Time.Advance(Ms(40));
        rig.Write(level: 20);
        rig.Time.Advance(Ms(40));
        rig.Write(level: 30);
        await rig.RunAsync(5);

        Assert.Equal(2, rig.Codecs.Inputs.Count);
        Assert.Equal(30, rig.Codecs.Inputs[1].FirstSample);
        Assert.Equal(2, rig.Half.Statistics.FramesSkippedReplaced);
        Assert.Equal(4, rig.Half.Statistics.FramesCaptured);
    }

    [Fact]
    public async Task AStillSource_IsSentAgainAfter200Milliseconds_ThenOnceASecond_WithTheElapsedTimeOnItsTimestamps()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        TimeSpan written = rig.Now;
        await rig.WriteAsync(level: 7);
        await rig.RunAsync(3400, tick: 1);

        Assert.Equal(5, rig.Frames.Count);
        double[] at = [.. rig.Frames.Select(frame => (frame.At - written).TotalMilliseconds)];
        Assert.InRange(at[1], 200, 202);
        Assert.InRange(at[2], 1200, 1204);
        Assert.InRange(at[3], 2200, 2206);
        Assert.InRange(at[4], 3200, 3208);
        for (int i = 1; i < 5; i++)
        {
            double elapsed = (rig.Frames[i].At - rig.Frames[i - 1].At).TotalMilliseconds;
            Assert.Equal(elapsed * 90, rig.Frames[i].Timestamp - rig.Frames[i - 1].Timestamp);
        }

        Assert.All(rig.Codecs.Inputs, input => Assert.Equal(7, input.FirstSample));
        Assert.Equal(1, rig.KeyFramesSent);
    }

    [Fact]
    public async Task AFrameCapturedBeforeARepeat_IsStillSent_WithALaterTimestamp()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        TimeSpan start = TimeSpan.FromSeconds(10);
        await rig.WriteAsync(capture: start);
        await rig.RunAsync(250);
        Assert.Equal(2, rig.Frames.Count);

        // Captured 190 ms after the first, before the repeat was made; written after it.
        await rig.WriteAsync(capture: start + Ms(190), level: 9);

        Assert.Equal(3, rig.Frames.Count);
        Assert.Equal(9, rig.Codecs.Inputs[2].FirstSample);
        Assert.True((int)(rig.Frames[2].Timestamp - rig.Frames[1].Timestamp) > 0);
    }

    [Fact]
    public async Task TheTimestamps_KeepTheSpacingOfTheCaptureTimes_AndALateWriteMovesThemByALittleOnly()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        TimeSpan start = TimeSpan.FromSeconds(5);
        await rig.WriteAsync(capture: start);
        await rig.RunAsync(40);
        await rig.WriteAsync(capture: start + Ms(40));
        await rig.RunAsync(50);

        // Written 10 ms late: the timestamp keeps the source's 40 ms, less at most 2 % of what passed since the last frame.
        await rig.WriteAsync(capture: start + Ms(80));

        Assert.Equal(3, rig.Frames.Count);
        Assert.Equal(3600u, rig.Frames[1].Timestamp - rig.Frames[0].Timestamp);
        Assert.Equal(3600u + 90u, rig.Frames[2].Timestamp - rig.Frames[1].Timestamp);
    }

    [Fact]
    public async Task ACaptureTimeThatRepeatsStepsBackOrComesAndGoes_DropsNoFrame_AndTheTimestampsRise()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        TimeSpan?[] captures =
        [
            null, null, TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(100), TimeSpan.FromSeconds(100) - Ms(30),
            TimeSpan.FromSeconds(100) - Ms(60), null, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(9000),
            TimeSpan.Zero, null, TimeSpan.Zero + Ms(33), TimeSpan.Zero + Ms(33),
        ];
        foreach (TimeSpan? capture in captures)
        {
            await rig.WriteAsync(capture: capture);
            await rig.RunAsync(35);
        }

        Assert.Equal(captures.Length, rig.Codecs.Inputs.Count);
        Assert.Equal(0, rig.Half.Statistics.FramesSkippedFrameRate);
        Assert.True(rig.Frames.Count >= captures.Length);
        for (int i = 1; i < rig.Frames.Count; i++)
        {
            Assert.True((int)(rig.Frames[i].Timestamp - rig.Frames[i - 1].Timestamp) > 0, $"Timestamp {i} did not rise.");
        }
    }

    [Theory]
    [InlineData(-30_000)]
    [InlineData(30_000)]
    public async Task ASourceWhoseClockRestarts_IsMappedAnewAtTheLinesPresent(int jump)
    {
        await using SendRig rig = await SendRig.CreateAsync();
        TimeSpan start = TimeSpan.FromSeconds(100);
        await rig.WriteAsync(capture: start);
        await rig.RunAsync(40);
        TimeSpan restarted = start + Ms(jump);
        await rig.WriteAsync(capture: restarted);
        await rig.RunAsync(40);
        await rig.WriteAsync(capture: restarted + Ms(40));

        Assert.Equal(3, rig.Frames.Count);
        Assert.Equal(3600u, rig.Frames[1].Timestamp - rig.Frames[0].Timestamp);
        Assert.Equal(3600u, rig.Frames[2].Timestamp - rig.Frames[1].Timestamp);
    }

    [Fact]
    public async Task ForSenderReports_TheHalfGivesTheTimestampOfAnInstant_ByTheSameMapping()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        Assert.False(rig.Half.TryGetRtpTimestamp(rig.Time.GetTimestamp(), out _));
        long wrote = rig.Time.GetTimestamp();
        await rig.WriteAsync(capture: TimeSpan.FromSeconds(3));

        Assert.True(rig.Half.TryGetRtpTimestamp(wrote, out uint then));
        Assert.True(rig.Half.TryGetRtpTimestamp(wrote + (2 * rig.Time.TimestampFrequency), out uint later));
        Assert.Equal(rig.Frames[0].Timestamp, then);
        Assert.Equal(180_000u, later - then);
    }

    [Theory]
    [InlineData(60.0, 30)]
    [InlineData(30.0, 30)]
    [InlineData(40.0, 30)]
    public async Task MaxFrameRate_IsHeldByDroppingFramesBeforeTheEncoder(double source, int expected)
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.SourceAsync(2, rate: source);

        Assert.InRange(rig.Codecs.Inputs.Count, (2 * expected) - 2, (2 * expected) + 2);
        Assert.Equal((long)(2 * source), rig.Half.Statistics.FramesCaptured);
        Assert.Equal(rig.Half.Statistics.FramesCaptured - rig.Codecs.Inputs.Count, rig.Half.Statistics.FramesSkippedFrameRate);
    }

    // Design section 6.2, first row: the allocation is paused, or CanSend is false.
    [Fact]
    public void ASourceThatWasLate_CatchesUpToItsAverage_WithoutLosingAFrame()
    {
        // 30 a second, but every tenth frame comes 60 ms late and the ones after it with it or on time.
        var limit = new FrameRateLimit();
        for (int i = 0; i < 300; i++)
        {
            double late = (i % 10) switch { 7 => 60, 8 => 28, _ => 0 };
            Assert.True(limit.Take(Ms((i * 1000 / 30d) + late), 30), $"frame {i}");
        }
    }

    [Theory]
    [InlineData(30.0, 60.0, 38)] // what the credit of 250 ms gives beside the 30 of the second
    [InlineData(5.0, 30.0, 7)] // below 4 a second and a little above, one interval or 250 ms
    public void AfterAPause_TheSourceMaySpendTheCreditOnly(double wanted, double source, int most)
    {
        var limit = new FrameRateLimit();
        Assert.True(limit.Take(TimeSpan.Zero, wanted));
        int taken = 0;
        for (int i = 0; i < source; i++)
        {
            taken += limit.Take(Ms(10_000 + (i * 1000 / source)), wanted) ? 1 : 0;
        }

        Assert.InRange(taken, (int)wanted, most);
    }

    [Fact]
    public void AClockThatJumpsBack_OrARateThatRises_StartsThePaceAnew()
    {
        var limit = new FrameRateLimit();
        Assert.True(limit.Take(TimeSpan.FromSeconds(50), 30));
        Assert.True(limit.Take(TimeSpan.FromSeconds(1), 30));
        Assert.False(limit.Take(TimeSpan.FromSeconds(1) + Ms(16), 30));
        Assert.True(limit.Take(TimeSpan.FromSeconds(2), 1));
        Assert.True(limit.Take(TimeSpan.FromSeconds(2) + Ms(34), 30));
    }

    [Fact]
    public async Task WhileTheSenderCannotSend_TheNewestFrameIsKept_AndSentOnResumeWithoutAKeyFrame()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.SourceAsync(0.2);
        int sent = rig.Frames.Count;

        rig.Active(false);
        await rig.RunAsync(50);
        await rig.WriteAsync(level: 1);
        await rig.RunAsync(40);
        await rig.WriteAsync(level: 2);
        await rig.RunAsync(3000);

        Assert.Equal(sent, rig.Frames.Count);
        Assert.Equal(sent, rig.Codecs.Inputs.Count);
        Assert.Equal(1, rig.Half.Statistics.FramesSkippedPaused);

        // An encoding that was turned off gets nothing, and that says nothing about the link (design V-S6 section 2.2).
        Assert.False(rig.Half.IsSendPaused);

        rig.Active(true);
        await rig.RunAsync(200);

        Assert.Equal(sent + 1, rig.Frames.Count);
        Assert.Equal(2, rig.Codecs.Inputs[^1].FirstSample);
        Assert.False(rig.IsKeyFrame(rig.Frames[^1]));
    }

    // Design V-S8 section 5.4: the transport holds its RTP while the path is silent, and the peer lacks what came before.
    [Fact]
    public async Task AfterTheTransportHeldItsMedia_TheNewestFrameIsSentAsAKeyFrame()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.SourceAsync(0.2);
        int sent = rig.Frames.Count;

        rig.Transport.SetMediaHeld(true);
        await rig.RunAsync(50);
        await rig.WriteAsync(level: 2);
        await rig.RunAsync(3000);

        Assert.False(rig.Sender.CanSend);
        Assert.Equal(sent, rig.Frames.Count);

        rig.Transport.SetMediaHeld(false);
        await rig.RunAsync(200);

        Assert.Equal(sent + 1, rig.Frames.Count);
        Assert.True(rig.IsKeyFrame(rig.Frames[^1]));
    }

    [Fact]
    public async Task WhileTheAllocationIsPaused_NothingIsEncoded_AndItResumesWithoutAKeyFrame()
    {
        // Audio enforces a minimum that takes the whole rate, so the video, which enforces none, gets nothing.
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { FixedRate = 1_000_000, Audio = true });
        await rig.SourceAsync(0.2);
        int sent = rig.Frames.Count;

        rig.Audio!.SetAllocationParameters(new Media.RtpTransport.RtpAllocationParameters { MinBitrate = 1_000_000, EnforceMinimum = true, MaxBitrate = 1_000_000 });
        await rig.RunAsync(200);
        Assert.True(rig.Half.IsSendPaused);
        await rig.SourceAsync(1);
        Assert.Equal(sent, rig.Frames.Count);

        rig.Audio.SetAllocationParameters(new Media.RtpTransport.RtpAllocationParameters { MinBitrate = 6_000, EnforceMinimum = true, MaxBitrate = 64_000 });
        await rig.RunAsync(300);

        Assert.False(rig.Half.IsSendPaused);
        Assert.True(rig.Frames.Count > sent);
        Assert.All(rig.FramesSince(sent), frame => Assert.False(rig.IsKeyFrame(frame)));
    }

    // The call copies the value when it is told, so a change nobody is told of stays wrong for good.
    [Fact]
    public async Task EveryChangeOfThePause_IsTold_AlsoWhenTheShareStaysTheSame()
    {
        // Too little for the least that video asks for: paused while the encoding is on, and nothing about the link while it is off.
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { FixedRate = 29_000 });
        Assert.True(rig.Half.IsSendPaused);
        Assert.Equal([true], rig.PausesTold);

        rig.Active(false);
        await rig.RunAsync(50);
        Assert.False(rig.Half.IsSendPaused);
        Assert.Equal([true, false], rig.PausesTold);

        rig.Active(true);
        await rig.RunAsync(50);
        Assert.True(rig.Half.IsSendPaused);
        Assert.Equal([true, false, true], rig.PausesTold);

        rig.Sender.SetSuspended(new(0), Media.RtpTransport.RtpSuspendReason.PeerRequest, true);
        await rig.RunAsync(50);
        Assert.False(rig.Half.IsSendPaused);
        Assert.Equal([true, false, true, false], rig.PausesTold);

        rig.Sender.UpdateEncodings(static encoding => encoding with { Active = false });
        rig.Sender.SetSuspended(new(0), Media.RtpTransport.RtpSuspendReason.PeerRequest, false);
        rig.Sender.UpdateEncodings(static encoding => encoding with { Active = true });
        await rig.RunAsync(50);
        Assert.True(rig.Half.IsSendPaused);
        Assert.True(rig.PausesTold.Last());
    }

    // Design section 6.2, second row: the pacer holds more than MaxSendQueue.
    [Fact]
    public async Task AboveMaxSendQueue_FramesAreSkippedBeforeTheEncoder_UnlessAKeyFrameIsNeeded()
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { FixedRate = 500_000 });
        rig.Codecs.Size = key => 600;
        await rig.SourceAsync(0.3);
        rig.Codecs.Size = key => key ? 3000 : 90_000;     // seconds of queue at this rate
        await rig.WriteAsync();
        await rig.RunAsync(40);
        int encoded = rig.Codecs.Inputs.Count;
        rig.Codecs.Size = key => key ? 3000 : 600;
        Assert.True(rig.Sender.QueuedDuration(0) > TimeSpan.FromMilliseconds(250));

        await rig.SourceAsync(0.3);

        Assert.Equal(encoded, rig.Codecs.Inputs.Count);
        Assert.Equal(9, rig.Half.Statistics.FramesSkippedQueue);

        // A request: the keyframe is made although the queue is long, and the queue is emptied for it.
        await rig.PliAsync();
        await rig.WriteAsync();
        await rig.RunAsync(20);

        Assert.Equal(encoded + 1, rig.Codecs.Inputs.Count);
        Assert.True(rig.Codecs.Inputs[^1].KeyFrame);
        Assert.True(rig.Sender.QueuedDuration(0) < TimeSpan.FromMilliseconds(100));
    }

    [Fact]
    public async Task ARepeatThatWaitsForTheQueue_DoesNotHoldUpARequestedKeyFrame()
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { FixedRate = 500_000 });
        rig.Codecs.Size = key => 600;
        await rig.SourceAsync(0.3);
        rig.Codecs.Size = key => key ? 3000 : 120_000;    // about two seconds of queue
        await rig.WriteAsync();
        await rig.RunAsync(300);                          // the repeat came due and waits for the queue
        int encoded = rig.Codecs.Inputs.Count;
        Assert.True(rig.Sender.QueuedDuration(0) > TimeSpan.FromSeconds(1));

        await rig.PliAsync();
        await rig.RunAsync(150);

        Assert.True(rig.Codecs.Inputs.Count > encoded);
        Assert.True(rig.Codecs.Inputs[encoded].KeyFrame);
    }

    [Fact]
    public async Task AForgottenPicture_IsNotRepeated_AndTheNextOneStartsWithAKeyFrame()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.SourceAsync(0.3);
        await rig.RunAsync(1500);                          // a still source repeats
        int encoded = rig.Codecs.Inputs.Count;

        rig.Half.ForgetPicture();
        await rig.RunAsync(5000);

        Assert.Equal(encoded, rig.Codecs.Inputs.Count);

        await rig.WriteAsync();
        await rig.RunAsync(100);

        Assert.True(rig.Codecs.Inputs.Count > encoded);
        Assert.True(rig.Codecs.Inputs[encoded].KeyFrame);
    }

    [Fact]
    public async Task AForgottenPicture_ThatStillWaitedToBeEncoded_IsNeverSent()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.SourceAsync(0.3);
        int encoded = rig.Codecs.Inputs.Count;
        using var pool = new RecyclingVideoFramePool();
        OwnedVideoFrame waiting = pool.Rent(new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 640, Height = 360 });
        Assert.True(rig.Half.TryWrite(waiting));

        rig.Half.ForgetPicture();
        await rig.RunAsync(2000);

        Assert.Equal(encoded, rig.Codecs.Inputs.Count);
        Assert.Throws<ObjectDisposedException>(() => _ = waiting.Lease.Memory);
    }

    [Fact]
    public async Task AnEncoderThatThrows_CostsAKeyFrame_NotThePipeline()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.SourceAsync(0.3);
        rig.Codecs.BeforeEncode = static () => throw new InvalidOperationException("from the test");
        await rig.WriteAsync();
        await rig.RunAsync(33);
        int frames = rig.Frames.Count;
        rig.Codecs.BeforeEncode = null;

        await rig.WriteAsync();
        await rig.RunAsync(33);

        Assert.True(rig.Frames.Count > frames);
        Assert.True(rig.Codecs.Inputs[^1].KeyFrame);
    }

    [Fact]
    public async Task ACaptureTimeNotGiven_IsTheTimeOfTheWrite()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.WriteAsync();
        await rig.RunAsync(50);
        await rig.WriteAsync();

        Assert.Equal(4500u, rig.Frames[1].Timestamp - rig.Frames[0].Timestamp);
    }

    [Fact]
    public async Task AnOwnedFrame_IsKeptWithoutACopy_AndDisposedOnce()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        using var pool = new RecyclingVideoFramePool();
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 320, Height = 180 };
        OwnedVideoFrame first = pool.Rent(format);
        first.Frame.Y.Data.Span.Fill(11);
        Assert.True(rig.Half.TryWrite(first));
        await rig.RunAsync(40);
        OwnedVideoFrame second = pool.Rent(format);
        Assert.True(rig.Half.TryWrite(second));
        await rig.RunAsync(40);

        // The first went back to the pool when the second took its place.
        Assert.Throws<ObjectDisposedException>(() => _ = first.Lease.Memory);
        Assert.Equal(11, rig.Codecs.Inputs[0].FirstSample);

        rig.Half.Stop();
        rig.Half.Close();
        Assert.Throws<ObjectDisposedException>(() => _ = second.Lease.Memory);
        OwnedVideoFrame third = pool.Rent(format);
        Assert.False(rig.Half.TryWrite(third));
        third.Dispose();
        Assert.False(rig.Write());
        Assert.Equal(1, rig.Codecs.Disposed);
        Assert.Null(rig.Half.Step());
    }

    [Fact]
    public async Task AnEncoderThatDropsOrFails_IsCounted_AndAFailureIsFollowedByAKeyFrame()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.SourceAsync(0.2);
        rig.Codecs.Drops = () => true;
        await rig.WriteAsync();
        await rig.RunAsync(40);
        rig.Codecs.Drops = null;
        await rig.WriteAsync();
        Assert.False(rig.IsKeyFrame(rig.Frames[^1]));      // a dropped frame breaks nothing
        Assert.Equal(1, rig.Half.Statistics.FramesSkippedEncoder);

        rig.Codecs.Status = VideoCodecStatus.InvalidInput;
        await rig.RunAsync(40);
        await rig.WriteAsync();
        rig.Codecs.Status = VideoCodecStatus.Success;
        int sent = rig.Frames.Count;
        await rig.RunAsync(40);
        await rig.WriteAsync();

        Assert.True(rig.IsKeyFrame(rig.Frames[sent]));
    }

    [Fact]
    public async Task FramesInNv12_AreConvertedToI420_AndAnOddSideLosesItsLastLine()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.WriteAsync(321, 181, level: 50, format: VideoPixelFormat.Nv12);

        EncodedInput input = Assert.Single(rig.Codecs.Inputs);
        Assert.Equal((320, 180), (input.Width, input.Height));
        Assert.Equal(VideoPixelFormat.I420, input.PixelFormat);
        Assert.Equal(50, input.FirstSample);
    }

    [Fact]
    public async Task ASourceBelow16By16_IsRefused()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.WriteAsync(14, 100);
        await rig.RunAsync(2000);

        Assert.Empty(rig.Codecs.Inputs);
        Assert.Equal(1, rig.Half.Statistics.FramesSkippedEncoder);
        await rig.WriteAsync(16, 16);
        Assert.Single(rig.Codecs.Inputs);
    }
}
