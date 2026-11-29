#nullable enable

using System.Text;

namespace HPD.Media.Sip.Tests.Tracing;

/// <summary>Trace redaction (design 12.2, decision 33): credentials and SDES keys hidden by default.</summary>
public sealed class SipRedactionTests
{
    private const string Register =
        "REGISTER sip:example.com SIP/2.0\r\n" +
        "Via: SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKabc;rport\r\n" +
        "From: <sip:alice@example.com>;tag=1\r\n" +
        "To: <sip:alice@example.com>\r\n" +
        "Call-ID: c1\r\n" +
        "CSeq: 2 REGISTER\r\n" +
        "Authorization: Digest username=\"alice\", realm=\"example.com\", nonce=\"dcd98b7102dd2f0e\", uri=\"sip:example.com\", " +
        "response=\"6629fae49393a05397450978507c4ef1\", algorithm=MD5, cnonce=\"0a4f113b\", qop=auth, nc=00000001\r\n" +
        "Content-Length: 0\r\n\r\n";

    private static string Redact(string message, SipRedaction? redaction = null) =>
        Encoding.UTF8.GetString((redaction ?? SipRedaction.Default).Apply(Encoding.UTF8.GetBytes(message)).Span);

    [Fact]
    public void AuthorizationSecretsAreMaskedAndIdentityKept()
    {
        string redacted = Redact(Register);
        Assert.DoesNotContain("6629fae49393a05397450978507c4ef1", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("dcd98b7102dd2f0e", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("0a4f113b", redacted, StringComparison.Ordinal);
        Assert.Contains("username=\"alice\"", redacted, StringComparison.Ordinal);
        Assert.Contains("realm=\"example.com\"", redacted, StringComparison.Ordinal);
        Assert.Contains("uri=\"sip:example.com\"", redacted, StringComparison.Ordinal);
        Assert.Contains("algorithm=MD5", redacted, StringComparison.Ordinal);
        Assert.Contains("response=\"***\"", redacted, StringComparison.Ordinal);

        // The redacted message is still a message: everything but the masked values is unchanged.
        SipRequest parsed = Assert.IsType<SipRequest>(SipMessageParser.Parse(Encoding.UTF8.GetBytes(redacted), SipParseMode.Datagram).Message);
        Assert.Equal("c1", parsed.CallId);
    }

    [Fact]
    public void ProxyAuthorizationAndAuthenticationInfoAreMasked()
    {
        string message = Register
            .Replace("Authorization:", "Proxy-Authorization:", StringComparison.Ordinal)
            .Replace("Content-Length: 0", "Authentication-Info: nextnonce=\"47364c23432d2e131a5fb210812c\", rspauth=\"d2a6b3a1\"\r\nContent-Length: 0", StringComparison.Ordinal);
        string redacted = Redact(message);
        Assert.DoesNotContain("6629fae49393a05397450978507c4ef1", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("47364c23432d2e131a5fb210812c", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("d2a6b3a1", redacted, StringComparison.Ordinal);
        Assert.Contains("Proxy-Authorization: Digest username=\"alice\"", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void FoldedAndLowerCaseCredentialHeadersAreMasked()
    {
        string message = Register.Replace(
            "Authorization: Digest username=\"alice\", realm=\"example.com\",",
            "authorization: Digest username=\"alice\",\r\n realm=\"example.com\",",
            StringComparison.Ordinal);
        string redacted = Redact(message);
        Assert.DoesNotContain("6629fae49393a05397450978507c4ef1", redacted, StringComparison.Ordinal);
        Assert.Contains("realm=\"example.com\"", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void OtherSchemesAreMaskedWhole()
    {
        string redacted = Redact(Register.Replace(
            "Authorization: Digest username=\"alice\", realm=\"example.com\", nonce=\"dcd98b7102dd2f0e\", uri=\"sip:example.com\", response=\"6629fae49393a05397450978507c4ef1\", algorithm=MD5, cnonce=\"0a4f113b\", qop=auth, nc=00000001",
            "Authorization: Basic YWxpY2U6c2VjcmV0",
            StringComparison.Ordinal));
        Assert.DoesNotContain("YWxpY2U6c2VjcmV0", redacted, StringComparison.Ordinal);
        Assert.Contains("Authorization: Basic ***", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void SdesInlineKeysAreMaskedWithLifetimeAndMki()
    {
        string sdp =
            "v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\nm=audio 4000 RTP/SAVP 0\r\n" +
            "a=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR|2^20|1:4\r\n" +
            "a=crypto:2 AES_256_CM_HMAC_SHA1_80 inline:d0RmdmcmVCspeEc3QGZiNWpVLFJhQX1cfHAwJSoj;inline:QUJDREVGR0hJSktMTU5PUFFSU1RVVldYWVo1|2^20 UNENCRYPTED_SRTCP\r\n";
        string message = "INVITE sip:bob@example.com SIP/2.0\r\nVia: SIP/2.0/TLS 192.0.2.1;branch=z9hG4bKx\r\nContent-Type: application/sdp\r\n" +
                         $"Content-Length: {sdp.Length}\r\n\r\n{sdp}";
        string redacted = Redact(message);
        Assert.DoesNotContain("PS1uQCVeeCFCanVmcjkpPywjNWhcYD0mXXtxaVBR", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("d0RmdmcmVCspeEc3QGZiNWpVLFJhQX1cfHAwJSoj", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("QUJDREVGR0hJSktMTU5PUFFSU1RVVldYWVo1", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("1:4", redacted, StringComparison.Ordinal);
        Assert.Contains("a=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:***\r\n", redacted, StringComparison.Ordinal);
        Assert.Contains("a=crypto:2 AES_256_CM_HMAC_SHA1_80 inline:***;inline:*** UNENCRYPTED_SRTCP\r\n", redacted, StringComparison.Ordinal);
        Assert.Contains("m=audio 4000 RTP/SAVP 0", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void KeysInEveryMultipartPartAreMasked()
    {
        string body =
            "--b1\r\nContent-Type: application/sdp\r\n\r\nv=0\r\na=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:SECRETKEYSECRETKEYSECRETKEYSECRETKEY12\r\n" +
            "--b1\r\nContent-Type: application/isup\r\n\r\nxyz\r\n--b1--\r\n";
        string message = "INVITE sip:bob@example.com SIP/2.0\r\nContent-Type: multipart/mixed;boundary=b1\r\n" +
                         $"Content-Length: {body.Length}\r\n\r\n{body}";
        string redacted = Redact(message);
        Assert.DoesNotContain("SECRETKEY", redacted, StringComparison.Ordinal);
        Assert.Contains("application/isup", redacted, StringComparison.Ordinal);
    }

    [Fact]
    public void NoneLeavesMessagesUntouchedAndCleanMessagesAreNotCopied()
    {
        Assert.Equal(Register, Redact(Register, SipRedaction.None));
        byte[] clean = Encoding.UTF8.GetBytes("OPTIONS sip:a@b SIP/2.0\r\nContent-Length: 0\r\n\r\n");
        ReadOnlyMemory<byte> result = SipRedaction.Default.Apply(clean);
        Assert.True(System.Runtime.InteropServices.MemoryMarshal.TryGetArray(result, out ArraySegment<byte> segment));
        Assert.Same(clean, segment.Array);
    }

    [Fact]
    public void CredentialsAndKeysCanBeChosenSeparately()
    {
        string sdp = "a=crypto:1 AES_CM_128_HMAC_SHA1_80 inline:KEYKEYKEYKEYKEYKEYKEYKEYKEYKEYKEYKEYKEYK\r\n";
        string message = Register.Replace("Content-Length: 0\r\n\r\n", $"Content-Type: application/sdp\r\nContent-Length: {sdp.Length}\r\n\r\n{sdp}", StringComparison.Ordinal);
        string onlyKeys = Redact(message, new SipRedaction { Credentials = false });
        Assert.Contains("6629fae49393a05397450978507c4ef1", onlyKeys, StringComparison.Ordinal);
        Assert.DoesNotContain("KEYKEYKEY", onlyKeys, StringComparison.Ordinal);
        string onlyCredentials = Redact(message, new SipRedaction { SdesKeys = false });
        Assert.DoesNotContain("6629fae49393a05397450978507c4ef1", onlyCredentials, StringComparison.Ordinal);
        Assert.Contains("KEYKEYKEY", onlyCredentials, StringComparison.Ordinal);
    }

    [Fact]
    public void StringOverloadRedacts()
    {
        Assert.DoesNotContain("6629fae49393a05397450978507c4ef1", SipRedaction.Default.Apply(Register), StringComparison.Ordinal);
        const string clean = "OPTIONS sip:a@b SIP/2.0\r\n\r\n";
        Assert.Same(clean, SipRedaction.Default.Apply(clean));
    }
}
