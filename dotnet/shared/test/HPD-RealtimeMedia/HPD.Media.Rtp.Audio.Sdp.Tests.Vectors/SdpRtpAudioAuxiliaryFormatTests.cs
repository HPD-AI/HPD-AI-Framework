#nullable enable

using HPD.Media.Rtp.Audio;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;

namespace HPD.Media.Rtp.Audio.Sdp.Tests.Vectors;

/// <summary>Telephone-event and comfort-noise payload types read from SIP audio sections (RFC 4733, RFC 3389).</summary>
public sealed class SdpRtpAudioAuxiliaryFormatTests
{
    private static readonly SdpParser Tolerant = new(new SdpParserOptions { Tolerant = true });

    [Fact]
    public void AsteriskStyleOffer_YieldsTelephoneEventAndStaticComfortNoise()
    {
        SdpMediaSection audio = Parse("""
m=audio 10000 RTP/AVP 0 8 101 13
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:101 telephone-event/8000
a=fmtp:101 0-16
""");

        IReadOnlyList<SdpRtpAudioAuxiliaryFormat> formats = SdpRtpAudioFormatMapBuilder.ReadAuxiliaryFormats(audio);

        Assert.Equal(2, formats.Count);
        Assert.Equal(new SdpRtpAudioAuxiliaryFormat(SdpRtpAudioAuxiliaryKind.TelephoneEvent, 101, 8000, RtpEventSet.Range(0, 16), false), formats[0]);
        Assert.Equal(new SdpRtpAudioAuxiliaryFormat(SdpRtpAudioAuxiliaryKind.ComfortNoise, 13, 8000, default, false), formats[1]);

        // The codec map still holds codecs only.
        Assert.True(SdpRtpAudioFormatMapBuilder.TryBuild(audio, 1, out RtpAudioFormatMap map));
        Assert.True(map.TryGetFormat(0, out _));
        Assert.False(map.TryGetFormat(101, out _));
        Assert.False(map.TryGetFormat(13, out _));
    }

    [Fact]
    public void ChromeOffer_YieldsEveryTelephoneEventClock()
    {
        SdpMediaSection audio = Parse("""
m=audio 9 RTP/AVP 111 63 9 0 8 13 110 126
a=rtpmap:111 opus/48000/2
a=rtpmap:63 red/48000/2
a=rtpmap:9 G722/8000
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:13 CN/8000
a=rtpmap:110 telephone-event/48000
a=rtpmap:126 telephone-event/8000
""");

        IReadOnlyList<SdpRtpAudioAuxiliaryFormat> formats = SdpRtpAudioFormatMapBuilder.ReadAuxiliaryFormats(audio);

        Assert.Equal([13, 110, 126], formats.Select(format => format.PayloadType));
        Assert.Equal(48000, formats[1].ClockRate);
        Assert.Equal(RtpEventSet.Dtmf, formats[1].Events);
        Assert.Equal(RtpEventSet.Dtmf, formats[2].Events);
    }

    [Fact]
    public void MalformedEventList_FallsBackToDtmf()
    {
        SdpMediaSection audio = Parse("""
m=audio 10000 RTP/AVP 0 101
a=rtpmap:101 telephone-event/8000
a=fmtp:101 16-0
""");

        SdpRtpAudioAuxiliaryFormat format = Assert.Single(SdpRtpAudioFormatMapBuilder.ReadAuxiliaryFormats(audio));
        Assert.Equal(RtpEventSet.Dtmf, format.Events);
        Assert.True(format.MalformedEvents);
    }

    [Fact]
    public void CodecsOnly_YieldsNothing()
    {
        SdpMediaSection audio = Parse("""
m=audio 10000 RTP/AVP 0 8
""");

        Assert.Empty(SdpRtpAudioFormatMapBuilder.ReadAuxiliaryFormats(audio));
    }

    private static SdpMediaSection Parse(string media)
    {
        string sdp = $"""
v=0
o=- 1 1 IN IP4 192.0.2.1
s=-
c=IN IP4 192.0.2.1
t=0 0
{media}
""".ReplaceLineEndings("\r\n");
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(sdp, out SdpSessionDescription description));
        return description.MediaSections.Span[0];
    }
}
