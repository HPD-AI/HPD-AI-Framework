#nullable enable

using HPD.Media.Rtp.Audio.Sdp;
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
        Assert.True(SdpMediaNegotiator.TryResolveRtpMap(ReadOnlySpan<SdpRtpMap>.Empty, (byte)payloadType, AudioSdpFormatRules.Default, out SdpRtpMap map));
        Assert.Equal((byte)payloadType, map.PayloadType);
        Assert.Equal(name, map.EncodingName);
        Assert.Equal(clockRate, map.ClockRate);
        Assert.Equal(channels, map.ChannelCount);
    }

    [Fact]
    public void TryResolveRtpMap_PrefersAnExplicitRtpMapAndRejectsUnknownPayloadTypes()
    {
        SdpRtpMap[] maps = [new() { PayloadType = 11, EncodingName = "L16", ClockRate = 16000 }];

        Assert.True(SdpMediaNegotiator.TryResolveRtpMap(maps, 11, AudioSdpFormatRules.Default, out SdpRtpMap map));
        Assert.Equal(16000, map.ClockRate);
        Assert.False(SdpMediaNegotiator.TryResolveRtpMap(ReadOnlySpan<SdpRtpMap>.Empty, 96, AudioSdpFormatRules.Default, out _));
        Assert.False(SdpMediaNegotiator.TryResolveRtpMap(ReadOnlySpan<SdpRtpMap>.Empty, 12, AudioSdpFormatRules.Default, out _));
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
        var local = new SdpMediaOfferOptions
        {
            Kind = SdpMediaKind.Audio,
            Formats = new[] { new SdpMediaFormat { RtpMap = new SdpRtpMap { PayloadType = 10, EncodingName = "L16", ClockRate = 44100, ChannelCount = 2 } } }
        };

        Assert.True(SdpMediaNegotiator.TryAnswer(offer, local, "RTP/AVP", SdpAnswerPolicy.Default, AudioSdpFormatRules.Default, out SdpMediaSection answer));
        Assert.Equal(new byte[] { 10 }, answer.PayloadTypes.ToArray());
        SdpRtpMap answered = Assert.Single(answer.RtpMaps.ToArray());
        Assert.Equal(2, answered.ChannelCount);
    }
}
