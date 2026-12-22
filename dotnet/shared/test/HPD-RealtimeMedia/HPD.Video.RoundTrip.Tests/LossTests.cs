#nullable enable

using HPD.Video.Codecs;
using Xunit.Abstractions;

namespace HPD.Video.RoundTrip.Tests;

public sealed class LossTests(ITestOutputHelper output)
{
    [LibVpxFact]
    public Task Vp8_APacketLostInsideAFrame_NeedsAKeyFrameUntilOneArrives() =>
        RoundTripScenarios.LossInsideAFrame(VideoPipeline.Vp8Format, losses: 20, output);

    [OpenH264Theory]
    [InlineData(H264PacketizationMode.SingleNal)]
    [InlineData(H264PacketizationMode.NonInterleaved)]
    public Task H264_APacketLostInsideAFrame_NeedsAKeyFrameUntilOneArrives(H264PacketizationMode mode) =>
        RoundTripScenarios.LossInsideAFrame(VideoPipeline.H264Format(mode), losses: 1, output);
}
