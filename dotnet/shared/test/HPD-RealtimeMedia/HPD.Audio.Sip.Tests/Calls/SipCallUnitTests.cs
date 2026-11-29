#nullable enable

using System.Net;
using HPD.Audio.Calls;
using HPD.Audio.Rtp;
using HPD.Media.Sdes;
using HPD.Media.Sip;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;

namespace HPD.Audio.Sip.Tests.Calls;

/// <summary>Units without a network: call options and the encryption policy, the INFO DTMF parser and deduplicator, trunk media options, and INVITE options from a trunk.</summary>
public sealed class SipCallUnitTests
{
    [Fact]
    public void Options_Defaults_FitTrunks()
    {
        var options = new SipAudioCallOptions();
        Assert.Equal(["PCMU", "PCMA"], options.Codecs.Select(codec => codec.RtpMap.EncodingName));
        Assert.Equal(SipMediaEncryption.Off, options.Encryption);
        Assert.False(options.AllowKeysOverInsecureSignaling);
        Assert.Equal(SipHoldStyle.SendOnly, options.HoldStyle);
        Assert.NotNull(options.Inactivity);
        Assert.Equal(TimeSpan.FromSeconds(30), options.Inactivity!.Initial);
        Assert.Equal(TimeSpan.FromSeconds(15), options.Inactivity.Ongoing);
        Assert.NotNull(options.Latching);
        Assert.Equal(RtpIdleFill.Silence, options.IdleFill);
        Assert.True(options.FollowRedirects);
        Assert.True(options.ReceiveInfoDtmf);
        Assert.Null(options.MaxCallDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(20), options.PacketTime);
        Assert.Equal(101, options.TelephoneEventPayloadType);
        SipAudioCall.ValidateOptions(options);
    }

    [Fact]
    public void Options_Invalid_AreRefusedWithTheirName()
    {
        Assert.Contains("MaxCallDuration", Assert.ThrowsAny<ArgumentException>(() => SipAudioCall.ValidateOptions(new SipAudioCallOptions { MaxCallDuration = TimeSpan.Zero })).ParamName);
        Assert.Contains("Codecs", Assert.ThrowsAny<ArgumentException>(() => SipAudioCall.ValidateOptions(new SipAudioCallOptions { Codecs = [] })).ParamName);
        Assert.Contains("PacketTime", Assert.ThrowsAny<ArgumentException>(() => SipAudioCall.ValidateOptions(new SipAudioCallOptions { PacketTime = TimeSpan.FromMilliseconds(15) })).ParamName);
        Assert.Contains("AdvertisedAddress", Assert.ThrowsAny<ArgumentException>(() => SipAudioCall.ValidateOptions(new SipAudioCallOptions { AdvertisedAddress = IPAddress.Any })).ParamName);
        Assert.Contains("Ports", Assert.ThrowsAny<ArgumentException>(() => SipAudioCall.ValidateOptions(new SipAudioCallOptions { Ports = new HPD.Media.Transport.UdpPortRange(40001, 40001) })).ParamName);
        Assert.Contains("CryptoSuites", Assert.ThrowsAny<ArgumentException>(() => SipAudioCall.ValidateOptions(new SipAudioCallOptions { Encryption = SipMediaEncryption.Required, CryptoSuites = [] })).ParamName);
        Assert.Contains("IdleFill", Assert.ThrowsAny<ArgumentException>(() => SipAudioCall.ValidateOptions(new SipAudioCallOptions { IdleFill = RtpIdleFill.ComfortNoise })).ParamName);
    }

    [Fact]
    public void Options_MonoAndStereoCodecsTogether_AreAccepted()
    {
        // The call's edge converts between mono and stereo, so a stereo codec may sit beside G.711.
        SipAudioCall.ValidateOptions(new SipAudioCallOptions { Codecs = [RtpAudioCodec.L16(48000, channelCount: 2), RtpAudioCodec.Pcmu(), RtpAudioCodec.Pcma()] });
        SipAudioCall.ValidateOptions(new SipAudioCallOptions { Codecs = [RtpAudioCodec.Pcmu(), RtpAudioCodec.L16(16000, channelCount: 2)] });
        Assert.Equal(2, SipCallMediaBinding.EndpointFormat([RtpAudioCodec.L16(48000, channelCount: 2), RtpAudioCodec.Pcmu()]).ChannelCount);
    }

    [Theory]
    [InlineData(SipMediaEncryption.Off, false, false, SdesMode.Off, false)]
    [InlineData(SipMediaEncryption.Off, true, false, SdesMode.Off, false)]
    [InlineData(SipMediaEncryption.BestEffort, true, false, SdesMode.BestEffort, false)]
    [InlineData(SipMediaEncryption.BestEffort, false, false, SdesMode.Off, false)]
    [InlineData(SipMediaEncryption.BestEffort, false, true, SdesMode.BestEffort, false)]
    [InlineData(SipMediaEncryption.Required, true, false, SdesMode.Required, false)]
    [InlineData(SipMediaEncryption.Required, false, false, SdesMode.Off, true)]
    [InlineData(SipMediaEncryption.Required, false, true, SdesMode.Required, false)]
    public void EncryptionPolicy_KeysOnlyOverTlsUnlessAllowed(SipMediaEncryption encryption, bool tls, bool allow, SdesMode expected, bool refuses)
    {
        var options = new SipAudioCallOptions { Encryption = encryption, AllowKeysOverInsecureSignaling = allow };
        Assert.Equal(expected, options.ResolveSdes(tls, out bool refusesEverything));
        Assert.Equal(refuses, refusesEverything);
    }

    [Fact]
    public void Options_DeriveTheMediaOptions()
    {
        var options = new SipAudioCallOptions
        {
            HoldStyle = SipHoldStyle.Inactive,
            ComfortNoise = true,
            IdleFill = RtpIdleFill.ComfortNoise,
            OfferRtcpMux = true,
            PacketTime = TimeSpan.FromMilliseconds(30),
            TelephoneEventPayloadType = 96
        };
        SipMediaOptions media = options.ToMediaOptions(SdesMode.BestEffort);
        Assert.Equal(SipHoldStyle.Inactive, media.HoldStyle);
        Assert.True(media.ComfortNoise);
        Assert.True(media.OfferRtcpMux);
        Assert.Equal(TimeSpan.FromMilliseconds(30), media.PacketTime);
        Assert.Equal(96, media.TelephoneEventPayloadType);
        Assert.Equal(SdesMode.BestEffort, media.Sdes);
        Assert.Same(options.Codecs, media.Codecs);
    }

    [Fact]
    public void EndpointFormat_IsTheFirstCodecsDecodingFormat()
    {
        Assert.Equal(8000, SipCallMediaBinding.EndpointFormat([RtpAudioCodec.Pcmu()]).SampleRate);
        Assert.Equal(16000, SipCallMediaBinding.EndpointFormat([RtpAudioCodec.L16(16000), RtpAudioCodec.Pcmu()]).SampleRate);
        var g722 = RtpAudioCodec.Pcmu() with { RtpMap = new HPD.Media.Sdp.SdpRtpMap { PayloadType = 9, EncodingName = "G722", ClockRate = 8000 } };
        Assert.Equal(16000, SipCallMediaBinding.EndpointFormat([g722]).SampleRate);
        Assert.Equal(1, SipCallMediaBinding.EndpointFormat([RtpAudioCodec.Pcmu()]).ChannelCount);
    }

    [Theory]
    [InlineData("Signal=5\r\nDuration=160\r\n", true, DtmfDigit.Five, 160)]
    [InlineData("signal= #\nduration= 100", true, DtmfDigit.Pound, 100)]
    [InlineData("Signal=11\r\n", true, DtmfDigit.Pound, null)]
    [InlineData("Signal=A\r\n", true, DtmfDigit.A, null)]
    [InlineData("Signal=d\r\nDuration=abc\r\n", true, DtmfDigit.D, null)]
    [InlineData("7", false, DtmfDigit.Seven, null)]
    [InlineData("*\r\n", false, DtmfDigit.Star, null)]
    [InlineData("10", false, DtmfDigit.Star, null)]
    [InlineData("Signal=3\r\nDuration=80", false, DtmfDigit.Three, 80)]
    public void InfoParser_ReadsBothBodyTypes(string body, bool relay, DtmfDigit digit, int? milliseconds)
    {
        Assert.True(SipInfoDtmf.TryParse(body, relay, out DtmfDigit parsed, out TimeSpan? duration));
        Assert.Equal(digit, parsed);
        Assert.Equal(milliseconds is { } ms ? TimeSpan.FromMilliseconds(ms) : null, duration);
    }

    [Theory]
    [InlineData("Signal=16\r\n", true)]
    [InlineData("Signal=Z\r\n", true)]
    [InlineData("Duration=100\r\n", true)]
    [InlineData("", true)]
    [InlineData("7", true)]
    [InlineData("hello", false)]
    public void InfoParser_RefusesWhatIsNotAKey(string body, bool relay) =>
        Assert.False(SipInfoDtmf.TryParse(body, relay, out _, out _));

    [Fact]
    public void InfoContentTypes_AreRecognized()
    {
        Assert.True(SipInfoDtmf.IsDtmfType(new SipMediaType("application", "dtmf-relay"), out bool relay) && relay);
        Assert.True(SipInfoDtmf.IsDtmfType(new SipMediaType("Application", "DTMF"), out relay) && !relay);
        Assert.False(SipInfoDtmf.IsDtmfType(new SipMediaType("text", "plain"), out _));
        Assert.False(SipInfoDtmf.IsDtmfType(null, out _));
    }

    [Fact]
    public void Deduplicator_DropsTheSecondReportWithin150Ms_KeepsOthers()
    {
        var time = new StepClock(DateTimeOffset.Parse("2026-11-29T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
        var dedup = new SipDtmfDeduplicator(time);

        // INFO first, the RFC 4733 event of the same press reported at its end.
        Assert.True(dedup.AcceptInfo(DtmfDigit.Five, TimeSpan.FromMilliseconds(100)));
        Assert.False(dedup.AcceptRfc4733(DtmfDigit.Five, time.GetUtcNow().AddMilliseconds(20), TimeSpan.FromMilliseconds(100)));

        // The event first, INFO 120 ms after it ended.
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(dedup.AcceptRfc4733(DtmfDigit.Six, time.GetUtcNow(), TimeSpan.FromMilliseconds(100)));
        time.Advance(TimeSpan.FromMilliseconds(220));
        Assert.False(dedup.AcceptInfo(DtmfDigit.Six, null));

        // Outside the window, or another digit: both kept.
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(dedup.AcceptRfc4733(DtmfDigit.Seven, time.GetUtcNow(), TimeSpan.FromMilliseconds(100)));
        time.Advance(TimeSpan.FromMilliseconds(400));
        Assert.True(dedup.AcceptInfo(DtmfDigit.Seven, null));
        Assert.True(dedup.AcceptInfo(DtmfDigit.Eight, null));
        Assert.True(dedup.AcceptRfc4733(DtmfDigit.Nine, time.GetUtcNow(), null));

        // A report matches at most one of the other kind: a repeated press is kept.
        time.Advance(TimeSpan.FromSeconds(2));
        Assert.True(dedup.AcceptInfo(DtmfDigit.One, null));
        Assert.False(dedup.AcceptRfc4733(DtmfDigit.One, time.GetUtcNow(), TimeSpan.FromMilliseconds(80)));
        Assert.True(dedup.AcceptRfc4733(DtmfDigit.One, time.GetUtcNow().AddMilliseconds(50), TimeSpan.FromMilliseconds(80)));
    }

    [Fact]
    public void Trunk_MediaOptions_AreValidatedWithTheTrunk()
    {
        var trunk = new SipTrunk
        {
            Name = "pbx",
            Outbound = new SipOutboundTrunk { Address = "pbx.example.com" },
            Media = new SipAudioCallOptions { MaxCallDuration = TimeSpan.FromHours(4), Encryption = SipMediaEncryption.BestEffort }
        };
        trunk.Validate();

        ArgumentException bad = Assert.ThrowsAny<ArgumentException>(() => (trunk with { Media = new SipAudioCallOptions { PacketTime = TimeSpan.Zero } }).Validate());
        Assert.Contains("pbx", bad.Message, StringComparison.Ordinal);
        Assert.Equal("trunk.Media", bad.ParamName);
    }

    [Fact]
    public void InviteOptions_FromTrunkAddressing()
    {
        var credentials = new SipCredentials { UserName = "acct", Password = "secret" };
        var trunk = new SipTrunk
        {
            Name = "twilio",
            Outbound = new SipOutboundTrunk
            {
                Address = "acme.pstn.twilio.com",
                Transport = SipTransportProtocol.Tls,
                Credentials = credentials,
                Numbers = ["+15550001111"],
                OutboundProxy = [SipUri.Parse("sip:edge.example.com;lr")],
                Headers = new Dictionary<string, string> { ["X-Account"] = "42" }
            }
        };
        SipOutboundAddressing addressing = SipOutboundAddressing.Create(trunk, "+15552223333");
        SipInviteOptions invite = SipAudioCall.CreateInviteOptions(addressing, trunk);
        Assert.Equal("sip:+15552223333@acme.pstn.twilio.com;transport=tls", invite.Target.ToString());
        Assert.Equal("+15550001111", invite.From.Uri.User);
        Assert.Same(credentials, Assert.Single(invite.Credentials!));
        Assert.Equal(SipTransportProtocol.Tls, invite.Transport);
        Assert.Equal("edge.example.com", Assert.Single(invite.Route!).Host);
        Assert.NotNull(invite.Decorate);
    }

    [Fact]
    public async Task OutboundOverTls_ResolvesKeysAllowed()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        SipAudioCallOptions required = CallKit.Options with { Encryption = SipMediaEncryption.Required };

        // sips: and transport=tls both count as TLS signaling; nothing is sent until StartOutboundAsync.
        await using SipAudioCall secure = CallKit.Dial(a, SipUri.Parse("sips:x@127.0.0.1:5061"), required);
        await using SipAudioCall tls = CallKit.Dial(a, SipUri.Parse("sip:x@127.0.0.1:5061;transport=tls"), required);
        Assert.Equal(AudioCallState.New, secure.State);
        Assert.Equal(AudioCallState.New, tls.State);
        Assert.Equal(AudioCallDirection.Outbound, tls.Info.Direction);
        Assert.Equal("x", tls.Info.CalledUri.User);
    }

    [Fact]
    public async Task MediaBinding_PortRangeExhausted_IsBusy()
    {
        var range = new HPD.Media.Transport.UdpPortRange(47100, 47101);
        SipAudioCallOptions options = CallKit.Options with { Ports = range };
        SipCallMediaBinding first = SipCallMediaBinding.Bind(options);
        try
        {
            AudioCallException busy = Assert.Throws<AudioCallException>(() => SipCallMediaBinding.Bind(options));
            Assert.Equal(AudioCallFailure.Busy, busy.Reason);
            Assert.Contains("47100", busy.Message, StringComparison.Ordinal);
        }
        finally
        {
            await first.DisposeAsync();
        }

        SipCallMediaBinding again = SipCallMediaBinding.Bind(options);
        Assert.Equal(47100, again.LocalAddresses.RtpPort);
        await again.DisposeAsync();
    }

    private sealed class StepClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset now = start;

        public override DateTimeOffset GetUtcNow() => now;

        public void Advance(TimeSpan by) => now += by;
    }
}
