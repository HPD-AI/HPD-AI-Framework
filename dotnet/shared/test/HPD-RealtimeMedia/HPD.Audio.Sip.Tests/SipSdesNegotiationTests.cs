#nullable enable

using System.Security.Cryptography;
using HPD.Audio.Sip;
using HPD.Media.Sdes;
using HPD.Media.Transport;
using static HPD.Audio.Sip.Tests.SipTestKit;

namespace HPD.Audio.Sip.Tests;

/// <summary>SDES (RFC 4568) in the SIP profile: suite selection, modes, answer checks, and rekeying.</summary>
public sealed class SipSdesNegotiationTests
{
    public static TheoryData<SdesCryptoSuite> Suites => new()
    {
        SdesCryptoSuite.AesCm128HmacSha1_80,
        SdesCryptoSuite.AesCm128HmacSha1_32,
        SdesCryptoSuite.Aes192CmHmacSha1_80,
        SdesCryptoSuite.Aes192CmHmacSha1_32,
        SdesCryptoSuite.Aes256CmHmacSha1_80,
        SdesCryptoSuite.Aes256CmHmacSha1_32,
        SdesCryptoSuite.AeadAes128Gcm,
        SdesCryptoSuite.AeadAes256Gcm
    };

    [Theory]
    [MemberData(nameof(Suites))]
    public async Task Answer_AcceptsEverySuiteWithTheOfferedTagAndAFreshKey(SdesCryptoSuite suite)
    {
        string offered = CryptoValue(7, suite);
        string offer = PbxOffer("RTP/SAVP", "a=crypto:" + offered);

        (string answer, SipNegotiatedMedia media) = await Negotiator(WithSdes).AnswerAsync(offer);

        Assert.Equal(["m=audio 40000 RTP/SAVP 0 101"], MediaLines(answer));
        string line = Assert.Single(CryptoLines(answer));
        Assert.StartsWith($"a=crypto:7 {SdesCryptoSuites.GetName(suite)} inline:", line, StringComparison.Ordinal);
        Assert.True(SdesCrypto.TryParse(line.AsSpan("a=crypto:".Length), out SdesCryptoAttribute? ours, out _));
        Assert.True(SdesCrypto.TryParse(offered, out SdesCryptoAttribute? theirs, out _));

        Assert.Equal(suite, media.Suite);
        SrtpProtectionMaterial material = media.Srtp!.Value;
        Assert.Equal(SdesCryptoSuites.GetProfile(suite), material.Profile);
        Assert.True(material.OutboundMasterKey.Span.SequenceEqual(ours!.Keys[0].Key.Span));
        Assert.True(material.InboundMasterKey.Span.SequenceEqual(theirs!.Keys[0].Key.Span));
        Assert.Equal(SdesCryptoSuites.GetKeyLength(suite), material.OutboundMasterKey.Length);
        Assert.False(material.OutboundMasterKey.Span.SequenceEqual(material.InboundMasterKey.Span));
    }

    [Fact]
    public async Task Answer_EchoesAnAliasSuiteName()
    {
        string offered = CryptoValue(1, SdesCryptoSuite.Aes256CmHmacSha1_80).Replace("AES_256_CM_HMAC_SHA1_80", "AES_CM_256_HMAC_SHA1_80", StringComparison.Ordinal);

        (string answer, SipNegotiatedMedia media) = await Negotiator(WithSdes).AnswerAsync(PbxOffer("RTP/SAVP", "a=crypto:" + offered));

        Assert.StartsWith("a=crypto:1 AES_CM_256_HMAC_SHA1_80 inline:", Assert.Single(CryptoLines(answer)), StringComparison.Ordinal);
        Assert.Equal(SdesCryptoSuite.Aes256CmHmacSha1_80, media.Suite);
    }

    [Fact]
    public async Task Answer_SkipsUnusableLinesAndTakesTheFirstUsable()
    {
        string key128 = Inline(SdesCryptoSuite.AesCm128HmacSha1_80);
        string offer = PbxOffer(
            "RTP/SAVP",
            "a=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:" + key128 + " KDR=10",
            $"a=crypto:2 AES_CM_128_HMAC_SHA1_80 inline:{key128}|2^20|1:4;inline:{Inline(SdesCryptoSuite.AesCm128HmacSha1_80)}|2^20|2:4",
            "a=crypto:3 AES_CM_128_HMAC_SHA1_80 inline:" + key128 + " UNENCRYPTED_SRTCP",
            "a=crypto:4 AES_CM_128_HMAC_SHA1_80 inline:" + key128 + " FEC_ORDER=FEC_SRTP",
            "a=crypto:5 AES_CM_128_HMAC_SHA1_80 inline:" + key128 + " UNAUTHENTICATED_SRTP",
            "a=crypto:6 F8_128_HMAC_SHA1_80 inline:" + key128,
            "a=crypto:7 AES_CM_128_HMAC_SHA1_80 inline:" + key128 + " WSH=32",
            "a=crypto:8 AES_CM_128_HMAC_SHA1_32 inline:not!base64",
            "a=crypto:9 AES_CM_128_HMAC_SHA1_32 inline:" + key128 + " WSH=128",
            "a=crypto:10 AES_CM_128_HMAC_SHA1_80 inline:" + key128);

        (string answer, SipNegotiatedMedia media) = await Negotiator(WithSdes).AnswerAsync(offer);

        Assert.StartsWith("a=crypto:9 AES_CM_128_HMAC_SHA1_32 inline:", Assert.Single(CryptoLines(answer)), StringComparison.Ordinal);
        Assert.Equal(SdesCryptoSuite.AesCm128HmacSha1_32, media.Suite);
    }

    [Fact]
    public async Task Answer_AcceptsAnMki()
    {
        string offered = CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80, mki: new byte[] { 0, 0, 0, 1 });

        (_, SipNegotiatedMedia media) = await Negotiator(WithSdes).AnswerAsync(PbxOffer("RTP/SAVP", "a=crypto:" + offered));

        Assert.Equal([0, 0, 0, 1], media.Srtp!.Value.InboundMki.ToArray());
        Assert.True(media.Srtp.Value.OutboundMki.IsEmpty);
    }

    [Fact]
    public async Task Answer_OnlyAcceptedSuitesAreAnswered()
    {
        string offer = PbxOffer(
            "RTP/AVP",
            "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AeadAes256Gcm),
            "a=crypto:" + CryptoValue(2, SdesCryptoSuite.AesCm128HmacSha1_80));

        (string answer, _) = await Negotiator(new SipMediaOptions { Sdes = SdesMode.BestEffort, AcceptedCryptoSuites = [SdesCryptoSuite.AesCm128HmacSha1_80] }).AnswerAsync(offer);

        Assert.StartsWith("a=crypto:2 AES_CM_128_HMAC_SHA1_80 ", Assert.Single(CryptoLines(answer)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task BestEffort_PlainWithoutCryptoAndSrtpWithIt()
    {
        (string plainAnswer, SipNegotiatedMedia plain) = await Negotiator(WithSdes).AnswerAsync(PbxOffer());
        Assert.Empty(CryptoLines(plainAnswer));
        Assert.Null(plain.Srtp);

        (string secureAnswer, SipNegotiatedMedia secure) = await Negotiator(WithSdes).AnswerAsync(PbxOffer("RTP/AVP", "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80)));
        Assert.Equal(["m=audio 40000 RTP/AVP 0 101"], MediaLines(secureAnswer));
        Assert.Single(CryptoLines(secureAnswer));
        Assert.NotNull(secure.Srtp);

        // Unusable lines on RTP/AVP fall back to plain RTP.
        (string fallbackAnswer, SipNegotiatedMedia fallback) = await Negotiator(WithSdes).AnswerAsync(PbxOffer("RTP/AVP", "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80, "KDR=4")));
        Assert.Empty(CryptoLines(fallbackAnswer));
        Assert.Null(fallback.Srtp);
    }

    [Fact]
    public async Task Required_RejectsOffersWithoutAUsableKey()
    {
        SipMediaOptions required = new() { Sdes = SdesMode.Required };

        SipSdpException missing = await Assert.ThrowsAsync<SipSdpException>(async () => await Negotiator(required).AnswerAsync(PbxOffer()));
        Assert.Equal(SipSdpFailure.CryptoRequired, missing.Failure);

        SipSdpException unusable = await Assert.ThrowsAsync<SipSdpException>(async () =>
            await Negotiator(required).AnswerAsync(PbxOffer("RTP/AVP", "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80, "UNENCRYPTED_SRTP"))));
        Assert.Equal(SipSdpFailure.CryptoUnusable, unusable.Failure);

        (_, SipNegotiatedMedia media) = await Negotiator(required).AnswerAsync(PbxOffer("RTP/AVP", "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80)));
        Assert.NotNull(media.Srtp);
    }

    [Fact]
    public async Task Savp_WithoutAUsableKeyIsRejected()
    {
        SipSdpException none = await Assert.ThrowsAsync<SipSdpException>(async () => await Negotiator(WithSdes).AnswerAsync(PbxOffer("RTP/SAVP")));
        Assert.Equal(SipSdpFailure.CryptoUnusable, none.Failure);

        SipSdpException off = await Assert.ThrowsAsync<SipSdpException>(async () =>
            await Negotiator(new SipMediaOptions { Sdes = SdesMode.Off }).AnswerAsync(PbxOffer("RTP/SAVP", "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80))));
        Assert.Equal(SipSdpFailure.CryptoUnusable, off.Failure);

        // With a plain audio line after it, the SAVP line is rejected (port 0) and the plain one accepted.
        string both = PbxOffer("RTP/SAVP") + "m=audio 30010 RTP/AVP 0\r\na=sendrecv\r\n";
        (string answer, SipNegotiatedMedia media) = await Negotiator(WithSdes).AnswerAsync(both);
        Assert.Equal(["m=audio 0 RTP/SAVP 0 8 101", "m=audio 40000 RTP/AVP 0"], MediaLines(answer));
        Assert.Null(media.Srtp);
    }

    [Fact]
    public async Task Off_IgnoresOfferedKeysOnRtpAvp()
    {
        SipSdpNegotiator negotiator = Negotiator(new SipMediaOptions { Sdes = SdesMode.Off });
        Assert.Empty(CryptoLines(negotiator.CreateOffer()));

        (string answer, SipNegotiatedMedia media) = await Negotiator(new SipMediaOptions { Sdes = SdesMode.Off })
            .AnswerAsync(PbxOffer("RTP/AVP", "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80)));
        Assert.Empty(CryptoLines(answer));
        Assert.Null(media.Srtp);
    }

    [Fact]
    public async Task ApplyAnswer_KeysFromTheAnsweredLine()
    {
        SipSdpNegotiator negotiator = Negotiator(WithSdes);
        string offer = negotiator.CreateOffer();
        SdesCryptoAttribute offered256 = OfferedLine(offer, 2);
        string answered = CryptoValue(2, SdesCryptoSuite.Aes256CmHmacSha1_80);

        SipNegotiatedMedia media = await negotiator.ApplyAnswerAsync(Answer("RTP/AVP", "a=crypto:" + answered));

        Assert.Equal(SdesCryptoSuite.Aes256CmHmacSha1_80, media.Suite);
        Assert.True(media.Srtp!.Value.OutboundMasterKey.Span.SequenceEqual(offered256.Keys[0].Key.Span));
        Assert.True(SdesCrypto.TryParse(answered, out SdesCryptoAttribute? theirs, out _));
        Assert.True(media.Srtp.Value.InboundMasterKey.Span.SequenceEqual(theirs!.Keys[0].Key.Span));
    }

    [Fact]
    public async Task ApplyAnswer_WrongTagSuiteOrSeveralLinesIsAMismatch()
    {
        SipSdpNegotiator negotiator = Negotiator(WithSdes);
        negotiator.CreateOffer();

        SipSdpException tag = await Assert.ThrowsAsync<SipSdpException>(async () =>
            await negotiator.ApplyAnswerAsync(Answer("RTP/AVP", "a=crypto:" + CryptoValue(9, SdesCryptoSuite.AesCm128HmacSha1_80))));
        Assert.Equal(SipSdpFailure.AnswerMismatch, tag.Failure);

        SipSdpException suite = await Assert.ThrowsAsync<SipSdpException>(async () =>
            await negotiator.ApplyAnswerAsync(Answer("RTP/AVP", "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_32))));
        Assert.Equal(SipSdpFailure.AnswerMismatch, suite.Failure);

        SipSdpException several = await Assert.ThrowsAsync<SipSdpException>(async () =>
            await negotiator.ApplyAnswerAsync(Answer(
                "RTP/AVP",
                "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80),
                "a=crypto:" + CryptoValue(2, SdesCryptoSuite.Aes256CmHmacSha1_80))));
        Assert.Equal(SipSdpFailure.AnswerMismatch, several.Failure);

        SipSdpException unusable = await Assert.ThrowsAsync<SipSdpException>(async () =>
            await negotiator.ApplyAnswerAsync(Answer("RTP/AVP", "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80, "UNENCRYPTED_SRTCP"))));
        Assert.Equal(SipSdpFailure.CryptoUnusable, unusable.Failure);

        SipSdpException garbled = await Assert.ThrowsAsync<SipSdpException>(async () =>
            await negotiator.ApplyAnswerAsync(Answer("RTP/AVP", "a=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:@@@")));
        Assert.Equal(SipSdpFailure.CryptoUnusable, garbled.Failure);

        // The offer is still outstanding: a plain answer to the best-effort offer completes it.
        SipNegotiatedMedia plain = await negotiator.ApplyAnswerAsync(Answer("RTP/AVP"));
        Assert.Null(plain.Srtp);
    }

    [Fact]
    public async Task ApplyAnswer_RequiredNeedsAKey()
    {
        SipSdpNegotiator negotiator = Negotiator(new SipMediaOptions { Sdes = SdesMode.Required });
        negotiator.CreateOffer();

        SipSdpException failure = await Assert.ThrowsAsync<SipSdpException>(async () => await negotiator.ApplyAnswerAsync(Answer("RTP/SAVP")));
        Assert.Equal(SipSdpFailure.CryptoRequired, failure.Failure);

        SipNegotiatedMedia media = await negotiator.ApplyAnswerAsync(Answer("RTP/SAVP", "a=crypto:" + CryptoValue(3, SdesCryptoSuite.AesCm128HmacSha1_32)));
        Assert.Equal(SdesCryptoSuite.AesCm128HmacSha1_32, media.Suite);
    }

    [Fact]
    public async Task ApplyAnswer_SavpAnswerToAPlainOfferIsAMismatch()
    {
        SipSdpNegotiator negotiator = Negotiator(new SipMediaOptions { Sdes = SdesMode.Off });
        negotiator.CreateOffer();

        SipSdpException failure = await Assert.ThrowsAsync<SipSdpException>(async () =>
            await negotiator.ApplyAnswerAsync(Answer("RTP/SAVP", "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80))));

        Assert.Equal(SipSdpFailure.AnswerMismatch, failure.Failure);
    }

    [Fact]
    public void LocalKeys_StayAcrossOffersUntilRenewed()
    {
        SipSdpNegotiator negotiator = Negotiator(WithSdes);
        string first = negotiator.CreateOffer();
        string hold = negotiator.CreateOffer(HPD.Media.Sdp.SdpMediaDirection.SendOnly);
        Assert.Equal(CryptoLines(first), CryptoLines(hold));

        negotiator.RenewKeys();
        string renewed = negotiator.CreateOffer(HPD.Media.Sdp.SdpMediaDirection.SendOnly);

        Assert.NotEqual(CryptoLines(first), CryptoLines(renewed));
        Assert.Equal(OriginVersion(hold) + 1, OriginVersion(renewed));
    }

    [Fact]
    public async Task ReOffer_WithANewRemoteKeyRekeys()
    {
        SipSdpNegotiator negotiator = Negotiator(WithSdes);
        (string firstAnswer, SipNegotiatedMedia first) = await negotiator.AnswerAsync(PbxOffer("RTP/SAVP", "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80)));

        (string secondAnswer, SipNegotiatedMedia second) = await negotiator.AnswerAsync(PbxOffer("RTP/SAVP", "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AesCm128HmacSha1_80)));

        Assert.Equal(SipMediaChange.Keys, second.Changes);
        Assert.True(first.Srtp!.Value.OutboundMasterKey.Span.SequenceEqual(second.Srtp!.Value.OutboundMasterKey.Span));
        Assert.False(first.Srtp.Value.InboundMasterKey.Span.SequenceEqual(second.Srtp.Value.InboundMasterKey.Span));
        Assert.Equal(firstAnswer, secondAnswer);

        // A new suite takes this side's key for that suite.
        (string thirdAnswer, SipNegotiatedMedia third) = await negotiator.AnswerAsync(PbxOffer("RTP/SAVP", "a=crypto:" + CryptoValue(1, SdesCryptoSuite.AeadAes128Gcm)));
        Assert.Equal(SipMediaChange.Keys, third.Changes);
        Assert.Equal(SdesCryptoSuite.AeadAes128Gcm, third.Suite);
        Assert.NotEqual(CryptoLines(firstAnswer), CryptoLines(thirdAnswer));

        // Plain RTP after SRTP is a key change too.
        (_, SipNegotiatedMedia plain) = await negotiator.AnswerAsync(PbxOffer());
        Assert.Equal(SipMediaChange.Keys, plain.Changes);
        Assert.Null(plain.Suite);
    }

    private static string Inline(SdesCryptoSuite suite) =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(SdesCryptoSuites.GetKeyLength(suite) + SdesCryptoSuites.GetSaltLength(suite)));

    private static SdesCryptoAttribute OfferedLine(string offer, int tag)
    {
        string line = CryptoLines(offer).Single(candidate => candidate.StartsWith($"a=crypto:{tag} ", StringComparison.Ordinal));
        Assert.True(SdesCrypto.TryParse(line.AsSpan("a=crypto:".Length), out SdesCryptoAttribute? attribute, out _));
        return attribute!;
    }

    private static string Answer(string protocol, params string[] crypto)
    {
        var lines = new List<string>
        {
            "v=0",
            "o=peer 77 77 IN IP4 198.51.100.20",
            "s=peer",
            "c=IN IP4 198.51.100.20",
            "t=0 0",
            $"m=audio 50000 {protocol} 0 101",
            "a=rtpmap:0 PCMU/8000",
            "a=rtpmap:101 telephone-event/8000",
            "a=fmtp:101 0-15"
        };
        lines.AddRange(crypto);
        lines.Add("a=sendrecv");
        return Sdp([.. lines]);
    }
}
