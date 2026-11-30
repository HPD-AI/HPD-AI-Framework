#nullable enable

using System.Net;
using HPD.Audio.Calls;
using HPD.Audio.Resampling;
using HPD.Audio.Rtp;
using HPD.Audio.Sip;
using HPD.Media.Sdes;
using HPD.Media.Sip;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace HPD.RealtimeMedia.Hosting.Tests;

/// <summary><see cref="SipSettings"/> to <see cref="SipEndpointOptions"/>: every key, the presets and their overrides, and errors that name the key.</summary>
public sealed class SipConfigurationTests
{
    [Fact]
    public void EveryEndpointKey_MapsToItsOption()
    {
        SipConfiguration mapped = Map(new()
        {
            ["Sip:Name"] = "trunks",
            ["Sip:Listen"] = "0.0.0.0:5070",
            ["Sip:Transports:0"] = "udp",
            ["Sip:Transports:1"] = "Tcp",
            ["Sip:PublicAddress"] = "198.51.100.7",
            ["Sip:AcceptCallsWithoutTrunk"] = "true",
            ["Sip:RingingTimeout"] = "00:00:45",
            ["Sip:MaxCallDuration"] = "01:00:00",
            ["Sip:DecisionTimeout"] = "00:00:05",
            ["Sip:DigestRealm"] = "acme",
            ["Sip:DigestKey"] = Convert.ToBase64String(new byte[32]),
            ["Sip:LogCallerIdentity"] = "true",
            ["Sip:AuthenticationLimits:MaxFailures"] = "8",
            ["Sip:AuthenticationLimits:Window"] = "00:01:00",
            ["Sip:AuthenticationLimits:MaxSources"] = "100",
            ["Sip:Media:Ports"] = "10000-20000",
            ["Sip:Media:BindAddress"] = "10.0.0.5",
            ["Sip:Media:AdvertisedAddress"] = "198.51.100.7",
            ["Sip:Media:Codecs:0"] = "PCMA",
            ["Sip:Media:Codecs:1"] = "pcmu",
            ["Sip:Media:Codecs:2"] = "L16",
            ["Sip:Media:Codecs:3"] = "Opus",
            ["Sip:Media:RtcpInterval"] = "00:00:02",
            ["Sip:Media:TelephoneEvents"] = "false",
            ["Sip:Media:DetectInBandDtmf"] = "true",
            ["Sip:Media:InboundFrameCapacity"] = "25",
            ["Sip:Media:ResamplerQuality"] = "LowLatency",
            ["Sip:Media:JitterBuffer:MinDelay"] = "00:00:00.040",
            ["Sip:Media:JitterBuffer:MaxDelay"] = "00:00:00.300",
            ["Sip:Media:JitterBuffer:InitialDelay"] = "00:00:00.080",
            ["Sip:Media:JitterBuffer:Adaptive"] = "false",
            ["Sip:Media:JitterBuffer:IdleTimeout"] = "00:00:01",
            ["Sip:Media:Encryption"] = "BestEffort",
            ["Sip:Media:CryptoSuites:0"] = "AesCm128HmacSha1_32",
            ["Sip:Media:AllowKeysOverInsecureSignaling"] = "true",
            ["Sip:Media:PacketTime"] = "00:00:00.030",
            ["Sip:Media:ComfortNoise"] = "true",
            ["Sip:Media:HoldStyle"] = "Inactive",
            ["Sip:Media:IdleFill"] = "None",
            ["Sip:Media:MaxCallDuration"] = "00:30:00",
            ["Sip:Media:ReceiveInfoDtmf"] = "false",
            ["Sip:Media:FollowRedirects"] = "false"
        });

        SipEndpointOptions options = mapped.Options;
        Assert.Equal("trunks", options.Name);
        Assert.Equal([SipTransportProtocol.Udp, SipTransportProtocol.Tcp], options.Listeners.Select(listener => listener.Protocol));
        Assert.All(options.Listeners, listener => Assert.Equal(new IPEndPoint(IPAddress.Any, 5070), listener.EndPoint));
        Assert.Equal("198.51.100.7", options.PublicAddress);
        Assert.True(options.AcceptCallsWithoutTrunk);
        Assert.Equal(TimeSpan.FromSeconds(45), options.RingingTimeout);
        Assert.Equal(TimeSpan.FromHours(1), options.MaxCallDuration);
        Assert.Equal(TimeSpan.FromSeconds(5), options.DecisionTimeout);
        Assert.Equal("acme", options.DigestRealm);
        Assert.Equal(32, options.DigestKey!.Value.Length);
        Assert.True(options.LogCallerIdentity);
        Assert.Equal(new SipAuthenticationLimits { MaxFailures = 8, Window = TimeSpan.FromMinutes(1), MaxSources = 100 }, options.AuthenticationLimits);

        SipAudioCallOptions media = options.Calls;
        Assert.Equal((10000, 20000), (media.Ports!.First, media.Ports.Last));
        Assert.Equal(IPAddress.Parse("10.0.0.5"), media.BindAddress);
        Assert.Equal(IPAddress.Parse("198.51.100.7"), media.AdvertisedAddress);
        Assert.Equal(["PCMA", "PCMU", "L16", "opus"], media.Codecs.Select(codec => codec.RtpMap.EncodingName));
        Assert.Equal(TimeSpan.FromSeconds(2), media.RtcpInterval);
        Assert.False(media.TelephoneEvents);
        Assert.True(media.DetectInBandDtmf);
        Assert.Equal(25, media.InboundFrameCapacity);
        Assert.Equal(AudioResamplerQuality.LowLatency, media.ResamplerQuality);
        Assert.Equal(TimeSpan.FromMilliseconds(40), media.JitterBuffer!.MinDelay);
        Assert.Equal(TimeSpan.FromMilliseconds(300), media.JitterBuffer.MaxDelay);
        Assert.Equal(TimeSpan.FromMilliseconds(80), media.JitterBuffer.InitialDelay);
        Assert.False(media.JitterBuffer.Adaptive);
        Assert.Equal(TimeSpan.FromSeconds(1), media.JitterBuffer.IdleTimeout);
        Assert.Equal(SipMediaEncryption.BestEffort, media.Encryption);
        Assert.Equal([SdesCryptoSuite.AesCm128HmacSha1_32], media.CryptoSuites);
        Assert.True(media.AllowKeysOverInsecureSignaling);
        Assert.Equal(TimeSpan.FromMilliseconds(30), media.PacketTime);
        Assert.True(media.ComfortNoise);
        Assert.Equal(SipHoldStyle.Inactive, media.HoldStyle);
        Assert.Equal(RtpIdleFill.None, media.IdleFill);
        Assert.Equal(TimeSpan.FromMinutes(30), media.MaxCallDuration);
        Assert.False(media.ReceiveInfoDtmf);
        Assert.False(media.FollowRedirects);
        Assert.Empty(options.Trunks);
        Assert.Empty(mapped.Pings);
    }

    [Fact]
    public void Defaults_ListenOnUdpAndTcpOn5060_WithTheDefaultSipMedia()
    {
        SipEndpointOptions options = Map(new() { ["Sip:Name"] = "sip" }).Options;

        Assert.Equal([SipTransportProtocol.Udp, SipTransportProtocol.Tcp], options.Listeners.Select(listener => listener.Protocol));
        Assert.All(options.Listeners, listener => Assert.Equal(new IPEndPoint(IPAddress.Any, 5060), listener.EndPoint));
        Assert.Equal(SipEndpointOptions.DefaultName, options.Name);
        Assert.Equal(["PCMU", "PCMA"], options.Calls.Codecs.Select(codec => codec.RtpMap.EncodingName));
        Assert.Equal(TimeSpan.FromSeconds(60), options.RingingTimeout);
        Assert.Null(options.DigestKey);
        Assert.False(options.AcceptCallsWithoutTrunk);
    }

    [Fact]
    public void Listen_WithAnAddressAlone_UsesPort5060()
    {
        SipEndpointOptions options = Map(new() { ["Sip:Listen"] = "10.1.2.3" }).Options;
        Assert.All(options.Listeners, listener => Assert.Equal(new IPEndPoint(IPAddress.Parse("10.1.2.3"), 5060), listener.EndPoint));
    }

    [Fact]
    public void Tls_NeedsACertificate_AndListensOn5061()
    {
        string certificate = Path.GetTempFileName();
        try
        {
            SipConfiguration mapped = SipSettingsMapper.Map(
                Bind(new()
                {
                    ["Sip:Transports:0"] = "Udp",
                    ["Sip:Transports:1"] = "Tls",
                    ["Sip:Tls:CertificatePath"] = certificate,
                    ["Sip:Tls:RequireClientCertificate"] = "true"
                }),
                "Sip",
                loadFiles: false);
            SipListenerOptions tls = mapped.Options.Listeners.Single(listener => listener.Protocol == SipTransportProtocol.Tls);
            Assert.Equal(5061, tls.EndPoint.Port);
            Assert.True(tls.Tls!.RequireClientCertificate);
        }
        finally
        {
            File.Delete(certificate);
        }

        AssertError(new() { ["Sip:Transports:0"] = "Tls" }, "Sip:Tls:CertificatePath:");
        AssertError(new() { ["Sip:Transports:0"] = "Tls", ["Sip:Tls:CertificatePath"] = "/no/such/file.pem" }, "Sip:Tls:CertificatePath: the file '/no/such/file.pem' does not exist.");
        AssertError(new() { ["Sip:TlsPort"] = "5071" }, "Sip:Transports: TLS settings are given");
    }

    [Fact]
    public void EveryTrunkKey_MapsToItsTrunkPart()
    {
        SipConfiguration mapped = Map(new()
        {
            ["Sip:Trunks:0:Name"] = "pbx",
            ["Sip:Trunks:0:Address"] = "pbx.example.com:5080",
            ["Sip:Trunks:0:Transport"] = "Tcp",
            ["Sip:Trunks:0:UserName"] = "acme",
            ["Sip:Trunks:0:Password"] = "s3cret",
            ["Sip:Trunks:0:Realm"] = "pbx.example.com",
            ["Sip:Trunks:0:Numbers:0"] = "+15550001111",
            ["Sip:Trunks:0:NumberFormat"] = "E164",
            ["Sip:Trunks:0:FromHost"] = "acme.example.com",
            ["Sip:Trunks:0:UserEqualsPhone"] = "true",
            ["Sip:Trunks:0:OutboundProxy:0"] = "sip:proxy.example.com;lr",
            ["Sip:Trunks:0:Headers:X-Customer"] = "42",
            ["Sip:Trunks:0:MaxConcurrentCalls"] = "10",
            ["Sip:Trunks:0:MaxCallsPerSecond"] = "2.5",
            ["Sip:Trunks:0:CallsPerSecondWait"] = "00:00:03",
            ["Sip:Trunks:0:AllowedSources:0"] = "203.0.113.0/24",
            ["Sip:Trunks:0:AllowedSources:1"] = "198.51.100.9",
            ["Sip:Trunks:0:InboundNumbers:0"] = "+15550002222",
            ["Sip:Trunks:0:AllowedCallers:0"] = "+15550003333",
            ["Sip:Trunks:0:Authentication:UserName"] = "provider",
            ["Sip:Trunks:0:Authentication:Password"] = "inbound-secret",
            ["Sip:Trunks:0:Authentication:Realm"] = "acme",
            ["Sip:Trunks:0:TrustIdentity"] = "true",
            ["Sip:Trunks:0:Registrar"] = "sip:pbx.example.com",
            ["Sip:Trunks:0:AddressOfRecord"] = "sip:1001@pbx.example.com",
            ["Sip:Trunks:0:RegistrationExpires"] = "00:05:00",
            ["Sip:Trunks:0:DefaultCountryCode"] = "1",
            ["Sip:Trunks:0:Media:Codecs:0"] = "PCMA",
            ["Sip:Trunks:0:OptionsPing:Interval"] = "00:00:15",
            ["Sip:Trunks:0:OptionsPing:Timeout"] = "00:00:02",
            ["Sip:Trunks:0:OptionsPing:FailureThreshold"] = "2",
            ["Sip:Trunks:0:OptionsPing:RecoveryThreshold"] = "3"
        });

        SipTrunk trunk = Assert.Single(mapped.Options.Trunks);
        Assert.Equal("pbx", trunk.Name);
        SipOutboundTrunk outbound = trunk.Outbound!;
        Assert.Equal("pbx.example.com:5080", outbound.Address);
        Assert.Equal(SipTransportProtocol.Tcp, outbound.Transport);
        Assert.Equal(("acme", "s3cret", "pbx.example.com"), (outbound.Credentials!.UserName, outbound.Credentials.Password, outbound.Credentials.Realm));
        Assert.Equal(["+15550001111"], outbound.Numbers);
        Assert.Equal(PhoneNumberFormat.E164, outbound.NumberFormat);
        Assert.Equal("acme.example.com", outbound.FromHost);
        Assert.True(outbound.UserEqualsPhone);
        Assert.Equal("proxy.example.com", Assert.Single(outbound.OutboundProxy).Host);
        Assert.Equal("42", outbound.Headers["X-Customer"]);
        Assert.Equal(10, outbound.MaxConcurrentCalls);
        Assert.Equal(2.5, outbound.MaxCallsPerSecond);
        Assert.Equal(TimeSpan.FromSeconds(3), outbound.CallsPerSecondWait);

        SipInboundTrunk inbound = trunk.Inbound!;
        Assert.Equal([SipAddressRange.Parse("203.0.113.0/24"), SipAddressRange.Parse("198.51.100.9")], inbound.AllowedSources);
        Assert.Equal(["+15550002222"], inbound.Numbers);
        Assert.Equal(["+15550003333"], inbound.AllowedCallers);
        Assert.Equal(("provider", "inbound-secret"), (inbound.Authentication!.UserName, inbound.Authentication.Password));
        Assert.True(inbound.TrustIdentity);
        Assert.Equal("acme", inbound.Realm);

        SipTrunkRegistration registration = trunk.Registration!;
        Assert.Equal("pbx.example.com", registration.Registrar.Host);
        Assert.Equal("1001", registration.AddressOfRecord.Uri.User);
        Assert.Equal("acme", registration.Credentials.UserName);
        Assert.Equal(TimeSpan.FromMinutes(5), registration.Expires);
        Assert.Equal("1", trunk.DefaultCountryCode);
        Assert.Equal(["PCMA"], trunk.Media!.Codecs.Select(codec => codec.RtpMap.EncodingName));

        SipTrunkPing ping = Assert.Single(mapped.Pings);
        Assert.Equal("pbx", ping.Trunk);
        Assert.Equal("pbx.example.com", ping.Options.Target.Host);
        Assert.Equal(5080, ping.Options.Target.Port);
        Assert.Equal(TimeSpan.FromSeconds(15), ping.Options.Interval);
        Assert.Equal(TimeSpan.FromSeconds(2), ping.Options.Timeout);
        Assert.Equal(2, ping.Options.FailureThreshold);
        Assert.Equal(3, ping.Options.RecoveryThreshold);
        Assert.Equal(SipTransportProtocol.Tcp, ping.Options.Transport);
        Assert.Equal("acme", ping.Options.Credentials!.UserName);
    }

    [Fact]
    public void TheDesignSample_TelnyxPreset_BuildsTheTelnyxTrunk()
    {
        // Design section 3.2, verbatim.
        SipConfiguration mapped = Map(new()
        {
            ["Sip:Listen"] = "0.0.0.0:5060",
            ["Sip:Transports:0"] = "Udp",
            ["Sip:Transports:1"] = "Tcp",
            ["Sip:PublicAddress"] = "198.51.100.7",
            ["Sip:Media:Ports"] = "10000-20000",
            ["Sip:Trunks:0:Name"] = "telnyx",
            ["Sip:Trunks:0:Preset"] = "Telnyx",
            ["Sip:Trunks:0:UserName"] = "acme",
            ["Sip:Trunks:0:Password"] = "...",
            ["Sip:Trunks:0:Numbers:0"] = "+15557654321"
        });

        SipTrunk expected = SipTrunkPresets.Telnyx("telnyx", new SipCredentials { UserName = "acme", Password = "..." }, ["+15557654321"]);
        SipTrunk trunk = Assert.Single(mapped.Options.Trunks);
        Assert.Equal(expected.Outbound!.Address, trunk.Outbound!.Address);
        Assert.Equal(expected.Outbound.MaxCallsPerSecond, trunk.Outbound.MaxCallsPerSecond);
        Assert.Equal(expected.Outbound.NumberFormat, trunk.Outbound.NumberFormat);
        Assert.Equal(expected.Outbound.Headers, trunk.Outbound.Headers);
        Assert.Equal(["+15557654321"], trunk.Outbound.Numbers);
        Assert.Equal(expected.Inbound!.AllowedSources, trunk.Inbound!.AllowedSources);
        Assert.Null(trunk.Registration);
        Assert.Null(trunk.Media);
        Assert.Equal("198.51.100.7", mapped.Options.PublicAddress);

        // The trunk is valid for an endpoint.
        _ = new SipEndpoint(new AudioCallHost((_, _) => Task.CompletedTask), mapped.Options);
    }

    [Fact]
    public void TelnyxPreset_RegionAndRegistration()
    {
        SipTrunk trunk = Assert.Single(Map(new()
        {
            ["Sip:Trunks:0:Name"] = "telnyx",
            ["Sip:Trunks:0:Preset"] = "telnyx",
            ["Sip:Trunks:0:UserName"] = "acme",
            ["Sip:Trunks:0:Password"] = "pw",
            ["Sip:Trunks:0:Region"] = "Europe",
            ["Sip:Trunks:0:Register"] = "true"
        }).Options.Trunks);

        Assert.Equal("sip.telnyx.eu", trunk.Outbound!.Address);
        Assert.Equal(SipTrunkPresets.TelnyxSignalingAddresses(TelnyxRegion.Europe), trunk.Inbound!.AllowedSources);
        Assert.Equal("sip.telnyx.eu", trunk.Registration!.Registrar.Host);
    }

    [Fact]
    public void TwilioPreset_BuildsTheElasticSipTrunk_WithEdgeAndSecureTrunking()
    {
        SipTrunk trunk = Assert.Single(Map(new()
        {
            ["Sip:Trunks:0:Name"] = "twilio",
            ["Sip:Trunks:0:Preset"] = "Twilio",
            ["Sip:Trunks:0:TerminationName"] = "acme",
            ["Sip:Trunks:0:Edge"] = "Dublin",
            ["Sip:Trunks:0:Secure"] = "true",
            ["Sip:Trunks:0:Numbers:0"] = "+15550001111"
        }).Options.Trunks);

        Assert.Equal("acme.pstn.dublin.twilio.com:5061", trunk.Outbound!.Address);
        Assert.Equal(SipTransportProtocol.Tls, trunk.Outbound.Transport);
        Assert.Equal(1, trunk.Outbound.MaxCallsPerSecond);
        Assert.Equal(SipTrunkPresets.TwilioSignalingAddresses, trunk.Inbound!.AllowedSources);
        Assert.Equal(SipMediaEncryption.Required, trunk.Media!.Encryption);
        Assert.Equal(["PCMU", "PCMA"], trunk.Media.Codecs.Select(codec => codec.RtpMap.EncodingName));
    }

    [Fact]
    public void ExplicitKeys_OverrideThePresetsValues()
    {
        SipTrunk trunk = Assert.Single(Map(new()
        {
            ["Sip:Media:Ports"] = "10000-10100",
            ["Sip:Trunks:0:Name"] = "twilio",
            ["Sip:Trunks:0:Preset"] = "Twilio",
            ["Sip:Trunks:0:TerminationName"] = "acme",
            ["Sip:Trunks:0:Numbers:0"] = "+15550001111",
            ["Sip:Trunks:0:MaxCallsPerSecond"] = "5",
            ["Sip:Trunks:0:NumberFormat"] = "AsDialed",
            ["Sip:Trunks:0:Address"] = "acme.pstn.ashburn.twilio.com",
            ["Sip:Trunks:0:AllowedSources:0"] = "192.0.2.0/24",
            ["Sip:Trunks:0:Headers:X-Extra"] = "1",
            ["Sip:Trunks:0:Media:Codecs:0"] = "PCMA"
        }).Options.Trunks);

        Assert.Equal(5, trunk.Outbound!.MaxCallsPerSecond);
        Assert.Equal(PhoneNumberFormat.AsDialed, trunk.Outbound.NumberFormat);
        Assert.Equal("acme.pstn.ashburn.twilio.com", trunk.Outbound.Address);
        Assert.Equal([SipAddressRange.Parse("192.0.2.0/24")], trunk.Inbound!.AllowedSources);
        Assert.Equal("1", trunk.Outbound.Headers["X-Extra"]);
        Assert.Equal(["PCMA"], trunk.Media!.Codecs.Select(codec => codec.RtpMap.EncodingName));

        // The preset built its media on the endpoint's, so the endpoint's port range carries over.
        Assert.Equal(10000, trunk.Media.Ports!.First);
    }

    [Theory]
    [InlineData("Sip:Listen", "0.0.0.0:99999", "Sip:Listen: '0.0.0.0:99999' is not an address and port")]
    [InlineData("Sip:Transports:0", "Sctp", "Sip:Transports:0: 'Sctp' is not one of Udp, Tcp, Tls.")]
    [InlineData("Sip:Transports:0", "2", "Sip:Transports:0: '2' is not one of")]
    [InlineData("Sip:AcceptCallsWithoutTrunk", "yes", "Sip:AcceptCallsWithoutTrunk: 'yes' is not true or false.")]
    [InlineData("Sip:RingingTimeout", "0", "Sip:RingingTimeout: '0' must be a positive duration.")]
    [InlineData("Sip:RingingTimeout", "soon", "Sip:RingingTimeout: 'soon' is not a duration")]
    [InlineData("Sip:DecisionTimeout", "00:01:00", "Sip:DecisionTimeout: must be at most")]
    [InlineData("Sip:Media:Ports", "20000-10000", "Sip:Media:Ports: '20000-10000' is not a port range")]
    [InlineData("Sip:Media:BindAddress", "10.0.0.300", "Sip:Media:BindAddress: '10.0.0.300' is not an IP address.")]
    [InlineData("Sip:Media:Codecs:0", "G729", "Sip:Media:Codecs:0: 'G729' is not a codec")]
    [InlineData("Sip:Media:Encryption", "Always", "Sip:Media:Encryption: 'Always' is not one of Off, BestEffort, Required.")]
    [InlineData("Sip:Media:JitterBuffer:MinDelay", "-00:00:01", "Sip:Media:JitterBuffer:MinDelay:")]
    [InlineData("Sip:AuthenticationLimits:MaxFailures", "0", "Sip:AuthenticationLimits:MaxFailures: 0 is not from 1 to")]
    public void BadEndpointValues_AreReportedWithTheirKey(string key, string value, string message) =>
        AssertError(new() { [key] = value }, message);

    [Theory]
    [InlineData("AllowedSources:1", "10.0.0.300/24", "Sip:Trunks:0:AllowedSources:1: '10.0.0.300/24' is not an address range.")]
    [InlineData("Transport", "Ws", "Sip:Trunks:0:Transport: 'Ws' is not one of Udp, Tcp, Tls.")]
    [InlineData("MaxCallsPerSecond", "-1", "Sip:Trunks:0:MaxCallsPerSecond: -1 must be positive.")]
    [InlineData("MaxConcurrentCalls", "ten", "Sip:Trunks:0:MaxConcurrentCalls: 'ten' is not a whole number.")]
    [InlineData("OutboundProxy:0", "not a uri", "Sip:Trunks:0:OutboundProxy:0: 'not a uri' is not a SIP URI")]
    [InlineData("DefaultCountryCode", "+1", "Sip:Trunks:0:DefaultCountryCode: '+1' is not a country code")]
    [InlineData("Preset", "Vonage", "Sip:Trunks:0:Preset: 'Vonage' is not a preset; use Twilio or Telnyx.")]
    [InlineData("Edge", "Dublin", "Sip:Trunks:0:Edge: this key belongs to a preset")]
    [InlineData("NumberFormat", "International", "Sip:Trunks:0:NumberFormat: 'International' is not one of E164WithPlus, E164, AsDialed.")]
    public void BadTrunkValues_AreReportedWithTheirKey(string key, string value, string message) =>
        AssertError(new()
        {
            ["Sip:Trunks:0:Name"] = "pbx",
            ["Sip:Trunks:0:Address"] = "pbx.example.com",
            ["Sip:Trunks:0:AllowedSources:0"] = "10.0.0.0/8",
            ["Sip:Trunks:0:" + key] = value
        }, message);

    [Fact]
    public void IncompleteTrunks_AreReportedWithTheirKey()
    {
        AssertError(new() { ["Sip:Trunks:0:Address"] = "pbx.example.com" }, "Sip:Trunks:0:Name: every trunk needs a name.");
        AssertError(new() { ["Sip:Trunks:0:Name"] = "empty" }, "Sip:Trunks:0: trunk 'empty' has no Address");
        AssertError(new() { ["Sip:Trunks:0:Name"] = "pbx", ["Sip:Trunks:0:Numbers:0"] = "+15550001111" }, "Sip:Trunks:0:Address: the trunk sets outbound keys");
        AssertError(new() { ["Sip:Trunks:0:Name"] = "pbx", ["Sip:Trunks:0:Address"] = "pbx", ["Sip:Trunks:0:UserName"] = "acme" }, "Sip:Trunks:0:Password: the user 'acme' has no password.");
        AssertError(new() { ["Sip:Trunks:0:Name"] = "pbx", ["Sip:Trunks:0:Registrar"] = "sip:pbx" }, "Sip:Trunks:0:UserName: a registration needs");
        AssertError(new() { ["Sip:Trunks:0:Name"] = "t", ["Sip:Trunks:0:Preset"] = "Twilio", ["Sip:Trunks:0:Numbers:0"] = "+15550001111" }, "Sip:Trunks:0:TerminationName: the Twilio preset needs");
        AssertError(new() { ["Sip:Trunks:0:Name"] = "t", ["Sip:Trunks:0:Preset"] = "Twilio", ["Sip:Trunks:0:TerminationName"] = "acme" }, "Sip:Trunks:0:Numbers: Twilio accepts only");
        AssertError(new() { ["Sip:Trunks:0:Name"] = "t", ["Sip:Trunks:0:Preset"] = "Telnyx" }, "Sip:Trunks:0:UserName: the Telnyx preset needs");
        AssertError(new() { ["Sip:Trunks:0:Name"] = "t", ["Sip:Trunks:0:Preset"] = "Telnyx", ["Sip:Trunks:0:UserName"] = "a", ["Sip:Trunks:0:Password"] = "b", ["Sip:Trunks:0:TerminationName"] = "x" }, "Sip:Trunks:0:TerminationName: this key does not apply to the Telnyx preset.");
        AssertError(new()
        {
            ["Sip:Trunks:0:Name"] = "pbx",
            ["Sip:Trunks:0:Address"] = "a",
            ["Sip:Trunks:1:Name"] = "PBX",
            ["Sip:Trunks:1:Address"] = "b"
        }, "Sip:Trunks:1:Name: another trunk is already named 'PBX'.");
        AssertError(new() { ["Sip:Trunks:0:Name"] = "pbx", ["Sip:Trunks:0:AllowedSources:0"] = "10.0.0.0/8", ["Sip:Trunks:0:OptionsPing:Interval"] = "00:00:10" }, "Sip:Trunks:0:OptionsPing: trunk 'pbx' has no outbound address to ping.");
    }

    [Fact]
    public void Secrets_NeverAppearInErrors()
    {
        const string Secret = "c2hvcnQ="; // "short": valid base64, too few bytes.
        ArgumentException tooShort = Assert.Throws<ArgumentException>(() => Map(new() { ["Sip:DigestKey"] = Secret }));
        Assert.StartsWith("Sip:DigestKey: the value holds 5 bytes", tooShort.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(Secret, tooShort.Message, StringComparison.Ordinal);

        ArgumentException notBase64 = Assert.Throws<ArgumentException>(() => Map(new() { ["Sip:DigestKey"] = "not*base64*secret" }));
        Assert.DoesNotContain("not*base64*secret", notBase64.Message, StringComparison.Ordinal);

        ArgumentException noUser = Assert.Throws<ArgumentException>(() => Map(new() { ["Sip:Trunks:0:Name"] = "pbx", ["Sip:Trunks:0:Address"] = "pbx", ["Sip:Trunks:0:Password"] = "hunter2" }));
        Assert.DoesNotContain("hunter2", noUser.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvalidConfiguration_FailsTheHostStart_NamingTheKey()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Sip:Trunks:0:Name"] = "pbx",
            ["Sip:Trunks:0:AllowedSources:0"] = "10.0.0.0/8",
            ["Sip:Trunks:0:AllowedSources:1"] = "10.0.0.300/24"
        });
        builder.Services.AddAudioCalls((_, _) => Task.CompletedTask).AddSip(builder.Configuration.GetSection("Sip"));
        using IHost host = builder.Build();

        OptionsValidationException failure = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        Assert.Contains("Sip:Trunks:0:AllowedSources:1: '10.0.0.300/24' is not an address range.", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OptionsTheEndpointRefuses_FailTheHostStart_NamingTheSection()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Pbx:PublicAddress"] = "198.51.100.7", ["Pbx:Media:AdvertisedAddress"] = "203.0.113.1" });
        builder.Services.AddAudioCalls((_, _) => Task.CompletedTask).AddSip(builder.Configuration.GetSection("Pbx"));
        using IHost host = builder.Build();

        ArgumentException failure = await Assert.ThrowsAsync<ArgumentException>(() => host.StartAsync());
        Assert.StartsWith("Pbx: ", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Configure_ReceivesTheBuiltOptions_AndItsResultIsUsed()
    {
        HostApplicationBuilder builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Sip:Name"] = "configured", ["Sip:Listen"] = "127.0.0.1:0", ["Sip:Transports:0"] = "Udp" });
        SipEndpointOptions? received = null;
        builder.Services.AddAudioCalls((_, _) => Task.CompletedTask).AddSip(builder.Configuration.GetSection("Sip"), options =>
        {
            received = options;
            return options with { Name = "changed", RingingTimeout = TimeSpan.FromSeconds(7) };
        });
        using IHost host = builder.Build();

        SipEndpoint endpoint = host.Services.GetRequiredService<SipEndpoint>();
        Assert.Equal("configured", received!.Name);
        Assert.Equal("changed", endpoint.Name);
        Assert.Same(endpoint, host.Services.GetRequiredKeyedService<SipEndpoint>("changed"));
    }

    private static SipSettings Bind(Dictionary<string, string?> values)
    {
        IConfigurationRoot configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var settings = new SipSettings();
        configuration.GetSection("Sip").Bind(settings);
        return settings;
    }

    private static SipConfiguration Map(Dictionary<string, string?> values) => SipSettingsMapper.Map(Bind(values), "Sip");

    private static void AssertError(Dictionary<string, string?> values, string message)
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => Map(values));
        Assert.StartsWith(message, error.Message, StringComparison.Ordinal);
        Assert.Null(error.ParamName);
    }
}
