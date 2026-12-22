#nullable enable

using HPD.Media.Rtp.Video.Sdp;
using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

public sealed class Vp8RoundTripTests(ITestOutputHelper output)
{
    [LibVpxFact]
    public Task ThePatternArrivesAtQualityAndAtTheTargetRate() => RoundTripScenarios.Quality(VideoPipeline.Vp8Format, output);

    [LibVpxFact]
    public Task ARequestedKeyFrameIsTheNextEmittedFrame() => RoundTripScenarios.RequestedKeyFrame(VideoPipeline.Vp8Format);

    [LibVpxFact]
    public Task ARateChangeTakesEffectWithinOneFrame() => RoundTripScenarios.RateChange(VideoPipeline.Vp8Format, output);

    [LibVpxFact]
    public Task AResolutionChangeGivesAKeyFrameAtTheNewSize() => RoundTripScenarios.ResolutionChange(VideoPipeline.Vp8Format);

    [LibVpxFact]
    public void AConfigurationBeyondThePeersMaxFsIsRefused() => RoundTripScenarios.BeyondPeerLimits(
        VideoPipeline.Vp8Format,
        VideoSdpParameters.ReadVp8EncoderLimits("max-fs=300;max-fr=30"),
        VideoSdpParameters.ReadVp8EncoderLimits("max-fs=920;max-fr=30"));
}
