#nullable enable

using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using HPD.Audio.Rtp;
using HPD.Calls.Sip;
using HPD.Media.Sdes;
using HPD.Media.Sdp;
using static HPD.Calls.Sip.Tests.SipTestKit;

namespace HPD.Calls.Sip.Tests;

/// <summary>
/// The SIP SDP the library writes today, as text. The expected text was captured from the code before the generic
/// negotiator replaced the audio-only one (V-S1 P1b) and must stay byte-identical. The origin line, which carries a random
/// session id, is left out.
/// </summary>
public sealed class SipSdpGoldenTests
{
    private static readonly SipMediaOptions Plain = new() { Sdes = SdesMode.Off };

    [Fact]
    public void Offer_IsByteIdenticalToTheBaseline()
    {
        GoldenAssert.Equal("SipOffer", Expected.SipOffer, Text(Negotiator(Plain).CreateOffer()));
    }

    [Fact]
    public void OfferWithEveryAuxiliaryFormat_IsByteIdenticalToTheBaseline()
    {
        SipSdpNegotiator negotiator = Negotiator(new SipMediaOptions
        {
            Sdes = SdesMode.Off,
            Codecs = [RtpAudioCodec.L16(16000), RtpAudioCodec.Pcmu(), RtpAudioCodec.Pcma()],
            ComfortNoise = true,
            MaxPacketTime = TimeSpan.FromMilliseconds(40),
            OfferRtcpMux = true
        });

        GoldenAssert.Equal("SipOfferAuxiliary", Expected.SipOfferAuxiliary, Text(negotiator.CreateOffer()));
    }

    [Fact]
    public void HoldOffer_IsByteIdenticalToTheBaseline()
    {
        SipSdpNegotiator negotiator = Negotiator(new SipMediaOptions { Sdes = SdesMode.Off, HoldStyle = SipHoldStyle.LegacyZeroAddress });

        GoldenAssert.Equal("SipHoldOffer", Expected.SipHoldOffer, Text(negotiator.CreateOffer(SdpMediaDirection.SendOnly)));
    }

    [Fact]
    public async Task Answer_IsByteIdenticalToTheBaseline()
    {
        (string answer, _) = await Negotiator(Plain).AnswerAsync(PbxOffer());

        GoldenAssert.Equal("SipAnswer", Expected.SipAnswer, Text(answer));
    }

    [Fact]
    public async Task AnswerWithSingleCodecInTheOffersOrder_IsByteIdenticalToTheBaseline()
    {
        string offer = Sdp(
            "v=0",
            "o=asterisk 1000 1000 IN IP4 203.0.113.5",
            "s=Asterisk",
            "c=IN IP4 203.0.113.5",
            "t=0 0",
            "m=audio 30000 RTP/AVP 8 0 13 101",
            "a=rtpmap:8 PCMA/8000",
            "a=rtpmap:0 PCMU/8000",
            "a=rtpmap:13 CN/8000",
            "a=rtpmap:101 telephone-event/8000",
            "a=fmtp:101 0-11",
            "a=sendonly");
        var options = new SipMediaOptions { Sdes = SdesMode.Off, AnswerWithSingleCodec = true, PreferRemoteCodecOrder = true, ComfortNoise = true };

        (string answer, _) = await Negotiator(options).AnswerAsync(offer);

        GoldenAssert.Equal("SipAnswerSingleCodec", Expected.SipAnswerSingleCodec, Text(answer));
    }

    [Fact]
    public async Task AnswerToAWidebandOfferWithVideo_IsByteIdenticalToTheBaseline()
    {
        string offer = Sdp(
            "v=0",
            "o=- 1 1 IN IP4 203.0.113.9",
            "s=-",
            "c=IN IP4 203.0.113.9",
            "t=0 0",
            "m=audio 30000 RTP/AVPF 96 0 97 101 13 98",
            "a=rtpmap:96 L16/16000",
            "a=rtpmap:0 PCMU/8000",
            "a=rtpmap:97 telephone-event/16000",
            "a=fmtp:97 0-15",
            "a=rtpmap:101 telephone-event/8000",
            "a=rtpmap:13 CN/8000",
            "a=rtpmap:98 red/8000",
            "a=rtcp-fb:96 nack",
            "a=extmap:1 urn:ietf:params:rtp-hdrext:ssrc-audio-level",
            "a=sendrecv",
            "m=video 0 RTP/AVP 31",
            "a=rtpmap:31 H261/90000");
        var options = new SipMediaOptions
        {
            Sdes = SdesMode.Off,
            Codecs = [RtpAudioCodec.L16(16000), RtpAudioCodec.Pcmu()],
            ComfortNoise = true
        };

        (string answer, _) = await Negotiator(options).AnswerAsync(offer);

        GoldenAssert.Equal("SipAnswerWideband", Expected.SipAnswerWideband, Text(answer));
    }

    private static string Text(string sdp) => string.Join("\n", BodyLines(sdp));
}

internal static class GoldenAssert
{
    public static void Equal(string name, string expected, string actual)
    {
        if (Environment.GetEnvironmentVariable("HPD_GOLDEN_DUMP") is { Length: > 0 } directory)
        {
            File.WriteAllText(Path.Combine(directory, name + ".txt"), actual);
        }

        Assert.Equal(expected, actual);
    }
}

internal static class Expected
{
    public const string SipOffer = """
v=0
s=HPD
c=IN IP4 192.0.2.10
t=0 0
m=audio 40000 RTP/AVP 0 8 101
a=sendrecv
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:101 telephone-event/8000
a=fmtp:101 0-15
a=ptime:20
a=rtcp:40001
""";

    public const string SipOfferAuxiliary = """
v=0
s=HPD
c=IN IP4 192.0.2.10
t=0 0
m=audio 40000 RTP/AVP 96 0 8 101 97 98 13
a=sendrecv
a=rtpmap:96 L16/16000
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:101 telephone-event/8000
a=rtpmap:97 telephone-event/16000
a=rtpmap:98 CN/16000
a=rtpmap:13 CN/8000
a=fmtp:101 0-15
a=fmtp:97 0-15
a=rtcp-mux
a=ptime:20
a=maxptime:40
a=rtcp:40001
""";

    public const string SipHoldOffer = """
v=0
s=HPD
c=IN IP4 0.0.0.0
t=0 0
m=audio 40000 RTP/AVP 0 8 101
a=sendonly
a=rtpmap:0 PCMU/8000
a=rtpmap:8 PCMA/8000
a=rtpmap:101 telephone-event/8000
a=fmtp:101 0-15
a=ptime:20
a=rtcp:40001
""";

    public const string SipAnswer = """
v=0
s=HPD
c=IN IP4 192.0.2.10
t=0 0
m=audio 40000 RTP/AVP 0 101
a=sendrecv
a=rtpmap:0 PCMU/8000
a=rtpmap:101 telephone-event/8000
a=fmtp:101 0-15
a=ptime:20
a=rtcp:40001
""";

    public const string SipAnswerSingleCodec = """
v=0
s=HPD
c=IN IP4 192.0.2.10
t=0 0
m=audio 40000 RTP/AVP 8 13 101
a=recvonly
a=rtpmap:8 PCMA/8000
a=rtpmap:13 CN/8000
a=rtpmap:101 telephone-event/8000
a=fmtp:101 0-11
a=ptime:20
a=rtcp:40001
""";

    public const string SipAnswerWideband = """
v=0
s=HPD
c=IN IP4 192.0.2.10
t=0 0
m=audio 40000 RTP/AVPF 96 97
a=sendrecv
a=rtpmap:96 L16/16000
a=rtpmap:97 telephone-event/16000
a=fmtp:97 0-15
a=ptime:20
a=rtcp:40001
m=video 0 RTP/AVP 31
a=inactive
""";
}
