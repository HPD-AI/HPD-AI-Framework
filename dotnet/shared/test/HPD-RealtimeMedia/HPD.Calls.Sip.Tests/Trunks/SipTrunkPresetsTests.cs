#nullable enable

using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Net;
using HPD.Calls;
using HPD.Audio.Rtp;
using HPD.Media.Sdes;
using HPD.Media.Sip;

namespace HPD.Calls.Sip.Tests.Trunks;

/// <summary>
/// T-S8 design 7.2: the provider presets. The address ranges and hosts are pinned here exactly as the providers published them
/// (fetched 2026-11-29), so any change to them is deliberate.
/// </summary>
public sealed class SipTrunkPresetsTests
{
    private static readonly SipCredentials Credentials = new() { UserName = "acme-user", Password = "s3cret" };

    // Twilio, https://www.twilio.com/docs/sip-trunking/ip-addresses, fetched 2026-11-29.
    [Fact]
    public void TwilioSignalingAddresses_ArePinned()
    {
        Assert.Equal(
            ["54.172.60.0/30", "54.244.51.0/30", "54.171.127.192/30", "35.156.191.128/30", "54.65.63.192/30", "54.169.127.128/30", "54.252.254.64/30", "177.71.206.192/30"],
            SipTrunkPresets.TwilioSignalingAddresses.Select(range => range.ToString()));
    }

    // Telnyx, https://sip.telnyx.com/, fetched 2026-11-29.
    [Theory]
    [InlineData(TelnyxRegion.UnitedStates, "sip.telnyx.com", new[] { "192.76.120.10", "64.16.250.10" })]
    [InlineData(TelnyxRegion.Europe, "sip.telnyx.eu", new[] { "185.246.41.140", "185.246.41.141" })]
    [InlineData(TelnyxRegion.Australia, "sip.telnyx.com.au", new[] { "103.115.244.145", "103.115.244.146" })]
    [InlineData(TelnyxRegion.Canada, "sip.telnyx.ca", new[] { "192.76.120.31", "64.16.250.13" })]
    [InlineData(TelnyxRegion.MiddleEast, "sip.telnyx.me", new[] { "185.246.42.128", "185.246.42.129", "185.246.43.0/24" })]
    [InlineData(TelnyxRegion.Asia, "sip.telnyx.asia", new[] { "103.115.244.158", "103.115.244.159" })]
    public void TelnyxRegions_ArePinned(TelnyxRegion region, string host, string[] sources)
    {
        Assert.Equal(sources, SipTrunkPresets.TelnyxSignalingAddresses(region).Select(range => range.ToString()));

        SipTrunk trunk = SipTrunkPresets.Telnyx("telnyx", Credentials, ["+15551110000"], region);
        Assert.Equal(host, trunk.Outbound!.Address);
        Assert.Equal(sources, trunk.Inbound!.AllowedSources.Select(range => range.ToString()));
    }

    [Theory]
    [InlineData(TwilioSipEdge.Default, "acme.pstn.twilio.com")]
    [InlineData(TwilioSipEdge.Ashburn, "acme.pstn.ashburn.twilio.com")]
    [InlineData(TwilioSipEdge.Umatilla, "acme.pstn.umatilla.twilio.com")]
    [InlineData(TwilioSipEdge.Dublin, "acme.pstn.dublin.twilio.com")]
    [InlineData(TwilioSipEdge.Frankfurt, "acme.pstn.frankfurt.twilio.com")]
    [InlineData(TwilioSipEdge.Singapore, "acme.pstn.singapore.twilio.com")]
    [InlineData(TwilioSipEdge.Tokyo, "acme.pstn.tokyo.twilio.com")]
    [InlineData(TwilioSipEdge.SaoPaulo, "acme.pstn.sao-paulo.twilio.com")]
    [InlineData(TwilioSipEdge.Sydney, "acme.pstn.sydney.twilio.com")]
    public void Twilio_TerminationHostFollowsTheEdge(TwilioSipEdge edge, string host)
    {
        SipTrunk trunk = SipTrunkPresets.TwilioElasticSipTrunking("twilio", "acme", Credentials, ["+15551110000"], edge);
        Assert.Equal(host, trunk.Outbound!.Address);
    }

    [Fact]
    public void Twilio_SetsTheDocumentedOutboundAndInboundRules()
    {
        SipTrunk trunk = SipTrunkPresets.TwilioElasticSipTrunking("twilio", "acme", Credentials, ["+15551110000", "+15551110001"]);

        Assert.Equal("twilio", trunk.Name);
        SipOutboundTrunk outbound = trunk.Outbound!;
        Assert.Null(outbound.Transport);
        Assert.Same(Credentials, outbound.Credentials);
        Assert.Equal(["+15551110000", "+15551110001"], outbound.Numbers);
        Assert.Equal(PhoneNumberFormat.E164WithPlus, outbound.NumberFormat);
        Assert.Equal(1, outbound.MaxCallsPerSecond);
        Assert.Equal(SipTrunkPresets.TwilioSignalingAddresses, trunk.Inbound!.AllowedSources);
        Assert.Null(trunk.Inbound.Authentication);
        Assert.False(trunk.Inbound.TrustIdentity);
        Assert.Null(trunk.Media);
        Assert.Null(trunk.Registration);

        // The trunk is valid and its numbers are dialed as Twilio requires: sip:+E164@{name}.pstn.twilio.com.
        SipOutboundAddressing addressing = SipOutboundAddressing.Create(trunk, "+1 (555) 222-0000");
        Assert.Equal("sip:+15552220000@acme.pstn.twilio.com", addressing.RequestUri.ToString());
        Assert.Equal("+15551110000", addressing.From.Uri.User);
        _ = new SipTrunkMatcher([trunk]);
    }

    [Fact]
    public void Twilio_AcceptsCallsFromEveryEdgeAndNoOtherSource()
    {
        var matcher = new SipTrunkMatcher([SipTrunkPresets.TwilioElasticSipTrunking("twilio", "acme", null, ["+15551110000"])]);
        SipRequest invite = TrunkTestKit.Invite("sip:+15551110000@203.0.113.1", "<sip:+15552220000@acme.pstn.twilio.com>;tag=1", "<sip:+15551110000@203.0.113.1>");

        foreach (string source in new[] { "54.172.60.3", "54.244.51.0", "54.171.127.194", "35.156.191.129", "54.65.63.195", "54.169.127.128", "54.252.254.66", "177.71.206.193" })
        {
            Assert.Equal(SipTrunkMatchStatus.Matched, matcher.Match(new IPEndPoint(IPAddress.Parse(source), 5060), invite).Status);
        }

        Assert.Equal(SipTrunkMatchStatus.UnknownSource, matcher.Match(new IPEndPoint(IPAddress.Parse("54.172.60.4"), 5060), invite).Status);
    }

    [Fact]
    public void Twilio_Secure_UsesTlsOn5061_AndRequiresSrtpWithTwiliosSuites()
    {
        var media = new SipCallOptions { Ports = new HPD.Media.Transport.UdpPortRange(40000, 40100), Codecs = [RtpAudioCodec.Pcma()] };
        SipTrunk trunk = SipTrunkPresets.TwilioElasticSipTrunking("twilio", "acme", Credentials, ["+15551110000"], TwilioSipEdge.Dublin, secure: true, media);

        Assert.Equal("acme.pstn.dublin.twilio.com:5061", trunk.Outbound!.Address);
        Assert.Equal(SipTransportProtocol.Tls, trunk.Outbound.Transport);
        SipCallOptions secured = trunk.Media!;
        Assert.Equal(SipMediaEncryption.Required, secured.Encryption);
        Assert.Equal([SdesCryptoSuite.AesCm128HmacSha1_80, SdesCryptoSuite.AesCm128HmacSha1_32], secured.CryptoSuites);
        Assert.Equal(["PCMU", "PCMA"], secured.Codecs.Select(codec => codec.RtpMap.EncodingName.ToUpperInvariant()));
        Assert.Equal(media.Ports, secured.Ports);

        // Dialed as sip: with transport=tls (Twilio does not support sips:).
        SipOutboundAddressing addressing = SipOutboundAddressing.Create(trunk, "+15552220000");
        Assert.Equal("sip:+15552220000@acme.pstn.dublin.twilio.com:5061;transport=tls", addressing.RequestUri.ToString());

        SipCallOptions defaults = SipTrunkPresets.TwilioElasticSipTrunking("twilio", "acme", null, ["+15551110000"], secure: true).Media!;
        Assert.Equal(SipMediaEncryption.Required, defaults.Encryption);
    }

    [Fact]
    public void Twilio_WithMediaAndNotSecure_SetsTwiliosCodecs()
    {
        var media = new SipCallOptions { Codecs = [RtpAudioCodec.Pcma()] };
        SipCallOptions trunkMedia = SipTrunkPresets.TwilioElasticSipTrunking("twilio", "acme", null, ["+15551110000"], media: media).Media!;

        Assert.Equal(["PCMU", "PCMA"], trunkMedia.Codecs.Select(codec => codec.RtpMap.EncodingName.ToUpperInvariant()));
        Assert.Equal(SipMediaEncryption.Off, trunkMedia.Encryption);
    }

    [Theory]
    [InlineData("")]
    [InlineData("acme.pstn.twilio.com")]
    [InlineData("bad name")]
    public void Twilio_RefusesATerminationNameThatIsNotALabel(string terminationName)
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => SipTrunkPresets.TwilioElasticSipTrunking("twilio", terminationName, null, ["+15551110000"]));
        Assert.Equal("terminationName", error.ParamName);
    }

    [Fact]
    public void Twilio_NeedsACallerId_AndADefinedEdge()
    {
        Assert.Throws<ArgumentException>(() => SipTrunkPresets.TwilioElasticSipTrunking("twilio", "acme", null, []));
        Assert.Throws<ArgumentOutOfRangeException>(() => SipTrunkPresets.TwilioElasticSipTrunking("twilio", "acme", null, ["+15551110000"], (TwilioSipEdge)99));
    }

    [Fact]
    public void Telnyx_SetsTheDocumentedOutboundRules()
    {
        SipTrunk trunk = SipTrunkPresets.Telnyx("telnyx", Credentials, ["+15551110000"]);

        SipOutboundTrunk outbound = trunk.Outbound!;
        Assert.Equal("sip.telnyx.com", outbound.Address);
        Assert.Null(outbound.Transport);
        Assert.Same(Credentials, outbound.Credentials);
        Assert.Equal(PhoneNumberFormat.E164WithPlus, outbound.NumberFormat);
        Assert.Equal(20, outbound.MaxCallsPerSecond);
        Assert.Equal("acme-user", outbound.Headers["X-Telnyx-Username"]);
        Assert.Null(trunk.Registration);
        Assert.Null(trunk.Media);

        SipOutboundAddressing addressing = SipOutboundAddressing.Create(trunk, "+15552220000");
        Assert.Equal("sip:+15552220000@sip.telnyx.com", addressing.RequestUri.ToString());
        Assert.Contains(addressing.Headers, header => header.Name == "X-Telnyx-Username" && header.Value == "acme-user");
        _ = new SipTrunkMatcher([trunk]);
    }

    [Fact]
    public void Telnyx_Register_AddsTheRegistrationAtTheRegionsProxy()
    {
        var media = new SipCallOptions();
        SipTrunk trunk = SipTrunkPresets.Telnyx("telnyx", Credentials, [], TelnyxRegion.Europe, register: true, media);

        SipTrunkRegistration registration = trunk.Registration!;
        Assert.Equal("sip:sip.telnyx.eu", registration.Registrar.ToString());
        Assert.Equal("sip:acme-user@sip.telnyx.eu", registration.AddressOfRecord.Uri.ToString());
        Assert.Same(Credentials, registration.Credentials);
        Assert.Same(media, trunk.Media);
        _ = new SipTrunkMatcher([trunk]);
    }

    [Fact]
    public void Presets_AreOverriddenWithWith()
    {
        SipTrunk trunk = SipTrunkPresets.TwilioElasticSipTrunking("twilio", "acme", null, ["+15551110000"]);
        SipTrunk raised = trunk with
        {
            Outbound = trunk.Outbound! with { MaxCallsPerSecond = 5 },
            Inbound = trunk.Inbound! with { AllowedSources = [SipAddressRange.Parse("198.51.100.0/24")] }
        };

        Assert.Equal(5, raised.Outbound!.MaxCallsPerSecond);
        Assert.Equal("198.51.100.0/24", Assert.Single(raised.Inbound!.AllowedSources).ToString());
        Assert.Equal(8, SipTrunkPresets.TwilioSignalingAddresses.Count);
    }

    [Fact]
    public void TwoPresets_LiveTogetherInOneEndpoint()
    {
        var matcher = new SipTrunkMatcher(
        [
            SipTrunkPresets.TwilioElasticSipTrunking("twilio", "acme", null, ["+15551110000"]),
            SipTrunkPresets.Telnyx("telnyx", Credentials, ["+15551110001"], register: true)
        ]);

        Assert.Equal(2, matcher.Trunks.Count);
    }
}
