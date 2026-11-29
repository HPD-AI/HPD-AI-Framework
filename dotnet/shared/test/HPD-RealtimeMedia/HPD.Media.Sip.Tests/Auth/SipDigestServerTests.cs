using System.Text;
using HPD.Media.Sip;
using HPD.Media.Tests.Shared;

namespace HPD.Media.Sip.Tests.Auth;

public sealed class SipDigestServerTests
{
    private const string Realm = "trunk.example.com";
    private const string CallId = "a84b4c76e66710@pc33.example.com";
    private const string Uri = "sip:+15551234567@trunk.example.com";
    private static readonly byte[] Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();

    private readonly ManualTimeProvider time = new(new DateTimeOffset(2026, 11, 29, 12, 0, 0, TimeSpan.Zero));

    [Fact]
    public void Challenges_md5_first_then_sha256_with_one_nonce()
    {
        SipDigestServer server = NewServer();
        string[] values = server.CreateChallengeValues(CallId, stale: false);
        Assert.Equal(2, values.Length);

        SipDigestChallenge md5 = Parse(values[0]);
        SipDigestChallenge sha = Parse(values[1]);
        Assert.Equal(SipDigestAlgorithm.Md5, md5.Algorithm);
        Assert.Equal(SipDigestAlgorithm.Sha256, sha.Algorithm);
        Assert.Equal(md5.Nonce, sha.Nonce);
        Assert.Equal(Realm, md5.Realm);
        Assert.True(md5.QopAuth);
        Assert.False(md5.QopAuthInt);
        Assert.False(md5.Stale);
        Assert.Equal(48, md5.Nonce.Length);
        Assert.StartsWith($"Digest realm=\"{Realm}\", nonce=\"", values[0]);
        Assert.EndsWith(", algorithm=MD5, qop=\"auth\"", values[0]);

        Assert.True(Parse(server.CreateChallengeValues(CallId, stale: true)[0]).Stale);
        Assert.NotEqual(md5.Nonce, Parse(server.CreateChallengeValues(CallId, stale: false)[0]).Nonce);
    }

    [Theory]
    [InlineData(SipDigestAlgorithm.Md5)]
    [InlineData(SipDigestAlgorithm.Md5Sess)]
    [InlineData(SipDigestAlgorithm.Sha256)]
    [InlineData(SipDigestAlgorithm.Sha256Sess)]
    [InlineData(SipDigestAlgorithm.Sha512_256)]
    [InlineData(SipDigestAlgorithm.Sha512_256Sess)]
    public async Task Verifies_client_answers_for_every_algorithm(SipDigestAlgorithm algorithm)
    {
        SipDigestServer server = NewServer(o => o with { Algorithms = [algorithm] });
        string authorization = Answer(server, algorithm);
        SipDigestVerification result = await Verify(server, authorization);
        Assert.Equal(SipDigestVerificationStatus.Valid, result.Status);
        Assert.True(result.IsValid);
        Assert.Equal("alice", result.UserName);
        Assert.Equal(algorithm, result.Algorithm);
    }

    [Fact]
    public async Task Verifies_auth_int_over_the_body()
    {
        SipDigestServer server = NewServer();
        byte[] body = Encoding.UTF8.GetBytes("v=0\r\n");
        SipDigestChallenge challenge = Parse(server.CreateChallengeValues(CallId, false)[0]);
        SipDigestChallenge authInt = Parse(challenge.ToHeaderValue().Replace("qop=\"auth\"", "qop=\"auth-int\""));
        string authorization = SipDigestClient.FormatAuthorization(Alice, authInt, "INVITE", Uri, body, "c1", 1);
        Assert.Contains("qop=auth-int", authorization);

        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, authorization, body: body)).Status);

        SipDigestServer second = NewServer();
        string again = SipDigestClient.FormatAuthorization(Alice, Parse(second.CreateChallengeValues(CallId, false)[0].Replace("qop=\"auth\"", "qop=\"auth-int\"")), "INVITE", Uri, body, "c1", 1);
        Assert.Equal(SipDigestVerificationStatus.WrongResponse, (await Verify(second, again, body: Encoding.UTF8.GetBytes("v=1\r\n"))).Status);
    }

    [Fact]
    public async Task Nonce_count_must_increase()
    {
        SipDigestServer server = NewServer();
        SipDigestChallenge challenge = Parse(server.CreateChallengeValues(CallId, false)[0]);
        string nc1 = SipDigestClient.FormatAuthorization(Alice, challenge, "INVITE", Uri, [], "c", 1);
        string nc2 = SipDigestClient.FormatAuthorization(Alice, challenge, "INVITE", Uri, [], "c", 2);
        string nc5 = SipDigestClient.FormatAuthorization(Alice, challenge, "INVITE", Uri, [], "c", 5);

        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, nc1)).Status);
        Assert.Equal(SipDigestVerificationStatus.Replayed, (await Verify(server, nc1)).Status);
        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, nc5)).Status);
        Assert.Equal(SipDigestVerificationStatus.Replayed, (await Verify(server, nc2)).Status);
        Assert.Equal(SipDigestVerificationStatus.Replayed, (await Verify(server, nc5)).Status);
    }

    [Fact]
    public async Task Without_qop_a_nonce_is_accepted_once_per_cseq()
    {
        SipDigestServer server = NewServer(o => o with { QopAuth = false });
        SipDigestChallenge challenge = Parse(server.CreateChallengeValues(CallId, false)[0]);
        Assert.False(challenge.HasQop);
        string authorization = SipDigestClient.FormatAuthorization(Alice, challenge, "INVITE", Uri, [], "c", 1);
        Assert.DoesNotContain("qop", authorization);

        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, authorization, cseq: 2)).Status);
        Assert.Equal(SipDigestVerificationStatus.Replayed, (await Verify(server, authorization, cseq: 2)).Status);
        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, authorization, cseq: 3)).Status);
    }

    [Fact]
    public async Task Forged_nonce_is_foreign()
    {
        SipDigestServer server = NewServer();
        SipDigestChallenge challenge = Parse(server.CreateChallengeValues(CallId, false)[0]);
        char[] nonce = challenge.Nonce.ToCharArray();
        for (int position = 0; position < nonce.Length; position += 5)
        {
            char[] flipped = (char[])nonce.Clone();
            flipped[position] = flipped[position] == 'A' ? 'B' : 'A';
            SipDigestChallenge forged = Parse(challenge.ToHeaderValue().Replace(challenge.Nonce, new string(flipped)));
            string authorization = SipDigestClient.FormatAuthorization(Alice, forged, "INVITE", Uri, [], "c", 1);
            Assert.Equal(SipDigestVerificationStatus.ForeignNonce, (await Verify(server, authorization)).Status);
        }

        foreach (string bogus in new[] { "", "abc", new string('A', 48), challenge.Nonce + "A", challenge.Nonce[..47] + "*" })
        {
            SipDigestChallenge forged = Parse(challenge.ToHeaderValue().Replace(challenge.Nonce, bogus));
            Assert.Equal(SipDigestVerificationStatus.ForeignNonce, (await Verify(server, SipDigestClient.FormatAuthorization(Alice, forged, "INVITE", Uri, [], "c", 1))).Status);
        }
    }

    [Fact]
    public async Task Nonce_is_bound_to_the_call_id()
    {
        SipDigestServer server = NewServer();
        string authorization = Answer(server, SipDigestAlgorithm.Md5);
        Assert.Equal(SipDigestVerificationStatus.ForeignNonce, (await Verify(server, authorization, callId: "other-call@example.com")).Status);

        SipDigestServer unbound = NewServer(o => o with { BindNonceToCallId = false });
        string free = Answer(unbound, SipDigestAlgorithm.Md5);
        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(unbound, free, callId: "other-call@example.com")).Status);
    }

    [Fact]
    public async Task Nonce_from_another_key_or_realm_is_foreign_and_a_shared_key_verifies()
    {
        SipDigestServer issuer = NewServer();
        string authorization = Answer(issuer, SipDigestAlgorithm.Md5);

        SipDigestServer otherKey = NewServer(o => o with { Key = Enumerable.Repeat((byte)9, 32).ToArray() });
        Assert.Equal(SipDigestVerificationStatus.ForeignNonce, (await Verify(otherKey, authorization)).Status);

        SipDigestServer sameKey = NewServer();
        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(sameKey, authorization)).Status);
    }

    [Fact]
    public async Task Expired_nonce_with_a_right_response_is_stale()
    {
        SipDigestServer server = NewServer();
        string authorization = Answer(server, SipDigestAlgorithm.Md5);
        string wrong = Answer(server, SipDigestAlgorithm.Md5, password: "wrong");

        time.Advance(TimeSpan.FromMinutes(5) + TimeSpan.FromSeconds(1));
        SipDigestVerification result = await Verify(server, authorization);
        Assert.Equal(SipDigestVerificationStatus.StaleNonce, result.Status);
        Assert.True(result.ChallengeStale);

        // A wrong password is never answered stale (RFC 2617 section 3.2.1: stale only with a valid digest).
        Assert.Equal(SipDigestVerificationStatus.WrongResponse, (await Verify(server, wrong)).Status);
    }

    [Fact]
    public async Task Nonce_within_its_lifetime_is_fresh()
    {
        SipDigestServer server = NewServer();
        string authorization = Answer(server, SipDigestAlgorithm.Sha256);
        time.Advance(TimeSpan.FromMinutes(4) + TimeSpan.FromSeconds(59));
        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, authorization)).Status);
    }

    [Fact]
    public async Task Nonce_from_the_future_beyond_clock_skew_is_stale()
    {
        var ahead = new ManualTimeProvider(time.GetUtcNow() + TimeSpan.FromMinutes(2));
        SipDigestServer issuer = NewServer(o => o with { TimeProvider = ahead });
        string authorization = Answer(issuer, SipDigestAlgorithm.Md5);
        Assert.Equal(SipDigestVerificationStatus.StaleNonce, (await Verify(NewServer(), authorization)).Status);
    }

    [Fact]
    public async Task Reports_wrong_unknown_missing_and_disallowed()
    {
        SipDigestServer server = NewServer();
        Assert.Equal(SipDigestVerificationStatus.WrongResponse, (await Verify(server, Answer(server, SipDigestAlgorithm.Md5, password: "nope"))).Status);
        Assert.Equal(SipDigestVerificationStatus.UnknownUser, (await Verify(server, Answer(server, SipDigestAlgorithm.Md5, userName: "mallory"))).Status);
        Assert.Equal(SipDigestVerificationStatus.Missing, (await Verify(server, [])).Status);
        Assert.Equal(SipDigestVerificationStatus.Missing, (await Verify(server, ["Basic YTpi"])).Status);

        string otherRealm = Answer(server, SipDigestAlgorithm.Md5).Replace($"realm=\"{Realm}\"", "realm=\"elsewhere\"");
        Assert.Equal(SipDigestVerificationStatus.Missing, (await Verify(server, otherRealm)).Status);

        SipDigestServer sha512Server = NewServer(o => o with { Algorithms = [SipDigestAlgorithm.Sha512_256] });
        string sha512 = Answer(sha512Server, SipDigestAlgorithm.Sha512_256);
        Assert.Equal(SipDigestVerificationStatus.AlgorithmNotAllowed, (await Verify(server, sha512)).Status);

        string unknownAlgorithm = Answer(server, SipDigestAlgorithm.Md5).Replace("algorithm=MD5", "algorithm=MD2");
        Assert.Equal(SipDigestVerificationStatus.AlgorithmNotAllowed, (await Verify(server, unknownAlgorithm)).Status);
    }

    [Fact]
    public async Task Picks_our_realm_and_an_offered_algorithm_among_several_headers()
    {
        SipDigestServer server = NewServer();
        string ours = Answer(server, SipDigestAlgorithm.Sha256);
        string foreign = Answer(NewServer(o => o with { Realm = "proxy.example" }), SipDigestAlgorithm.Md5);
        SipDigestVerification result = await Verify(server, [foreign, "Basic YTpi", ours]);
        Assert.Equal(SipDigestVerificationStatus.Valid, result.Status);
        Assert.Equal(SipDigestAlgorithm.Sha256, result.Algorithm);
    }

    [Fact]
    public async Task Malformed_credentials()
    {
        SipDigestServer server = NewServer();
        string valid = Answer(server, SipDigestAlgorithm.Md5);
        Assert.Equal(SipDigestVerificationStatus.Malformed, (await Verify(server, valid.Replace("nc=00000001", "nc=1"))).Status);
        Assert.Equal(SipDigestVerificationStatus.Malformed, (await Verify(server, valid.Replace("qop=auth", "qop=auth-conf"))).Status);
        Assert.Equal(SipDigestVerificationStatus.Malformed, (await Verify(server, valid + ", userhash=true")).Status);

        // The uri must be the Request-URI (RFC 7616 section 3.4.6).
        Assert.Equal(SipDigestVerificationStatus.Malformed, (await Verify(server, valid, requestUri: "sip:other@trunk.example.com")).Status);
        Assert.Equal(SipDigestVerificationStatus.Malformed, (await Verify(server, $"Digest realm=\"{Realm}\", nonce=\"x\"")).Status);
    }

    [Fact]
    public async Task Response_case_does_not_matter()
    {
        SipDigestServer server = NewServer();
        string authorization = Answer(server, SipDigestAlgorithm.Md5);
        string response = SipDigestClientTests.Param(authorization, "response");
        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, authorization.Replace(response, response.ToUpperInvariant()))).Status);
    }

    [Fact]
    public async Task Ha1_secrets_verify_and_missing_ha1_is_not_allowed()
    {
        string md5Ha1 = SipDigestVectorTests.H(SipDigestAlgorithm.Md5, $"alice:{Realm}:secret");
        var secret = new SipDigestSecret { Ha1 = new Dictionary<SipDigestAlgorithm, string> { [SipDigestAlgorithm.Md5] = md5Ha1.ToUpperInvariant() } };
        SipDigestSecretLookup lookup = (_, _, _) => ValueTask.FromResult<SipDigestSecret?>(secret);
        SipDigestServer server = NewServer();

        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, [Answer(server, SipDigestAlgorithm.Md5)], lookup: lookup)).Status);
        Assert.Equal(SipDigestVerificationStatus.AlgorithmNotAllowed, (await Verify(server, [Answer(server, SipDigestAlgorithm.Sha256)], lookup: lookup)).Status);

        var broken = new SipDigestSecret { Ha1 = new Dictionary<SipDigestAlgorithm, string> { [SipDigestAlgorithm.Md5] = "zz" } };
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Verify(server, [Answer(server, SipDigestAlgorithm.Md5)], lookup: (_, _, _) => ValueTask.FromResult<SipDigestSecret?>(broken)));
    }

    [Fact]
    public async Task Lookup_receives_user_realm_and_token()
    {
        SipDigestServer server = NewServer();
        using var cts = new CancellationTokenSource();
        (string, string, CancellationToken)? seen = null;
        SipDigestSecretLookup lookup = (user, realm, token) =>
        {
            seen = (user, realm, token);
            return ValueTask.FromResult<SipDigestSecret?>(new SipDigestSecret { Password = "secret" });
        };
        await server.VerifyAsync(Request(), [Answer(server, SipDigestAlgorithm.Md5)], lookup, cts.Token);
        Assert.Equal(("alice", Realm, cts.Token), seen);
    }

    [Fact]
    public async Task Full_replay_cache_answers_older_forgotten_nonces_stale()
    {
        SipDigestServer server = NewServer(o => o with { ReplayCacheCapacity = 2 });
        string first = Answer(server, SipDigestAlgorithm.Md5);
        time.Advance(TimeSpan.FromSeconds(1));
        string second = Answer(server, SipDigestAlgorithm.Md5);
        time.Advance(TimeSpan.FromSeconds(1));
        string third = Answer(server, SipDigestAlgorithm.Md5);
        time.Advance(TimeSpan.FromSeconds(1));
        string unused = Answer(server, SipDigestAlgorithm.Md5);

        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, first)).Status);
        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, second)).Status);

        // The cache drops "first" (still live) to admit "third": "first" can no longer be tracked, so it is stale, not
        // replayable. A nonce issued later still verifies.
        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, third)).Status);
        Assert.Equal(SipDigestVerificationStatus.StaleNonce, (await Verify(server, first)).Status);
        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, unused)).Status);
    }

    [Fact]
    public async Task Expired_entries_make_room_in_the_replay_cache()
    {
        SipDigestServer server = NewServer(o => o with { ReplayCacheCapacity = 1 });
        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, Answer(server, SipDigestAlgorithm.Md5))).Status);
        string pending = Answer(server, SipDigestAlgorithm.Md5);
        time.Advance(TimeSpan.FromMinutes(6));

        // The first entry expired, so the new nonce takes its place without dropping live state: a nonce issued after
        // the expired one but before this one still verifies.
        string between = Answer(server, SipDigestAlgorithm.Md5);
        time.Advance(TimeSpan.FromSeconds(1));
        string fresh = Answer(server, SipDigestAlgorithm.Md5);
        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, fresh)).Status);
        Assert.Equal(SipDigestVerificationStatus.StaleNonce, (await Verify(server, pending)).Status);

        // "between" displaces the live "fresh" entry (capacity 1), which raises the watermark to fresh's issue time:
        // "fresh" can then never be replayed; it is answered stale.
        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, between)).Status);
        Assert.Equal(SipDigestVerificationStatus.StaleNonce, (await Verify(server, fresh)).Status);
    }

    [Fact]
    public async Task Concurrent_replays_verify_exactly_once()
    {
        SipDigestServer server = NewServer();
        string authorization = Answer(server, SipDigestAlgorithm.Sha256);
        Task<SipDigestVerification>[] attempts = Enumerable.Range(0, 64)
            .Select(_ => Task.Run(() => Verify(server, authorization)))
            .ToArray();
        SipDigestVerification[] results = await Task.WhenAll(attempts);
        Assert.Equal(1, results.Count(r => r.Status == SipDigestVerificationStatus.Valid));
        Assert.Equal(63, results.Count(r => r.Status == SipDigestVerificationStatus.Replayed));
    }

    [Fact]
    public void Validates_options()
    {
        Assert.Throws<ArgumentException>(() => NewServer(o => o with { Realm = "" }));
        Assert.Throws<ArgumentException>(() => NewServer(o => o with { Key = new byte[31] }));
        Assert.Throws<ArgumentException>(() => NewServer(o => o with { Algorithms = [] }));
        Assert.Throws<ArgumentException>(() => NewServer(o => o with { Algorithms = [SipDigestAlgorithm.Md5, SipDigestAlgorithm.Md5] }));
        Assert.Throws<ArgumentException>(() => NewServer(o => o with { Algorithms = [(SipDigestAlgorithm)9] }));
        Assert.Throws<ArgumentException>(() => NewServer(o => o with { NonceLifetime = TimeSpan.Zero }));
        Assert.Throws<ArgumentException>(() => NewServer(o => o with { ReplayCacheCapacity = 0 }));
    }

    [Fact]
    public async Task Key_is_copied()
    {
        byte[] key = (byte[])Key.Clone();
        var server = new SipDigestServer(new SipDigestServerOptions { Realm = Realm, Key = key, TimeProvider = time });
        string authorization = Answer(server, SipDigestAlgorithm.Md5);
        key.AsSpan().Clear();
        Assert.Equal(SipDigestVerificationStatus.Valid, (await Verify(server, authorization)).Status);
    }

    private static readonly SipCredentials Alice = new() { UserName = "alice", Password = "secret" };

    private SipDigestServer NewServer(Func<SipDigestServerOptions, SipDigestServerOptions>? adjust = null)
    {
        var options = new SipDigestServerOptions { Realm = Realm, Key = Key, TimeProvider = time };
        return new SipDigestServer(adjust is null ? options : adjust(options));
    }

    private static string Answer(SipDigestServer server, SipDigestAlgorithm algorithm, string userName = "alice", string password = "secret")
    {
        SipDigestChallenge challenge = Parse(SipDigestChallenge.Create(server.Realm, server.CreateNonce(CallId), algorithm, qopAuth: true, stale: false).ToHeaderValue());
        var credentials = new SipCredentials { UserName = userName, Password = password, Algorithms = [algorithm] };
        var client = new SipDigestClient([credentials], () => "0a4f113b");
        Assert.Equal(SipDigestChallengeOutcome.Retry, client.HandleChallenges(401, [challenge]).Outcome);
        var headers = new List<SipDigestHeader>();
        client.WriteAuthorizations("INVITE", Uri, [], headers);
        return Assert.Single(headers).Value;
    }

    private static Task<SipDigestVerification> Verify(
        SipDigestServer server, string authorization, string callId = CallId, uint cseq = 1, string requestUri = Uri, byte[]? body = null) =>
        Verify(server, [authorization], callId, cseq, requestUri, body);

    private static async Task<SipDigestVerification> Verify(
        SipDigestServer server, string[] authorizations, string callId = CallId, uint cseq = 1, string requestUri = Uri, byte[]? body = null,
        SipDigestSecretLookup? lookup = null)
    {
        lookup ??= (user, realm, _) => ValueTask.FromResult(user == "alice" && realm == Realm ? new SipDigestSecret { Password = "secret" } : null);
        return await server.VerifyAsync(Request(callId, cseq, requestUri, body), authorizations, lookup, CancellationToken.None);
    }

    private static SipDigestRequestData Request(string callId = CallId, uint cseq = 1, string requestUri = Uri, byte[]? body = null) =>
        new("INVITE", requestUri, callId, cseq, body ?? []);

    private static SipDigestChallenge Parse(string value)
    {
        Assert.True(SipDigestChallenge.TryParse(value, proxy: false, out SipDigestChallenge? challenge));
        return challenge!;
    }
}
