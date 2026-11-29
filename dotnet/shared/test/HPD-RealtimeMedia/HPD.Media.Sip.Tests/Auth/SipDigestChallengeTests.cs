using HPD.Media.Sip;

namespace HPD.Media.Sip.Tests.Auth;

public sealed class SipDigestChallengeTests
{
    [Fact]
    public void Parses_every_parameter()
    {
        Assert.True(SipDigestChallenge.TryParse(
            "Digest realm=\"api@example.org\", domain=\"sip:example.org\", qop=\"auth, auth-int\", algorithm=SHA-512-256, " +
            "nonce=\"5TsQ\", opaque=\"HRPC\", charset=UTF-8, userhash=true, stale=TRUE, future=\"ignored\"",
            proxy: true, out SipDigestChallenge? challenge));
        Assert.NotNull(challenge);
        Assert.True(challenge.IsProxy);
        Assert.Equal("api@example.org", challenge.Realm);
        Assert.Equal("sip:example.org", challenge.Domain);
        Assert.Equal("5TsQ", challenge.Nonce);
        Assert.Equal("HRPC", challenge.Opaque);
        Assert.Equal("UTF-8", challenge.Charset);
        Assert.Equal("SHA-512-256", challenge.AlgorithmToken);
        Assert.Equal(SipDigestAlgorithm.Sha512_256, challenge.Algorithm);
        Assert.True(challenge.UserHash);
        Assert.True(challenge.Stale);
        Assert.True(challenge.HasQop);
        Assert.True(challenge.QopAuth);
        Assert.True(challenge.QopAuthInt);
        Assert.True(challenge.IsUsable);
    }

    [Fact]
    public void Missing_algorithm_means_md5_and_is_not_echoed()
    {
        SipDigestChallenge challenge = Parse("Digest realm=\"example.net\", nonce=\"YZlVk2GZVGegVBZVKaMHpnxmUA+QyoSl\"");
        Assert.Equal(SipDigestAlgorithm.Md5, challenge.Algorithm);
        Assert.Null(challenge.AlgorithmToken);
        Assert.False(challenge.HasQop);
        Assert.False(challenge.Stale);
        Assert.Null(challenge.Opaque);
    }

    // Formats seen in the field, from the reference tree's captures and test scripts.
    [Theory]
    // Asterisk chan_sip 407 (sipsorcery SIPHeaderUnitTest.cs:321): algorithm first, comma + space.
    [InlineData("Digest algorithm=MD5, realm=\"sip.blueface.ie\", nonce=\"789f00ab\"", "sip.blueface.ie", "789f00ab", "MD5", false)]
    // Asterisk res_pjsip style: no spaces after commas, lower-case algorithm, opaque, qop.
    [InlineData("Digest realm=\"asterisk\",nonce=\"1701234567/0123456789abcdef0123456789abcdef\",opaque=\"1a2b3c4d5e6f7a8b\",algorithm=md5,qop=\"auth\"", "asterisk", "1701234567/0123456789abcdef0123456789abcdef", "md5", true)]
    // FreeSWITCH (sofia-sip): UUID nonce, comma + space, qop last.
    [InlineData("Digest realm=\"192.0.2.10\", nonce=\"3b8c0e52-5c1f-4d3e-9a4b-1f2e3d4c5b6a\", algorithm=MD5, qop=\"auth\"", "192.0.2.10", "3b8c0e52-5c1f-4d3e-9a4b-1f2e3d4c5b6a", "MD5", true)]
    // Huawei SoftX3000 (sipsorcery SIPHeaderUnitTest.cs:359): folded lines, domain, stale=false, no spaces.
    [InlineData("Digest realm=\"huawei\",\r\n nonce=\"248e4b4457f252ae53c859bfe03c4f93\",domain=\"sip:huawei.com\",\r\n stale=false,algorithm=MD5", "huawei", "248e4b4457f252ae53c859bfe03c4f93", "MD5", false)]
    // libre test vector (re/test/sipauth.c:29): quoted algorithm.
    [InlineData("Digest realm=\"example.net\", algorithm=\"SHA-256\", qop=\"auth\", nonce=\"YZlVk2GZVGegVBZVKaMHpnxmUA+QyoS\"", "example.net", "YZlVk2GZVGegVBZVKaMHpnxmUA+QyoS", "SHA-256", true)]
    // sipp script (pjproject tests/pjsua/scripts-sipp/strict-route.xml:47): upper-case scheme.
    [InlineData("DIGEST realm=\"test\", nonce=\"12345\", algorithm=MD5", "test", "12345", "MD5", false)]
    // Unquoted qop and tab separators.
    [InlineData("Digest\trealm=\"r\",\tnonce=\"n\",\tqop=auth", "r", "n", null, true)]
    public void Parses_field_formats(string value, string realm, string nonce, string? algorithmToken, bool qopAuth)
    {
        SipDigestChallenge challenge = Parse(value);
        Assert.Equal(realm, challenge.Realm);
        Assert.Equal(nonce, challenge.Nonce);
        Assert.Equal(algorithmToken, challenge.AlgorithmToken);
        Assert.Equal(qopAuth, challenge.QopAuth);
        Assert.True(challenge.IsUsable);
    }

    [Fact]
    public void Quoted_strings_resolve_escapes()
    {
        SipDigestChallenge challenge = Parse("Digest realm=\"a \\\"quoted\\\" realm, with comma\", nonce=\"x\\\\y\"");
        Assert.Equal("a \"quoted\" realm, with comma", challenge.Realm);
        Assert.Equal("x\\y", challenge.Nonce);
    }

    [Fact]
    public void Unknown_algorithm_or_qop_makes_the_challenge_unusable()
    {
        SipDigestChallenge md2 = Parse("Digest realm=\"sip.linphone.org\", nonce=\"PARV\", opaque=\"+GNywA==\", algorithm=MD2, qop=\"auth\"");
        Assert.Null(md2.Algorithm);
        Assert.Equal("MD2", md2.AlgorithmToken);
        Assert.False(md2.IsUsable);

        SipDigestChallenge authConf = Parse("Digest realm=\"r\", nonce=\"n\", qop=\"auth-conf\"");
        Assert.True(authConf.HasQop);
        Assert.False(authConf.IsUsable);

        SipDigestChallenge mixed = Parse("Digest realm=\"r\", nonce=\"n\", qop=\"auth-conf,auth-int\"");
        Assert.True(mixed.IsUsable);
        Assert.False(mixed.QopAuth);
        Assert.True(mixed.QopAuthInt);
    }

    [Theory]
    [InlineData("Digest nonce=\"n\"")]
    [InlineData("Digest realm=\"r\"")]
    [InlineData("Digest realm=\"r, nonce=\"n\"")]
    [InlineData("Basic realm=\"r\"")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Digest realm=")]
    public void Rejects_unusable_values(string value)
    {
        Assert.False(SipDigestChallenge.TryParse(value, proxy: false, out SipDigestChallenge? challenge));
        Assert.Null(challenge);
    }

    [Fact]
    public void Reads_several_challenges_from_one_value()
    {
        var challenges = new List<SipDigestChallenge>();
        int added = SipDigestChallenge.ParseAll(
            "Basic realm=\"legacy\", Digest realm=\"a\", nonce=\"1\", algorithm=SHA-256, Digest realm=\"a\", nonce=\"1\", algorithm=MD5, Newauth foo=bar",
            proxy: false,
            challenges);
        Assert.Equal(2, added);
        Assert.Equal(SipDigestAlgorithm.Sha256, challenges[0].Algorithm);
        Assert.Equal(SipDigestAlgorithm.Md5, challenges[1].Algorithm);
    }

    [Fact]
    public void Server_challenge_formats_per_rfc7616_quoting_rules()
    {
        SipDigestChallenge challenge = SipDigestChallenge.Create("sip.example.com", "abc", SipDigestAlgorithm.Sha256, qopAuth: true, stale: true);
        Assert.Equal("Digest realm=\"sip.example.com\", nonce=\"abc\", stale=true, algorithm=SHA-256, qop=\"auth\"", challenge.ToHeaderValue());

        SipDigestChallenge reparsed = Parse(challenge.ToHeaderValue());
        Assert.Equal(SipDigestAlgorithm.Sha256, reparsed.Algorithm);
        Assert.True(reparsed.Stale);
        Assert.True(reparsed.QopAuth);
    }

    [Fact]
    public void Parses_authorization_credentials()
    {
        Assert.Equal(SipDigestAuthorizationParse.Parsed, SipDigestAuthorization.TryParse(
            "Digest username=\"Mufasa\", realm=\"http-auth@example.org\", uri=\"/dir/index.html\", algorithm=MD5, " +
            "nonce=\"7ypf\", nc=0000000A, cnonce=\"f2/w\", qop=auth, response=\"8ca523f5e9506fed4657c9700eebdbec\", opaque=\"FQhe\"",
            out SipDigestAuthorization? authorization));
        Assert.NotNull(authorization);
        Assert.Equal("Mufasa", authorization.UserName);
        Assert.Equal("http-auth@example.org", authorization.Realm);
        Assert.Equal("/dir/index.html", authorization.Uri);
        Assert.Equal(SipDigestAlgorithm.Md5, authorization.Algorithm);
        Assert.Equal("7ypf", authorization.Nonce);
        Assert.Equal("0000000A", authorization.NonceCountText);
        Assert.Equal(10u, authorization.NonceCount);
        Assert.Equal("f2/w", authorization.Cnonce);
        Assert.Equal("auth", authorization.Qop);
        Assert.Equal("FQhe", authorization.Opaque);
        Assert.False(authorization.UserHash);
    }

    [Fact]
    public void Decodes_extended_username()
    {
        Assert.Equal(SipDigestAuthorizationParse.Parsed, SipDigestAuthorization.TryParse(
            "Digest username*=UTF-8''J%C3%A4s%C3%B8n%20Doe, realm=\"api@example.org\", uri=\"/doe.json\", nonce=\"n\", response=\"r\"",
            out SipDigestAuthorization? authorization));
        Assert.Equal("Jäsøn Doe", authorization!.UserName);
    }

    [Theory]
    [InlineData("Digest username=\"a\", username*=UTF-8''a, realm=\"r\", uri=\"u\", nonce=\"n\", response=\"x\"")]
    [InlineData("Digest realm=\"r\", uri=\"u\", nonce=\"n\", response=\"x\"")]
    [InlineData("Digest username=\"a\", uri=\"u\", nonce=\"n\", response=\"x\"")]
    [InlineData("Digest username=\"a\", realm=\"r\", nonce=\"n\", response=\"x\"")]
    [InlineData("Digest username=\"a\", realm=\"r\", uri=\"u\", response=\"x\"")]
    [InlineData("Digest username=\"a\", realm=\"r\", uri=\"u\", nonce=\"n\"")]
    [InlineData("Digest username=\"a\", realm=\"r\", uri=\"u\", nonce=\"n\", response=\"x\", qop=auth, nc=00000001")]
    [InlineData("Digest username=\"a\", realm=\"r\", uri=\"u\", nonce=\"n\", response=\"x\", qop=auth, cnonce=\"c\"")]
    [InlineData("Digest username=\"a\", realm=\"r\", uri=\"u\", nonce=\"n\", response=\"x\", qop=auth, cnonce=\"c\", nc=1")]
    [InlineData("Digest username=\"a\", realm=\"r\", uri=\"u\", nonce=\"n\", response=\"x\", nonce=\"m\"")]
    [InlineData("Digest username*=ISO-8859-1''a, realm=\"r\", uri=\"u\", nonce=\"n\", response=\"x\"")]
    [InlineData("Digest username*=UTF-8''%C3, realm=\"r\", uri=\"u\", nonce=\"n\", response=\"x\"")]
    [InlineData("Digest username=\"a, realm=\"r\"")]
    public void Rejects_malformed_credentials(string value)
    {
        Assert.Equal(SipDigestAuthorizationParse.Malformed, SipDigestAuthorization.TryParse(value, out SipDigestAuthorization? authorization));
        Assert.Null(authorization);
    }

    [Fact]
    public void Other_schemes_are_not_digest()
    {
        Assert.Equal(SipDigestAuthorizationParse.NotDigest, SipDigestAuthorization.TryParse("Basic QWxhZGRpbjpvcGVuIHNlc2FtZQ==", out _));
        Assert.Null(SipDigestAuthorization.ReadRealm("Bearer abc"));
        Assert.Equal("r", SipDigestAuthorization.ReadRealm("Digest username=\"a\", realm=\"r\""));
    }

    [Fact]
    public void Redaction_masks_secrets_and_keeps_identity()
    {
        string redacted = SipDigestRedaction.Redact(
            "Digest username=\"alice\", realm=\"example.com\", nonce=\"abc\", uri=\"sip:example.com\", " +
            "response=\"6629fae49393a05397450978507c4ef1\", algorithm=MD5, cnonce=\"0a4f113b\", qop=auth, nc=00000001");
        Assert.Equal(
            "Digest username=\"alice\", realm=\"example.com\", nonce=\"***\", uri=\"sip:example.com\", response=\"***\", " +
            "algorithm=MD5, cnonce=\"***\", qop=auth, nc=00000001",
            redacted);
        Assert.DoesNotContain("6629fae4", redacted);

        Assert.Equal("Basic ***", SipDigestRedaction.Redact("Basic QWxhZGRpbjpvcGVuIHNlc2FtZQ=="));
        Assert.Equal("Bearer ***", SipDigestRedaction.Redact("Bearer abc.def, Digest realm=\"x\""));
        Assert.Equal("nextnonce=\"***\", qop=auth, rspauth=\"***\", cnonce=\"***\", nc=00000001",
            SipDigestRedaction.Redact("nextnonce=\"n2\", qop=auth, rspauth=\"d3ad\", cnonce=\"c\", nc=00000001"));

        // A broken value never leaks what follows the break.
        string broken = SipDigestRedaction.Redact("Digest username=\"a\", response=\"secret");
        Assert.DoesNotContain("secret", broken);
    }

    private static SipDigestChallenge Parse(string value)
    {
        Assert.True(SipDigestChallenge.TryParse(value, proxy: false, out SipDigestChallenge? challenge));
        return challenge!;
    }
}
