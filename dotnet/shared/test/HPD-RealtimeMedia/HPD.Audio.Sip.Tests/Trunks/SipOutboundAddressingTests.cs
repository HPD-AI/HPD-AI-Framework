#nullable enable

using HPD.Audio.Calls;
using HPD.Media.Sip;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;

namespace HPD.Audio.Sip.Tests.Trunks;

public sealed class SipOutboundAddressingTests
{
    private static SipTrunk Twilio(Func<SipOutboundTrunk, SipOutboundTrunk>? change = null)
    {
        var outbound = new SipOutboundTrunk { Address = "acme.pstn.twilio.com", Numbers = ["+15550001111", "+15550002222"] };
        return new SipTrunk { Name = "twilio", Outbound = change is null ? outbound : change(outbound) };
    }

    private static SipTrunk Pbx() => new()
    {
        Name = "pbx",
        Registration = new SipTrunkRegistration
        {
            Registrar = SipUri.Parse("sip:pbx.example.com:5080"),
            AddressOfRecord = SipNameAddress.Parse("\"Desk\" <sip:1001@pbx.example.com>"),
            Credentials = new SipCredentials { UserName = "1001", Password = "s3cret" }
        }
    };

    // Design 4.2: Request-URI sip:<number>@<address>; Twilio requires sip:+E164@{trunk}.pstn.twilio.com.
    [Fact]
    public void Create_NumberToTwilio()
    {
        SipOutboundAddressing addressing = SipOutboundAddressing.Create(Twilio(), "+1 (555) 123-4567");

        Assert.Equal("sip:+15551234567@acme.pstn.twilio.com", addressing.RequestUri.ToString());
        Assert.Equal("<sip:+15551234567@acme.pstn.twilio.com>", addressing.To.ToString());
        Assert.Equal("<sip:+15550001111@acme.pstn.twilio.com>", addressing.From.ToString());
        Assert.Null(addressing.From.Tag);
        Assert.Null(addressing.AssertedIdentity);
        Assert.False(addressing.Anonymous);
        Assert.Empty(addressing.Headers);
    }

    [Fact]
    public void Create_TransportAndUserPhone()
    {
        SipTrunk trunk = Twilio(outbound => outbound with { Transport = SipTransportProtocol.Tls, UserEqualsPhone = true, Address = "acme.pstn.twilio.com:5061" });

        SipOutboundAddressing addressing = SipOutboundAddressing.Create(trunk, "tel:+1-555-123-4567");

        Assert.Equal("sip:+15551234567@acme.pstn.twilio.com:5061;user=phone;transport=tls", addressing.RequestUri.ToString());
        Assert.Equal("sip:+15551234567@acme.pstn.twilio.com:5061;user=phone", addressing.To.Uri.ToString());
        Assert.Equal("sip:+15550001111@acme.pstn.twilio.com;user=phone", addressing.From.Uri.ToString());
    }

    [Theory]
    [InlineData(SipTransportProtocol.Udp, "udp")]
    [InlineData(SipTransportProtocol.Tcp, "tcp")]
    [InlineData(SipTransportProtocol.Tls, "tls")]
    public void Create_TransportParameter(SipTransportProtocol transport, string expected)
    {
        SipOutboundAddressing addressing = SipOutboundAddressing.Create(Twilio(outbound => outbound with { Transport = transport }), "+15551234567");

        Assert.Equal(expected, addressing.RequestUri.Transport);
        Assert.Null(addressing.To.Uri.Transport);
    }

    // Design 16: Telnyx takes numbers without the plus by default; Bandwidth E.164 with the plus.
    [Theory]
    [InlineData(PhoneNumberFormat.E164WithPlus, null, "+15551234567", "+15550001111")]
    [InlineData(PhoneNumberFormat.E164, null, "15551234567", "15550001111")]
    [InlineData(PhoneNumberFormat.AsDialed, null, "5551234567", "+15550001111")]
    [InlineData(PhoneNumberFormat.E164WithPlus, "1", "+15551234567", "+15550001111")]
    public void Create_NumberFormats(PhoneNumberFormat format, string? countryCode, string expectedUser, string expectedFrom)
    {
        SipTrunk trunk = Twilio(outbound => outbound with { NumberFormat = format }) with { DefaultCountryCode = countryCode };
        string target = countryCode is null && format != PhoneNumberFormat.AsDialed ? "+15551234567" : "5551234567";

        SipOutboundAddressing addressing = SipOutboundAddressing.Create(trunk, target);

        Assert.Equal(expectedUser, addressing.RequestUri.User);
        Assert.Equal(expectedFrom, addressing.From.Uri.User);
    }

    [Fact]
    public void Create_IPv6Address()
    {
        SipTrunk trunk = new() { Name = "v6", Outbound = new SipOutboundTrunk { Address = "[2001:db8::10]:5060" } };

        SipOutboundAddressing addressing = SipOutboundAddressing.Create(trunk, "+15551234567", from: "+15550001111");

        Assert.Equal("sip:+15551234567@[2001:db8::10]:5060", addressing.RequestUri.ToString());
        Assert.Equal("sip:+15550001111@[2001:db8::10]", addressing.From.Uri.ToString());
    }

    // A SIP URI target is used as given; the trunk supplies routing, credentials and limits.
    [Fact]
    public void Create_SipUriTarget()
    {
        SipOutboundAddressing addressing = SipOutboundAddressing.Create(Twilio(), "sip:1001@pbx.example.com:5080;transport=tcp;user=phone");

        Assert.Equal("sip:1001@pbx.example.com:5080;transport=tcp;user=phone", addressing.RequestUri.ToString());
        Assert.Equal("sip:1001@pbx.example.com:5080;user=phone", addressing.To.Uri.ToString());

        SipOutboundAddressing secure = SipOutboundAddressing.Create(Twilio(), "sips:alice@example.com");
        Assert.Equal("sips:alice@example.com", secure.RequestUri.ToString());
    }

    [Theory]
    [InlineData("sip:alice@example.com?Subject=hi")]
    [InlineData("sip:")]
    [InlineData("sip:alice@0.0.0.0")]
    [InlineData("alice")]
    [InlineData("mailto:alice@example.com")]
    [InlineData("  ")]
    public void Create_RefusesBadTargets(string target)
    {
        Assert.ThrowsAny<ArgumentException>(() => SipOutboundAddressing.Create(Twilio(), target));
    }

    [Fact]
    public void Create_RefusesNumbersWithoutTheTrunkFormat()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(Twilio(), "tel:7042;phone-context=example.com"));
        Assert.Contains("E164WithPlus", error.Message);
    }

    // Design 6.2: the caller ID must be one of the trunk's numbers when it lists any; the first is the default.
    [Fact]
    public void Create_CallerIdComesFromTheTrunkNumbers()
    {
        Assert.Equal("+15550002222", SipOutboundAddressing.Create(Twilio(), "+15551234567", from: "1-555-000-2222").From.Uri.User);

        ArgumentException error = Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(Twilio(), "+15551234567", from: "+15559999999"));
        Assert.Contains("not one of trunk 'twilio''s numbers", error.Message);
        Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(Twilio(), "+15551234567", from: "alice"));
        Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(Twilio(), "+15551234567", from: " "));
    }

    [Fact]
    public void Create_CallerIdWithoutTrunkNumbers()
    {
        SipTrunk trunk = new() { Name = "open", Outbound = new SipOutboundTrunk { Address = "sbc.example.net", FromHost = "calls.example.com" } };

        Assert.Equal("sip:+15559999999@calls.example.com", SipOutboundAddressing.Create(trunk, "+15551234567", from: "+15559999999").From.Uri.ToString());
        Assert.Equal("sip:alice@calls.example.com", SipOutboundAddressing.Create(trunk, "+15551234567", from: "alice").From.Uri.ToString());
        Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(trunk, "+15551234567"));
        Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(trunk, "+15551234567", from: "alice@example.com"));
    }

    // livekit's three-way rule (LK/client.go:260-276): null leaves the display name out so the network can do CNAM.
    [Fact]
    public void Create_DisplayName()
    {
        Assert.Equal("\"Acme Support\" <sip:+15550001111@acme.pstn.twilio.com>",
            SipOutboundAddressing.Create(Twilio(), "+15551234567", displayName: "Acme Support").From.ToString());
        Assert.Null(SipOutboundAddressing.Create(Twilio(), "+15551234567").From.DisplayName);
        Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(Twilio(), "+15551234567", displayName: ""));
        Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(Twilio(), "+15551234567", displayName: "bad\r\nname"));
    }

    [Fact]
    public void Create_AssertedIdentity()
    {
        SipOutboundAddressing addressing = SipOutboundAddressing.Create(Twilio(), "+15551234567", displayName: "Acme", assertIdentity: true);

        Assert.Equal("\"Acme\" <sip:+15550001111@acme.pstn.twilio.com>", addressing.AssertedIdentity?.ToString());
        SipHeader header = Assert.Single(addressing.Headers);
        Assert.Equal("P-Asserted-Identity", header.Name);
        Assert.Equal("\"Acme\" <sip:+15550001111@acme.pstn.twilio.com>", header.Value);
    }

    // RFC 3323 section 4.1.1.3 and RFC 3325 section 10.1: anonymous From, Privacy: id, real identity asserted to the trusted hop.
    [Fact]
    public void Create_AnonymousCall()
    {
        SipOutboundAddressing hidden = SipOutboundAddressing.Create(Twilio(), "+15551234567", anonymous: true);

        Assert.Equal("\"Anonymous\" <sip:anonymous@anonymous.invalid>", hidden.From.ToString());
        Assert.True(hidden.Anonymous);
        Assert.Null(hidden.AssertedIdentity);
        Assert.Equal([new SipHeader("Privacy", "id")], hidden.Headers);

        SipOutboundAddressing asserted = SipOutboundAddressing.Create(Twilio(), "+15551234567", from: "+15550002222", assertIdentity: true, anonymous: true);
        Assert.Equal("\"Anonymous\" <sip:anonymous@anonymous.invalid>", asserted.From.ToString());
        Assert.Equal("<sip:+15550002222@acme.pstn.twilio.com>", asserted.AssertedIdentity?.ToString());
        Assert.Equal(["P-Asserted-Identity", "Privacy"], asserted.Headers.Select(header => header.Name));
    }

    [Fact]
    public void Create_AnonymousWithoutCallerIdNeedsNoNumbers()
    {
        SipTrunk trunk = new() { Name = "open", Outbound = new SipOutboundTrunk { Address = "sbc.example.net" } };

        Assert.True(SipOutboundAddressing.Create(trunk, "+15551234567", anonymous: true).Anonymous);
        Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(trunk, "+15551234567", anonymous: true, assertIdentity: true));
    }

    // Design 9: trunk Headers, then request Headers; reserved headers refused.
    [Fact]
    public void Create_MergesHeaders()
    {
        SipTrunk trunk = Twilio(outbound => outbound with
        {
            Headers = new Dictionary<string, string> { ["X-Account"] = "acme", ["X-Route"] = "default" }
        });

        SipOutboundAddressing addressing = SipOutboundAddressing.Create(
            trunk, "+15551234567", headers: new Dictionary<string, string> { ["x-route"] = "priority", ["X-Ticket"] = "42" });

        Assert.Equal(
            [new SipHeader("X-Account", "acme"), new SipHeader("x-route", "priority"), new SipHeader("X-Ticket", "42")],
            addressing.Headers);

        SipRequest invite = SipRequest.Create(SipMethod.Invite, addressing.RequestUri, addressing.From.WithTag("t1"), addressing.To, "call-1", new SipCSeq(1, SipMethod.Invite));
        addressing.ApplyHeaders(invite);
        Assert.Equal("priority", invite.Headers.Get("X-Route"));
        Assert.Equal("acme", invite.Headers.Get("X-Account"));
    }

    [Fact]
    public void Create_RefusesReservedOrConflictingHeaders()
    {
        Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(Twilio(), "+15551234567", headers: new Dictionary<string, string> { ["To"] = "x" }));
        Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(Twilio(), "+15551234567", headers: new Dictionary<string, string> { ["Content-Type"] = "x" }));
        Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(Twilio(), "+15551234567", headers: new Dictionary<string, string> { ["X-A"] = "a\nb" }));
        Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(Twilio(), "+15551234567", assertIdentity: true,
            headers: new Dictionary<string, string> { ["P-Asserted-Identity"] = "<tel:+15550001111>" }));
        Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(Twilio(), "+15551234567", anonymous: true,
            headers: new Dictionary<string, string> { ["privacy"] = "none" }));

        SipOutboundAddressing custom = SipOutboundAddressing.Create(Twilio(), "+15551234567",
            headers: new Dictionary<string, string> { ["P-Asserted-Identity"] = "<tel:+15550001111>" });
        Assert.Equal("P-Asserted-Identity", Assert.Single(custom.Headers).Name);
    }

    // Design 4.3: a registered trunk without an Outbound part dials through its registrar with the AOR as From.
    [Fact]
    public void Create_RegisteredTrunkDialsThroughTheRegistrar()
    {
        SipOutboundAddressing addressing = SipOutboundAddressing.Create(Pbx(), "1002");

        Assert.Equal("sip:1002@pbx.example.com:5080", addressing.RequestUri.ToString());
        Assert.Equal("<sip:1001@pbx.example.com>", addressing.From.ToString());

        SipOutboundAddressing named = SipOutboundAddressing.Create(Pbx(), "*67", displayName: "Front Desk");
        Assert.Equal("sip:*67@pbx.example.com:5080", named.RequestUri.ToString());
        Assert.Equal("Front Desk", named.From.DisplayName);

        SipOutboundAddressing withCaller = SipOutboundAddressing.Create(Pbx(), "+15551234567", from: "1001");
        Assert.Equal("sip:+15551234567@pbx.example.com:5080", withCaller.RequestUri.ToString());
        Assert.Equal("sip:1001@pbx.example.com", withCaller.From.Uri.ToString());
    }

    [Fact]
    public void Create_RegisteredTrunkWithOutboundUsesTheAorHost()
    {
        SipTrunk trunk = Pbx() with { Outbound = new SipOutboundTrunk { Address = "sip.telnyx.com", NumberFormat = PhoneNumberFormat.E164 } };

        SipOutboundAddressing addressing = SipOutboundAddressing.Create(trunk, "+15551234567", from: "+15550001111");

        Assert.Equal("sip:15551234567@sip.telnyx.com", addressing.RequestUri.ToString());
        Assert.Equal("sip:15550001111@pbx.example.com", addressing.From.Uri.ToString());
        Assert.Equal("<sip:1001@pbx.example.com>", SipOutboundAddressing.Create(trunk, "+15551234567").From.ToString());
    }

    [Fact]
    public void Create_RefusesTrunksThatCannotPlaceCalls()
    {
        SipTrunk inboundOnly = new() { Name = "in", Inbound = new SipInboundTrunk() };

        Assert.Throws<ArgumentException>(() => SipOutboundAddressing.Create(inboundOnly, "+15551234567"));
        Assert.Throws<ArgumentNullException>(() => SipOutboundAddressing.Create(null!, "+15551234567"));
    }
}
