#nullable enable

using HPD.Audio.Calls;
using HPD.Media.Sip;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;
using static HPD.Audio.Sip.Tests.Trunks.TrunkTestKit;

namespace HPD.Audio.Sip.Tests.Calls;

/// <summary>The common identity of a SIP call (AudioCall.From, To, Route) built from its INVITE.</summary>
public sealed class SipAudioCallIdentityTests
{
    private static readonly SipTrunk Acme = new() { Name = "acme" };

    [Fact]
    public void Incoming_MapsNumbersUrisAndDisplayName_AndTheTrunkRoute()
    {
        SipRequest invite = Invite(
            "sip:+15551234567@192.0.2.10;transport=udp",
            "\"Alice Smith\" <sip:+15550001111@acme.pstn.twilio.com>;tag=1",
            "\"Support\" <sip:+15551234567@acme.pstn.twilio.com>");

        AudioCallIdentity identity = Incoming(invite, trusted: false, Acme);

        Assert.Equal("sip:acme", identity.Route);
        Assert.Equal("+15550001111", identity.From!.Number);
        Assert.Equal("sip:+15550001111@acme.pstn.twilio.com", identity.From.Uri);
        Assert.Equal("Alice Smith", identity.From.DisplayName);
        Assert.Equal("+15551234567", identity.To!.Number);
        Assert.Equal("sip:+15551234567@192.0.2.10;transport=udp", identity.To.Uri);
        Assert.Equal("Support", identity.To.DisplayName);
    }

    [Fact]
    public void Incoming_WithoutATrunk_IsOnTheSipRoute()
    {
        SipRequest invite = Invite("sip:bob@192.0.2.10", "<sip:alice@example.com>;tag=1", "<sip:bob@example.com>");

        Assert.Equal("sip", Incoming(invite, trusted: false, trunk: null).Route);
        Assert.Equal("sip", SipAudioCall.RouteName(null));
        Assert.Equal("sip:telnyx", SipAudioCall.RouteName("telnyx"));
    }

    [Fact]
    public void Incoming_ANameThatIsNotANumber_HasOnlyAUri()
    {
        SipRequest invite = Invite("sip:bob@192.0.2.10", "\"Alice\" <sip:alice@example.com>;tag=1", "<sip:bob@example.com>");

        AudioCallIdentity identity = Incoming(invite, trusted: false, trunk: null);

        Assert.Null(identity.From!.Number);
        Assert.Equal("sip:alice@example.com", identity.From.Uri);
        Assert.Equal("sip:alice@example.com", identity.From.ToString());
        Assert.Null(identity.To!.Number);
    }

    // Telnyx sends E.164 digits without the plus; a trunk's default country code completes national numbers.
    [Fact]
    public void Incoming_NumbersBecomeE164WithThePlus()
    {
        SipRequest telnyx = Invite("sip:15551234567@192.0.2.10", "<sip:15550001111@sip.telnyx.com>;tag=1", "<sip:15551234567@sip.telnyx.com>");
        Assert.Equal("+15550001111", Incoming(telnyx, trusted: false, Acme).From!.Number);

        SipRequest national = Invite("sip:5551234567@192.0.2.10", "<sip:5550001111@pbx.example.com>;tag=1", "<sip:5551234567@pbx.example.com>");
        AudioCallIdentity identity = Incoming(national, trusted: false, Acme with { DefaultCountryCode = "1" });
        Assert.Equal("+15550001111", identity.From!.Number);
        Assert.Equal("+15551234567", identity.To!.Number);

        SipRequest extension = Invite("sip:*67@192.0.2.10", "<sip:1001@pbx.example.com>;tag=1", "<sip:*67@pbx.example.com>");
        Assert.Null(Incoming(extension, trusted: false, Acme).To!.Number);
    }

    [Fact]
    public void Incoming_ATrustedAssertedIdentity_WinsOverTheFrom()
    {
        SipRequest invite = Invite(
            "sip:+14085551212@gw.pstn.net",
            "\"Spoofed\" <sip:+19995550000@carrier.example.net>;tag=1",
            "<sip:+14085551212@cisco.com>",
            ["P-Asserted-Identity: tel:+14085264000", "P-Asserted-Identity: \"Cullen Jennings\" <sip:fluffy@cisco.com>"]);

        AudioCallIdentity trusted = Incoming(invite, trusted: true, Acme);
        Assert.Equal("+14085264000", trusted.From!.Number);
        Assert.Equal("sip:fluffy@cisco.com", trusted.From.Uri);
        Assert.Equal("Cullen Jennings", trusted.From.DisplayName);

        AudioCallIdentity untrusted = Incoming(invite, trusted: false, Acme);
        Assert.Equal("+19995550000", untrusted.From!.Number);
        Assert.Equal("sip:+19995550000@carrier.example.net", untrusted.From.Uri);
        Assert.Equal("Spoofed", untrusted.From.DisplayName);
    }

    // RFC 3325 section 10.1 F5: trusted, asserted, and private. The common view hides the caller.
    [Fact]
    public void Incoming_APrivateCaller_IsAnonymous()
    {
        SipRequest invite = Invite(
            "sip:+14085551212@gw.pstn.net",
            "\"Anonymous\" <sip:anonymous@anonymous.invalid>;tag=9802748",
            "<sip:+14085551212@cisco.com>",
            ["P-Asserted-Identity: \"Cullen Jennings\" <sip:fluffy@cisco.com>", "P-Asserted-Identity: tel:+14085264000", "Privacy: id"]);

        foreach (bool trusted in new[] { true, false })
        {
            AudioCallIdentity identity = Incoming(invite, trusted, Acme);
            Assert.Equal(new AudioCallParty { DisplayName = "Anonymous" }, identity.From);
            Assert.Equal("+14085551212", identity.To!.Number);
        }
    }

    [Fact]
    public void Outbound_MapsTheFromAndTheRequestUri()
    {
        var invite = new SipInviteOptions
        {
            Target = SipUri.Parse("sip:+15557654321@acme.pstn.twilio.com"),
            From = SipNameAddress.Parse("\"Agent\" <sip:+15550001111@acme.example.com>")
        };

        AudioCallIdentity identity = SipCallInfo.OutboundIdentity(invite, Acme);

        Assert.Equal("sip:acme", identity.Route);
        Assert.Equal("+15550001111", identity.From!.Number);
        Assert.Equal("Agent", identity.From.DisplayName);
        Assert.Equal("+15557654321", identity.To!.Number);
        Assert.Equal("sip:+15557654321@acme.pstn.twilio.com", identity.To.Uri);
    }

    [Fact]
    public void Outbound_AnAnonymousFrom_IsAnonymous()
    {
        var invite = new SipInviteOptions
        {
            Target = SipUri.Parse("sip:bob@example.com"),
            From = SipNameAddress.Parse("\"Anonymous\" <sip:anonymous@anonymous.invalid>")
        };

        AudioCallIdentity identity = SipCallInfo.OutboundIdentity(invite, trunk: null);

        Assert.Equal("sip", identity.Route);
        Assert.Equal(new AudioCallParty { DisplayName = "Anonymous" }, identity.From);
        Assert.Null(identity.To!.Number);
    }

    [Fact]
    public void Incoming_ANumberThatCannotBeParsed_KeepsOnlyTheUri()
    {
        SipRequest invite = Invite("sip:+1555ABC@192.0.2.10", "<sip:+1555XYZ@carrier.example.net>;tag=1", "<sip:+1555ABC@192.0.2.10>");

        AudioCallIdentity identity = Incoming(invite, trusted: false, Acme);

        Assert.Null(identity.From!.Number);
        Assert.Equal("sip:+1555XYZ@carrier.example.net", identity.From.Uri);
        Assert.Null(identity.To!.Number);
        Assert.Equal("sip:+1555ABC@192.0.2.10", identity.To.Uri);
    }

    // A trusted assertion with only a tel URI gives the number and keeps that URI as the caller's.
    [Fact]
    public void Incoming_ATrustedTelAssertion_GivesTheNumber()
    {
        SipRequest invite = Invite(
            "sip:+14085551212@gw.pstn.net",
            "<sip:+19995550000@carrier.example.net>;tag=1",
            "<sip:+14085551212@cisco.com>",
            ["P-Asserted-Identity: <tel:+14085264000>"]);

        AudioCallIdentity identity = Incoming(invite, trusted: true, Acme);

        Assert.Equal("+14085264000", identity.From!.Number);
        Assert.Equal("tel:+14085264000", identity.From.Uri);
    }

    // RFC 3323: privacy without an anonymous From still hides the caller in the common view.
    [Theory]
    [InlineData("Privacy: id")]
    [InlineData("Privacy: user")]
    [InlineData("Privacy: header;id")]
    public void Incoming_PrivacyWithARealFrom_IsAnonymous(string privacy)
    {
        SipRequest invite = Invite("sip:+14085551212@gw.pstn.net", "\"Alice\" <sip:+15550001111@carrier.example.net>;tag=1", "<sip:+14085551212@cisco.com>", [privacy]);

        Assert.Equal(new AudioCallParty { DisplayName = "Anonymous" }, Incoming(invite, trusted: true, Acme).From);
    }

    [Fact]
    public void Incoming_PrivacyNone_ShowsTheCaller()
    {
        SipRequest invite = Invite("sip:+14085551212@gw.pstn.net", "<sip:+15550001111@carrier.example.net>;tag=1", "<sip:+14085551212@cisco.com>", ["Privacy: none"]);

        Assert.Equal("+15550001111", Incoming(invite, trusted: false, Acme).From!.Number);
    }

    // Privacy that a trunk or call header adds through the INVITE's decoration hides the caller, as Info.IsPrivate does.
    [Theory]
    [InlineData("id", true)]
    [InlineData("user", true)]
    [InlineData("header", true)]
    [InlineData("none", false)]
    public void Outbound_PrivacyAddedByTheDecoration_HidesTheCaller(string privacy, bool hidden)
    {
        var invite = new SipInviteOptions
        {
            Target = SipUri.Parse("sip:+15557654321@acme.pstn.twilio.com"),
            From = SipNameAddress.Parse("\"Agent\" <sip:+15550001111@acme.example.com>"),
            Decorate = request => request.Headers.Add(SipHeaderNames.Privacy, privacy)
        };

        AudioCallIdentity identity = SipCallInfo.OutboundIdentity(invite, Acme);

        if (hidden)
        {
            Assert.Equal(new AudioCallParty { DisplayName = "Anonymous" }, identity.From);
        }
        else
        {
            Assert.Equal("+15550001111", identity.From!.Number);
            Assert.Equal("Agent", identity.From.DisplayName);
        }

        Assert.Equal("+15557654321", identity.To!.Number);
    }

    // An anonymous call that asserts its identity to a trusted trunk still shows no caller in the common view.
    [Fact]
    public void Outbound_AnonymousWithAnAssertedIdentity_IsAnonymous()
    {
        var trunk = new SipTrunk { Name = "acme", Outbound = new SipOutboundTrunk { Address = "acme.pstn.twilio.com", Numbers = ["+15550001111"] } };
        SipOutboundAddressing addressing = SipOutboundAddressing.Create(trunk, "+15557654321", assertIdentity: true, anonymous: true);
        SipInviteOptions invite = SipAudioCall.CreateInviteOptions(addressing, trunk);

        AudioCallIdentity identity = SipCallInfo.OutboundIdentity(invite, trunk);

        Assert.Equal("sip:acme", identity.Route);
        Assert.Equal(new AudioCallParty { DisplayName = "Anonymous" }, identity.From);
        Assert.Equal("+15557654321", identity.To!.Number);
    }

    // A national number of a trunk with a default country code is reported in E.164 for outbound calls too.
    [Fact]
    public void Outbound_NationalNumbers_BecomeE164WithTheTrunksCountryCode()
    {
        var trunk = new SipTrunk
        {
            Name = "pbx",
            DefaultCountryCode = "44",
            Outbound = new SipOutboundTrunk { Address = "pbx.example.com", NumberFormat = PhoneNumberFormat.AsDialed, Numbers = ["2079460000"] }
        };
        SipInviteOptions invite = SipAudioCall.CreateInviteOptions(SipOutboundAddressing.Create(trunk, "2079460958"), trunk);

        AudioCallIdentity identity = SipCallInfo.OutboundIdentity(invite, trunk);

        Assert.Equal("+442079460000", identity.From!.Number);
        Assert.Equal("+442079460958", identity.To!.Number);
        Assert.Equal("sip:2079460958@pbx.example.com", identity.To.Uri);
    }

    private static AudioCallIdentity Incoming(SipRequest invite, bool trusted, SipTrunk? trunk) =>
        SipCallInfo.ForIncoming(invite, SipCallIdentity.FromInvite(invite, trusted), trunk).ToAudioCallIdentity();
}
