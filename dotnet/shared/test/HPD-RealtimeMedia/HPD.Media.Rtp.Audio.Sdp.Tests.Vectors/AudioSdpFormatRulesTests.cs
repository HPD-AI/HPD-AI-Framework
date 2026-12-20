#nullable enable

using HPD.Media.Sdp;

namespace HPD.Media.Rtp.Audio.Sdp.Tests.Vectors;

/// <summary>
/// The audio rules of <see cref="AudioSdpFormatRules"/>: the encodings it names, which formats are auxiliary, how
/// telephone-event, comfort noise and RED pair with the answered codecs (RFC 4733, RFC 3389 section 5, RFC 2198), and the
/// static payload types of RFC 3551 section 6.
/// </summary>
public sealed class AudioSdpFormatRulesTests
{
    private static SdpMediaFormat Format(byte payloadType, string name, int clockRate, string? fmtp = null, int? channels = null) => new()
    {
        RtpMap = new SdpRtpMap { PayloadType = payloadType, EncodingName = name, ClockRate = clockRate, ChannelCount = channels },
        Fmtp = fmtp
    };

    [Theory]
    [InlineData("opus", false)]
    [InlineData("OPUS", false)]
    [InlineData("PCMU", false)]
    [InlineData("pcma", false)]
    [InlineData("G722", false)]
    [InlineData("L16", false)]
    [InlineData("telephone-event", true)]
    [InlineData("Telephone-Event", true)]
    [InlineData("CN", true)]
    [InlineData("cn", true)]
    [InlineData("red", true)]
    [InlineData("RED", true)]
    [InlineData("iLBC", false)]
    public void IsAuxiliary_IsTrueForTelephoneEventComfortNoiseAndRedOnly(string encoding, bool auxiliary)
    {
        SdpMediaFormat format = Format(96, encoding, 8000);

        Assert.Equal(auxiliary, AudioSdpFormatRules.Default.Find(encoding).IsAuxiliary(format));
    }

    [Fact]
    public void Codecs_MatchByClockRateAndChannelCount()
    {
        ISdpFormatRules opus = AudioSdpFormatRules.Default.Find("opus");

        Assert.True(opus.TryMatch(Format(111, "opus", 48000, channels: 2), Format(96, "OPUS", 48000, channels: 2)));
        Assert.True(opus.TryMatch(Format(111, "opus", 48000), Format(96, "opus", 48000, channels: 1)));
        Assert.False(opus.TryMatch(Format(111, "opus", 48000, channels: 2), Format(96, "opus", 48000)));
        Assert.False(opus.TryMatch(Format(111, "opus", 48000, channels: 2), Format(96, "opus", 16000, channels: 2)));
    }

    [Fact]
    public void Codecs_AnswerWithTheLocalFmtp()
    {
        ISdpFormatRules opus = AudioSdpFormatRules.Default.Find("opus");

        Assert.True(opus.AnswerFmtp(Format(111, "opus", 48000, "useinbandfec=0"), Format(96, "opus", 48000, "minptime=10;useinbandfec=1"), out string? fmtp));
        Assert.Equal("minptime=10;useinbandfec=1", fmtp);
        Assert.True(opus.AnswerFmtp(Format(111, "opus", 48000, "x"), Format(96, "opus", 48000), out string? none));
        Assert.Null(none);
    }

    [Theory]
    [InlineData("0-16", "0-15", "0-15")]
    [InlineData(null, null, "0-15")]
    [InlineData("0-15,66", "66,70-72", "66")]
    public void TelephoneEvent_AnswersTheIntersectionOfTheEventSets_Rfc4733Section2_4_1(string? offered, string? local, string expected)
    {
        ISdpFormatRules rules = AudioSdpFormatRules.Default.Find("telephone-event");

        Assert.True(rules.AnswerFmtp(Format(101, "telephone-event", 8000, offered), Format(126, "telephone-event", 8000, local), out string? fmtp));
        Assert.Equal(expected, fmtp);
    }

    [Fact]
    public void TelephoneEvent_WithNoEventInCommonCannotBeAnswered()
    {
        ISdpFormatRules rules = AudioSdpFormatRules.Default.Find("telephone-event");

        Assert.False(rules.AnswerFmtp(Format(101, "telephone-event", 8000, "16"), Format(126, "telephone-event", 8000, "0-15"), out _));
    }

    [Fact]
    public void TelephoneEvent_PairsByClockRate_ElseIsAFallback()
    {
        ISdpFormatRules rules = AudioSdpFormatRules.Default.Find("telephone-event");
        SdpFormatMatch opus = new(Format(111, "opus", 48000, channels: 2), Format(96, "opus", 48000, channels: 2));

        Assert.Equal(SdpPairing.Paired, rules.Pair(Format(110, "telephone-event", 48000), Format(97, "telephone-event", 48000), [opus]));
        Assert.Equal(SdpPairing.Fallback, rules.Pair(Format(101, "telephone-event", 8000), Format(98, "telephone-event", 8000), [opus]));
    }

    [Fact]
    public void ComfortNoise_PairsByClockRate_ElseIsNotAnswered_Rfc3389Section5()
    {
        ISdpFormatRules rules = AudioSdpFormatRules.Default.Find("CN");
        SdpFormatMatch pcmu = new(Format(0, "PCMU", 8000), Format(0, "PCMU", 8000));

        Assert.Equal(SdpPairing.Paired, rules.Pair(Format(13, "CN", 8000), Format(13, "CN", 8000), [pcmu]));
        Assert.Equal(SdpPairing.Unpaired, rules.Pair(Format(105, "CN", 16000), Format(98, "CN", 16000), [pcmu]));
    }

    [Fact]
    public void OneTelephoneEventOrComfortNoiseIsAnsweredPerClockRate()
    {
        SdpFormatMatch answered = new(Format(101, "telephone-event", 8000), Format(126, "telephone-event", 8000));

        Assert.True(AudioSdpFormatRules.Default.Find("telephone-event").IsDuplicate(Format(96, "telephone-event", 8000), [answered]));
        Assert.False(AudioSdpFormatRules.Default.Find("telephone-event").IsDuplicate(Format(97, "telephone-event", 48000), [answered]));
        Assert.False(AudioSdpFormatRules.Default.Find("CN").IsDuplicate(Format(13, "CN", 8000), [answered]));
    }

    [Fact]
    public void Redundancy_IsNeverMatchedAndNeverAnswered_Rfc2198()
    {
        ISdpFormatRules red = AudioSdpFormatRules.Default.Find("red");

        Assert.False(red.TryMatch(Format(63, "red", 48000, "111/111", 2), Format(63, "red", 48000, "111/111", 2)));
        Assert.False(red.AnswerFmtp(Format(63, "red", 48000), Format(63, "red", 48000), out _));
        Assert.Equal(SdpPairing.Unpaired, red.Pair(Format(63, "red", 48000), Format(63, "red", 48000), []));
    }

    [Theory]
    [InlineData(0, "PCMU", 8000, null)]
    [InlineData(8, "PCMA", 8000, null)]
    [InlineData(9, "G722", 8000, null)]
    [InlineData(10, "L16", 44100, 2)]
    [InlineData(11, "L16", 44100, null)]
    [InlineData(13, "CN", 8000, null)]
    [InlineData(18, "G729", 8000, null)]
    public void StaticPayloadTypes_AreRfc3551Section6(int payloadType, string name, int clockRate, int? channels)
    {
        Assert.True(AudioSdpFormatRules.Default.TryGetStaticPayloadType((byte)payloadType, out SdpRtpMap map));

        Assert.Equal(name, map.EncodingName);
        Assert.Equal(clockRate, map.ClockRate);
        Assert.Equal(channels, map.ChannelCount);
        Assert.False(AudioSdpFormatRules.Default.TryGetStaticPayloadType(96, out _));
    }

    [Fact]
    public void ARequiredClockMatchPolicyKeepsTheDefaultsAnswer_ForPcmuWithTelephoneEvent8000()
    {
        // The usual SIP offer needs no fallback: telephone-event/8000 pairs with PCMU, so both policies answer the same.
        const string Offer = "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\nm=audio 4000 RTP/AVP 0 101\r\na=rtpmap:0 PCMU/8000\r\na=rtpmap:101 telephone-event/8000\r\n";
        Assert.Equal(SdpStatus.Success, new SdpParser().TryParse(Offer, out SdpSessionDescription description));
        var local = new SdpMediaOfferOptions
        {
            Kind = SdpMediaKind.Audio,
            Formats = new[] { Format(0, "PCMU", 8000), Format(126, "telephone-event", 8000, "0-15") }
        };

        Assert.True(SdpMediaNegotiator.TryAnswer(description.MediaSections.Span[0], local, "RTP/AVP", SdpAnswerPolicy.Default, AudioSdpFormatRules.Default, out SdpMediaSection loose));
        Assert.True(SdpMediaNegotiator.TryAnswer(description.MediaSections.Span[0], local, "RTP/AVP", new SdpAnswerPolicy { RequireTelephoneEventClockMatch = true }, AudioSdpFormatRules.Default, out SdpMediaSection strict));
        Assert.Equal([0, 101], loose.PayloadTypes.ToArray());
        Assert.Equal(loose.PayloadTypes.ToArray(), strict.PayloadTypes.ToArray());
    }
}
