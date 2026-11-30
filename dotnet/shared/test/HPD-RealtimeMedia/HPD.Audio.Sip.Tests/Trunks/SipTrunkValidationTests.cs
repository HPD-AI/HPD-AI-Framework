#nullable enable

using HPD.Audio.Calls;
using HPD.Media.Sip;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;

namespace HPD.Audio.Sip.Tests.Trunks;

public sealed class SipTrunkValidationTests
{
    private static readonly SipCredentials Credentials = new() { UserName = "trunk-user", Password = "s3cret" };

    private static SipTrunk Outbound(SipOutboundTrunk outbound) => new() { Name = "out", Outbound = outbound };

    private static SipTrunk Inbound(SipInboundTrunk inbound) => new() { Name = "in", Inbound = inbound };

    private static SipTrunkRegistration Registration() => new()
    {
        Registrar = SipUri.Parse("sip:pbx.example.com"),
        AddressOfRecord = SipNameAddress.Parse("<sip:1001@pbx.example.com>"),
        Credentials = Credentials
    };

    [Fact]
    public void Defaults_MatchTheDesign()
    {
        var outbound = new SipOutboundTrunk { Address = "acme.pstn.twilio.com" };
        Assert.Null(outbound.Transport);
        Assert.Equal(PhoneNumberFormat.E164WithPlus, outbound.NumberFormat);
        Assert.False(outbound.UserEqualsPhone);
        Assert.Empty(outbound.Numbers);
        Assert.Empty(outbound.Headers);
        Assert.Empty(outbound.OutboundProxy);
        Assert.Null(outbound.MaxConcurrentCalls);
        Assert.Null(outbound.MaxCallsPerSecond);
        Assert.Equal(TimeSpan.FromSeconds(10), outbound.CallsPerSecondWait);

        var inbound = new SipInboundTrunk();
        Assert.Empty(inbound.AllowedSources);
        Assert.Empty(inbound.Numbers);
        Assert.Empty(inbound.AllowedCallers);
        Assert.False(inbound.TrustIdentity);
        Assert.Null(inbound.Authentication);

        Assert.Equal(TimeSpan.FromMinutes(10), Registration().Expires);
    }

    [Fact]
    public void Validate_AcceptsProviderConfigurations()
    {
        new SipTrunk
        {
            Name = "twilio",
            Inbound = new SipInboundTrunk
            {
                AllowedSources = [SipAddressRange.Parse("54.172.60.0/30"), SipAddressRange.Parse("54.244.51.0/30")],
                Numbers = ["+15551234567"],
                TrustIdentity = true
            },
            Outbound = new SipOutboundTrunk
            {
                Address = "acme.pstn.twilio.com",
                Transport = SipTransportProtocol.Tls,
                Credentials = Credentials,
                Numbers = ["+15551234567"],
                MaxCallsPerSecond = 1,
                Headers = new Dictionary<string, string> { ["X-Customer"] = "42" }
            }
        }.Validate();

        new SipTrunk
        {
            Name = "telnyx",
            Registration = Registration(),
            Outbound = new SipOutboundTrunk { Address = "sip.telnyx.com:5061", NumberFormat = PhoneNumberFormat.E164 }
        }.Validate();

        new SipTrunk { Name = "ipv6", Outbound = new SipOutboundTrunk { Address = "[2001:db8::10]:5060" } }.Validate();
        new SipTrunk { Name = "ipv6-bare", Outbound = new SipOutboundTrunk { Address = "2001:db8::10" } }.Validate();
        new SipTrunk { Name = "uk", DefaultCountryCode = "44", Inbound = new SipInboundTrunk { Numbers = ["020 7946 0958"] } }.Validate();
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(" padded")]
    [InlineData("tab\tname")]
    public void Validate_RefusesBadNames(string name)
    {
        var trunk = new SipTrunk { Name = name, Outbound = new SipOutboundTrunk { Address = "example.com" } };

        Assert.Throws<ArgumentException>(trunk.Validate);
    }

    [Fact]
    public void Validate_RefusesAnEmptyTrunk()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(new SipTrunk { Name = "empty" }.Validate);
        Assert.Contains("no Inbound, Outbound, or Registration", error.Message);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("+1")]
    [InlineData("1234")]
    public void Validate_RefusesBadCountryCodes(string code)
    {
        var trunk = new SipTrunk { Name = "cc", DefaultCountryCode = code, Outbound = new SipOutboundTrunk { Address = "example.com" } };

        Assert.Throws<ArgumentException>(trunk.Validate);
    }

    [Theory]
    [InlineData("")]
    [InlineData("sip:acme.pstn.twilio.com")]
    [InlineData("sips:acme.pstn.twilio.com")]
    [InlineData("udp://acme.pstn.twilio.com")]
    [InlineData("user@acme.pstn.twilio.com")]
    [InlineData("acme.pstn.twilio.com;transport=tls")]
    [InlineData("acme.pstn.twilio.com:99999")]
    [InlineData("acme pstn")]
    [InlineData("0.0.0.0")]
    [InlineData("[::]:5060")]
    public void Validate_RefusesBadAddresses(string address)
    {
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk { Address = address }).Validate);
    }

    // Design 9: headers the stack owns are refused (livekit's lesson: a "To" in headers produced duplicate headers).
    [Theory]
    [InlineData("Via")]
    [InlineData("from")]
    [InlineData("TO")]
    [InlineData("Call-ID")]
    [InlineData("CSeq")]
    [InlineData("Contact")]
    [InlineData("Route")]
    [InlineData("Record-Route")]
    [InlineData("Max-Forwards")]
    [InlineData("Content-Type")]
    [InlineData("Content-Length")]
    [InlineData("Content-Disposition")]
    [InlineData("content-encoding")]
    [InlineData("Authorization")]
    [InlineData("Proxy-Authorization")]
    [InlineData("v")]
    [InlineData("f")]
    [InlineData("t")]
    [InlineData("i")]
    [InlineData("m")]
    [InlineData("l")]
    [InlineData("c")]
    [InlineData("e")]
    public void Validate_RefusesReservedHeaders(string name)
    {
        Assert.True(SipOutboundTrunk.IsReservedHeader(name));
        var outbound = new SipOutboundTrunk { Address = "example.com", Headers = new Dictionary<string, string> { [name] = "x" } };

        ArgumentException error = Assert.Throws<ArgumentException>(Outbound(outbound).Validate);
        Assert.Contains("written by the SIP stack", error.Message);
    }

    [Theory]
    [InlineData("X-Customer-Id")]
    [InlineData("User-to-User")]
    [InlineData("P-Asserted-Identity")]
    [InlineData("Identity")]
    public void IsReservedHeader_AllowsApplicationHeaders(string name)
    {
        Assert.False(SipOutboundTrunk.IsReservedHeader(name));
    }

    [Fact]
    public void Validate_RefusesMalformedOrDuplicateHeaders()
    {
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk
        {
            Address = "example.com",
            Headers = new Dictionary<string, string> { ["X Bad"] = "1" }
        }).Validate);
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk
        {
            Address = "example.com",
            Headers = new Dictionary<string, string> { ["X-Inject"] = "1\r\nVia: evil" }
        }).Validate);
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk
        {
            Address = "example.com",
            Headers = new Dictionary<string, string>(StringComparer.Ordinal) { ["X-A"] = "1", ["x-a"] = "2" }
        }).Validate);
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk { Address = "example.com", Headers = null! }).Validate);
    }

    [Fact]
    public void Validate_ChecksOutboundLimits()
    {
        Assert.Throws<ArgumentOutOfRangeException>(Outbound(new SipOutboundTrunk { Address = "example.com", MaxConcurrentCalls = 0 }).Validate);
        Assert.Throws<ArgumentOutOfRangeException>(Outbound(new SipOutboundTrunk { Address = "example.com", MaxCallsPerSecond = 0 }).Validate);
        Assert.Throws<ArgumentOutOfRangeException>(Outbound(new SipOutboundTrunk { Address = "example.com", MaxCallsPerSecond = double.NaN }).Validate);
        Assert.Throws<ArgumentOutOfRangeException>(Outbound(new SipOutboundTrunk { Address = "example.com", MaxCallsPerSecond = double.PositiveInfinity }).Validate);
        Assert.Throws<ArgumentOutOfRangeException>(Outbound(new SipOutboundTrunk { Address = "example.com", CallsPerSecondWait = TimeSpan.FromSeconds(-1) }).Validate);
        Outbound(new SipOutboundTrunk { Address = "example.com", MaxCallsPerSecond = 0.5, CallsPerSecondWait = TimeSpan.Zero }).Validate();
    }

    [Fact]
    public void Validate_ChecksOutboundNumbersHostsAndProxies()
    {
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk { Address = "example.com", Numbers = ["alice"] }).Validate);
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk { Address = "example.com", Numbers = ["+15551234567", "15551234567"] }).Validate);
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk { Address = "example.com", FromHost = "example.com:5060" }).Validate);
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk { Address = "example.com", FromHost = "0.0.0.0" }).Validate);
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk { Address = "example.com", OutboundProxy = [SipUri.Parse("tel:+15551234567")] }).Validate);
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk { Address = "example.com", NumberFormat = (PhoneNumberFormat)7 }).Validate);
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk { Address = "example.com", Transport = (SipTransportProtocol)9 }).Validate);
        Outbound(new SipOutboundTrunk { Address = "example.com", OutboundProxy = [SipUri.Parse("sip:edge.example.com;lr")] }).Validate();
    }

    [Fact]
    public void Validate_ChecksCredentialsUpFront()
    {
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk { Address = "example.com", Credentials = new SipCredentials { UserName = "" , Password = "x" } }).Validate);
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk { Address = "example.com", Credentials = new SipCredentials { UserName = "u" } }).Validate);
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk { Address = "example.com", Credentials = new SipCredentials { UserName = "u", Password = "x", Algorithms = [] } }).Validate);
        Assert.Throws<ArgumentException>(Outbound(new SipOutboundTrunk
        {
            Address = "example.com",
            Credentials = new SipCredentials { UserName = "u", Ha1 = new Dictionary<SipDigestAlgorithm, string> { [SipDigestAlgorithm.Md5] = "abc" } }
        }).Validate);
        Outbound(new SipOutboundTrunk
        {
            Address = "example.com",
            Credentials = new SipCredentials { UserName = "u", Realm = "example.com", Ha1 = new Dictionary<SipDigestAlgorithm, string> { [SipDigestAlgorithm.Md5] = new string('a', 32) } }
        }).Validate();
    }

    [Fact]
    public void Validate_ChecksInboundParts()
    {
        Assert.Throws<ArgumentException>(Inbound(new SipInboundTrunk { AllowedSources = null! }).Validate);
        Assert.Throws<ArgumentException>(Inbound(new SipInboundTrunk { AllowedSources = [null!] }).Validate);
        Assert.Throws<ArgumentException>(Inbound(new SipInboundTrunk { Numbers = ["not a number"] }).Validate);
        Assert.Throws<ArgumentException>(Inbound(new SipInboundTrunk { AllowedCallers = ["sip:alice@example.com"] }).Validate);
        Assert.Throws<ArgumentException>(Inbound(new SipInboundTrunk { Realm = "example.com" }).Validate);
        Assert.Throws<ArgumentException>(Inbound(new SipInboundTrunk { Authentication = Credentials, Realm = "bad\"realm" }).Validate);
        Assert.Throws<ArgumentException>(Inbound(new SipInboundTrunk
        {
            Authentication = new SipCredentials { UserName = "u", Realm = "a.example.com", Ha1 = new Dictionary<SipDigestAlgorithm, string> { [SipDigestAlgorithm.Md5] = new string('b', 32) } },
            Realm = "b.example.com"
        }).Validate);
        Inbound(new SipInboundTrunk { Authentication = Credentials, Realm = "sip.example.com", AllowedCallers = ["+15550001111"] }).Validate();
    }

    [Fact]
    public void Validate_ChecksRegistration()
    {
        SipTrunk With(SipTrunkRegistration registration) => new() { Name = "reg", Registration = registration };

        With(Registration()).Validate();
        Assert.Throws<ArgumentException>(With(Registration() with { Registrar = SipUri.Parse("tel:+15551234567") }).Validate);
        Assert.Throws<ArgumentException>(With(Registration() with { AddressOfRecord = SipNameAddress.Parse("<sip:pbx.example.com>") }).Validate);
        Assert.Throws<ArgumentException>(With(Registration() with { Credentials = null! }).Validate);
        Assert.Throws<ArgumentOutOfRangeException>(With(Registration() with { Expires = TimeSpan.FromMilliseconds(1500) }).Validate);
        Assert.Throws<ArgumentOutOfRangeException>(With(Registration() with { Expires = TimeSpan.Zero }).Validate);

        SipRegistrationOptions advanced = Registration().ToRegistrationOptions();
        Assert.Throws<ArgumentException>(With(Registration() with { Advanced = advanced with { InstanceId = "urn:uuid:00000000-0000-0000-0000-000000000001" } }).Validate);
        Assert.Throws<ArgumentOutOfRangeException>(With(Registration() with { Advanced = advanced with { RefreshRatio = 1 } }).Validate);
        Assert.Throws<ArgumentOutOfRangeException>(With(Registration() with
        {
            Advanced = advanced with { InstanceId = "urn:uuid:00000000-0000-0000-0000-000000000001", RegId = 0 }
        }).Validate);
        With(Registration() with { Advanced = advanced with { InstanceId = "urn:uuid:00000000-0000-0000-0000-000000000001", RegId = 1 } }).Validate();
    }

    [Fact]
    public void ToRegistrationOptions_TakesThisRecordsIdentity()
    {
        SipTrunkRegistration registration = Registration() with
        {
            Expires = TimeSpan.FromMinutes(5),
            Advanced = new SipRegistrationOptions
            {
                Registrar = SipUri.Parse("sip:ignored.example.com"),
                AddressOfRecord = SipNameAddress.Parse("<sip:ignored@ignored.example.com>"),
                RefreshRatio = 0.5,
                Transport = SipTransportProtocol.Tcp
            }
        };

        SipRegistrationOptions options = registration.ToRegistrationOptions();

        Assert.Equal("sip:pbx.example.com", options.Registrar.ToString());
        Assert.Equal("1001", options.AddressOfRecord.Uri.User);
        Assert.Same(Credentials, options.Credentials);
        Assert.Equal(TimeSpan.FromMinutes(5), options.Expires);
        Assert.Equal(0.5, options.RefreshRatio);
        Assert.Equal(SipTransportProtocol.Tcp, options.Transport);
        Assert.Equal(TimeSpan.FromMinutes(10), Registration().ToRegistrationOptions().Expires);
    }
}
