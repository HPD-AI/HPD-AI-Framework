using System.Security.Cryptography;
using System.Text;
using HPD.Media.Sip;

namespace HPD.Media.Sip.Tests.Auth;

/// <summary>
/// Published digest vectors: RFC 2617 section 3.5, RFC 7616 sections 3.9.1 and 3.9.2 (with erratum 4897), RFC 8760
/// section 2.6, and SIPSorcery's captured Asterisk/Blueface vectors (<c>sst/core/SIP/SIPAuthorisationDigestUnitTest.cs</c>).
/// </summary>
public sealed class SipDigestVectorTests
{
    [Fact]
    public void Rfc2617_section_3_5_example()
    {
        SipDigestChallenge challenge = Parse(
            "Digest\r\n realm=\"testrealm@host.com\",\r\n qop=\"auth,auth-int\",\r\n nonce=\"dcd98b7102dd2f0e8b11d0f600bfb0c093\",\r\n opaque=\"5ccc069c403ebaf9f0171e9517f40e41\"");
        string header = SipDigestClient.FormatAuthorization(
            new SipCredentials { UserName = "Mufasa", Password = "Circle Of Life" }, challenge, "GET", "/dir/index.html", [], "0a4f113b", 1);

        Assert.Equal(
            "Digest username=\"Mufasa\", realm=\"testrealm@host.com\", nonce=\"dcd98b7102dd2f0e8b11d0f600bfb0c093\", uri=\"/dir/index.html\", " +
            "response=\"6629fae49393a05397450978507c4ef1\", cnonce=\"0a4f113b\", opaque=\"5ccc069c403ebaf9f0171e9517f40e41\", qop=auth, nc=00000001",
            header);
    }

    [Theory]
    [InlineData("MD5", "8ca523f5e9506fed4657c9700eebdbec")]
    [InlineData("SHA-256", "753927fa0e85d155564e2e272a28d1802ca10daf4496794697cf8db5856cb6c1")]
    public void Rfc7616_section_3_9_1_examples(string algorithm, string expectedResponse)
    {
        // Erratum 4495 (verified): the password is "Circle of Life" with a lower-case "of".
        SipDigestChallenge challenge = Parse(
            $"Digest realm=\"http-auth@example.org\", qop=\"auth, auth-int\", algorithm={algorithm}, " +
            "nonce=\"7ypf/xlj9XXwfDPEoM4URrv/xwf94BcCAzFZH4GiTo0v\", opaque=\"FQhe/qaU925kfnzjCev0ciny7QMkPqMAFRtzCUYo5tdS\"");
        var credentials = new SipCredentials { UserName = "Mufasa", Password = "Circle of Life" };
        string header = SipDigestClient.FormatAuthorization(
            credentials, challenge, "GET", "/dir/index.html", [], "f2/wE4q74E6zIJEtWaHKaf5wv/H5QzzpXusqGemxURZJ", 1);

        Assert.Equal(
            "Digest username=\"Mufasa\", realm=\"http-auth@example.org\", nonce=\"7ypf/xlj9XXwfDPEoM4URrv/xwf94BcCAzFZH4GiTo0v\", " +
            $"uri=\"/dir/index.html\", response=\"{expectedResponse}\", algorithm={algorithm}, cnonce=\"f2/wE4q74E6zIJEtWaHKaf5wv/H5QzzpXusqGemxURZJ\", " +
            "opaque=\"FQhe/qaU925kfnzjCev0ciny7QMkPqMAFRtzCUYo5tdS\", qop=auth, nc=00000001",
            header);
    }

    [Fact]
    public void Rfc7616_section_3_9_2_userhash_example_with_erratum_4897()
    {
        // The username is "Jäsøn Doe" (U+00E4, U+00F8). The RFC's printed username hash and response were computed with
        // SHA-512 truncated to 256 bits; erratum 4897 (https://www.rfc-editor.org/errata/eid4897, status "Reported", checked
        // 2026-11-29) gives the values for SHA-512/256 as FIPS 180-4 section 6.7 defines it: the expected username and
        // response below are the erratum's corrected values, and the cross-check reproduces the RFC's original ones.
        const string userName = "Jäsøn Doe";
        SipDigestChallenge challenge = Parse(
            "Digest realm=\"api@example.org\", qop=\"auth\", algorithm=SHA-512-256, nonce=\"5TsQWLVdgBdmrQ0XsxbDODV+57QdFR34I9HAbC/RVvkK\", " +
            "opaque=\"HRPCssKJSGjCrkzDg8OhwpzCiGPChXYjwrI2QmXDnsOS\", charset=UTF-8, userhash=true");
        Assert.True(challenge.UserHash);
        Assert.Equal("UTF-8", challenge.Charset);

        string header = SipDigestClient.FormatAuthorization(
            new SipCredentials { UserName = userName, Password = "Secret, or not?" },
            challenge, "GET", "/doe.json", [], "NTg6RKcb9boFIAS3KrFK9BGeh+iDa/sm6jUMp2wds69v", 1);

        Assert.Equal(
            "Digest username=\"793263caabb707a56211940d90411ea4a575adeccb7e360aeb624ed06ece9b0b\", realm=\"api@example.org\", " +
            "nonce=\"5TsQWLVdgBdmrQ0XsxbDODV+57QdFR34I9HAbC/RVvkK\", uri=\"/doe.json\", " +
            "response=\"3798d4131c277846293534c3edc11bd8a5e4cdcbff78b05db9d95eeb1cec68a5\", algorithm=SHA-512-256, " +
            "cnonce=\"NTg6RKcb9boFIAS3KrFK9BGeh+iDa/sm6jUMp2wds69v\", opaque=\"HRPCssKJSGjCrkzDg8OhwpzCiGPChXYjwrI2QmXDnsOS\", " +
            "qop=auth, nc=00000001, userhash=true",
            header);

        // Cross-check: the RFC's printed values are reproduced by the same computation over truncated SHA-512, which shows
        // the difference is the hash, not the digest construction.
        static string T(string s) => Convert.ToHexStringLower(SHA512.HashData(Encoding.UTF8.GetBytes(s)).AsSpan(0, 32));
        Assert.Equal("488869477bf257147b804c45308cd62ac4e25eb717b12b298c79e62dcea254ec", T($"{userName}:api@example.org"));
        string ha1 = T($"{userName}:api@example.org:Secret, or not?");
        string ha2 = T("GET:/doe.json");
        Assert.Equal(
            "ae66e67d6b427bd3f120414a82e4acff38e8ecd9101d6c861229025f607a79dd",
            T($"{ha1}:5TsQWLVdgBdmrQ0XsxbDODV+57QdFR34I9HAbC/RVvkK:00000001:NTg6RKcb9boFIAS3KrFK9BGeh+iDa/sm6jUMp2wds69v:auth:{ha2}"));
    }

    [Fact]
    public void Rfc8760_empty_body_hashes_the_empty_string()
    {
        // RFC 8760 section 2.6 item 7: H(entity-body) for an empty body is the hash of "".
        Span<char> hex = stackalloc char[64];
        int length = SipDigest.HashHex(SipDigestAlgorithm.Sha256, [], hex);
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", hex[..length].ToString());
    }

    // SIPSorcery's vectors from Asterisk and Blueface challenges without qop (the RFC 2069 form), including passwords
    // with quote and punctuation characters.
    [Theory]
    [InlineData("asterisk", "aaronxten2", "password", "sip:303@bluesipd", "17190028", "INVITE", "06b931d79a06b4e9426b7efbbd6c8da2")]
    [InlineData("sip.blueface.ie", "aaronnetgear", "!\"$%^&*()_-+=}[{]~#@':;?><,.", "sip:sip.blueface.ie:5060", "1430352056", "REGISTER", "500fd998b609a0f24b45edfe190f2a17")]
    [InlineData("sip.blueface.ie", "aaronxten", "_*!$%^()\"", "sip:sip.blueface.ie", "1263192143", "REGISTER", "54b08b70ed1976068b9e18d38ea59849")]
    [InlineData("asterisk", "aaron", "password", "sip:blueface", "1c8192c9", "REGISTER", "08881d1d56c0b21f11d19f4067da7045")]
    [InlineData("asterisk", "aaron", "password", "sip:blueface", "1c3c7a97", "REGISTER", "1ef20beed71043225873e4f6712e4922")]
    public void Sipsorcery_rfc2069_vectors(string realm, string userName, string password, string uri, string nonce, string method, string expected)
    {
        // The Asterisk chan_sip challenge format of the time (algorithm first, no qop): `ss` test SIPHeaderUnitTest.cs:321.
        SipDigestChallenge challenge = Parse($"Digest algorithm=MD5, realm=\"{realm}\", nonce=\"{nonce}\"");
        string header = SipDigestClient.FormatAuthorization(new SipCredentials { UserName = userName, Password = password }, challenge, method, uri, [], "unused", 1);
        Assert.Contains($"response=\"{expected}\"", header);
        Assert.DoesNotContain("cnonce", header);
        Assert.DoesNotContain("qop", header);
        Assert.DoesNotContain("nc=", header);
    }

    [Fact]
    public void Sipsorcery_aol_vector_with_qop()
    {
        SipDigestChallenge challenge = Parse(
            "Digest realm=\"aol.com\",nonce=\"48e757f3b95250379d63fe29f777984a93831b80\",qop=\"auth\",opaque=\"004533235332435434ffac663e\",algorithm=MD5");
        string header = SipDigestClient.FormatAuthorization(
            new SipCredentials { UserName = "user@aim.com", Password = "password" }, challenge, "INVITE",
            "sip:01135312222222@sip.aol.com;transport=udp", [], "e66ea40d700e8ab69509df4893f4a821", 1);
        Assert.Contains("response=\"6221ea0348e2d5229dd1f3825d633295\"", header);
    }

    [Theory]
    [InlineData(SipDigestAlgorithm.Md5)]
    [InlineData(SipDigestAlgorithm.Sha256)]
    [InlineData(SipDigestAlgorithm.Sha512_256)]
    public void Auth_int_hashes_the_exact_body(SipDigestAlgorithm algorithm)
    {
        byte[] body = Encoding.UTF8.GetBytes("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\n");
        SipDigestChallenge challenge = Parse($"Digest realm=\"r\", nonce=\"n\", qop=\"auth-int\", algorithm={SipDigest.GetName(algorithm)}");
        string header = SipDigestClient.FormatAuthorization(new SipCredentials { UserName = "u", Password = "p" }, challenge, "INVITE", "sip:x@y", body, "c", 1);

        // Second computation straight from RFC 7616 section 3.4 with the hash primitives.
        string ha1 = H(algorithm, "u:r:p");
        string ha2 = H(algorithm, "INVITE:sip:x@y:" + H(algorithm, body));
        string expected = H(algorithm, $"{ha1}:n:00000001:c:auth-int:{ha2}");
        Assert.Contains($"response=\"{expected}\"", header);
        Assert.Contains("qop=auth-int", header);

        // An empty body hashes "" (RFC 8760 section 2.6 item 7).
        string empty = SipDigestClient.FormatAuthorization(new SipCredentials { UserName = "u", Password = "p" }, challenge, "BYE", "sip:x@y", [], "c", 1);
        string emptyHa2 = H(algorithm, "BYE:sip:x@y:" + H(algorithm, []));
        Assert.Contains($"response=\"{H(algorithm, $"{ha1}:n:00000001:c:auth-int:{emptyHa2}")}\"", empty);
    }

    [Theory]
    [InlineData(SipDigestAlgorithm.Md5Sess)]
    [InlineData(SipDigestAlgorithm.Sha256Sess)]
    [InlineData(SipDigestAlgorithm.Sha512_256Sess)]
    public void Session_variants_build_a1_from_nonce_and_cnonce(SipDigestAlgorithm algorithm)
    {
        SipDigestChallenge challenge = Parse($"Digest realm=\"r\", nonce=\"n\", qop=\"auth\", algorithm={SipDigest.GetName(algorithm)}");
        var credentials = new SipCredentials { UserName = "u", Password = "p", Algorithms = [algorithm] };
        string header = SipDigestClient.FormatAuthorization(credentials, challenge, "REGISTER", "sip:example.com", [], "c", 3);

        // RFC 7616 section 3.4.2: A1 = H(username:realm:password):nonce:cnonce.
        string ha1 = H(algorithm, H(algorithm, "u:r:p") + ":n:c");
        string ha2 = H(algorithm, "REGISTER:sip:example.com");
        Assert.Contains($"response=\"{H(algorithm, $"{ha1}:n:00000003:c:auth:{ha2}")}\"", header);
        Assert.Contains($"algorithm={SipDigest.GetName(algorithm)}", header);
        Assert.Contains("nc=00000003", header);
    }

    [Fact]
    public void Precomputed_ha1_gives_the_password_result()
    {
        SipDigestChallenge challenge = Parse("Digest realm=\"http-auth@example.org\", qop=\"auth\", algorithm=SHA-256, nonce=\"7ypf/xlj9XXwfDPEoM4URrv/xwf94BcCAzFZH4GiTo0v\"");
        string ha1 = H(SipDigestAlgorithm.Sha256, "Mufasa:http-auth@example.org:Circle of Life").ToUpperInvariant();
        var credentials = new SipCredentials
        {
            UserName = "Mufasa",
            Realm = "http-auth@example.org",
            Ha1 = new Dictionary<SipDigestAlgorithm, string> { [SipDigestAlgorithm.Sha256] = ha1 }
        };
        string header = SipDigestClient.FormatAuthorization(credentials, challenge, "GET", "/dir/index.html", [], "f2/wE4q74E6zIJEtWaHKaf5wv/H5QzzpXusqGemxURZJ", 1);
        Assert.Contains("response=\"753927fa0e85d155564e2e272a28d1802ca10daf4496794697cf8db5856cb6c1\"", header);
    }

    private static readonly SipDigestAlgorithm[] GateAlgorithms = [SipDigestAlgorithm.Md5, SipDigestAlgorithm.Sha256Sess, SipDigestAlgorithm.Sha512_256];

    [Fact]
    public void Response_computation_allocates_nothing()
    {
        byte[] body = new byte[700];
        Span<char> baseHa1 = stackalloc char[64];
        Span<char> ha1 = stackalloc char[64];
        Span<char> response = stackalloc char[64];
        Span<char> nc = stackalloc char[8];
        string longPassword = new('x', 600);
        Run(baseHa1, ha1, response, nc);

        // The 600-character password goes through a buffer rented from ArrayPool<byte>.Shared, which a gen 2 collection may
        // trim after a gen 2 collection (see AllocationGate). The span locals cannot enter a lambda, so the gate's retry is
        // written out here: one of five passes must allocate nothing.
        long allocated = 0;
        for (int attempt = 0; attempt < 5; attempt++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++)
            {
                Run(baseHa1, ha1, response, nc);
            }

            allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (allocated == 0)
            {
                break;
            }
        }

        Assert.Equal(0, allocated);

        void Run(Span<char> baseHa1, Span<char> ha1, Span<char> response, Span<char> nc)
        {
            foreach (SipDigestAlgorithm algorithm in GateAlgorithms)
            {
                SipDigest.WriteNonceCount(7, nc);
                int b = SipDigest.ComputeBaseHa1(algorithm, "alice", "example.com", longPassword, baseHa1);
                int h = SipDigest.ComputeHa1(algorithm, baseHa1[..b], "nonce", "cnonce", ha1);
                SipDigest.ComputeResponse(algorithm, ha1[..h], "nonce", nc, "cnonce", "auth-int", "INVITE", "sip:bob@example.com", body, response);
                SipDigest.ComputeResponse(algorithm, ha1[..h], "nonce", default, default, default, "ACK", "sip:bob@example.com", default, response);
                SipDigest.FixedTimeHexEquals(response[..SipDigest.GetHexLength(algorithm)], response[..SipDigest.GetHexLength(algorithm)]);
            }
        }
    }

    [Fact]
    public void Algorithm_names_round_trip_and_parse_without_case()
    {
        foreach (SipDigestAlgorithm algorithm in Enum.GetValues<SipDigestAlgorithm>())
        {
            Assert.True(SipDigest.TryParse(SipDigest.GetName(algorithm), out SipDigestAlgorithm parsed));
            Assert.Equal(algorithm, parsed);
            Assert.True(SipDigest.TryParse(SipDigest.GetName(algorithm).ToLowerInvariant(), out parsed));
            Assert.Equal(algorithm, parsed);
        }

        Assert.False(SipDigest.TryParse("MD2", out _));
        Assert.False(SipDigest.TryParse("AKAv1-MD5", out _));
        Assert.False(SipDigest.TryParse("SHA-512", out _));
    }

    [Fact]
    public void Fixed_time_hex_compare_ignores_case_and_rejects_non_hex_aliases()
    {
        Assert.True(SipDigest.FixedTimeHexEquals("6629fae49393a05397450978507c4ef1", "6629FAE49393A05397450978507C4EF1"));
        Assert.False(SipDigest.FixedTimeHexEquals("6629fae49393a05397450978507c4ef1", "6629fae49393a05397450978507c4ef2"));
        Assert.False(SipDigest.FixedTimeHexEquals("6629fae49393a05397450978507c4ef1", "6629fae49393a05397450978507c4ef"));

        // 0x10 | 0x20 is '0' and 'P' | 0x20 is 'p'; neither may pass for a digit or letter.
        Assert.False(SipDigest.FixedTimeHexEquals("00", "\u0010\u0010"));
        Assert.False(SipDigest.FixedTimeHexEquals("0a", "\u0010A"));
        Assert.False(SipDigest.FixedTimeHexEquals("a0", "\u0001\u0010"));
    }

    [Fact]
    public void Nonce_count_is_eight_hex_digits()
    {
        Span<char> nc = stackalloc char[8];
        SipDigest.WriteNonceCount(0x1a, nc);
        Assert.Equal("0000001a", nc.ToString());
        Assert.True(SipDigest.TryParseNonceCount("0000001A", out uint value));
        Assert.Equal(0x1au, value);
        Assert.False(SipDigest.TryParseNonceCount("1", out _));
        Assert.False(SipDigest.TryParseNonceCount("0000001g", out _));
        Assert.False(SipDigest.TryParseNonceCount("+0000001", out _));
    }

    private static SipDigestChallenge Parse(string value)
    {
        Assert.True(SipDigestChallenge.TryParse(value, proxy: false, out SipDigestChallenge? challenge));
        return challenge!;
    }

    internal static string H(SipDigestAlgorithm algorithm, string text) => H(algorithm, Encoding.UTF8.GetBytes(text));

    internal static string H(SipDigestAlgorithm algorithm, byte[] data)
    {
        byte[] hash = SipDigest.GetBase(algorithm) switch
        {
            SipDigestAlgorithm.Md5 => MD5.HashData(data),
            SipDigestAlgorithm.Sha256 => SHA256.HashData(data),
            _ => Sha512Slash256Bytes(data)
        };
        return Convert.ToHexStringLower(hash);

        static byte[] Sha512Slash256Bytes(byte[] data)
        {
            byte[] hash = new byte[32];
            Sha512Slash256.HashData(data, hash);
            return hash;
        }
    }
}
