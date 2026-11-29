#nullable enable

using HPD.Audio.Codecs;
using HPD.Media.Rtp.Audio;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;

namespace HPD.Media.Rtp.Audio.Sdp.Tests.Vectors;

/// <summary>Session-level <c>a=ptime</c> / <c>a=maxptime</c> fallback when building a map from a SIP description.</summary>
public sealed class SdpRtpAudioFormatMapBuilderPacketTimeTests
{
    private static readonly SdpParser Tolerant = new(new SdpParserOptions { Tolerant = true });

    [Fact]
    public void SessionLevelPtime_AppliesWhenTheSectionHasNone()
    {
        const string Sdp = """
v=0
o=- 1 1 IN IP4 192.0.2.1
s=-
c=IN IP4 192.0.2.1
t=0 0
a=ptime:30
a=maxptime:60
m=audio 4000 RTP/AVP 0 8 101
a=rtpmap:101 telephone-event/8000
""";
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Sdp, out SdpSessionDescription description));

        Assert.True(SdpRtpAudioFormatMapBuilder.TryBuild(description.MediaSections.Span[0], description.Attributes.Span, version: 1, out RtpAudioFormatMap map));

        foreach (byte payloadType in new byte[] { 0, 8 })
        {
            Assert.True(map.TryGetFormat(payloadType, out RtpAudioFormatBinding binding));
            Assert.Equal(TimeSpan.FromMilliseconds(30), binding.DefaultPacketTime);
            Assert.NotNull(binding.EncodedFormat.Parameters);
            Assert.True(binding.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.PacketTimeMilliseconds, out EncodedAudioFormatParameter packetTime));
            Assert.Equal(30, packetTime.Int32Value);
            Assert.True(binding.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.MaxPacketTimeMilliseconds, out EncodedAudioFormatParameter maxPacketTime));
            Assert.Equal(60, maxPacketTime.Int32Value);
        }
    }

    [Fact]
    public void MediaLevelPtime_WinsOverTheSessionLevel()
    {
        const string Sdp = """
v=0
o=- 1 1 IN IP4 192.0.2.1
s=-
c=IN IP4 192.0.2.1
t=0 0
a=ptime:30
a=maxptime:60
m=audio 4000 RTP/AVP 0
a=ptime:20
""";
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Sdp, out SdpSessionDescription description));

        Assert.True(SdpRtpAudioFormatMapBuilder.TryBuild(description.MediaSections.Span[0], description.Attributes.Span, version: 2, out RtpAudioFormatMap map));

        Assert.True(map.TryGetFormat(0, out RtpAudioFormatBinding binding));
        Assert.Equal(TimeSpan.FromMilliseconds(20), binding.DefaultPacketTime);
        Assert.True(binding.EncodedFormat.Parameters!.TryGet(EncodedAudioParameter.PacketTimeMilliseconds, out EncodedAudioFormatParameter packetTime));
        Assert.Equal(20, packetTime.Int32Value);
        // maxptime is not stated on the section, so the session's value still applies.
        Assert.True(binding.EncodedFormat.Parameters.TryGet(EncodedAudioParameter.MaxPacketTimeMilliseconds, out EncodedAudioFormatParameter maxPacketTime));
        Assert.Equal(60, maxPacketTime.Int32Value);
    }

    [Fact]
    public void SessionLevelPtime_WinsOverAnOpusMinptimeFmtp()
    {
        const string Sdp = """
v=0
o=- 1 1 IN IP4 192.0.2.1
s=-
c=IN IP4 192.0.2.1
t=0 0
a=ptime:20
m=audio 4000 RTP/AVP 107
a=rtpmap:107 opus/48000/2
a=fmtp:107 minptime=10;useinbandfec=1
""";
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Sdp, out SdpSessionDescription description));

        Assert.True(SdpRtpAudioFormatMapBuilder.TryBuild(description.MediaSections.Span[0], description.Attributes.Span, version: 3, out RtpAudioFormatMap map));
        Assert.True(map.TryGetFormat(107, out RtpAudioFormatBinding opus));
        Assert.Equal(TimeSpan.FromMilliseconds(20), opus.DefaultPacketTime);

        Assert.True(SdpRtpAudioFormatMapBuilder.TryBuild(description.MediaSections.Span[0], version: 3, out RtpAudioFormatMap withoutSession));
        Assert.True(withoutSession.TryGetFormat(107, out RtpAudioFormatBinding fmtpOnly));
        Assert.Equal(TimeSpan.FromMilliseconds(10), fmtpOnly.DefaultPacketTime);
    }

    [Fact]
    public void MediaOnlyOverload_IgnoresSessionAttributes()
    {
        const string Sdp = """
v=0
o=- 1 1 IN IP4 192.0.2.1
s=-
c=IN IP4 192.0.2.1
t=0 0
a=ptime:30
m=audio 4000 RTP/AVP 0
""";
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Sdp, out SdpSessionDescription description));

        Assert.True(SdpRtpAudioFormatMapBuilder.TryBuild(description.MediaSections.Span[0], version: 4, out RtpAudioFormatMap map));

        Assert.True(map.TryGetFormat(0, out RtpAudioFormatBinding binding));
        Assert.Null(binding.DefaultPacketTime);
        Assert.Null(binding.EncodedFormat.Parameters);
    }

    [Fact]
    public void NoPtimeAnywhere_LeavesThePacketTimeUnset()
    {
        // SIPSorcery SDPUnitTests.cs:66 (Bria): static payload types without rtpmap or ptime.
        const string Bria = "v=0\r\no=- 5 2 IN IP4 10.1.1.2\r\ns=CounterPath Bria\r\nc=IN IP4 144.137.16.240\r\nt=0 0\r\nm=audio 34640 RTP/AVP 0 8 101\r\na=sendrecv\r\na=rtpmap:101 telephone-event/8000\r\na=fmtp:101 0-15\r\na=alt:1 1 : STu/ZtOu 7hiLQmUp 10.1.1.2 34640\r\n";
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Bria, out SdpSessionDescription description));

        Assert.True(SdpRtpAudioFormatMapBuilder.TryBuild(description.MediaSections.Span[0], description.Attributes.Span, version: 5, out RtpAudioFormatMap map));

        Assert.True(map.TryGetFormat(0, out RtpAudioFormatBinding pcmu));
        Assert.Equal(AudioEncoding.Pcmu, pcmu.EncodedFormat.Encoding);
        Assert.Null(pcmu.DefaultPacketTime);
        Assert.True(map.TryGetFormat(8, out RtpAudioFormatBinding pcma));
        Assert.Equal(AudioEncoding.Pcma, pcma.EncodedFormat.Encoding);
        Assert.False(map.TryGetFormat(101, out _));
    }

    [Fact]
    public void AsteriskOffer_UsesItsMediaLevelPtime()
    {
        // SIPSorcery SDPUnitTests.cs:44.
        const string Asterisk =
            "v=0\r\no=root 3285 3285 IN IP4 10.0.0.4\r\ns=session\r\nc=IN IP4 10.0.0.4\r\nt=0 0\r\n" +
            "m=audio 12228 RTP/AVP 0 101\r\na=rtpmap:0 PCMU/8000\r\na=rtpmap:101 telephone-event/8000\r\n" +
            "a=fmtp:101 0-16\r\na=silenceSupp:off - - - -\r\na=ptime:20\r\na=sendrecv";
        Assert.Equal(SdpStatus.Success, Tolerant.TryParse(Asterisk, out SdpSessionDescription description));

        Assert.True(SdpRtpAudioFormatMapBuilder.TryBuild(description.MediaSections.Span[0], description.Attributes.Span, version: 6, out RtpAudioFormatMap map));

        Assert.True(map.TryGetFormat(0, out RtpAudioFormatBinding pcmu));
        Assert.Equal(TimeSpan.FromMilliseconds(20), pcmu.DefaultPacketTime);
    }
}
