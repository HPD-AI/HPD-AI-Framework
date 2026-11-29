#nullable enable

using HPD.Media.Sip;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;
using static HPD.Audio.Sip.Tests.Trunks.TrunkTestKit;

namespace HPD.Audio.Sip.Tests.Trunks;

public sealed class SipTrunkMatcherTests
{
    private const string Twilio = "54.172.60.0/30";
    private const string Telnyx = "192.76.120.10";

    private static readonly SipCredentials Digest = new() { UserName = "pbx", Password = "s3cret" };

    private static SipTrunk Trunk(string name, string[]? sources = null, string[]? numbers = null, string[]? callers = null,
        SipCredentials? authentication = null, bool trust = false, string? countryCode = null) => new()
    {
        Name = name,
        DefaultCountryCode = countryCode,
        Inbound = new SipInboundTrunk
        {
            AllowedSources = (sources ?? []).Select(SipAddressRange.Parse).ToArray(),
            Numbers = numbers ?? [],
            AllowedCallers = callers ?? [],
            Authentication = authentication,
            TrustIdentity = trust
        }
    };

    private static SipTrunk Registered(string name, string aorUser, SipInboundTrunk? inbound = null) => new()
    {
        Name = name,
        Inbound = inbound,
        Registration = new SipTrunkRegistration
        {
            Registrar = SipUri.Parse("sip:pbx.example.com"),
            AddressOfRecord = SipNameAddress.Parse($"<sip:{aorUser}@pbx.example.com>"),
            Credentials = Digest
        }
    };

    private static SipTrunkMatcher Matcher(params SipTrunk[] trunks) => new(trunks);

    private static void AssertMatched(SipTrunkMatch match, string trunk)
    {
        Assert.Equal(SipTrunkMatchStatus.Matched, match.Status);
        Assert.True(match.IsMatched);
        Assert.Equal(trunk, match.Trunk?.Name);
        Assert.Null(match.ResponseStatus);
    }

    // Specificity: a source match beats an any-source trunk; a number match beats an any-number trunk.
    [Theory]
    [InlineData("54.172.60.1", "+15551234567", "source+number")]
    [InlineData("54.172.60.1", "+15559999999", "source")]
    [InlineData("203.0.113.9", "+15551234567", "number")]
    [InlineData("203.0.113.9", "+15559999999", "any")]
    public void Match_PrefersTheMostSpecificTrunk(string source, string called, string expected)
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("any"),
            Trunk("number", numbers: ["+15551234567"]),
            Trunk("source", sources: [Twilio]),
            Trunk("source+number", sources: [Twilio], numbers: ["+15551234567"]));

        AssertMatched(matcher.Match(Source(source), Call(called)), expected);
    }

    [Fact]
    public void Match_SourceTrunkBeatsAnySourceTrunkForTheSameNumber()
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("open", numbers: ["+15551234567"]),
            Trunk("twilio", sources: [Twilio], numbers: ["+15551234567"]));

        AssertMatched(matcher.Match(Source("54.172.60.2"), Call("+15551234567")), "twilio");
        AssertMatched(matcher.Match(Source("198.51.100.20"), Call("+15551234567")), "open");
    }

    [Fact]
    public void Match_NumberTrunkBeatsAnyNumberTrunkForTheSameSource()
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("all", sources: [Twilio]),
            Trunk("sales", sources: [Twilio], numbers: ["+15551234567"]));

        AssertMatched(matcher.Match(Source("54.172.60.2"), Call("+15551234567")), "sales");
        AssertMatched(matcher.Match(Source("54.172.60.2"), Call("+15557654321")), "all");
    }

    [Fact]
    public void Match_SelectsByDisjointSourcesAndNumbers()
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("twilio", sources: [Twilio]),
            Trunk("telnyx", sources: [Telnyx]),
            Trunk("sales", sources: [Telnyx], numbers: ["+15551234567"]),
            Trunk("support", sources: [Telnyx], numbers: ["+15557654321"]));

        AssertMatched(matcher.Match(Source("54.172.60.3"), Call("+15551234567")), "twilio");
        AssertMatched(matcher.Match(Source(Telnyx), Call("15551234567")), "sales");
        AssertMatched(matcher.Match(Source(Telnyx), Call("+15557654321")), "support");
        AssertMatched(matcher.Match(Source(Telnyx), Call("+15550000000")), "telnyx");
    }

    // Design 6.1 step 2: 403 if the source matches no trunk, 404 if a source-matched trunk does not accept the number.
    [Fact]
    public void Match_UnknownSourceIs403()
    {
        SipTrunkMatch match = Matcher(Trunk("twilio", sources: [Twilio])).Match(Source("203.0.113.1"), Call("+15551234567"));

        Assert.Equal(SipTrunkMatchStatus.UnknownSource, match.Status);
        Assert.Equal(403, match.ResponseStatus);
        Assert.Null(match.Trunk);
        Assert.False(match.IsMatched);
    }

    [Fact]
    public void Match_UnknownNumberFromAKnownSourceIs404()
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("twilio", sources: [Twilio], numbers: ["+15551234567"]),
            Trunk("other", sources: ["198.51.100.0/24"]));

        SipTrunkMatch match = matcher.Match(Source("54.172.60.1"), Call("+15559999999"));

        Assert.Equal(SipTrunkMatchStatus.NumberNotAccepted, match.Status);
        Assert.Equal(404, match.ResponseStatus);
        Assert.Equal("+15559999999", match.CalledNumber?.ToString());
    }

    [Fact]
    public void Match_AnySourceTrunkTurnsUnknownNumbersInto404()
    {
        SipTrunkMatch match = Matcher(Trunk("open", numbers: ["+15551234567"])).Match(Source("203.0.113.1"), Call("+15550000000"));

        Assert.Equal(SipTrunkMatchStatus.NumberNotAccepted, match.Status);
    }

    [Fact]
    public void Match_WithNoInboundTrunksIs403()
    {
        SipTrunkMatcher matcher = Matcher(new SipTrunk { Name = "out", Outbound = new SipOutboundTrunk { Address = "example.com" } });

        Assert.Equal(SipTrunkMatchStatus.UnknownSource, matcher.Match(Source("203.0.113.1"), Call("+15551234567")).Status);
        Assert.Equal(SipTrunkMatchStatus.UnknownSource, Matcher().Match(Source("203.0.113.1"), Call("+15551234567")).Status);
    }

    [Fact]
    public void Match_CalledNumberFallsBackToTheToUser()
    {
        SipTrunkMatcher matcher = Matcher(Trunk("sales", numbers: ["+15551234567"]));
        SipRequest invite = Invite("sip:192.0.2.10", "<sip:+15550001111@carrier.example.net>;tag=1", "<sip:+15551234567@example.com>");

        SipTrunkMatch match = matcher.Match(Source("203.0.113.1"), invite);

        AssertMatched(match, "sales");
        Assert.Equal("+15551234567", match.CalledNumber?.ToString());
    }

    [Theory]
    [InlineData("sip:+15551234567@192.0.2.10")]
    [InlineData("sip:15551234567@192.0.2.10")]
    [InlineData("sip:+1-555-123-4567@192.0.2.10;user=phone")]
    [InlineData("tel:+1-555-123-4567")]
    public void Match_ComparesNumbersByDigits(string requestUri)
    {
        SipTrunkMatcher matcher = Matcher(Trunk("sales", numbers: ["+1 (555) 123-4567"]));
        SipRequest invite = Invite(requestUri, "<sip:+15550001111@carrier.example.net>;tag=1", "<sip:+15551234567@example.com>");

        AssertMatched(matcher.Match(Source("203.0.113.1"), invite), "sales");
    }

    [Fact]
    public void Match_NationalNumbersNeedTheTrunkCountryCode()
    {
        SipRequest national = Call("5551234567");

        Assert.Equal(SipTrunkMatchStatus.NumberNotAccepted,
            Matcher(Trunk("us", numbers: ["+15551234567"])).Match(Source("203.0.113.1"), national).Status);
        AssertMatched(Matcher(Trunk("us", numbers: ["+15551234567"], countryCode: "1")).Match(Source("203.0.113.1"), national), "us");
    }

    [Theory]
    [InlineData("::ffff:54.172.60.1")]
    [InlineData("54.172.60.1")]
    public void Match_TreatsMappedSourcesAsIPv4(string source)
    {
        AssertMatched(Matcher(Trunk("twilio", sources: [Twilio])).Match(Source(source), Call("+15551234567")), "twilio");
    }

    [Fact]
    public void Match_IPv6Sources()
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("v6", sources: ["2001:db8:10::/48"]),
            Trunk("v4", sources: ["192.0.2.0/24"]));

        AssertMatched(matcher.Match(Source("2001:db8:10:1::5"), Call("+15551234567")), "v6");
        AssertMatched(matcher.Match(Source("192.0.2.5"), Call("+15551234567")), "v4");
        Assert.Equal(SipTrunkMatchStatus.UnknownSource, matcher.Match(Source("2001:db8:11::5"), Call("+15551234567")).Status);
    }

    // Ties and ambiguous overlaps are configuration errors found at construction (design 4.1, decision 13).
    [Fact]
    public void Constructor_RefusesTwoAnyTrunks()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => Matcher(Trunk("a"), Trunk("b")));

        Assert.Contains("'a' and 'b'", error.Message);
        Assert.Contains("equal specificity", error.Message);
    }

    // Nested source ranges: the longest matching prefix wins (a PBX inside a provider's broad range).
    [Theory]
    [InlineData("10.1.2.3", "pbx")]
    [InlineData("10.1.2.4", "office")]
    [InlineData("10.200.0.1", "office")]
    [InlineData("::ffff:10.1.2.3", "pbx")]
    [InlineData("::ffff:10.9.9.9", "office")]
    public void Match_NestedIPv4SourcesUseTheLongestPrefix(string source, string expected)
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("office", sources: ["10.0.0.0/8"]),
            Trunk("pbx", sources: ["10.1.2.3/32"]));

        AssertMatched(matcher.Match(Source(source), Call("+15551234567")), expected);
        Assert.Equal(SipTrunkMatchStatus.UnknownSource, matcher.Match(Source("11.0.0.1"), Call("+15551234567")).Status);
    }

    [Theory]
    [InlineData("10.1.2.3", "host")]
    [InlineData("10.1.9.9", "site")]
    [InlineData("10.2.0.1", "region")]
    [InlineData("192.0.2.1", "open")]
    public void Match_ThreeLevelsOfNesting(string source, string expected)
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("open"),
            Trunk("region", sources: ["10.0.0.0/8"]),
            Trunk("host", sources: ["10.1.2.3"]),
            Trunk("site", sources: ["10.1.0.0/16"]));

        AssertMatched(matcher.Match(Source(source), Call("+15551234567")), expected);
    }

    [Theory]
    [InlineData("2001:db8:10:1::5", "pbx")]
    [InlineData("2001:db8:10:2::5", "edge")]
    [InlineData("2001:db8:ffff::1", "provider")]
    public void Match_NestedIPv6SourcesUseTheLongestPrefix(string source, string expected)
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("provider", sources: ["2001:db8::/32"]),
            Trunk("edge", sources: ["2001:db8:10::/48"]),
            Trunk("pbx", sources: ["2001:db8:10:1::/64"]));

        AssertMatched(matcher.Match(Source(source), Call("+15551234567")), expected);
    }

    [Fact]
    public void Match_MappedRangeNestedInsideAnIPv4Range()
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("provider", sources: ["192.0.2.0/24"]),
            Trunk("pbx", sources: ["::ffff:192.0.2.128/121"]));

        AssertMatched(matcher.Match(Source("192.0.2.130"), Call("+15551234567")), "pbx");
        AssertMatched(matcher.Match(Source("::ffff:192.0.2.130"), Call("+15551234567")), "pbx");
        AssertMatched(matcher.Match(Source("192.0.2.5"), Call("+15551234567")), "provider");
    }

    [Fact]
    public void Match_NestedSourceWithNumbersBeatsTheBroadTrunk()
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("office", sources: ["10.0.0.0/8"]),
            Trunk("pbx-sales", sources: ["10.1.2.3/32"], numbers: ["+15551234567"]));

        AssertMatched(matcher.Match(Source("10.1.2.3"), Call("+15551234567")), "pbx-sales");
        AssertMatched(matcher.Match(Source("10.1.2.3"), Call("+15550000000")), "office");
        AssertMatched(matcher.Match(Source("10.7.7.7"), Call("+15551234567")), "office");
    }

    [Fact]
    public void Match_TrunkWithANestedRangeOfItsOwn()
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("a", sources: ["10.0.0.0/8", "10.1.2.3/32"]),
            Trunk("b", sources: ["10.1.0.0/16"]));

        AssertMatched(matcher.Match(Source("10.1.2.3"), Call("+15551234567")), "a");
        AssertMatched(matcher.Match(Source("10.1.2.4"), Call("+15551234567")), "b");
        AssertMatched(matcher.Match(Source("10.2.0.1"), Call("+15551234567")), "a");
    }

    [Fact]
    public void Constructor_RefusesIdenticalRangesWithEqualSpecificity()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => Matcher(
            Trunk("a", sources: ["10.1.0.0/16"]),
            Trunk("b", sources: ["10.1.77.0/16"])));

        Assert.Contains("10.1.0.0/16", error.Message);
        Assert.Contains("equal specificity", error.Message);
    }

    [Fact]
    public void Constructor_AcceptsIdenticalRangesWithDisjointNumbers()
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("sales", sources: [Twilio], numbers: ["+15551234567"]),
            Trunk("support", sources: [Twilio], numbers: ["+15557654321"]));

        AssertMatched(matcher.Match(Source("54.172.60.1"), Call("+15557654321")), "support");
    }

    // The broad trunk restricts numbers, the nested one does not: neither wins on both axes.
    [Fact]
    public void Constructor_RefusesNestedSourceVersusNumberAmbiguity()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => Matcher(
            Trunk("office-sales", sources: ["10.0.0.0/8"], numbers: ["+15551234567"]),
            Trunk("pbx", sources: ["10.1.2.3/32"])));

        Assert.Contains("neither is more specific", error.Message);
        Assert.Contains("10.1.2.3", error.Message);
    }

    [Fact]
    public void Constructor_AcceptsNestedSourceVersusNumberCoveredByATrunkWithBoth()
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("office-sales", sources: ["10.0.0.0/8"], numbers: ["+15551234567"]),
            Trunk("pbx", sources: ["10.1.2.3/32"]),
            Trunk("pbx-sales", sources: ["10.1.2.3/32"], numbers: ["+15551234567"]));

        AssertMatched(matcher.Match(Source("10.1.2.3"), Call("+15551234567")), "pbx-sales");
        AssertMatched(matcher.Match(Source("10.1.2.3"), Call("+15550000000")), "pbx");
        AssertMatched(matcher.Match(Source("10.5.5.5"), Call("+15551234567")), "office-sales");
    }

    [Fact]
    public void Constructor_RefusesTheSameNumberOnTwoAnySourceTrunks()
    {
        Assert.Throws<ArgumentException>(() => Matcher(
            Trunk("a", numbers: ["+15551234567"]),
            Trunk("b", numbers: ["15551234567"])));
    }

    [Fact]
    public void Constructor_RefusesSourceVersusNumberAmbiguity()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => Matcher(
            Trunk("by-source", sources: [Twilio]),
            Trunk("by-number", numbers: ["+15551234567"])));

        Assert.Contains("neither is more specific", error.Message);
    }

    [Fact]
    public void Constructor_AcceptsSourceVersusNumberCoveredByATrunkWithBoth()
    {
        SipTrunkMatcher matcher = Matcher(
            Trunk("by-source", sources: [Twilio]),
            Trunk("by-number", numbers: ["+15551234567"]),
            Trunk("both", sources: [Twilio], numbers: ["15551234567"]));

        AssertMatched(matcher.Match(Source("54.172.60.1"), Call("+15551234567")), "both");
        AssertMatched(matcher.Match(Source("54.172.60.1"), Call("+15550000000")), "by-source");
        AssertMatched(matcher.Match(Source("203.0.113.1"), Call("+15551234567")), "by-number");
    }

    [Fact]
    public void Constructor_RefusesSourceVersusNumberCoveredOnlyInPart()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => Matcher(
            Trunk("by-source", sources: ["54.172.60.0/24"]),
            Trunk("by-number", numbers: ["+15551234567", "+15557654321"]),
            Trunk("both", sources: [Twilio], numbers: ["+15551234567", "+15557654321"])));

        Assert.Contains("54.172.60.0/24", error.Message);
    }

    [Fact]
    public void Constructor_RefusesIPv6Ties()
    {
        Assert.Throws<ArgumentException>(() => Matcher(
            Trunk("a", sources: ["2001:db8::/32"]),
            Trunk("b", sources: ["2001:db8:ffff::/32"])));
    }

    [Fact]
    public void Constructor_RefusesMappedAndPlainIPv4Ties()
    {
        Assert.Throws<ArgumentException>(() => Matcher(
            Trunk("a", sources: ["::ffff:192.0.2.0/120"]),
            Trunk("b", sources: ["192.0.2.0/24"])));
    }

    [Fact]
    public void Constructor_RefusesACoveringTrunkWithAShorterPrefix()
    {
        // "both" restricts numbers but its /24 is shorter than "by-source"'s /30, so it does not outrank it there.
        Assert.Throws<ArgumentException>(() => Matcher(
            Trunk("by-source", sources: [Twilio]),
            Trunk("by-number", numbers: ["+15551234567"]),
            Trunk("both", sources: ["54.172.60.0/24"], numbers: ["+15551234567"])));
    }

    [Fact]
    public void Constructor_AcceptsDisjointTrunks()
    {
        _ = Matcher(
            Trunk("twilio", sources: [Twilio]),
            Trunk("telnyx", sources: [Telnyx]),
            Trunk("sales", sources: [Telnyx], numbers: ["+15551234567"]),
            Trunk("twilio-sales", sources: [Twilio], numbers: ["+15551234567"]),
            Trunk("v6", sources: ["2001:db8::/32"]),
            Trunk("v6-other", sources: ["2001:db9::/32"]));
    }

    [Fact]
    public void Constructor_RefusesDuplicateNamesAndNullTrunks()
    {
        Assert.Throws<ArgumentException>(() => Matcher(Trunk("Twilio", sources: [Twilio]), Trunk("twilio", sources: [Telnyx])));
        Assert.Throws<ArgumentException>(() => new SipTrunkMatcher([null!]));
        Assert.Throws<ArgumentNullException>(() => new SipTrunkMatcher(null!));
    }

    [Fact]
    public void Constructor_ValidatesEveryTrunk()
    {
        Assert.Throws<ArgumentException>(() => Matcher(Trunk("bad", numbers: ["not-a-number"])));
    }

    // Design 6.1 step 3: digest when the trunk has Authentication.
    [Fact]
    public void Match_TrunkWithAuthenticationNeedsDigest()
    {
        SipTrunkMatcher matcher = Matcher(Trunk("pbx", sources: ["198.51.100.0/24"], authentication: Digest));

        SipTrunkMatch challenge = matcher.Match(Source("198.51.100.1"), Call("+15551234567"));
        Assert.Equal(SipTrunkMatchStatus.AuthenticationRequired, challenge.Status);
        Assert.Equal(401, challenge.ResponseStatus);
        Assert.Equal("pbx", challenge.Trunk?.Name);

        AssertMatched(matcher.Match(Source("198.51.100.1"), Call("+15551234567"), new SipTrunkMatchContext { AuthenticatedUser = "pbx" }), "pbx");

        SipTrunkMatch wrongUser = matcher.Match(Source("198.51.100.1"), Call("+15551234567"), new SipTrunkMatchContext { AuthenticatedUser = "other" });
        Assert.Equal(SipTrunkMatchStatus.AuthenticationFailed, wrongUser.Status);
        Assert.Equal(403, wrongUser.ResponseStatus);
    }

    [Fact]
    public void Match_DigestOnlyTrunkAcceptsAnySourceAfterAuthentication()
    {
        SipTrunkMatcher matcher = Matcher(Trunk("plivo", authentication: Digest));

        Assert.Equal(SipTrunkMatchStatus.AuthenticationRequired, matcher.Match(Source("203.0.113.50"), Call("+15551234567")).Status);
        AssertMatched(matcher.Match(Source("203.0.113.50"), Call("+15551234567"), new SipTrunkMatchContext { AuthenticatedUser = "pbx" }), "plivo");
    }

    // Design 6.1 step 4: the caller filter runs after digest.
    [Fact]
    public void Match_CallerFilterRunsAfterAuthentication()
    {
        SipTrunkMatcher matcher = Matcher(Trunk("pbx", authentication: Digest, callers: ["+15550001111"]));

        Assert.Equal(SipTrunkMatchStatus.AuthenticationRequired,
            matcher.Match(Source("203.0.113.1"), Call("+15551234567", caller: "+15559998888")).Status);

        SipTrunkMatch refused = matcher.Match(Source("203.0.113.1"), Call("+15551234567", caller: "+15559998888"),
            new SipTrunkMatchContext { AuthenticatedUser = "pbx" });
        Assert.Equal(SipTrunkMatchStatus.CallerNotAllowed, refused.Status);
        Assert.Equal(403, refused.ResponseStatus);
        Assert.Equal("+15559998888", refused.CallerNumber?.ToString());

        AssertMatched(matcher.Match(Source("203.0.113.1"), Call("+15551234567", caller: "15550001111"),
            new SipTrunkMatchContext { AuthenticatedUser = "pbx" }), "pbx");
    }

    [Fact]
    public void Match_CallerFilterRefusesAnonymousCallers()
    {
        SipTrunkMatcher matcher = Matcher(Trunk("sales", callers: ["+15550001111"]));
        SipRequest invite = Invite("sip:+15551234567@192.0.2.10", "\"Anonymous\" <sip:anonymous@anonymous.invalid>;tag=1", "<sip:+15551234567@192.0.2.10>");

        Assert.Equal(SipTrunkMatchStatus.CallerNotAllowed, matcher.Match(Source("203.0.113.1"), invite).Status);
    }

    [Fact]
    public void Match_CallerFilterUsesTheAssertedIdentityOnlyWhenTrusted()
    {
        string[] headers = ["P-Asserted-Identity: <tel:+15550001111>", "Privacy: id"];
        SipRequest invite = Invite(
            "sip:+15551234567@192.0.2.10", "\"Anonymous\" <sip:anonymous@anonymous.invalid>;tag=1", "<sip:+15551234567@192.0.2.10>", headers);

        AssertMatched(Matcher(Trunk("trusted", callers: ["+15550001111"], trust: true)).Match(Source("203.0.113.1"), invite), "trusted");
        Assert.Equal(SipTrunkMatchStatus.CallerNotAllowed,
            Matcher(Trunk("untrusted", callers: ["+15550001111"])).Match(Source("203.0.113.1"), invite).Status);
    }

    // Registration flows (design 4.3): the Contact user, the AOR user, or the registration's connection.
    [Fact]
    public void Match_RegistrationByAddressOfRecordUser()
    {
        SipTrunkMatcher matcher = Matcher(Registered("ext1001", "1001"), Registered("ext1002", "1002"), Trunk("open"));
        SipRequest invite = Invite("sip:1002@192.0.2.10:5060", "<sip:+15550001111@pbx.example.com>;tag=1", "<sip:1002@pbx.example.com>");

        AssertMatched(matcher.Match(Source("198.51.100.1"), invite), "ext1002");
    }

    [Fact]
    public void Match_RegistrationByContactUser()
    {
        SipTrunkMatcher matcher = Matcher(Registered("ext1001", "1001"), Registered("ext1002", "1002"), Trunk("open"));
        SipRequest invite = Invite("sip:hpd-7f3a@192.0.2.10:5060", "<sip:+15550001111@pbx.example.com>;tag=1", "<sip:1001@pbx.example.com>");
        var context = new SipTrunkMatchContext
        {
            Registrations = [new SipRegistrationBinding("ext1001", "hpd-7f3a", null), new SipRegistrationBinding("ext1002", "hpd-0000", null)]
        };

        AssertMatched(matcher.Match(Source("198.51.100.1"), invite, context), "ext1001");
        AssertMatched(matcher.Match(Source("198.51.100.1"), invite), "open");
    }

    [Fact]
    public void Match_RegistrationByConnection()
    {
        SipTrunkMatcher matcher = Matcher(Registered("telnyx", "hpd-user"), Trunk("open"));
        SipRequest invite = Invite("sip:+15551234567@192.0.2.10", "<sip:+15550001111@sip.telnyx.com>;tag=1", "<sip:+15551234567@sip.telnyx.com>", connectionId: "tcp-42");
        var bindings = new SipRegistrationBinding[] { new("telnyx", "hpd-user", "tcp-42") };

        AssertMatched(matcher.Match(Source("192.76.120.10"), invite, new SipTrunkMatchContext { Registrations = bindings }), "telnyx");
        AssertMatched(matcher.Match(Source("192.76.120.10"), invite, new SipTrunkMatchContext { Registrations = bindings, ConnectionId = "tcp-9" }), "open");
        AssertMatched(matcher.Match(Source("192.76.120.10"), Call("+15551234567"), new SipTrunkMatchContext { Registrations = bindings, ConnectionId = "tcp-42" }), "telnyx");
    }

    [Fact]
    public void Match_RegistrationUserOutranksAnotherRegistrationsConnection()
    {
        SipTrunkMatcher matcher = Matcher(Registered("a", "1001"), Registered("b", "1002"));
        SipRequest invite = Invite("sip:1002@192.0.2.10", "<sip:1001@pbx.example.com>;tag=1", "<sip:1002@pbx.example.com>", connectionId: "shared");
        var context = new SipTrunkMatchContext
        {
            Registrations = [new SipRegistrationBinding("a", "1001", "shared"), new SipRegistrationBinding("b", "1002", "shared")]
        };

        AssertMatched(matcher.Match(Source("198.51.100.1"), invite, context), "b");
    }

    [Fact]
    public void Match_RegistrationOutranksSourceAndNumberTrunks()
    {
        SipTrunkMatcher matcher = Matcher(
            Registered("ext", "15551234567"),
            Trunk("specific", sources: ["198.51.100.0/24"], numbers: ["+15551234567"]));

        AssertMatched(matcher.Match(Source("198.51.100.1"), Call("15551234567")), "ext");
        AssertMatched(matcher.Match(Source("198.51.100.1"), Call("+15551234567")), "specific");
    }

    [Fact]
    public void Match_RegistrationTrunkDoesNotMatchOtherCalls()
    {
        SipTrunkMatcher matcher = Matcher(Registered("ext", "1001"));

        Assert.Equal(SipTrunkMatchStatus.UnknownSource, matcher.Match(Source("198.51.100.1"), Call("+15551234567")).Status);
    }

    [Fact]
    public void Match_RegistrationTrunkInboundPartFilters()
    {
        SipTrunkMatcher matcher = Matcher(Registered("ext", "1001", new SipInboundTrunk
        {
            AllowedSources = [SipAddressRange.Parse("198.51.100.0/24")],
            AllowedCallers = ["+15550001111"],
            Authentication = Digest
        }));
        SipRequest invite = Invite("sip:1001@192.0.2.10", "<sip:+15550001111@pbx.example.com>;tag=1", "<sip:1001@pbx.example.com>");

        Assert.Equal(SipTrunkMatchStatus.UnknownSource, matcher.Match(Source("203.0.113.1"), invite).Status);
        Assert.Equal(SipTrunkMatchStatus.AuthenticationRequired, matcher.Match(Source("198.51.100.1"), invite).Status);
        AssertMatched(matcher.Match(Source("198.51.100.1"), invite, new SipTrunkMatchContext { AuthenticatedUser = "pbx" }), "ext");

        SipTrunkMatcher numbered = Matcher(Registered("ext", "1001", new SipInboundTrunk { Numbers = ["+15551234567"] }));
        Assert.Equal(SipTrunkMatchStatus.NumberNotAccepted, numbered.Match(Source("198.51.100.1"), invite).Status);
    }

    [Fact]
    public void Constructor_RefusesTwoRegistrationsOfTheSameUser()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => Matcher(Registered("a", "1001"), Registered("b", "1001")));

        Assert.Contains("'1001'", error.Message);
    }

    [Fact]
    public void Constructor_RegistrationTrunksDoNotTieWithAnyTrunks()
    {
        _ = Matcher(Registered("ext", "1001"), Trunk("open"));
    }

    [Fact]
    public void TryGetOutboundTrunk_FindsByNameOrTheOnlyOne()
    {
        SipTrunk outbound = new() { Name = "Twilio", Outbound = new SipOutboundTrunk { Address = "acme.pstn.twilio.com" } };
        SipTrunkMatcher single = Matcher(Trunk("inbound-only"), outbound);

        Assert.True(single.TryGetOutboundTrunk(null, out SipTrunk? found));
        Assert.Same(outbound, found);
        Assert.True(single.TryGetOutboundTrunk("twilio", out found));
        Assert.Same(outbound, found);
        Assert.False(single.TryGetOutboundTrunk("inbound-only", out found));
        Assert.Null(found);
        Assert.False(single.TryGetOutboundTrunk("missing", out _));

        SipTrunkMatcher two = Matcher(outbound, Registered("ext", "1001"));
        Assert.False(two.TryGetOutboundTrunk(null, out found));
        Assert.Null(found);
        Assert.True(two.TryGetOutboundTrunk("ext", out found));
        Assert.True(two.TryGetTrunk("EXT", out _));
        Assert.Equal(["Twilio", "ext"], two.Trunks.Select(trunk => trunk.Name));
    }
}
