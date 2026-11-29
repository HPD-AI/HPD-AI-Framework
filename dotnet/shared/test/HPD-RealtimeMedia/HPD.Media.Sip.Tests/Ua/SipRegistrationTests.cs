#nullable enable

using System.Text;
using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Ua;

/// <summary>
/// Registration against a fake registrar on the loop network (design 13.4, decision 29; pjsip's regc table,
/// <c>pjt/regc_test.c:1767-2054</c>, as checklist): basic, digest, refresh timing on a manual clock, 423, binding checks,
/// contact expiry precedence, NAT Contact rewrite, Service-Route, unregister, backoff, outbound and keep-alive policy.
/// </summary>
public sealed class SipRegistrationTests
{
    private static readonly SipUri Registrar = SipUri.Parse("sip:192.0.2.10");
    private static readonly SipNameAddress Aor = SipNameAddress.Parse("<sip:alice@example.com>");

    private static SipRegistrationOptions Options(Func<SipRegistrationOptions, SipRegistrationOptions>? configure = null)
    {
        var options = new SipRegistrationOptions { Registrar = Registrar, AddressOfRecord = Aor, Expires = TimeSpan.FromSeconds(600) };
        return configure?.Invoke(options) ?? options;
    }

    /// <summary>A 200 that echoes the request's Contacts (with their expires) plus extra header lines.</summary>
    private static string Ok(SipRequest register, uint? contactExpires = null, params string[] extra)
    {
        var headers = new List<string>();
        foreach (SipContact contact in register.Contact)
        {
            SipNameAddress address = contact.Address!;
            if (contactExpires is { } expires && contact.Expires != 0)
            {
                address = address.WithParameter("expires", expires.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            if (contact.Expires != 0)
            {
                headers.Add("Contact: " + address);
            }
        }

        headers.AddRange(extra);
        return LoopPeer.Respond(register, 200, "reg", [.. headers]);
    }

    private static IEnumerable<string> Once(string text) => [text];

    [Fact]
    public async Task RegistersWithOneCallIdAndIncreasingCSeq()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "REGISTER" ? Once(Ok(m.Request)) : [];
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        await registration.StartAsync().WithTimeout();

        Assert.Equal(SipRegistrationState.Registered, registration.State);
        Assert.Equal(TimeSpan.FromSeconds(600), registration.Granted);
        SipRequest register = harness.Peer.Requests("REGISTER").Single().Request;
        Assert.Equal("sip:192.0.2.10", register.RequestUri.ToString());
        Assert.Equal(Aor.Uri, register.To.Uri);
        Assert.Null(register.To.Tag);
        Assert.NotNull(register.From.Tag);
        Assert.Equal("600", register.Headers.Get("Expires"));
        SipContact contact = Assert.Single(register.Contact);
        Assert.Equal(600u, contact.Expires);
        Assert.Equal("192.0.2.1", contact.Address!.Uri.Host);
        Assert.Equal("alice", contact.Address.Uri.User);
        Assert.Equal(registration.Contact, contact.Address.Uri);
        Assert.Equal(1, harness.Stack.Statistics.GetRegistrations(SipRegistrationState.Registered));

        await registration.DisposeAsync();
        SipRequest[] all = harness.Peer.Requests("REGISTER").Select(m => m.Request).ToArray();
        Assert.Equal(2, all.Length);
        Assert.Equal(all[0].CallId, all[1].CallId);
        Assert.Equal(all[0].From.Tag, all[1].From.Tag);
        Assert.Equal(all[0].CSeq.Number + 1, all[1].CSeq.Number);
    }

    [Fact]
    public async Task AnswersADigestChallengeWithCSeqPlusOne()
    {
        await using StackHarness harness = StackHarness.Create();
        int count = 0;
        harness.Peer.Reply = m =>
        {
            if (m.Method != "REGISTER")
            {
                return [];
            }

            return Interlocked.Increment(ref count) == 1
                ? Once(LoopPeer.Respond(m.Request, 401, "reg", "WWW-Authenticate: Digest realm=\"example.com\", nonce=\"abc123\", qop=\"auth\", algorithm=MD5"))
                : Once(Ok(m.Request));
        };
        SipRegistration registration = harness.Stack.CreateRegistration(Options(o => o with
        {
            Credentials = new SipCredentials { UserName = "alice", Password = "secret" }
        }));
        await registration.StartAsync().WithTimeout();

        SipRequest[] sent = harness.Peer.Requests("REGISTER").Select(m => m.Request).ToArray();
        Assert.Equal(2, sent.Length);
        Assert.Null(sent[0].Headers.Get("Authorization"));
        string authorization = sent[1].Headers.Get("Authorization")!;
        Assert.Contains("username=\"alice\"", authorization, StringComparison.Ordinal);
        Assert.Contains("realm=\"example.com\"", authorization, StringComparison.Ordinal);
        Assert.Contains("uri=\"sip:192.0.2.10\"", authorization, StringComparison.Ordinal);
        Assert.Equal(sent[0].CSeq.Number + 1, sent[1].CSeq.Number);
        Assert.Equal(sent[0].CallId, sent[1].CallId);
        Assert.NotEqual(sent[0].TopVia!.Branch, sent[1].TopVia!.Branch);
        Assert.Equal(1, harness.Stack.Statistics.AuthenticationChallengesAnswered);
    }

    [Fact]
    public async Task RejectedCredentialsFailTheStartWithTheAuthenticationFailure()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "REGISTER"
            ? Once(LoopPeer.Respond(m.Request, 401, "reg", "WWW-Authenticate: Digest realm=\"example.com\", nonce=\"n" + m.Request.CSeq.Number + "\", algorithm=MD5"))
            : [];
        SipRegistration registration = harness.Stack.CreateRegistration(Options(o => o with
        {
            Credentials = new SipCredentials { UserName = "alice", Password = "wrong" }
        }));
        SipRegistrationException error = await Assert.ThrowsAsync<SipRegistrationException>(() => registration.StartAsync().AsTask()).WithTimeout();
        Assert.Equal(401, error.StatusCode);
        Assert.NotNull(error.AuthenticationFailure);
        Assert.Equal(SipRegistrationState.Failed, registration.State);
    }

    [Fact]
    public async Task ChallengeWithoutCredentialsIsTheFinalResponse()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "REGISTER"
            ? Once(LoopPeer.Respond(m.Request, 401, "reg", "WWW-Authenticate: Digest realm=\"example.com\", nonce=\"abc\""))
            : [];
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        SipRegistrationException error = await Assert.ThrowsAsync<SipRegistrationException>(() => registration.StartAsync().AsTask()).WithTimeout();
        Assert.Equal(401, error.StatusCode);
        Assert.Single(harness.Peer.Requests("REGISTER"));
    }

    [Fact]
    public async Task RefreshesAtNinetyPercentOfTheGrantedLifetime()
    {
        var clock = new ConcurrentManualTime();
        await using StackHarness harness = StackHarness.Create(time: clock);
        harness.Peer.Reply = m => m.Method == "REGISTER" ? Once(Ok(m.Request, contactExpires: 100)) : [];
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        Task start = registration.StartAsync().AsTask();
        await harness.PumpUntilAsync(() => start.IsCompleted);
        await start;
        Assert.Equal(TimeSpan.FromSeconds(100), registration.Granted);
        TimeSpan registeredAt = clock.Elapsed;

        await harness.AdvanceAsync(TimeSpan.FromSeconds(89), TimeSpan.FromSeconds(1));
        Assert.Single(harness.Peer.Requests("REGISTER"));
        await harness.AdvanceAsync(TimeSpan.FromSeconds(1.5), TimeSpan.FromMilliseconds(250));
        await harness.PumpUntilAsync(() => harness.Peer.Requests("REGISTER").Count() == 2);
        Assert.InRange(clock.Elapsed - registeredAt, TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(91));
        Assert.Equal(SipRegistrationState.Registered, registration.State);
    }

    [Fact]
    public async Task ShortLifetimesRefreshAtLeastFiveSecondsBeforeExpiry()
    {
        StackHarness harness = StackHarness.Create();
        await using (harness)
        {
            SipRegistration registration = harness.Stack.CreateRegistration(Options());
            Assert.Equal(TimeSpan.FromSeconds(25), registration.RefreshDelay(TimeSpan.FromSeconds(30)));
            Assert.Equal(TimeSpan.FromSeconds(540), registration.RefreshDelay(TimeSpan.FromSeconds(600)));
            Assert.Equal(TimeSpan.FromSeconds(2), registration.RefreshDelay(TimeSpan.FromSeconds(4)));
        }
    }

    [Fact]
    public async Task Response423RetriesWithMinExpires()
    {
        await using StackHarness harness = StackHarness.Create();
        int count = 0;
        harness.Peer.Reply = m => m.Method != "REGISTER"
            ? []
            : Interlocked.Increment(ref count) == 1
                ? Once(LoopPeer.Respond(m.Request, 423, "reg", "Min-Expires: 3600"))
                : Once(Ok(m.Request));
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        await registration.StartAsync().WithTimeout();
        SipRequest[] sent = harness.Peer.Requests("REGISTER").Select(m => m.Request).ToArray();
        Assert.Equal("600", sent[0].Headers.Get("Expires"));
        Assert.Equal("3600", sent[1].Headers.Get("Expires"));
        Assert.Equal(3600u, sent[1].Contact[0].Expires);
        Assert.Equal(TimeSpan.FromSeconds(3600), registration.Granted);
    }

    [Fact]
    public async Task Response423WithoutMinExpiresDoublesAndGivesUpAfterTwo()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "REGISTER" ? Once(LoopPeer.Respond(m.Request, 423, "reg")) : [];
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        SipRegistrationException error = await Assert.ThrowsAsync<SipRegistrationException>(() => registration.StartAsync().AsTask()).WithTimeout();
        Assert.Equal(423, error.StatusCode);
        string[] expires = harness.Peer.Requests("REGISTER").Select(m => m.Request.Headers.Get("Expires")!).ToArray();
        Assert.Equal(["600", "1200", "2400"], expires);
    }

    [Fact]
    public async Task OkThatListsOtherBindingsButNotOursFails()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "REGISTER"
            ? Once(LoopPeer.Respond(m.Request, 200, "reg", "Contact: <sip:alice@198.51.100.7:5060>;expires=300"))
            : [];
        SipRegistration registration = harness.Stack.CreateRegistration(Options(o => o with { ContactRewrite = SipContactRewrite.Never }));
        SipRegistrationException error = await Assert.ThrowsAsync<SipRegistrationException>(() => registration.StartAsync().AsTask()).WithTimeout();
        Assert.Equal(200, error.StatusCode);
        Assert.Equal(SipRegistrationState.Failed, registration.State);
    }

    [Theory]
    [InlineData(120u, "300", 120)]   // our Contact's expires wins
    [InlineData(null, "300", 300)]   // else the Expires header
    [InlineData(null, null, 600)]    // else what we asked for
    public async Task GrantedLifetimePrecedence(uint? contactExpires, string? expiresHeader, int grantedSeconds)
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m =>
        {
            if (m.Method != "REGISTER")
            {
                return [];
            }

            SipNameAddress ours = m.Request.Contact[0].Address!;
            SipNameAddress echoed = new SipNameAddress(ours.Uri);
            if (contactExpires is { } value)
            {
                echoed = echoed.WithParameter("expires", value.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            var extra = new List<string> { "Contact: " + echoed };
            if (expiresHeader is not null)
            {
                extra.Add("Expires: " + expiresHeader);
            }

            return Once(LoopPeer.Respond(m.Request, 200, "reg", [.. extra]));
        };
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        await registration.StartAsync().WithTimeout();
        Assert.Equal(TimeSpan.FromSeconds(grantedSeconds), registration.Granted);
    }

    [Fact]
    public async Task OkWithoutAnyContactUsesTheExpiresHeader()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "REGISTER" ? Once(LoopPeer.Respond(m.Request, 200, "reg", "Expires: 90")) : [];
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        await registration.StartAsync().WithTimeout();
        Assert.Equal(TimeSpan.FromSeconds(90), registration.Granted);
    }

    [Fact]
    public async Task NatRewritesTheContactAndRemovesTheOldBindingAtMostTwice()
    {
        await using StackHarness harness = StackHarness.Create();
        int count = 0;
        harness.Peer.Reply = m =>
        {
            if (m.Method != "REGISTER")
            {
                return [];
            }

            int n = Interlocked.Increment(ref count);
            string text = Ok(m.Request);

            // The registrar sees a different public address and port each time (a NAT that keeps changing its mapping).
            string publicAddress = $"203.0.113.{n}";
            text = text.Replace(";rport", $";received={publicAddress};rport={40000 + n}", StringComparison.Ordinal);
            return Once(text);
        };
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        await registration.StartAsync().WithTimeout();

        SipRequest[] sent = harness.Peer.Requests("REGISTER").Select(m => m.Request).ToArray();
        Assert.Equal(3, sent.Length);
        Assert.Single(sent[0].Contact);
        Assert.Equal("192.0.2.1", sent[0].Contact[0].Address!.Uri.Host);

        // Second REGISTER: the public address, and the old binding removed in the same request.
        Assert.Equal(2, sent[1].Contact.Count);
        Assert.Equal("203.0.113.1", sent[1].Contact[0].Address!.Uri.Host);
        Assert.Equal(40001, sent[1].Contact[0].Address!.Uri.Port);
        Assert.Equal(600u, sent[1].Contact[0].Expires);
        Assert.Equal("192.0.2.1", sent[1].Contact[1].Address!.Uri.Host);
        Assert.Equal(0u, sent[1].Contact[1].Expires);

        // Third: rewritten again (the mapping changed), and then no more rewrites.
        Assert.Equal("203.0.113.2", sent[2].Contact[0].Address!.Uri.Host);
        Assert.Equal(0u, sent[2].Contact[1].Expires);
        Assert.Equal("203.0.113.1", sent[2].Contact[1].Address!.Uri.Host);
        Assert.Equal(SipRegistrationState.Registered, registration.State);
        Assert.True(registration.BehindNat);
        Assert.Equal("203.0.113.2", registration.Contact!.Host);
    }

    [Fact]
    public async Task RegistrarThatKeepsListingTheOriginalContactAfterARewriteStaysRegisteredThroughRefreshes()
    {
        // Asterisk rewrite_contact=yes: it stores the source address it saw and keeps listing the Contact of our first
        // REGISTER, never the rewritten one (seen against Asterisk 22.11).
        var clock = new ConcurrentManualTime();
        await using StackHarness harness = StackHarness.Create(time: clock);
        string? original = null;
        harness.Peer.Reply = m =>
        {
            if (m.Method != "REGISTER")
            {
                return [];
            }

            original ??= m.Request.Contact[0].Address!.Uri.ToString();
            string text = LoopPeer.Respond(m.Request, 200, "reg", $"Contact: <{original}>;expires=100");
            return Once(text.Replace(";rport", ";received=203.0.113.9;rport=40009", StringComparison.Ordinal));
        };
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        Task start = registration.StartAsync().AsTask();
        await harness.PumpUntilAsync(() => start.IsCompleted);
        await start;

        Assert.Equal(SipRegistrationState.Registered, registration.State);
        Assert.Equal(TimeSpan.FromSeconds(100), registration.Granted);
        Assert.Equal("203.0.113.9", registration.Contact!.Host);
        Assert.Equal(2, harness.Peer.Requests("REGISTER").Count());

        // The refresh carries the rewritten Contact; the registrar still lists the original, and we stay registered.
        await harness.AdvanceAsync(TimeSpan.FromSeconds(91), TimeSpan.FromMilliseconds(250));
        await harness.PumpUntilAsync(() => harness.Peer.Requests("REGISTER").Count() == 3);
        await harness.AdvanceAsync(TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(250));
        Assert.Equal("203.0.113.9", harness.Peer.Requests("REGISTER").Last().Request.Contact[0].Address!.Uri.Host);
        Assert.Equal(SipRegistrationState.Registered, registration.State);
        Assert.Equal(TimeSpan.FromSeconds(100), registration.Granted);
    }

    [Fact]
    public async Task AfterARewriteAListWithoutAnyOfOurContactsFallsBackToTheExpiresHeader()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m =>
        {
            if (m.Method != "REGISTER")
            {
                return [];
            }

            string text = LoopPeer.Respond(m.Request, 200, "reg", "Contact: <sip:other@198.51.100.7:5060>;expires=300", "Expires: 80");
            return Once(text.Replace(";rport", ";received=203.0.113.9;rport=40009", StringComparison.Ordinal));
        };
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        await registration.StartAsync().WithTimeout();
        Assert.Equal(SipRegistrationState.Registered, registration.State);
        Assert.Equal(TimeSpan.FromSeconds(80), registration.Granted);
    }

    [Fact]
    public async Task NoRewriteWhenDisabledButNatStillDetected()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "REGISTER"
            ? Once(Ok(m.Request).Replace(";rport", ";received=203.0.113.9;rport=41000", StringComparison.Ordinal))
            : [];
        SipRegistration registration = harness.Stack.CreateRegistration(Options(o => o with { ContactRewrite = SipContactRewrite.Never }));
        await registration.StartAsync().WithTimeout();
        Assert.Single(harness.Peer.Requests("REGISTER"));
        Assert.True(registration.BehindNat);

        // Auto keep-alive: CRLF on the UDP flow because the registrar saw another address.
        SipKeepAlive flow = Assert.IsAssignableFrom<SipKeepAlive>(registration.KeepAliveFlow);
        Assert.Equal(SipKeepAliveKind.Crlf, flow.Options.Kind);
        Assert.Equal(SipTransportProtocol.Udp, flow.Options.Protocol);
        Assert.Null(flow.Options.Interval);
    }

    [Fact]
    public async Task NoKeepAliveOnUdpWithoutNatInAutoMode()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "REGISTER" ? Once(Ok(m.Request)) : [];
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        await registration.StartAsync().WithTimeout();
        Assert.False(registration.BehindNat);
        Assert.Null(registration.KeepAliveFlow);

        await using StackHarness always = StackHarness.Create();
        always.Peer.Reply = m => m.Method == "REGISTER" ? Once(Ok(m.Request)) : [];
        SipRegistration forced = always.Stack.CreateRegistration(Options(o => o with { KeepAlive = SipKeepAliveMode.Always }));
        await forced.StartAsync().WithTimeout();
        Assert.NotNull(forced.KeepAliveFlow);
    }

    [Fact]
    public async Task ServiceRouteIsStoredAndPreloadable()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "REGISTER"
            ? Once(Ok(m.Request, null, "Service-Route: <sip:orig@scscf.example.com;lr>", "Service-Route: <sip:edge@pcscf.example.com;lr>"))
            : [];
        SipRegistration registration = harness.Stack.CreateRegistration(Options(o => o with
        {
            OutboundProxy = SipUri.Parse("sip:192.0.2.10;lr"),
            Credentials = new SipCredentials { UserName = "alice", Password = "pw" }
        }));
        await registration.StartAsync().WithTimeout();
        Assert.Equal(2, registration.ServiceRoute.Count);
        Assert.Equal("scscf.example.com", registration.ServiceRoute[0].Uri.Host);

        SipSendOptions send = registration.CreateSendOptions();
        Assert.Equal(["sip:192.0.2.10;lr", "sip:orig@scscf.example.com;lr", "sip:edge@pcscf.example.com;lr"], send.Route!.Select(u => u.ToString()).ToArray());
        Assert.NotNull(send.Credentials);

        // The REGISTER itself went through the outbound proxy as a preloaded loose route.
        SipRequest register = harness.Peer.Requests("REGISTER").First().Request;
        Assert.Equal("sip:192.0.2.10;lr", Assert.Single(register.Route).Uri.ToString());
    }

    [Fact]
    public async Task UnregisterRemovesOnlyOurBinding()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "REGISTER" ? Once(Ok(m.Request)) : [];
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        var states = new List<SipRegistrationState>();
        IAsyncEnumerator<SipRegistrationState> enumerator = registration.ReadStateChangesAsync().GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        states.Add(enumerator.Current);
        Task reader = Task.Run(async () =>
        {
            while (await enumerator.MoveNextAsync())
            {
                lock (states)
                {
                    states.Add(enumerator.Current);
                }
            }
        });
        await registration.StartAsync().WithTimeout();
        await registration.UnregisterAsync().WithTimeout();

        Assert.Equal(SipRegistrationState.Unregistered, registration.State);
        SipRequest removal = harness.Peer.Requests("REGISTER").Last().Request;
        Assert.Equal("0", removal.Headers.Get("Expires"));
        SipContact contact = Assert.Single(removal.Contact);
        Assert.False(contact.IsWildcard);
        Assert.Equal(0u, contact.Expires);
        Assert.Equal(registration.Contact, contact.Address!.Uri);
        Assert.DoesNotContain("*", removal.Headers.GetAll("Contact"));

        // Registering again after unregistering works.
        await registration.StartAsync().WithTimeout();
        Assert.Equal(SipRegistrationState.Registered, registration.State);
        await registration.DisposeAsync();
        await reader.WithTimeout();
        Assert.Equal(
            [SipRegistrationState.Idle, SipRegistrationState.Registering, SipRegistrationState.Registered, SipRegistrationState.Unregistering,
             SipRegistrationState.Unregistered, SipRegistrationState.Registering, SipRegistrationState.Registered, SipRegistrationState.Unregistering,
             SipRegistrationState.Unregistered],
            states);
    }

    [Fact]
    public async Task BackoffFollowsTheLibreSequenceWithinJitterBounds()
    {
        await using StackHarness harness = StackHarness.Create();
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        int[] ceilings = [60, 120, 240, 480, 960, 1800, 1800, 1800];
        for (int n = 1; n <= ceilings.Length; n++)
        {
            registration.JitterSource = () => 0.0;
            Assert.Equal(TimeSpan.FromSeconds(ceilings[n - 1] * 0.5), registration.Backoff(n));
            registration.JitterSource = () => 0.999999;
            Assert.InRange(registration.Backoff(n).TotalSeconds, ceilings[n - 1] * 0.99, ceilings[n - 1]);
        }
    }

    [Fact]
    public async Task FailureRetriesAfterTheBackoffOnTheManualClock()
    {
        var clock = new ConcurrentManualTime();
        await using StackHarness harness = StackHarness.Create(time: clock);
        int count = 0;
        harness.Peer.Reply = m => m.Method != "REGISTER"
            ? []
            : Interlocked.Increment(ref count) == 1 ? Once(LoopPeer.Respond(m.Request, 500, "reg")) : Once(Ok(m.Request));
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        registration.JitterSource = () => 0.0;   // first failure: 60 s x 0.5 = 30 s
        Task start = registration.StartAsync().AsTask();
        await harness.PumpUntilAsync(() => start.IsCompleted);
        await Assert.ThrowsAsync<SipRegistrationException>(() => start);
        Assert.Equal(SipRegistrationState.Failed, registration.State);

        await harness.AdvanceAsync(TimeSpan.FromSeconds(29), TimeSpan.FromSeconds(1));
        Assert.Single(harness.Peer.Requests("REGISTER"));
        await harness.AdvanceAsync(TimeSpan.FromSeconds(1.5), TimeSpan.FromMilliseconds(250));
        await harness.PumpUntilAsync(() => registration.State == SipRegistrationState.Registered);
        Assert.Equal(2, harness.Peer.Requests("REGISTER").Count());
        Assert.Equal(0, registration.Failures);
    }

    [Fact]
    public async Task RetryAfterOn503OverridesAShorterBackoff()
    {
        var clock = new ConcurrentManualTime();
        await using StackHarness harness = StackHarness.Create(time: clock);
        int count = 0;
        harness.Peer.Reply = m => m.Method != "REGISTER"
            ? []
            : Interlocked.Increment(ref count) == 1 ? Once(LoopPeer.Respond(m.Request, 500, "reg", "Retry-After: 120")) : Once(Ok(m.Request));
        SipRegistration registration = harness.Stack.CreateRegistration(Options());
        registration.JitterSource = () => 0.0;
        Task start = registration.StartAsync().AsTask();
        await harness.PumpUntilAsync(() => start.IsCompleted);
        await harness.AdvanceAsync(TimeSpan.FromSeconds(119), TimeSpan.FromSeconds(1));
        Assert.Single(harness.Peer.Requests("REGISTER"));
        await harness.AdvanceAsync(TimeSpan.FromSeconds(1.5), TimeSpan.FromMilliseconds(250));
        await harness.PumpUntilAsync(() => registration.State == SipRegistrationState.Registered);
    }

    [Fact]
    public async Task OutboundAddsInstanceRegIdObAndStartsFlowTimerStunKeepAlives()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "REGISTER" ? Once(Ok(m.Request, null, "Require: outbound", "Flow-Timer: 25")) : [];
        SipRegistration registration = harness.Stack.CreateRegistration(Options(o => o with
        {
            InstanceId = "urn:uuid:00000000-0000-1000-8000-000A95A0E128",
            RegId = 1
        }));
        await registration.StartAsync().WithTimeout();

        SipRequest register = harness.Peer.Requests("REGISTER").Single().Request;
        string supported = string.Join(", ", register.Headers.GetAll("Supported"));
        Assert.Contains("outbound", supported, StringComparison.Ordinal);
        Assert.Contains("path", supported, StringComparison.Ordinal);
        SipNameAddress contact = register.Contact[0].Address!;
        Assert.True(contact.Uri.Parameters.Contains("ob"));
        Assert.Equal("1", contact.Parameters["reg-id"]);
        Assert.Equal("<urn:uuid:00000000-0000-1000-8000-000A95A0E128>", contact.Parameters.GetUnquoted("+sip.instance"));

        Assert.True(registration.OutboundNegotiated);
        SipKeepAlive flow = Assert.IsAssignableFrom<SipKeepAlive>(registration.KeepAliveFlow);
        Assert.Equal(SipKeepAliveKind.Stun, flow.Options.Kind);
        Assert.Equal(TimeSpan.FromSeconds(25), flow.Options.Interval);
        Assert.True(flow.Options.Jitter);
    }

    [Fact]
    public async Task FailedFlowReRegistersAtOnce()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "REGISTER" ? Once(Ok(m.Request, null, "Require: outbound", "Flow-Timer: 25")) : [];
        SipRegistration registration = harness.Stack.CreateRegistration(Options(o => o with
        {
            InstanceId = "urn:uuid:00000000-0000-1000-8000-000A95A0E128",
            RegId = 1
        }));
        await registration.StartAsync().WithTimeout();
        SipKeepAlive flow = registration.KeepAliveFlow!;
        flow.Options.Failed!(flow, SipKeepAliveFailure.MappingChanged);
        await harness.Peer.WaitForCountAsync(m => m.Method == "REGISTER", 2);
        await UaWait.UntilAsync(() => registration.KeepAliveFlow is { } next && !ReferenceEquals(next, flow));
        Assert.True(flow.IsDisposed);
        Assert.Equal(1, harness.Stack.Statistics.KeepAliveFailures);
    }

    [Fact]
    public async Task TransportFailureFailsOverToTheNextTarget()
    {
        await using StackHarness harness = StackHarness.Create();
        var dead = new SipTarget(SipTransportProtocol.Udp, new System.Net.IPEndPoint(System.Net.IPAddress.Parse("192.0.2.99"), 5060), null, "example.com");
        var live = new SipTarget(SipTransportProtocol.Udp, StackHarness.PeerEndPoint, null, "example.com");
        harness.Resolver.Add("registrar.example.com", dead, live);
        harness.Network.FailSendsTo(dead.EndPoint);
        harness.Peer.Reply = m => m.Method == "REGISTER" ? Once(Ok(m.Request)) : [];
        SipRegistration registration = harness.Stack.CreateRegistration(Options(o => o with { Registrar = SipUri.Parse("sip:registrar.example.com") }));
        await registration.StartAsync().WithTimeout();
        Assert.Equal(SipRegistrationState.Registered, registration.State);
        Assert.Contains(harness.Resolver.Failures, f => f.Target.Equals(dead));
    }

    [Fact]
    public void OptionsAreValidated()
    {
        Assert.Throws<ArgumentException>(() => Options(o => o with { Registrar = SipUri.Parse("tel:+1555") }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => Options(o => o with { Expires = TimeSpan.FromMilliseconds(1500) }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => Options(o => o with { RefreshRatio = 1.0 }).Validate());
        Assert.Throws<ArgumentException>(() => Options(o => o with { InstanceId = "urn:uuid:1" }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => Options(o => o with { InstanceId = "urn:uuid:1", RegId = 0 }).Validate());
        Options().Validate();
    }

    [Fact]
    public async Task DisposedStackRefusesNewRegistrations()
    {
        StackHarness harness = StackHarness.Create();
        await harness.DisposeAsync();
        Assert.Throws<ObjectDisposedException>(() => harness.Stack.CreateRegistration(Options()));
        _ = Encoding.UTF8;
    }
}
