#nullable enable

using HPD.Media.Sdp;

namespace HPD.Media.Sdp.Tests.Vectors;

public sealed class SdpStaticPayloadTypeTests
{
    [Theory]
    [InlineData(0, "PCMU", 8000, null)]
    [InlineData(8, "PCMA", 8000, null)]
    [InlineData(9, "G722", 8000, null)]
    [InlineData(10, "L16", 44100, 2)]
    [InlineData(11, "L16", 44100, null)]
    [InlineData(13, "CN", 8000, null)]
    [InlineData(18, "G729", 8000, null)]
    public void TryResolveRtpMap_ResolvesRfc3551StaticPayloadTypes(int payloadType, string name, int clockRate, int? channels)
    {
        Assert.True(SdpAudioNegotiation.TryResolveRtpMap(ReadOnlySpan<SdpRtpMap>.Empty, (byte)payloadType, out SdpRtpMap map));
        Assert.Equal((byte)payloadType, map.PayloadType);
        Assert.Equal(name, map.EncodingName);
        Assert.Equal(clockRate, map.ClockRate);
        Assert.Equal(channels, map.ChannelCount);
    }

    [Fact]
    public void TryResolveRtpMap_PrefersAnExplicitRtpMapAndRejectsUnknownPayloadTypes()
    {
        SdpRtpMap[] maps = [new() { PayloadType = 11, EncodingName = "L16", ClockRate = 16000 }];

        Assert.True(SdpAudioNegotiation.TryResolveRtpMap(maps, 11, out SdpRtpMap map));
        Assert.Equal(16000, map.ClockRate);
        Assert.False(SdpAudioNegotiation.TryResolveRtpMap(ReadOnlySpan<SdpRtpMap>.Empty, 96, out _));
        Assert.False(SdpAudioNegotiation.TryResolveRtpMap(ReadOnlySpan<SdpRtpMap>.Empty, 12, out _));
    }

    [Fact]
    public void TryAnswer_AcceptsAStaticL16OfferWithoutAnRtpMap()
    {
        var offer = new SdpMediaSection
        {
            Kind = SdpMediaKind.Audio,
            Protocol = "RTP/AVP",
            Direction = SdpMediaDirection.SendRecv,
            PayloadTypes = new byte[] { 10 },
            Formats = new[] { "10" }
        };
        var local = new SdpAudioOfferOptions
        {
            PayloadTypes = new byte[] { 10 },
            RtpMaps = new[] { new SdpRtpMap { PayloadType = 10, EncodingName = "L16", ClockRate = 44100, ChannelCount = 2 } }
        };

        Assert.True(SdpAudioNegotiation.TryAnswer(offer, local, "RTP/AVP", out SdpMediaSection answer));
        Assert.Equal(new byte[] { 10 }, answer.PayloadTypes.ToArray());
        SdpRtpMap answered = Assert.Single(answer.RtpMaps.ToArray());
        Assert.Equal(2, answered.ChannelCount);
    }
}
