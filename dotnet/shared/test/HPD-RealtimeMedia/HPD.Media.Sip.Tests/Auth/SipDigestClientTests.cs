using HPD.Media.Sip;

namespace HPD.Media.Sip.Tests.Auth;

public sealed class SipDigestClientTests
{
    private static readonly SipCredentials Alice = new() { UserName = "alice", Password = "secret" };

    [Fact]
    public void Answers_exactly_one_challenge_per_realm_in_server_order()
    {
        // The RFC 7616 section 3.9.1 response lists SHA-256 first, then MD5 for the same realm.
        SipDigestClient client = NewClient(Alice);
        Assert.Equal(SipDigestChallengeOutcome.Retry, client.HandleChallenges(401, [
            Www("realm=\"a\", nonce=\"n1\", algorithm=SHA-256, qop=\"auth\""),
            Www("realm=\"a\", nonce=\"n1\", algorithm=MD5, qop=\"auth\"")]).Outcome);

        List<SipDigestHeader> headers = Write(client);
        SipDigestHeader header = Assert.Single(headers);
        Assert.False(header.Proxy);
        Assert.Contains("algorithm=SHA-256", header.Value);
    }

    [Fact]
    public void Md5_first_gets_md5()
    {
        SipDigestClient client = NewClient(Alice);
        client.HandleChallenges(401, [Www("realm=\"a\", nonce=\"n\", algorithm=MD5"), Www("realm=\"a\", nonce=\"n\", algorithm=SHA-256")]);
        Assert.Contains("algorithm=MD5", Assert.Single(Write(client)).Value);
    }

    [Fact]
    public void Skips_unknown_and_disallowed_algorithms()
    {
        // pjproject tests/pjsua/scripts-sipp/uas-auth-two-algo.xml: SHA-256, MD5, MD2 for one realm.
        var md5Only = new SipCredentials { UserName = "alice", Password = "secret", Algorithms = [SipDigestAlgorithm.Md5] };
        SipDigestClient client = NewClient(md5Only);
        client.HandleChallenges(401, [
            Www("realm=\"sip.linphone.org\", nonce=\"PARV4gAAAADgw3asAADW8zsi5BEAAAAA\", opaque=\"+GNywA==\", algorithm=SHA-256, qop=\"auth\""),
            Www("realm=\"sip.linphone.org\", nonce=\"PARV4gAAAADgw3asAADW8zsi5BEAAAAA\", opaque=\"+GNywA==\", algorithm=MD5, qop=\"auth\""),
            Www("realm=\"sip.linphone.org\", nonce=\"PARV4gAAAADgw3asAADW8zsi5BEAAAAA\", opaque=\"+GNywA==\", algorithm=MD2, qop=\"auth\"")]);
        string value = Assert.Single(Write(client)).Value;
        Assert.Contains("algorithm=MD5", value);
        Assert.Contains("opaque=\"+GNywA==\"", value);

        SipDigestClient md2 = NewClient(Alice);
        Assert.Equal(SipDigestChallengeOutcome.NoUsableChallenge, md2.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n\", algorithm=MD2")]).Outcome);

        // Session variants are opt-in.
        Assert.Equal(SipDigestChallengeOutcome.NoUsableChallenge,
            NewClient(Alice).HandleChallenges(401, [Www("realm=\"r\", nonce=\"n\", algorithm=SHA-256-sess")]).Outcome);
    }

    [Fact]
    public void Client_order_prefers_the_credentials_order()
    {
        var credentials = Alice with { Selection = SipDigestSelection.ClientOrder, Algorithms = [SipDigestAlgorithm.Sha512_256, SipDigestAlgorithm.Md5] };
        SipDigestClient client = NewClient(credentials);
        client.HandleChallenges(401, [
            Www("realm=\"a\", nonce=\"n\", algorithm=MD5"),
            Www("realm=\"a\", nonce=\"n\", algorithm=SHA-256"),
            Www("realm=\"a\", nonce=\"n\", algorithm=SHA-512-256")]);
        Assert.Contains("algorithm=SHA-512-256", Assert.Single(Write(client)).Value);
    }

    [Fact]
    public void Proxy_and_registrar_challenges_are_both_kept()
    {
        SipDigestClient client = NewClient(Alice);
        Assert.Equal(SipDigestChallengeOutcome.Retry, client.HandleChallenges(407, [Proxy("realm=\"proxy\", nonce=\"p1\", qop=\"auth\"")]).Outcome);
        Assert.Single(Write(client));

        Assert.Equal(SipDigestChallengeOutcome.Retry, client.HandleChallenges(401, [Www("realm=\"registrar\", nonce=\"r1\", qop=\"auth\"")]).Outcome);
        List<SipDigestHeader> headers = Write(client);
        Assert.Equal(2, headers.Count);
        Assert.True(headers[0].Proxy);
        Assert.Contains("realm=\"proxy\"", headers[0].Value);
        Assert.Contains("nc=00000002", headers[0].Value);
        Assert.False(headers[1].Proxy);
        Assert.Contains("realm=\"registrar\"", headers[1].Value);
        Assert.Contains("nc=00000001", headers[1].Value);
    }

    [Fact]
    public void Same_realm_in_www_and_proxy_are_separate()
    {
        SipDigestClient client = NewClient(Alice);
        client.HandleChallenges(407, [Proxy("realm=\"x\", nonce=\"1\""), Www("realm=\"x\", nonce=\"2\"")]);
        List<SipDigestHeader> headers = Write(client);
        Assert.Equal(2, headers.Count);
        Assert.NotEqual(headers[0].Proxy, headers[1].Proxy);
    }

    [Fact]
    public void Qop_auth_preferred_auth_int_only_when_alone_rfc2069_without_qop()
    {
        Assert.Contains("qop=auth,", Answer("realm=\"r\", nonce=\"n\", qop=\"auth-int,auth\""));
        Assert.Contains("qop=auth-int,", Answer("realm=\"r\", nonce=\"n\", qop=\"auth-int\""));

        string plain = Answer("realm=\"r\", nonce=\"n\"");
        Assert.DoesNotContain("qop", plain);
        Assert.DoesNotContain("cnonce", plain);
        Assert.DoesNotContain("nc=", plain);
        Assert.DoesNotContain("algorithm", plain);
    }

    [Fact]
    public void Echoes_algorithm_and_opaque_exactly()
    {
        string value = Answer("realm=\"asterisk\",nonce=\"1701234567/0123\",opaque=\"1a2b\",algorithm=md5,qop=\"auth\"");
        Assert.Contains("algorithm=md5,", value);
        Assert.Contains("opaque=\"1a2b\"", value);
        Assert.Contains("uri=\"sip:bob@example.com\"", value);
    }

    [Fact]
    public void Nonce_count_increments_per_nonce_and_cnonce_is_kept()
    {
        SipDigestClient client = NewClient(Alice);
        client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n1\", qop=\"auth\"")]);
        string first = Assert.Single(Write(client)).Value;
        Assert.Contains("nc=00000001", first);

        // Pre-emptive credentials on the next requests of a dialog (design section 9.2).
        client.BeginRequest();
        string second = Assert.Single(Write(client)).Value;
        client.BeginRequest();
        string third = Assert.Single(Write(client)).Value;
        Assert.Contains("nc=00000002", second);
        Assert.Contains("nc=00000003", third);
        Assert.Equal(Param(first, "cnonce"), Param(third, "cnonce"));
        Assert.NotEqual(Param(first, "response"), Param(second, "response"));
    }

    [Fact]
    public void Random_cnonce_is_16_bytes_hex_and_new_per_nonce()
    {
        var client = new SipDigestClient(Alice);
        client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n1\", qop=\"auth\"")]);
        string first = Param(Assert.Single(Write(client)).Value, "cnonce");
        Assert.Equal(32, first.Length);
        Assert.True(first.All(Uri.IsHexDigit));

        client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n2\", qop=\"auth\", stale=true")]);
        string second = Param(Assert.Single(Write(client)).Value, "cnonce");
        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Stale_nonce_retries_without_failing_up_to_three_times()
    {
        SipDigestClient client = NewClient(Alice);
        Assert.Equal(SipDigestChallengeOutcome.Retry, client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n0\", qop=\"auth\"")]).Outcome);
        Write(client);
        for (int i = 1; i <= SipDigestClient.MaxStaleRetries; i++)
        {
            Assert.Equal(SipDigestChallengeOutcome.Retry, client.HandleChallenges(401, [Www($"realm=\"r\", nonce=\"n{i}\", qop=\"auth\", stale=true")]).Outcome);
            string value = Assert.Single(Write(client)).Value;
            Assert.Contains($"nonce=\"n{i}\"", value);
            Assert.Contains("nc=00000001", value);
        }

        SipDigestChallengeResult result = client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n9\", qop=\"auth\", stale=true")]);
        Assert.Equal(SipDigestChallengeOutcome.StaleLimit, result.Outcome);
        Assert.Equal("r", result.Realm);
        Assert.NotNull(result.ToException());
    }

    [Fact]
    public void Stale_limit_is_reported_before_the_round_limit()
    {
        SipDigestClient client = NewClient(Alice);
        client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n0\"")]);
        Write(client);
        for (int i = 1; i <= 3; i++)
        {
            client.HandleChallenges(401, [Www($"realm=\"r\", nonce=\"n{i}\", stale=true")]);
            Write(client);
        }

        // Round 5: a fourth stale nonce.
        SipDigestChallengeResult result = client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n4\", stale=true")]);
        Assert.Equal(SipDigestChallengeOutcome.StaleLimit, result.Outcome);
        SipAuthenticationFailedException exception = result.ToException()!;
        Assert.Equal(SipAuthenticationFailureReason.StaleNonceLimit, exception.Reason);
        Assert.Equal(401, exception.StatusCode);
    }

    [Fact]
    public void Repeated_challenge_without_stale_is_a_rejection()
    {
        SipDigestClient client = NewClient(Alice);
        client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n1\"")]);
        Write(client);

        SipDigestChallengeResult result = client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n2\"")]);
        Assert.Equal(SipDigestChallengeOutcome.Rejected, result.Outcome);
        Assert.Equal("r", result.Realm);
        SipAuthenticationFailedException exception = result.ToException()!;
        Assert.Equal(SipAuthenticationFailureReason.CredentialsRejected, exception.Reason);
        Assert.Equal("r", exception.Realm);
        Assert.DoesNotContain("secret", exception.Message);
    }

    [Fact]
    public void Repeated_401_with_the_same_nonce_is_a_rejection_even_when_stale()
    {
        SipDigestClient client = NewClient(Alice);
        client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n1\"")]);
        Write(client);
        Assert.Equal(SipDigestChallengeOutcome.Rejected, client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n1\"")]).Outcome);

        SipDigestClient stale = NewClient(Alice);
        stale.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n1\"")]);
        Write(stale);
        Assert.Equal(SipDigestChallengeOutcome.Rejected, stale.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n1\", stale=true")]).Outcome);
    }

    [Fact]
    public void Challenge_after_preemptive_credentials_is_not_a_rejection()
    {
        SipDigestClient client = NewClient(Alice);
        client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n1\", qop=\"auth\"")]);
        Write(client);

        client.BeginRequest();
        Write(client);
        Assert.Equal(SipDigestChallengeOutcome.Retry, client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n2\", qop=\"auth\"")]).Outcome);
        Assert.Contains("nonce=\"n2\"", Assert.Single(Write(client)).Value);
    }

    [Fact]
    public void Same_nonce_rechallenged_in_a_new_request_continues_its_count()
    {
        SipDigestClient client = NewClient(Alice);
        client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n1\", qop=\"auth\"")]);
        string first = Assert.Single(Write(client)).Value;

        client.BeginRequest();
        client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n1\", qop=\"auth\"")]);
        string second = Assert.Single(Write(client)).Value;
        Assert.Contains("nc=00000002", second);
        Assert.Equal(Param(first, "cnonce"), Param(second, "cnonce"));
    }

    [Fact]
    public void No_credentials_for_the_realm_ends_with_the_challenge()
    {
        var other = new SipCredentials { UserName = "alice", Password = "secret", Realm = "elsewhere" };
        SipDigestChallengeResult result = NewClient(other).HandleChallenges(401, [Www("realm=\"r\", nonce=\"n\"")]);
        Assert.Equal(SipDigestChallengeOutcome.NoCredentials, result.Outcome);
        Assert.Equal("r", result.Realm);
        Assert.Null(result.ToException());

        Assert.Equal(SipDigestChallengeOutcome.NoUsableChallenge, NewClient(Alice).HandleChallenges(401, []).Outcome);
    }

    [Fact]
    public void Picks_credentials_per_realm()
    {
        var proxy = new SipCredentials { UserName = "trunk", Password = "p1", Realm = "Proxy.Example" };
        var registrar = new SipCredentials { UserName = "alice", Password = "p2", Realm = "registrar" };
        var client = new SipDigestClient([proxy, registrar], () => "c");
        client.HandleChallenges(407, [Proxy("realm=\"proxy.example\", nonce=\"1\""), Www("realm=\"registrar\", nonce=\"2\"")]);
        List<SipDigestHeader> headers = Write(client);
        Assert.Contains("username=\"trunk\"", headers[0].Value);
        Assert.Contains("username=\"alice\"", headers[1].Value);
    }

    [Fact]
    public void Answers_the_realms_it_can_and_drops_the_rest()
    {
        // RFC 8760 section 2.4: retry with credentials for any realm that can be answered.
        var only = new SipCredentials { UserName = "alice", Password = "secret", Realm = "known" };
        SipDigestClient client = NewClient(only);
        Assert.Equal(SipDigestChallengeOutcome.Retry, client.HandleChallenges(401, [Www("realm=\"unknown\", nonce=\"1\""), Www("realm=\"known\", nonce=\"2\"")]).Outcome);
        Assert.Contains("realm=\"known\"", Assert.Single(Write(client)).Value);

        // The unknown realm challenges again; nothing new can be answered.
        Assert.Equal(SipDigestChallengeOutcome.NoCredentials, client.HandleChallenges(401, [Www("realm=\"unknown\", nonce=\"3\"")]).Outcome);
    }

    [Fact]
    public void Round_limit_is_five()
    {
        SipDigestClient client = NewClient(Alice);
        for (int i = 0; i < SipDigestClient.MaxRounds; i++)
        {
            Assert.Equal(SipDigestChallengeOutcome.Retry, client.HandleChallenges(401, [Www($"realm=\"r{i}\", nonce=\"n\"")]).Outcome);
            Write(client);
        }

        SipDigestChallengeResult result = client.HandleChallenges(401, [Www("realm=\"r9\", nonce=\"n\"")]);
        Assert.Equal(SipDigestChallengeOutcome.RoundLimit, result.Outcome);
        Assert.Equal(SipAuthenticationFailureReason.RoundLimit, result.ToException()!.Reason);

        client.BeginRequest();
        Assert.Equal(SipDigestChallengeOutcome.Retry, client.HandleChallenges(401, [Www("realm=\"r9\", nonce=\"n\"")]).Outcome);
    }

    [Fact]
    public void Ha1_only_credentials_answer_their_algorithms()
    {
        string ha1 = SipDigestVectorTests.H(SipDigestAlgorithm.Md5, "alice:r:secret");
        var stored = new SipCredentials { UserName = "alice", Realm = "r", Ha1 = new Dictionary<SipDigestAlgorithm, string> { [SipDigestAlgorithm.Md5] = ha1 } };
        SipDigestClient client = NewClient(stored);

        // No SHA-256 HA1: the MD5 challenge is chosen even though SHA-256 comes first.
        client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n\", algorithm=SHA-256"), Www("realm=\"r\", nonce=\"n\", algorithm=MD5")]);
        string fromHa1 = Assert.Single(Write(client)).Value;

        SipDigestClient withPassword = NewClient(Alice with { Algorithms = [SipDigestAlgorithm.Md5] });
        withPassword.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n\", algorithm=MD5")]);
        Assert.Equal(Param(Assert.Single(Write(withPassword)).Value, "response"), Param(fromHa1, "response"));
    }

    [Fact]
    public void Userhash_sends_the_hashed_username()
    {
        string value = Answer("realm=\"r\", nonce=\"n\", qop=\"auth\", algorithm=SHA-256, userhash=true");
        Assert.Contains($"username=\"{SipDigestVectorTests.H(SipDigestAlgorithm.Sha256, "alice:r")}\"", value);
        Assert.Contains("userhash=true", value);
    }

    [Fact]
    public void Quotes_and_backslashes_in_values_are_escaped()
    {
        var odd = new SipCredentials { UserName = "a\"b\\c", Password = "p" };
        SipDigestClient client = NewClient(odd);
        client.HandleChallenges(401, [Www("realm=\"r\", nonce=\"n\"")]);
        string value = Assert.Single(Write(client)).Value;
        Assert.Contains("username=\"a\\\"b\\\\c\"", value);

        Assert.Equal(SipDigestAuthorizationParse.Parsed, SipDigestAuthorization.TryParse(value, out SipDigestAuthorization? parsed));
        Assert.Equal("a\"b\\c", parsed!.UserName);
    }

    [Fact]
    public void Credentials_to_string_never_reveals_secrets()
    {
        var credentials = new SipCredentials
        {
            UserName = "alice",
            Password = "hunter2-secret",
            Ha1 = new Dictionary<SipDigestAlgorithm, string> { [SipDigestAlgorithm.Md5] = "0123456789abcdef0123456789abcdef" }
        };
        string text = credentials.ToString();
        Assert.Contains("alice", text);
        Assert.DoesNotContain("hunter2", text);
        Assert.DoesNotContain("0123456789abcdef", text);
        Assert.Contains("Md5 = ***", text);

        string secret = new SipDigestSecret { Password = "hunter2-secret", Ha1 = credentials.Ha1 }.ToString();
        Assert.DoesNotContain("hunter2", secret);
        Assert.DoesNotContain("0123456789abcdef", secret);
    }

    [Fact]
    public void Validates_credentials_up_front()
    {
        Assert.Throws<ArgumentException>(() => new SipDigestClient(new SipCredentials { UserName = "", Password = "p" }));
        Assert.Throws<ArgumentException>(() => new SipDigestClient(new SipCredentials { UserName = "a" }));
        Assert.Throws<ArgumentException>(() => new SipDigestClient(new SipCredentials { UserName = "a", Password = "p", Algorithms = [] }));
        Assert.Throws<ArgumentException>(() => new SipDigestClient(new SipCredentials { UserName = "a", Password = "p", Algorithms = [(SipDigestAlgorithm)42] }));
        Assert.Throws<ArgumentException>(() => new SipDigestClient(new SipCredentials { UserName = "a", Password = "p", Realm = "" }));
        Assert.Throws<ArgumentException>(() => new SipDigestClient(new SipCredentials
        {
            UserName = "a",
            Ha1 = new Dictionary<SipDigestAlgorithm, string> { [SipDigestAlgorithm.Sha256] = "0123456789abcdef0123456789abcdef" }
        }));
        Assert.Throws<ArgumentException>(() => new SipDigestClient(Array.Empty<SipCredentials>()));
    }

    internal static SipDigestChallenge Www(string parameters) => ParseChallenge("Digest " + parameters, proxy: false);

    internal static SipDigestChallenge Proxy(string parameters) => ParseChallenge("Digest " + parameters, proxy: true);

    internal static string Param(string header, string name)
    {
        int start = header.IndexOf(name + "=", StringComparison.Ordinal) + name.Length + 1;
        if (header[start] == '"')
        {
            return header[(start + 1)..header.IndexOf('"', start + 1)];
        }

        int end = header.IndexOf(',', start);
        return end < 0 ? header[start..] : header[start..end];
    }

    private static SipDigestChallenge ParseChallenge(string value, bool proxy)
    {
        Assert.True(SipDigestChallenge.TryParse(value, proxy, out SipDigestChallenge? challenge));
        return challenge!;
    }

    private static SipDigestClient NewClient(SipCredentials credentials)
    {
        int counter = 0;
        return new SipDigestClient([credentials], () => $"cnonce{++counter}");
    }

    private static List<SipDigestHeader> Write(SipDigestClient client)
    {
        var headers = new List<SipDigestHeader>();
        client.WriteAuthorizations("INVITE", "sip:bob@example.com", [], headers);
        return headers;
    }

    private static string Answer(string parameters)
    {
        SipDigestClient client = NewClient(Alice);
        Assert.Equal(SipDigestChallengeOutcome.Retry, client.HandleChallenges(401, [Www(parameters)]).Outcome);
        return Assert.Single(Write(client)).Value;
    }
}
