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
    public Task H264_ThePatternArrivesAtQualityAndAtTheTargetRate(H264PacketizationMode mode) =>
        RoundTripScenarios.Quality(Of(mode), output);

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_APeersPictureLossIndication_IsAnsweredByTheNextFrame(H264PacketizationMode mode) =>
        RoundTripScenarios.PeersPictureLossIndication(Of(mode));

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_ARateChangeTakesEffectWithinOneFrame(H264PacketizationMode mode) =>
        RoundTripScenarios.RateChange(Of(mode), output);

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_ASourceSizeChange_GivesAKeyFrameAtTheNewSize(H264PacketizationMode mode) =>
        RoundTripScenarios.SourceSizeChange(Of(mode));

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_ScaleResolutionDownBy_SendsTheSmallerPicture(H264PacketizationMode mode) =>
        RoundTripScenarios.ScaleResolutionDownBy(Of(mode));

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_ALostPacket_IsRepairedByNackAndRtx(H264PacketizationMode mode) =>
        RoundTripScenarios.LossRepaired(Of(mode), output);

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_RandomLoss_IsRepaired_AndNeverShowsAWrongPicture(H264PacketizationMode mode) =>
        RoundTripScenarios.RandomLoss(Of(mode), output);

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_ALostFirstKeyFrame_HoldsEveryDeltaUntilAKeyFrameArrives(H264PacketizationMode mode) =>
        RoundTripScenarios.FirstKeyFrameLost(Of(mode));

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_ThePeersLimits_AreKept(H264PacketizationMode mode) =>
        RoundTripScenarios.PeersLimits(Of(mode), output);

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_ARotation_TravelsBesideThePixels_WithTheExtension(H264PacketizationMode mode) =>
        RoundTripScenarios.Rotation(Of(mode), extension: true);

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_ARotation_TurnsThePixels_WithoutTheExtension(H264PacketizationMode mode) =>
        RoundTripScenarios.Rotation(Of(mode), extension: false);

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_ALossWithoutNack_IsRecoveredByAKeyFrame(H264PacketizationMode mode) =>
        RoundTripScenarios.LossUnrepaired(Of(mode), nack: false, output);

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_ALossWhoseRepairsAreLost_IsRecoveredByAKeyFrame(H264PacketizationMode mode) =>
        RoundTripScenarios.LossUnrepaired(Of(mode), nack: true, output);

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_ACodecRefusesAConfigurationBeyondThePeersLimits(H264PacketizationMode mode)
    {
        string fmtp = $"profile-level-id=42e01f;packetization-mode={(int)mode};level-asymmetry-allowed=1";
        Assert.True(VideoSdpParameters.TryReadH264EncoderLimits(fmtp + ";max-fs=1200", fmtp, out VideoEncoderLimits enough));
        const string Small = "profile-level-id=42e00a;level-asymmetry-allowed=1"; // Level 1: 99 macroblocks.
        Assert.True(VideoSdpParameters.TryReadH264EncoderLimits(Small, fmtp, out VideoEncoderLimits tooSmall));
        var format = new EncodedVideoFormat
        {
            Encoding = VideoEncoding.H264,
            H264 = new H264Parameters
            {
                Profile = H264Profile.ConstrainedBaseline,
                Level = H264Level.Level3_1,
                Mode = mode,
                LevelAsymmetryAllowed = true,
            },
        };
        return RoundTripScenarios.CodecRefusesBeyondPeerLimits(format, tooSmall, enough);
    }

    [LibVpxAndOpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_ARenegotiationFromVp8_GoesOnWithAKeyFrame(H264PacketizationMode mode) =>
        RoundTripScenarios.Vp8ToH264(Of(mode));

    private static Wire Of(H264PacketizationMode mode) => mode == H264PacketizationMode.SingleNal ? Wire.H264Mode0 : Wire.H264Mode1;
}
