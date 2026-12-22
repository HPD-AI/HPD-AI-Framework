#nullable enable

using HPD.Video.Codecs;
using static HPD.Media.Rtp.Video.Tests.Vectors.VideoTestData;

namespace HPD.Media.Rtp.Video.Tests.Vectors;

public sealed class PayloadFormatTests
{
    [Fact]
    public void CreatesThePairOfAFormat()
    {
        RtpVideoPayloadFormat vp8 = RtpVideoPayloadFormats.Create(Vp8Format);
        RtpVideoPayloadFormat h264 = RtpVideoPayloadFormats.Create(H264Format(H264PacketizationMode.SingleNal));

        Assert.IsType<Vp8RtpPacketizer>(vp8.Packetizer);
        Assert.IsType<Vp8RtpDepacketizer>(vp8.Depacketizer);
        Assert.IsType<H264RtpPacketizer>(h264.Packetizer);
        Assert.IsType<H264RtpDepacketizer>(h264.Depacketizer);

        // The pair follows the negotiated mode.
        Assert.False(h264.Depacketizer.TryParse(StapA(0x78, Pps), marker: true, out _));
        Assert.NotSame(vp8.Packetizer, RtpVideoPayloadFormats.Create(Vp8Format).Packetizer);
    }

    [Fact]
    public void RefusesAFormatWithoutAPayloadFormat()
    {
        Assert.Throws<ArgumentException>(() => RtpVideoPayloadFormats.Create(default));
        Assert.Throws<ArgumentException>(
            () => RtpVideoPayloadFormats.Create(new EncodedVideoFormat { Encoding = VideoEncoding.H264 }));
    }
}
