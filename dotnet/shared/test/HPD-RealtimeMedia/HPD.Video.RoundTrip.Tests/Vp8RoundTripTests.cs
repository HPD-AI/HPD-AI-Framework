#nullable enable

using HPD.Media.Rtp.Video.Sdp;
using HPD.Video.Codecs;
using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

public sealed class Vp8RoundTripTests(ITestOutputHelper output)
{
    [LibVpxFact]
    public Task ThePatternArrivesAtQualityAndAtTheTargetRate() =>
        RoundTripScenarios.Quality(Wire.Vp8, output);

    [LibVpxFact]
    public Task APeersPictureLossIndication_IsAnsweredByTheNextFrame() =>
        RoundTripScenarios.PeersPictureLossIndication(Wire.Vp8);

    [LibVpxFact]
    public Task ARateChangeTakesEffectWithinOneFrame() =>
        RoundTripScenarios.RateChange(Wire.Vp8, output);

    [LibVpxFact]
    public Task ASourceSizeChange_GivesAKeyFrameAtTheNewSize() =>
        RoundTripScenarios.SourceSizeChange(Wire.Vp8);

    [LibVpxFact]
    public Task ScaleResolutionDownBy_SendsTheSmallerPicture() =>
        RoundTripScenarios.ScaleResolutionDownBy(Wire.Vp8);

    [LibVpxFact]
    public Task ALostPacket_IsRepairedByNackAndRtx() =>
        RoundTripScenarios.LossRepaired(Wire.Vp8, output);

    [LibVpxFact]
    public Task RandomLoss_IsRepaired_AndNeverShowsAWrongPicture() =>
        RoundTripScenarios.RandomLoss(Wire.Vp8, output);

    [LibVpxFact]
    public Task ALostFirstKeyFrame_HoldsEveryDeltaUntilAKeyFrameArrives() =>
        RoundTripScenarios.FirstKeyFrameLost(Wire.Vp8);

    [LibVpxFact]
    public Task ThePeersLimits_AreKept() =>
        RoundTripScenarios.PeersLimits(Wire.Vp8, output);

    [LibVpxFact]
    public Task ARotation_TravelsBesideThePixels_WithTheExtension() => RoundTripScenarios.Rotation(Wire.Vp8, extension: true);

    [LibVpxFact]
    public Task ARotation_TurnsThePixels_WithoutTheExtension() => RoundTripScenarios.Rotation(Wire.Vp8, extension: false);

    [LibVpxFact]
    public Task ALossWithoutNack_IsRecoveredByAKeyFrame() => RoundTripScenarios.LossUnrepaired(Wire.Vp8, nack: false, output);

    [LibVpxFact]
    public Task ALossWhoseRepairsAreLost_IsRecoveredByAKeyFrame() => RoundTripScenarios.LossUnrepaired(Wire.Vp8, nack: true, output);

    [LibVpxFact]
    public Task ACodecRefusesAConfigurationBeyondThePeersMaxFs() => RoundTripScenarios.CodecRefusesBeyondPeerLimits(
        new EncodedVideoFormat { Encoding = VideoEncoding.Vp8 },
        VideoSdpParameters.ReadVp8EncoderLimits("max-fs=300;max-fr=30"),
        VideoSdpParameters.ReadVp8EncoderLimits("max-fs=920;max-fr=30"));
}
