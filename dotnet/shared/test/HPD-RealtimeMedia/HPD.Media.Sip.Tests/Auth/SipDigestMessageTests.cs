using System.Text;
using HPD.Media.Sip;
using HPD.Media.Tests.Shared;

namespace HPD.Media.Sip.Tests.Auth;

/// <summary>The digest client and server over <see cref="SipRequest"/> and <see cref="SipResponse"/>.</summary>
public sealed class SipDigestMessageTests
{
    private static readonly byte[] Key = Enumerable.Range(100, 32).Select(i => (byte)i).ToArray();
    private readonly ManualTimeProvider time = new(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public async Task Register_challenge_answer_and_verify()
    {
        var server = new SipDigestServer(new SipDigestServerOptions { Realm = "pbx.example.com", Key = Key, TimeProvider = time });
        SipRequest register = NewRequest(SipMethod.Parse("REGISTER"), "sip:pbx.example.com", cseq: 1);

        Assert.Equal(SipDigestVerificationStatus.Missing, (await server.VerifyAsync(register, Lookup)).Status);
        SipResponse challenge = server.CreateChallenge(register);
        Assert.Equal(401, challenge.StatusCode);
        Assert.Equal(register.CallId, challenge.CallId);
        IReadOnlyList<string> offered = challenge.Headers.GetAll(SipHeaderNames.WwwAuthenticate);
        Assert.Equal(2, offered.Count);
        Assert.Contains("algorithm=MD5", offered[0]);
        Assert.Contains("algorithm=SHA-256", offered[1]);

        var client = new SipDigestClient(new SipCredentials { UserName = "1001", Password = "s3cret" });
        Assert.Equal(SipDigestChallengeOutcome.Retry, client.HandleChallenges(challenge).Outcome);

        // The retry: same Call-ID and From tag, CSeq + 1 (RFC 3261 section 22.2).
        SipRequest retry = NewRequest(SipMethod.Parse("REGISTER"), "sip:pbx.example.com", cseq: 2);
        Assert.Equal(1, client.Authorize(retry));
        string authorization = Assert.Single(retry.Headers.GetAll(SipHeaderNames.Authorization));
        Assert.Contains("algorithm=MD5", authorization);
        Assert.Contains("uri=\"sip:pbx.example.com\"", authorization);
        Assert.Empty(retry.Headers.GetAll(SipHeaderNames.ProxyAuthorization));

        SipDigestVerification verification = await server.VerifyAsync(retry, Lookup);
        Assert.Equal(SipDigestVerificationStatus.Valid, verification.Status);
        Assert.Equal("1001", verification.UserName);

        // Authorizing again replaces the header and advances the nonce count.
        client.BeginRequest();
        client.Authorize(retry);
        Assert.Contains("nc=00000002", Assert.Single(retry.Headers.GetAll(SipHeaderNames.Authorization)));
    }

    [Fact]
    public async Task Proxy_challenge_with_auth_int_over_the_invite_body()
    {
        var server = new SipDigestServer(new SipDigestServerOptions { Realm = "sbc.example.net", Key = Key, TimeProvider = time, Algorithms = [SipDigestAlgorithm.Sha256] });
        SipRequest invite = NewRequest(SipMethod.Invite, "sip:+15550100@sbc.example.net;user=phone", cseq: 1);
        SipResponse challenge = server.CreateChallenge(invite, proxy: true);
        Assert.Equal(407, challenge.StatusCode);
        string offered = Assert.Single(challenge.Headers.GetAll(SipHeaderNames.ProxyAuthenticate));
        Assert.Empty(challenge.Headers.GetAll(SipHeaderNames.WwwAuthenticate));

        // A server that offers auth-int only (rewritten here) gets H(entity-body) over the exact SDP bytes.
        var rewritten = SipResponse.Create(invite, 407);
        rewritten.Headers.Add(SipHeaderNames.ProxyAuthenticate, offered.Replace("qop=\"auth\"", "qop=\"auth-int\""));
        var client = new SipDigestClient(new SipCredentials { UserName = "trunk", Password = "pw" });
        Assert.Equal(SipDigestChallengeOutcome.Retry, client.HandleChallenges(rewritten).Outcome);

        SipRequest retry = NewRequest(SipMethod.Invite, "sip:+15550100@sbc.example.net;user=phone", cseq: 2);
        retry.Body = Encoding.UTF8.GetBytes("v=0\r\no=- 1 1 IN IP4 192.0.2.1\r\ns=-\r\nc=IN IP4 192.0.2.1\r\nt=0 0\r\n");
        client.Authorize(retry);
        string authorization = Assert.Single(retry.Headers.GetAll(SipHeaderNames.ProxyAuthorization));
        Assert.Contains("qop=auth-int", authorization);
        Assert.Contains("uri=\"sip:+15550100@sbc.example.net;user=phone\"", authorization);

        Assert.Equal(SipDigestVerificationStatus.Missing, (await server.VerifyAsync(retry, Lookup)).Status);
        Assert.Equal(SipDigestVerificationStatus.Valid, (await server.VerifyAsync(retry, Lookup, proxy: true)).Status);

        retry.Body = Encoding.UTF8.GetBytes("v=0\r\n");
        Assert.Equal(SipDigestVerificationStatus.WrongResponse, (await server.VerifyAsync(retry, Lookup, proxy: true)).Status);
    }

    [Fact]
    public async Task Stale_challenge_round_trip()
    {
        var server = new SipDigestServer(new SipDigestServerOptions { Realm = "pbx", Key = Key, TimeProvider = time });
        SipRequest request = NewRequest(SipMethod.Parse("OPTIONS"), "sip:pbx", cseq: 1);
        var client = new SipDigestClient(new SipCredentials { UserName = "1001", Password = "s3cret" });
        client.HandleChallenges(server.CreateChallenge(request));
        SipRequest retry = NewRequest(SipMethod.Parse("OPTIONS"), "sip:pbx", cseq: 2);
        client.Authorize(retry);

        time.Advance(TimeSpan.FromMinutes(10));
        SipDigestVerification verification = await server.VerifyAsync(retry, Lookup);
        Assert.True(verification.ChallengeStale);

        SipResponse stale = server.CreateChallenge(retry, stale: verification.ChallengeStale);
        Assert.All(stale.Headers.GetAll(SipHeaderNames.WwwAuthenticate), value => Assert.Contains("stale=true", value));
        Assert.Equal(SipDigestChallengeOutcome.Retry, client.HandleChallenges(stale).Outcome);
        SipRequest third = NewRequest(SipMethod.Parse("OPTIONS"), "sip:pbx", cseq: 3);
        client.Authorize(third);
        Assert.Equal(SipDigestVerificationStatus.Valid, (await server.VerifyAsync(third, Lookup)).Status);
    }

    private static ValueTask<SipDigestSecret?> Lookup(string userName, string realm, CancellationToken cancellationToken) =>
        ValueTask.FromResult<SipDigestSecret?>(userName switch
        {
            "1001" => new SipDigestSecret { Password = "s3cret" },
            "trunk" => new SipDigestSecret { Password = "pw" },
            _ => null
        });

    private static SipRequest NewRequest(SipMethod method, string uri, uint cseq) =>
        SipRequest.Create(
            method,
            SipUri.Parse(uri),
            SipNameAddress.Parse("<sip:1001@pbx.example.com>;tag=a73kszlfl"),
            SipNameAddress.Parse("<sip:1001@pbx.example.com>"),
            "1j9FpLxk3uxtm8tn@192.0.2.10",
            new SipCSeq(cseq, method));
}
