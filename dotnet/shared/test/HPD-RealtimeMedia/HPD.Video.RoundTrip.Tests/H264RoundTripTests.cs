#nullable enable

using HPD.Media.Rtp.Video.Sdp;
using HPD.Video.Codecs;
using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

public sealed class H264RoundTripTests(ITestOutputHelper output)
{
    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task ThePatternArrivesAtQualityAndAtTheTargetRate(H264PacketizationMode mode) =>
        RoundTripScenarios.Quality(VideoPipeline.H264Format(mode), output);

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task ARequestedKeyFrameIsTheNextEmittedFrame(H264PacketizationMode mode) =>
        RoundTripScenarios.RequestedKeyFrame(VideoPipeline.H264Format(mode));

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task ARateChangeTakesEffectWithinOneFrame(H264PacketizationMode mode) =>
        RoundTripScenarios.RateChange(VideoPipeline.H264Format(mode), output);

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task AResolutionChangeGivesAKeyFrameAtTheNewSize(H264PacketizationMode mode) =>
        RoundTripScenarios.ResolutionChange(VideoPipeline.H264Format(mode));

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public void AConfigurationBeyondThePeersLimitsIsRefused(H264PacketizationMode mode)
    {
        string fmtp = $"profile-level-id=42e01f;packetization-mode={(int)mode};level-asymmetry-allowed=1";
        Assert.True(VideoSdpParameters.TryReadH264EncoderLimits(fmtp + ";max-fs=1200", fmtp, out VideoEncoderLimits enough));
        const string Small = "profile-level-id=42e00a;level-asymmetry-allowed=1"; // Level 1: 99 macroblocks.
        Assert.True(VideoSdpParameters.TryReadH264EncoderLimits(Small, fmtp, out VideoEncoderLimits tooSmall));
        RoundTripScenarios.BeyondPeerLimits(VideoPipeline.H264Format(mode), tooSmall, enough);
    }

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public async Task DeltaFramesBeforeTheFirstIdrNeedAKeyFrame(H264PacketizationMode mode)
    {
        await using VideoPipeline pipeline = VideoPipeline.Create(VideoPipeline.H264Format(mode));
        int index = 0;

        // The IDR is lost, so the decoder's first frames are P frames. The assembler also gives up the frame after the gap, whose
        // first packet it cannot vouch for.
        Assert.True(pipeline.Send(index++, deliver: false).KeyFrame);
        Assert.False(RoundTripScenarios.NextEmitted(pipeline, ref index).Assembled);
        for (int i = 0; i < 10; i++)
        {
            Step step = RoundTripScenarios.NextEmitted(pipeline, ref index);
            Assert.False(step.KeyFrame);
            Assert.True(step.Assembled);
            Assert.Equal(VideoCodecStatus.NeedsKeyFrame, step.Decoded);
        }

        pipeline.Encoder.RequestKeyFrame();
        Step key = RoundTripScenarios.NextEmitted(pipeline, ref index);
        Assert.True(key.KeyFrame);
        Assert.Equal(VideoCodecStatus.Success, key.Decoded);
        Assert.Equal(VideoCodecStatus.Success, RoundTripScenarios.NextEmitted(pipeline, ref index).Decoded);
    }
}
