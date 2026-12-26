#nullable enable

using HPD.Media.RtpTransport;
using HPD.Media.Tests.Shared;
using HPD.Video.Codecs;

namespace HPD.Video.Pipeline.Tests;

/// <summary>Rate and size (design sections 6.3 and 6.5).</summary>
public sealed class SendSizeAndRateTests
{
    private const long Kbps = 1000;

    // The rows of the table of design section 6.5, at 30 frames a second.
    [Theory]
    [InlineData(1920, 1080, 800)]
    [InlineData(1280, 720, 600)]
    [InlineData(960, 540, 350)]
    [InlineData(640, 360, 150)]
    [InlineData(480, 270, 100)]
    [InlineData(320, 180, 30)]
    public void Row(int width, int height, int kilobits) =>
        Assert.Equal(kilobits * Kbps, VideoSizeLadder.LeastBitrate(width * height, 30));

    [Fact]
    public void BetweenRowsTheTableIsLinearInPixels_AndBelow30FramesItScales_ToNoLessThanHalf()
    {
        long middle = ((640 * 360) + (960 * 540)) / 2;
        Assert.Equal(250 * Kbps, VideoSizeLadder.LeastBitrate(middle, 30));
        Assert.Equal(800 * Kbps, VideoSizeLadder.LeastBitrate(3840 * 2160, 30));
        Assert.Equal(30 * Kbps, VideoSizeLadder.LeastBitrate(160 * 90, 30));
        Assert.Equal(400 * Kbps, VideoSizeLadder.LeastBitrate(1280 * 720, 20));
        Assert.Equal(300 * Kbps, VideoSizeLadder.LeastBitrate(1280 * 720, 10));
        Assert.Equal(600 * Kbps, VideoSizeLadder.LeastBitrate(1280 * 720, 60));
    }

    private sealed class Ladder
    {
        private readonly ManualTimeProvider time = new(DateTimeOffset.UnixEpoch);
        private readonly VideoSizeLadder ladder;

        public Ladder(int width = 1280, int height = 720)
        {
            ladder = new VideoSizeLadder(time);
            ladder.SetBase(new VideoSize(width, height));
        }

        public int At(double seconds, long kilobits)
        {
            time.Advance(TimeSpan.FromSeconds(seconds) - TimeSpan.FromTicks(time.GetTimestamp()));
            return ladder.Select(kilobits * Kbps, 30, time.GetTimestamp()).Width;
        }
    }

    [Fact]
    public void TheSizeIsChosenAtOnceAtTheStart_InStepsOfTheSource()
    {
        Assert.Equal(1280, new Ladder().At(0, 600));
        Assert.Equal(960, new Ladder().At(0, 599));
        Assert.Equal(640, new Ladder().At(0, 300));
        Assert.Equal(480, new Ladder().At(0, 149));
        Assert.Equal(320, new Ladder().At(0, 10));
    }

    [Fact]
    public void NoStepGoesBelow320x180_UnlessTheSourceIsSmaller()
    {
        Assert.Equal(320, new Ladder(640, 360).At(0, 10));
        Assert.Equal(240, new Ladder(240, 136).At(0, 10));
    }

    [Fact]
    public void ItStepsDownWhenTheRateHasBeenBelowTheRowForOneSecond()
    {
        var ladder = new Ladder();
        Assert.Equal(1280, ladder.At(0, 1000));
        Assert.Equal(1280, ladder.At(1, 400));
        Assert.Equal(1280, ladder.At(1.999, 400));
        Assert.Equal(960, ladder.At(2, 400));

        // A rate that comes back meanwhile starts the second again.
        Assert.Equal(960, ladder.At(3, 100));
        Assert.Equal(960, ladder.At(3.5, 400));
        Assert.Equal(960, ladder.At(4, 100));
        Assert.Equal(960, ladder.At(4.9, 100));
        Assert.Equal(480, ladder.At(5, 100));
    }

    [Fact]
    public void ItStepsUpAfterThreeSecondsAt1Point3TimesTheNextRow_AndFiveSecondsAfterAnyChange()
    {
        var ladder = new Ladder();
        Assert.Equal(640, ladder.At(0, 200));

        // 960x540 needs 350; 1.3 times that is 455.
        Assert.Equal(640, ladder.At(10, 454));
        Assert.Equal(640, ladder.At(20, 454));
        Assert.Equal(640, ladder.At(30, 455));
        Assert.Equal(640, ladder.At(32.999, 455));
        Assert.Equal(960, ladder.At(33, 455));

        // Three seconds of 1.3 x 600 are up at 36.1, the five seconds since the last change at 38.
        Assert.Equal(960, ladder.At(33.1, 780));
        Assert.Equal(960, ladder.At(37.999, 780));
        Assert.Equal(1280, ladder.At(38, 780));

        // A downward change does not wait for the five seconds.
        Assert.Equal(1280, ladder.At(38.1, 100));
        Assert.Equal(480, ladder.At(39.1, 100));
    }

    [Fact]
    public async Task TheEncodedSizeFollowsTheBitrate_AndEveryChangeStartsWithAKeyFrame()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        rig.MaxBitrate(2_000_000);
        await rig.SourceAsync(1, 1280, 720);
        Assert.Equal(1280, rig.Codecs.Inputs[^1].Width);

        rig.MaxBitrate(200_000);
        await rig.SourceAsync(0.8, 1280, 720);
        Assert.Equal(1280, rig.Codecs.Inputs[^1].Width);
        await rig.SourceAsync(0.5, 1280, 720);
        Assert.Equal((640, 360), (rig.Codecs.Inputs[^1].Width, rig.Codecs.Inputs[^1].Height));
        Assert.Equal(VideoQualityLimitationReason.Bandwidth, rig.Half.Statistics.QualityLimitationReason);
        EncodedInput changed = rig.Codecs.Inputs.First(input => input.Width == 640);
        Assert.True(changed.KeyFrame);
        Assert.Equal(200_000, rig.Codecs.Rates[^1].Bitrate);

        rig.MaxBitrate(2_000_000);
        await rig.SourceAsync(2.5, 1280, 720);
        Assert.Equal(640, rig.Codecs.Inputs[^1].Width);
        // Five seconds after the step down, then five more after the first step up.
        await rig.SourceAsync(5, 1280, 720);
        Assert.Equal(960, rig.Codecs.Inputs[^1].Width);
        await rig.SourceAsync(5, 1280, 720);
        Assert.Equal(1280, rig.Codecs.Inputs[^1].Width);
        Assert.Equal(VideoQualityLimitationReason.None, rig.Half.Statistics.QualityLimitationReason);
        Assert.True(rig.Half.Statistics.QualityLimitationBandwidthDuration > TimeSpan.FromSeconds(3));
    }

    [Theory]
    [InlineData(VideoContentHint.Detail, null)]
    [InlineData(VideoContentHint.Text, null)]
    [InlineData(VideoContentHint.Motion, VideoDegradationPreference.MaintainResolution)]
    public async Task MaintainResolution_KeepsTheSize_AndLowersTheFrameRate_ToNoLessThanFive(VideoContentHint hint, VideoDegradationPreference? preference)
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { Send = new VideoSendOptions { ContentHint = hint, Degradation = preference } });
        rig.MaxBitrate(200_000);                                     // a third of what 1280x720 needs at 30
        await rig.SourceAsync(3, 1280, 720);
        int before = rig.Codecs.Inputs.Count;
        await rig.SourceAsync(2, 1280, 720);

        Assert.Equal(1280, rig.Codecs.Inputs[^1].Width);
        Assert.InRange(rig.Codecs.Inputs.Count - before, 18, 22);
        Assert.Equal(VideoQualityLimitationReason.Bandwidth, rig.Half.Statistics.QualityLimitationReason);
        Assert.InRange(rig.Codecs.Rates[^1].FrameRate, 9, 11);

        rig.MaxBitrate(30_000);
        await rig.SourceAsync(1, 1280, 720);
        before = rig.Codecs.Inputs.Count;
        await rig.SourceAsync(2, 1280, 720);
        Assert.InRange(rig.Codecs.Inputs.Count - before, 9, 11);
    }

    [Fact]
    public async Task MaintainBoth_ChangesNeither()
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { Send = new VideoSendOptions { Degradation = VideoDegradationPreference.MaintainBoth } });
        rig.MaxBitrate(50_000);
        await rig.SourceAsync(3, 1280, 720);

        Assert.All(rig.Codecs.Inputs, input => Assert.Equal(1280, input.Width));
        Assert.InRange(rig.Codecs.Inputs.Count, 88, 90);
    }

    [Fact]
    public async Task ScaleResolutionDownBy_IsAppliedFirst()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        rig.Encoding(e => e with { ScaleResolutionDownBy = 2 });
        await rig.WriteAsync(1280, 720);

        Assert.Equal((640, 360), (rig.Codecs.Inputs[0].Width, rig.Codecs.Inputs[0].Height));
    }

    [Fact]
    public async Task ThePeersScaleAndFrameRate_ApplyOnTopOfTheEncodings_WhichStayAsTheyAre()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        rig.Encoding(e => e with { ScaleResolutionDownBy = 2 });
        rig.Sender.PeerRequest = new RtpPeerVideoRequest(2, 10);

        await rig.SourceAsync(2, 1280, 720);

        Assert.Equal((320, 180), (rig.Codecs.Inputs[0].Width, rig.Codecs.Inputs[0].Height));
        Assert.InRange(rig.Codecs.Inputs.Count, 19, 21);
        Assert.Equal(2, rig.Sender.CurrentEncoding(0).ScaleResolutionDownBy);
    }

    [Fact]
    public async Task TheLimitOnTheSendersTotal_HoldsTheEncoder()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        await rig.SourceAsync(1, 1280, 720);
        int free = rig.Codecs.Inputs[^1].Width;

        rig.Sender.MaxTotalBitrate = 100_000;
        await rig.SourceAsync(3, 1280, 720);

        Assert.True(rig.Codecs.Inputs[^1].Width < free, $"{rig.Codecs.Inputs[^1].Width} is not below {free}");
        Assert.True(rig.Half.Statistics.TargetBitrate <= 100_000, $"{rig.Half.Statistics.TargetBitrate}");
    }

    [Fact]
    public async Task ASenderWithSeveralEncodings_IsRefused()
    {
        NotSupportedException refused = await Assert.ThrowsAsync<NotSupportedException>(() => SendRig.CreateAsync(new RigOptions { Encodings = 2 }));
        Assert.Contains("one encoding", refused.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(VideoEncoding.Vp8, "max-fs=920", 640, 360)]         // 920 macroblocks of 256 pixels
    [InlineData(VideoEncoding.H264, "max-fs=920", 640, 360)]
    public async Task ThePeersFrameSizeReducesTheSize_AndSaysSo(VideoEncoding encoding, string fmtp, int width, int height)
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { Encoding = encoding, PeerFmtp = fmtp });
        await rig.WriteAsync(1280, 720);

        EncodedInput input = rig.Codecs.Inputs[0];
        VideoEncoderConfiguration configuration = rig.Codecs.Configurations[0];
        Assert.True(configuration.PeerLimits.Validate(configuration, out string? reason), reason);
        Assert.InRange(input.Width, width - 10, width + 60);
        Assert.InRange(input.Height, height - 10, height + 40);
        Assert.Equal(VideoQualityLimitationReason.Other, rig.Half.Statistics.QualityLimitationReason);
    }

    [Fact]
    public async Task ThePeersFrameRate_AndTheEncodingsFrameRate_HoldTheSource()
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { PeerFmtp = "max-fr=15" });
        await rig.SourceAsync(2);
        Assert.InRange(rig.Codecs.Inputs.Count, 29, 31);
        Assert.Equal(15, rig.Codecs.Configurations[0].MaxFrameRate);

        rig.Encoding(e => e with { MaxFramerate = 5 });
        int before = rig.Codecs.Inputs.Count;
        await rig.SourceAsync(2);
        Assert.InRange(rig.Codecs.Inputs.Count - before, 9, 11);
    }

    [Fact]
    public async Task AnEncoderSlowerThanTheSource_IsReportedAsCpu()
    {
        SendRig? built = null;
        await using SendRig rig = built = await SendRig.CreateAsync();
        // The source writes three frames while the encoder is busy with one.
        rig.Codecs.BeforeEncode = () =>
        {
            for (int i = 0; i < 3; i++)
            {
                built!.Time.Advance(TimeSpan.FromMilliseconds(20));
                built.Write();
            }
        };
        rig.Write();
        for (int i = 0; i < 20; i++)
        {
            await rig.RunAsync(5);
        }

        Assert.Equal(VideoQualityLimitationReason.Cpu, rig.Half.Statistics.QualityLimitationReason);
        Assert.Equal(TimeSpan.FromMilliseconds(60 * rig.Codecs.Inputs.Count), rig.Half.Statistics.TotalEncodeTime);
        Assert.True(rig.Half.Statistics.FramesSkippedReplaced > 0);
        rig.Codecs.BeforeEncode = null;
    }

    [Theory]
    [InlineData(320, 180, 600_000)]
    [InlineData(640, 480, 1_700_000)]
    [InlineData(960, 540, 2_000_000)]
    [InlineData(1280, 720, 2_500_000)]
    [InlineData(1920, 1080, 4_000_000)]
    public async Task TheDefaultMaximumAskedOfTheAllocator_FollowsTheSize(int width, int height, long maximum)
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { FixedRate = 100_000_000 });
        await rig.WriteAsync(width, height);
        await rig.RunAsync(100);

        // An elastic sender takes up to twice its maximum of a surplus.
        Assert.Equal(2 * maximum, rig.Sender.Allocation!.Value.Bitrate);
    }

    [Fact]
    public async Task TheMinimumAskedIs30Kilobits_AndIsNotEnforced()
    {
        await using SendRig below = await SendRig.CreateAsync(new RigOptions { FixedRate = 29_000 });
        await below.SourceAsync(0.5);
        Assert.True(below.Half.IsSendPaused);
        Assert.Empty(below.Codecs.Inputs);

        await using SendRig above = await SendRig.CreateAsync(new RigOptions { FixedRate = 31_000 });
        await above.WriteAsync();
        Assert.False(above.Half.IsSendPaused);
        Assert.Single(above.Codecs.Inputs);
    }

    [Theory]
    [InlineData(1_000_000, 24, 1176, 30, 0, 1_000_000 - (4 * 30 * 24 * 8))]   // four packets a frame
    [InlineData(100_000, 24, 1176, 30, 0, 100_000 - (30 * 24 * 8))]           // at least one a frame
    [InlineData(1_000_000, 24, 1176, 30, 200_000, 800_000 - (4 * 30 * 24 * 8))]
    [InlineData(1_000_000, 24, 1176, 30, 900_000, 500_000)]                   // at least half the allocation
    public void TheEncoderRate_IsTheAllocationLessOverheadAndResends(long allocation, int overhead, int payload, double frameRate, long resent, long expected) =>
        Assert.Equal(expected, VideoSendRate.Encoder(allocation, overhead, payload, frameRate, resent, 0, long.MaxValue, null, null));

    [Theory]
    [InlineData(30_000, 5_000_000, null, null, 1_000_000)]
    [InlineData(30_000, 400_000, null, null, 400_000)]
    [InlineData(30_000, 5_000_000, 300_000L, null, 300_000)]
    [InlineData(30_000, 5_000_000, null, 200_000L, 200_000)]
    [InlineData(2_000_000, 5_000_000, null, null, 2_000_000)]
    [InlineData(2_000_000, 5_000_000, 300_000L, null, 300_000)]              // a maximum wins over the encoder's minimum
    public void TheEncoderRate_IsClamped(long minimum, long maximum, long? encoding, long? peer, long expected) =>
        Assert.Equal(expected, VideoSendRate.Encoder(1_000_000 + (4 * 30 * 24 * 8), 24, 1176, 30, 0, minimum, maximum, encoding, peer));

    [Fact]
    public async Task ResendsComeOutOfTheEncodersRate()
    {
        await using SendRig rig = await SendRig.CreateAsync(new RigOptions { FixedRate = 500_000 });
        await rig.SourceAsync(1);
        long before = rig.Codecs.Rates[^1].Bitrate;
        int overhead = rig.Sender.PacketOverheadBytes;
        Assert.Equal(500_000 - (2 * 30 * overhead * 8), before, 2000.0);

        foreach (WirePacket packet in rig.Packets.TakeLast(12).ToList())
        {
            await rig.NackAsync(packet.Sequence);
        }

        long resent = rig.Sender.RetransmittedBitrate(0);
        Assert.True(resent > 5_000, $"resent {resent}");
        await rig.SourceAsync(0.1);

        // The overhead share moves by a little with the measured frame rate.
        Assert.InRange(before - rig.Codecs.Rates[^1].Bitrate, resent - 2_000, resent + 2_000);
    }

    [Fact]
    public async Task HugeFrames_AreThoseOf2Point5TimesTheAverage()
    {
        await using SendRig rig = await SendRig.CreateAsync();
        rig.MaxBitrate(960_000);                                     // 4,000 bytes a frame at 30
        rig.Codecs.Size = _ => 9_000;
        await rig.SourceAsync(0.2);
        Assert.Equal(0, rig.Half.Statistics.HugeFramesSent);

        rig.Codecs.Size = _ => 10_000;
        await rig.SourceAsync(0.2);
        Assert.Equal(6, rig.Half.Statistics.HugeFramesSent);
        Assert.Equal(960_000, rig.Half.Statistics.TargetBitrate);
        Assert.Equal((640, 360), (rig.Half.Statistics.FrameWidth, rig.Half.Statistics.FrameHeight));
    }
}
