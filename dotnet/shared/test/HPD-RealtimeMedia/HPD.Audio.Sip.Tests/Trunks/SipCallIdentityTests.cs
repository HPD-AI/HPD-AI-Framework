#nullable enable

using HPD.Audio.Calls;
using HPD.Media.Sip;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;
using static HPD.Audio.Sip.Tests.Trunks.TrunkTestKit;

namespace HPD.Audio.Sip.Tests.Trunks;

public sealed class SipCallIdentityTests
{
    [Fact]
    public void FromInvite_ReadsCallerAndCalled()
    {
        SipRequest invite = Invite(
            "sip:+15551234567@192.0.2.10;transport=udp",
            "\"Alice Smith\" <sip:+15550001111@acme.pstn.twilio.com>;tag=1",
            "<sip:+15551234567@acme.pstn.twilio.com>");

        SipCallIdentity identity = SipCallIdentity.FromInvite(invite, trustIdentity: false);

        Assert.Equal("+15550001111", identity.CallerNumber?.ToString());
        Assert.Equal("+15551234567", identity.CalledNumber?.ToString());
        Assert.Equal("Alice Smith", identity.CallerDisplayName);
        Assert.Equal("sip:+15550001111@acme.pstn.twilio.com", identity.CallerUri.ToString());
        Assert.Equal("sip:+15551234567@192.0.2.10;transport=udp", identity.CalledUri.ToString());
        Assert.Equal("sip:+15551234567@acme.pstn.twilio.com", identity.ToUri.ToString());
        Assert.False(identity.IsPrivate);
        Assert.Null(identity.Privacy);
        Assert.Empty(identity.AssertedIdentities);
        Assert.Empty(identity.Diversion);
        Assert.Empty(identity.HistoryInfo);
    }

    // Telnyx sends numbers without the plus by default.
    [Fact]
    public void FromInvite_TelnyxNumbersWithoutPlus()
    {
        SipRequest invite = Invite("sip:15551234567@192.0.2.10", "<sip:15550001111@sip.telnyx.com>;tag=1", "<sip:15551234567@sip.telnyx.com>");

        SipCallIdentity identity = SipCallIdentity.FromInvite(invite, trustIdentity: false);

        Assert.Equal("15550001111", identity.CallerNumber?.ToString());
        Assert.True(identity.CalledNumber!.Matches(PhoneNumber.Parse("+15551234567")));
    }

    [Fact]
    public void FromInvite_CalledNumberFallsBackToTheToUser()
    {
        SipRequest invite = Invite("sip:hpd-contact@192.0.2.10", "<sip:1001@pbx.example.com>;tag=1", "<sip:+15551234567@pbx.example.com>");

        SipCallIdentity identity = SipCallIdentity.FromInvite(invite, trustIdentity: false);

        Assert.Equal("+15551234567", identity.CalledNumber?.ToString());
        Assert.Equal("1001", identity.CallerNumber?.ToString());
    }

    [Fact]
    public void FromInvite_NamesAreNotNumbers()
    {
        SipRequest invite = Invite("sip:bob@192.0.2.10", "\"Alice\" <sip:alice@example.com>;tag=1", "<sip:bob@example.com>");

        SipCallIdentity identity = SipCallIdentity.FromInvite(invite, trustIdentity: true);

        Assert.Null(identity.CallerNumber);
        Assert.Null(identity.CalledNumber);
        Assert.Equal("Alice", identity.CallerDisplayName);
    }

    // RFC 3325 section 10.1, message F5 (proxy.pstn.net -> gw.pstn.net, trusted).
    private static SipRequest Rfc3325F5() => Invite(
        "sip:+14085551212@gw.pstn.net",
        "\"Anonymous\" <sip:anonymous@anonymous.invalid>;tag=9802748",
        "<sip:+14085551212@cisco.com>",
        [
            "P-Asserted-Identity: \"Cullen Jennings\" <sip:fluffy@cisco.com>",
            "P-Asserted-Identity: tel:+14085264000",
            "Privacy: id"
        ]);

    [Fact]
    public void FromInvite_TrustedAssertedIdentityRfc3325()
    {
        SipCallIdentity identity = SipCallIdentity.FromInvite(Rfc3325F5(), trustIdentity: true);

        Assert.Equal(2, identity.AssertedIdentities.Count);
        Assert.Equal("Cullen Jennings", identity.AssertedIdentities[0].DisplayName);
        Assert.Equal("sip:fluffy@cisco.com", identity.AssertedIdentities[0].Uri.ToString());
        Assert.Equal(SipUriScheme.Tel, identity.AssertedIdentities[1].Uri.Scheme);

        // Inside the trust domain the asserted number is the caller, marked private (design 9).
        Assert.Equal("+14085264000", identity.CallerNumber?.ToString());
        Assert.Equal("Cullen Jennings", identity.CallerDisplayName);
        Assert.True(identity.IsPrivate);
        Assert.True(identity.Privacy!.Id);
        Assert.Equal("sip:anonymous@anonymous.invalid", identity.CallerUri.ToString());
        Assert.Equal("+14085551212", identity.CalledNumber?.ToString());
    }

    // RFC 3325 section 8: an asserted identity from an untrusted source is not used.
    [Fact]
    public void FromInvite_UntrustedAssertedIdentityIsIgnored()
    {
        SipCallIdentity identity = SipCallIdentity.FromInvite(Rfc3325F5(), trustIdentity: false);

        Assert.Empty(identity.AssertedIdentities);
        Assert.Null(identity.CallerNumber);
        Assert.Null(identity.CallerDisplayName);
        Assert.True(identity.IsPrivate);
    }

    // RFC 3323 section 4.1.1.3: the anonymous From.
    [Fact]
    public void FromInvite_AnonymousFromRfc3323()
    {
        SipRequest invite = Invite(
            "sip:+15551234567@192.0.2.10",
            "\"Anonymous\" <sip:anonymous@anonymous.invalid>;tag=1928301774",
            "<sip:+15551234567@192.0.2.10>");

        SipCallIdentity identity = SipCallIdentity.FromInvite(invite, trustIdentity: true);

        Assert.True(identity.IsPrivate);
        Assert.Null(identity.CallerNumber);
        Assert.Null(identity.CallerDisplayName);
        Assert.Null(identity.Privacy);
        Assert.True(SipCallIdentity.IsAnonymous(identity.CallerUri));
    }

    [Theory]
    [InlineData("<sip:anonymous@carrier.example.net>")]
    [InlineData("<sip:+15550001111@anonymous.invalid>")]
    [InlineData("<sip:Anonymous@ANONYMOUS.INVALID>")]
    public void IsAnonymous_RecognizesAnonymousUris(string from)
    {
        Assert.True(SipCallIdentity.IsAnonymous(SipNameAddress.Parse(from).Uri));
    }

    [Theory]
    [InlineData("id", true)]
    [InlineData("user", true)]
    [InlineData("header", true)]
    [InlineData("header;id", true)]
    [InlineData("session", false)]
    [InlineData("none", false)]
    [InlineData("history", false)]
    public void FromInvite_PrivacyValues(string privacy, bool isPrivate)
    {
        SipRequest invite = Invite(
            "sip:+15551234567@192.0.2.10",
            "<sip:+15550001111@carrier.example.net>;tag=1",
            "<sip:+15551234567@192.0.2.10>",
            ["Privacy: " + privacy]);

        SipCallIdentity identity = SipCallIdentity.FromInvite(invite, trustIdentity: false);

        Assert.Equal(isPrivate, identity.IsPrivate);
        Assert.Equal(privacy.Split(';'), identity.Privacy!.Values);
        Assert.Equal("+15550001111", identity.CallerNumber?.ToString());
    }

    [Fact]
    public void FromInvite_TrustedSipAssertedIdentityWithANumber()
    {
        SipRequest invite = Invite(
            "sip:+15551234567@192.0.2.10",
            "<sip:+15559999999@carrier.example.net>;tag=1",
            "<sip:+15551234567@192.0.2.10>",
            ["P-Asserted-Identity: <sip:+15550001111@carrier.example.net;user=phone>"]);

        Assert.Equal("+15550001111", SipCallIdentity.FromInvite(invite, trustIdentity: true).CallerNumber?.ToString());
        Assert.Equal("+15559999999", SipCallIdentity.FromInvite(invite, trustIdentity: false).CallerNumber?.ToString());
    }

    [Fact]
    public void FromInvite_TrustedAssertionWithoutANumberKeepsTheFromNumber()
    {
        SipRequest invite = Invite(
            "sip:+15551234567@192.0.2.10",
            "\"Front Desk\" <sip:+15550001111@pbx.example.com>;tag=1",
            "<sip:+15551234567@192.0.2.10>",
            ["P-Asserted-Identity: <sip:frontdesk@pbx.example.com>, <bad uri>"]);

        SipCallIdentity identity = SipCallIdentity.FromInvite(invite, trustIdentity: true);

        Assert.Single(identity.AssertedIdentities);
        Assert.Equal("+15550001111", identity.CallerNumber?.ToString());
        Assert.Equal("Front Desk", identity.CallerDisplayName);
    }

    // RFC 5806 section 9 example (ISUP to SIP): the top-most Diversion is the most recent.
    [Fact]
    public void FromInvite_DiversionNewestFirstRfc5806()
    {
        SipRequest invite = Invite(
            "sip:+19195551004@192.0.2.10",
            "<sip:+19195551000@gw.example.net>;tag=1",
            "<sip:+19195551001@gw.example.net>",
            [
                "Diversion: <tel:+19195551002>;reason=user-busy;privacy=\"full\";counter=4",
                "Diversion: <tel:+19195551001>;reason=unconditional;counter=1"
            ]);

        SipCallIdentity identity = SipCallIdentity.FromInvite(invite, trustIdentity: false);

        Assert.Equal(2, identity.Diversion.Count);
        Assert.Equal("tel:+19195551002", identity.Diversion[0].Address.Uri.ToString());
        Assert.Equal("user-busy", identity.Diversion[0].Reason);
        Assert.Equal("full", identity.Diversion[0].Privacy);
        Assert.Equal(4, identity.Diversion[0].Counter);
        Assert.Equal("tel:+19195551001", identity.Diversion[1].Address.Uri.ToString());
        Assert.Equal("unconditional", identity.Diversion[1].Reason);
        Assert.Equal(1, identity.Diversion[1].Counter);
    }

    [Fact]
    public void FromInvite_DiversionOnOneLineAndMalformedEntries()
    {
        SipRequest invite = Invite(
            "sip:NightService@p3.isp.com",
            "sip:alice@isp.com",
            "sip:pizza@p1.isp.com",
            ["Diversion: <sip:WeSellPizza@p2.isp.com>;reason=time-of-day, <sip:pizza@p1.isp.com>;reason=deflection, not a uri"]);

        SipCallIdentity identity = SipCallIdentity.FromInvite(invite, trustIdentity: false);

        Assert.Equal(2, identity.Diversion.Count);
        Assert.Equal("time-of-day", identity.Diversion[0].Reason);
        Assert.Equal("deflection", identity.Diversion[1].Reason);
    }

    // RFC 7044 section 5 example.
    [Fact]
    public void FromInvite_HistoryInfoRfc7044()
    {
        SipRequest invite = Invite(
            "sip:45432@192.168.0.3",
            "<sip:alice@example.com>;tag=1",
            "<sip:UserA@ims.example.com>",
            [
                "History-Info: <sip:UserA@ims.example.com?Reason=SIP%3Bcause%3D302>;index=1.1," +
                " <sip:UserB@example.com?Privacy=history&Reason=SIP%3Bcause%3D486>;index=1.2;mp=1.1," +
                " <sip:45432@192.168.0.3>;index=1.3;rc=1.2"
            ]);

        IReadOnlyList<SipHistoryInfoEntry> history = SipCallIdentity.FromInvite(invite, trustIdentity: false).HistoryInfo;

        Assert.Equal(3, history.Count);
        Assert.Equal("1.1", history[0].Index);
        Assert.Equal("sip:UserA@ims.example.com", history[0].Target.ToString());
        Assert.Equal(new SipReason("SIP", 302, null), history[0].Reason);
        Assert.False(history[0].IsPrivate);

        Assert.Equal("1.2", history[1].Index);
        Assert.Equal("1.1", history[1].Mp);
        Assert.Equal(486, history[1].Reason?.Cause);
        Assert.True(history[1].IsPrivate);
        Assert.Equal("sip:UserB@example.com", history[1].Target.ToString());

        Assert.Equal("1.3", history[2].Index);
        Assert.Equal("1.2", history[2].Rc);
        Assert.Null(history[2].Np);
        Assert.Null(history[2].Reason);
        Assert.Equal("sip:45432@192.168.0.3", history[2].Target.ToString());
    }

    [Fact]
    public void FromInvite_HistoryInfoAcrossLines()
    {
        SipRequest invite = Invite(
            "sip:bob@192.0.2.3",
            "<sip:alice@atlanta.example.com>;tag=1",
            "<sip:bob@biloxi.example.com>",
            [
                "History-Info: <sip:bob@biloxi.example.com;p=x>;index=1",
                "History-Info: <sip:bob@biloxi.example.com;p=x>;np=1;index=1.1",
                "History-Info: <sip:bob@192.0.2.3>;index=1.1.1;rc=1.1"
            ]);

        IReadOnlyList<SipHistoryInfoEntry> history = SipCallIdentity.FromInvite(invite, trustIdentity: false).HistoryInfo;

        Assert.Equal(["1", "1.1", "1.1.1"], history.Select(entry => entry.Index));
        Assert.Equal("1", history[1].Np);
        Assert.Equal("1.1", history[2].Rc);
        Assert.Equal("sip:bob@biloxi.example.com;p=x", history[0].Target.ToString());
    }

    [Theory]
    [InlineData("<sip:a@example.com>;index=1", true)]
    [InlineData("<sip:a@example.com>;index=1.10.2", true)]
    [InlineData("<sip:a@example.com>;index=0", true)]
    [InlineData("<sip:a@example.com>", true)]
    [InlineData("<sip:a@example.com>;index=01", false)]
    [InlineData("<sip:a@example.com>;index=1..2", false)]
    [InlineData("<sip:a@example.com>;index=1.", false)]
    [InlineData("<sip:a@example.com>;index=a", false)]
    [InlineData("<sip:a@example.com>;index", false)]
    [InlineData("<sip:a@example.com>;index=1;rc=x", false)]
    [InlineData("not an address", false)]
    public void HistoryInfoEntry_ValidatesIndexValues(string text, bool valid)
    {
        Assert.Equal(valid, SipHistoryInfoEntry.TryParse(text, out _));
    }

    [Fact]
    public void HistoryInfoEntry_TelTargetsHaveNoEmbeddedHeaders()
    {
        Assert.True(SipHistoryInfoEntry.TryParse("<tel:+15551234567>;index=1.2", out SipHistoryInfoEntry? entry));
        Assert.Equal("tel:+15551234567", entry.Target.ToString());
        Assert.Null(entry.Reason);
        Assert.False(entry.IsPrivate);
    }
}
