#nullable enable

using System.Globalization;
using System.Net;
using HPD.Media.Sip;
using Xunit.Abstractions;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;

namespace HPD.Audio.Sip.Tests.Interop;

/// <summary>Where and as whom a scenario registers, per peer and transport.</summary>
internal sealed record PbxRegistrationTarget(SipUri Registrar, SipNameAddress AddressOfRecord, SipCredentials Credentials, string AorKey, SipTransportProtocol Protocol)
{
    public static PbxRegistrationTarget For(PbxEnvironment pbx, SipTransportProtocol protocol)
    {
        string? transport = protocol switch
        {
            SipTransportProtocol.Tcp => "tcp",
            SipTransportProtocol.Tls => "tls",
            _ => null
        };
        int port = protocol == SipTransportProtocol.Tls ? pbx.TlsPort : pbx.SipPort;
        SipUri registrar = PbxUris.Server(pbx.Host, port, transport);
        switch (pbx.Kind)
        {
            case PbxKind.Asterisk:
                string user = protocol switch
                {
                    SipTransportProtocol.Tcp => "hpd-reg-tcp",
                    SipTransportProtocol.Tls => "hpd-reg-tls",
                    _ => "hpd-reg"
                };
                return new(registrar, PbxUris.Address($"sip:{user}@{PbxUris.Host(pbx.Host)}"), PbxCredentials.AsteriskRegistration(user), user, protocol);
            case PbxKind.FreeSwitch:
                return new(registrar, PbxUris.Address("sip:1000@hpd.test"), PbxCredentials.FreeSwitchUser, "1000@hpd.test", protocol);
            default:
                return new(registrar, PbxUris.Address("sip:hpd-fork@hpd.test"), PbxCredentials.KamailioFork, "hpd-fork", protocol);
        }
    }

    public SipRegistrationOptions Options(TimeSpan expires, double refreshRatio = 0.9) => new()
    {
        Registrar = Registrar,
        AddressOfRecord = AddressOfRecord,
        Credentials = Credentials,
        Expires = expires,
        RefreshRatio = refreshRatio,
        Transport = Protocol
    };
}

/// <summary>Reads the registrar's bindings: AMI <c>PJSIPShowContacts</c>, ESL <c>sofia status</c>, Kamailio <c>ul.lookup</c>.</summary>
internal static class PbxBindings
{
    public static async Task<IReadOnlyList<string>> GetAsync(PbxEnvironment pbx, string aorKey, CancellationToken cancellationToken)
    {
        switch (pbx.Kind)
        {
            case PbxKind.Asterisk:
                return await PbxControl.AsteriskContactsAsync(pbx, aorKey, cancellationToken);
            case PbxKind.FreeSwitch:
                string status = await PbxControl.EslApiAsync(pbx, "sofia status profile hpd reg", cancellationToken);
                var contacts = new List<string>();
                string? user = null;
                foreach (string line in status.Split('\n'))
                {
                    if (line.StartsWith("User:", StringComparison.Ordinal))
                    {
                        user = line["User:".Length..].Trim();
                    }
                    else if (line.StartsWith("Contact:", StringComparison.Ordinal) && user == aorKey)
                    {
                        contacts.Add(line["Contact:".Length..].Trim());
                    }
                }

                return contacts;
            default:
                return await PbxControl.KamailioContactsAsync(pbx, aorKey, cancellationToken);
        }
    }

    /// <summary>The <c>host:port</c> a binding of the given contact shows (registrars append parameters or rewrite around it).</summary>
    public static string Key(SipUri contact) => $"{contact.Host}:{(contact.Port ?? 5060).ToString(CultureInfo.InvariantCulture)}";

    public static string Key(IPEndPoint endPoint) => $"{endPoint.Address}:{endPoint.Port.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>The number of bindings that are the given contact (other devices and stale test bindings are ignored).</summary>
    public static int Count(IReadOnlyList<string> bindings, string key) =>
        bindings.Count(binding => binding.Contains("@" + key, StringComparison.OrdinalIgnoreCase) || binding.Contains("=" + key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Polls until <paramref name="condition"/> holds for the bindings, or the timeout passes; returns the last read.</summary>
    public static async Task<IReadOnlyList<string>> WaitAsync(PbxEnvironment pbx, string aorKey, Func<IReadOnlyList<string>, bool> condition, TimeSpan timeout, CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        IReadOnlyList<string> bindings = await GetAsync(pbx, aorKey, cancellationToken);
        while (!condition(bindings) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(250, cancellationToken);
            bindings = await GetAsync(pbx, aorKey, cancellationToken);
        }

        return bindings;
    }
}

/// <summary>
/// T-S6 PBX interop, registration and OPTIONS (design 13.6): digest REGISTER over UDP, TCP, and TLS with a refresh and an
/// unregister checked in the registrar's own table; 423 and Min-Expires; the Contact rewrite through Docker's NAT; the
/// registrar's OPTIONS qualify answered; the stack's pinger marking the peer Up, then Down while its container is paused.
/// Skipped unless <c>HPD_PBX</c> names a reachable peer (see <c>Interop/README.md</c>).
/// </summary>
[Trait("Category", "Pbx")]
[Collection("Pbx")]
public sealed class SipStackRegistrationTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(90);

    [PbxTheory(PbxKind.Any)]
    [InlineData(SipTransportProtocol.Udp)]
    [InlineData(SipTransportProtocol.Tcp)]
    [InlineData(SipTransportProtocol.Tls)]
    public Task Register_Digest_RefreshObserved_UnregisterRemovesBinding(SipTransportProtocol protocol) => PbxScenario.RunAsync(output, async scenario =>
    {
        Assert.True(protocol != SipTransportProtocol.Tls || PbxSipStack.HasTestCa, "TLS needs the test CA: run Interop/pbx/make-certs.sh and recreate the containers.");
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("registrar", tls: protocol == SipTransportProtocol.Tls);
        var target = PbxRegistrationTarget.For(pbx, protocol);

        // 120 s granted, refreshed after 12 s (ratio 0.1), so the refresh is seen within the test.
        SipRegistration registration = stack.Stack.CreateRegistration(target.Options(TimeSpan.FromSeconds(120), refreshRatio: 0.1));
        await registration.StartAsync(cancel.Token);
        scenario.Log($"{protocol}: registered, granted {registration.Granted?.TotalSeconds} s, contact {registration.Contact}, behind NAT {registration.BehindNat}");
        Assert.Equal(SipRegistrationState.Registered, registration.State);
        AssertGranted(registration, 120);

        // Digest: the first REGISTER was challenged (401), the retry carried Authorization (redacted in the trace).
        Assert.Contains(stack.Find(SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 401, "REGISTER")), _ => true);
        Assert.Contains(stack.Find(SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "REGISTER") && PbxSipStack.HeaderValues(t, "Authorization").Any()), _ => true);
        Assert.All(stack.Traces, entry => Assert.Equal(protocol, entry.Protocol));

        string ours = PbxBindings.Key(registration.Contact!);
        IReadOnlyList<string> bindings = await PbxBindings.WaitAsync(pbx, target.AorKey, b => PbxBindings.Count(b, ours) == 1, TimeSpan.FromSeconds(5), cancel.Token);
        scenario.Log($"{protocol}: registrar bindings {string.Join(" | ", bindings)}");
        Assert.Equal(1, PbxBindings.Count(bindings, ours));

        // The refresh: a further 2xx to REGISTER (same Call-ID, higher CSeq) after ~12 s, while still registered.
        int before = stack.Find(SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 200, "REGISTER")).Count();
        DateTime refreshDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (stack.Find(SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 200, "REGISTER")).Count() <= before && DateTime.UtcNow < refreshDeadline)
        {
            await Task.Delay(250, cancel.Token);
        }

        int after = stack.Find(SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 200, "REGISTER")).Count();
        scenario.Log($"{protocol}: 2xx to REGISTER before refresh {before}, after {after}");
        Assert.True(after > before, "No refresh REGISTER was answered within 30 s.");
        Assert.Equal(SipRegistrationState.Registered, registration.State);
        Assert.Equal(1, PbxBindings.Count(await PbxBindings.GetAsync(pbx, target.AorKey, cancel.Token), ours));

        await registration.UnregisterAsync(cancel.Token);
        Assert.Equal(SipRegistrationState.Unregistered, registration.State);
        SipTraceEntry unregister = stack.Find(SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "REGISTER")).Last();
        Assert.DoesNotContain("Contact: *", unregister.Text, StringComparison.Ordinal);
        bindings = await PbxBindings.WaitAsync(pbx, target.AorKey, b => PbxBindings.Count(b, ours) == 0, TimeSpan.FromSeconds(5), cancel.Token);
        scenario.Log($"{protocol}: bindings after unregister: {string.Join(" | ", bindings)}");
        Assert.Equal(0, PbxBindings.Count(bindings, ours));
        await registration.DisposeAsync();
    });

    [PbxFact(PbxKind.Any)]
    public Task Register_BelowMinimum_423ThenMinExpires() => PbxScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("registrar");
        var target = PbxRegistrationTarget.For(pbx, SipTransportProtocol.Udp);
        await using SipRegistration registration = stack.Stack.CreateRegistration(target.Options(TimeSpan.FromSeconds(60)));
        await registration.StartAsync(cancel.Token);

        SipTraceEntry? tooBrief = stack.Find(SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 423, "REGISTER")).FirstOrDefault();
        scenario.Log($"granted {registration.Granted?.TotalSeconds} s; 423 {(tooBrief is null ? "not sent" : PbxSipStack.HeaderValues(tooBrief.Text, "Min-Expires").FirstOrDefault())}");
        if (pbx.Kind != PbxKind.Kamailio)
        {
            // Neither PBX answers 423. Asterisk 22.11 clamps the request to the AOR's minimum_expiration
            // (res_pjsip_registrar has no 423 path); FreeSWITCH has no Min-Expires check either, and
            // sip-force-expires-min=120 grants the minimum. The registration takes the granted lifetime from the 2xx's
            // Contact expires, not from what it asked for.
            Assert.Null(tooBrief);
        }
        else
        {
            Assert.NotNull(tooBrief);
            Assert.Equal("120", PbxSipStack.HeaderValues(tooBrief!.Text, "Min-Expires").Single());
            SipTraceEntry retry = stack.Find(SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "REGISTER")).Last();
            Assert.Contains(PbxSipStack.HeaderValues(retry.Text, "Expires").Concat(PbxSipStack.HeaderValues(retry.Text, "Contact", "m")), v => v.Contains("120", StringComparison.Ordinal));
        }

        Assert.Equal(SipRegistrationState.Registered, registration.State);
        AssertGranted(registration, 120);
    });

    [PbxFact(PbxKind.Asterisk)]
    public Task Register_AutoRewrite_AgainstRegistrarThatRewritesContacts() => PbxScenario.RunAsync(output, async scenario =>
    {
        // hpd-reg-nat has rewrite_contact=yes: Asterisk stores the source address (sip:...@<gateway>:<port>;
        // x-ast-orig-host=<our address>) and every 2xx lists the Contact of the first REGISTER, even after the client
        // registered its public address and removed that one (expires=0). pjsip (sip_reg.c:1099-1273) and libre
        // (reg.c:225-266) fall back to the Expires header when their Contact is not listed; the registration must
        // still succeed here.
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("registrar");
        await using SipRegistration registration = stack.Stack.CreateRegistration(new SipRegistrationOptions
        {
            Registrar = PbxUris.Server(pbx.Host, pbx.SipPort),
            AddressOfRecord = PbxUris.Address($"sip:hpd-reg-nat@{PbxUris.Host(pbx.Host)}"),
            Credentials = PbxCredentials.AsteriskRegistration("hpd-reg-nat"),
            Expires = TimeSpan.FromSeconds(120),
            Transport = SipTransportProtocol.Udp
        });
        await registration.StartAsync(cancel.Token);
        scenario.Log($"registered contact {registration.Contact}, granted {registration.Granted?.TotalSeconds} s");
        Assert.Equal(SipRegistrationState.Registered, registration.State);
        Assert.NotEmpty(await PbxBindings.GetAsync(pbx, "hpd-reg-nat", cancel.Token));
    });

    [PbxFact(PbxKind.Any)]
    public Task Register_ThroughDockerNat_ContactRewrittenToReceivedAndRport() => PbxScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("registrar");
        var target = PbxRegistrationTarget.For(pbx, SipTransportProtocol.Udp);
        await using SipRegistration registration = stack.Stack.CreateRegistration(target.Options(TimeSpan.FromSeconds(120)));
        await registration.StartAsync(cancel.Token);

        SipTraceEntry first = stack.Find(SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 200, "REGISTER")).First();
        string via = PbxSipStack.HeaderValues(first.Text, "Via", "v").First();
        string? received = Parameter(via, "received");
        string? rport = Parameter(via, "rport");
        scenario.Log($"top Via of the first 2xx: {via}");
        scenario.Log($"registered contact {registration.Contact}; behind NAT {registration.BehindNat}");
        if (!pbx.ExpectNat)
        {
            return;
        }

        Assert.True(registration.BehindNat, "The registrar saw our own address: no NAT between the host and the container.");
        Assert.NotNull(received);
        Assert.NotNull(rport);
        Assert.Equal(received, registration.Contact!.Host);
        Assert.Equal(int.Parse(rport!, CultureInfo.InvariantCulture), registration.Contact.Port);

        // The rewriting REGISTER added the public contact and removed the advertised one (expires=0) in one request.
        SipTraceEntry rewrite = stack.Find(SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "REGISTER") && t.Contains(received!, StringComparison.Ordinal)).First();
        scenario.Log($"rewriting REGISTER contacts: {string.Join(" | ", PbxSipStack.HeaderValues(rewrite.Text, "Contact", "m"))}");
        Assert.Contains(PbxSipStack.HeaderValues(rewrite.Text, "Contact", "m"), c => c.Contains("expires=0", StringComparison.OrdinalIgnoreCase));
        // The registrar holds the public binding and no longer the advertised one.
        string advertised = PbxBindings.Key(stack.Listener(SipTransportProtocol.Udp).BoundEndPoint);
        string ours = PbxBindings.Key(registration.Contact!);
        IReadOnlyList<string> bindings = await PbxBindings.WaitAsync(pbx, target.AorKey, b => PbxBindings.Count(b, ours) == 1 && PbxBindings.Count(b, advertised) == 0, TimeSpan.FromSeconds(5), cancel.Token);
        scenario.Log($"registrar bindings {string.Join(" | ", bindings)}");
        Assert.Equal(1, PbxBindings.Count(bindings, ours));
        Assert.Equal(0, PbxBindings.Count(bindings, advertised));
    });

    [PbxFact(PbxKind.Kamailio)]
    public Task Register_Rfc5626Outbound_FlowAndKeepAlive() => PbxScenario.RunAsync(output, async scenario =>
    {
        // RFC 5626 over TCP: +sip.instance, reg-id, and ob in the Contact, Supported: outbound, path. Kamailio (edge proxy
        // and registrar in one box, so no Path) answers Require: outbound with Flow-Timer: 25 and ties the binding to the
        // connection (Tcpconn-Id).
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("outbound");
        var target = PbxRegistrationTarget.For(pbx, SipTransportProtocol.Tcp);
        string instance = $"urn:uuid:{Guid.NewGuid()}";
        await using SipRegistration registration = stack.Stack.CreateRegistration(target.Options(TimeSpan.FromSeconds(120)) with { InstanceId = instance, RegId = 1 });
        await registration.StartAsync(cancel.Token);

        SipTraceEntry register = stack.Find(SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "REGISTER")).Last();
        SipTraceEntry ok = stack.Find(SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 200, "REGISTER")).Last();
        scenario.Log($"REGISTER Contact: {PbxSipStack.HeaderValues(register.Text, "Contact", "m").First()}; Supported: {string.Join(",", PbxSipStack.HeaderValues(register.Text, "Supported", "k"))}");
        scenario.Log($"2xx Require: {string.Join(",", PbxSipStack.HeaderValues(ok.Text, "Require"))}; Flow-Timer: {PbxSipStack.HeaderValues(ok.Text, "Flow-Timer").FirstOrDefault() ?? "(none)"}; Path: {string.Join(", ", PbxSipStack.HeaderValues(ok.Text, "Path"))}");
        System.Text.Json.JsonElement binding = await PbxControl.KamailioRpcAsync(pbx, "ul.lookup", cancel.Token, "location", target.AorKey);
        scenario.Log($"Kamailio binding: {binding.ToString().ReplaceLineEndings(" ")}");
        Assert.True(registration.OutboundNegotiated, "The registrar did not confirm outbound (Require: outbound).");
        Assert.Contains(PbxSipStack.HeaderValues(register.Text, "Supported", "k"), value => value.Contains("outbound", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(instance, binding.ToString(), StringComparison.Ordinal);
        System.Text.Json.JsonElement contact = binding.GetProperty("Contacts")[0].GetProperty("Contact");
        Assert.Equal(1, contact.GetProperty("Reg-Id").GetInt32());
        Assert.True(contact.GetProperty("Tcpconn-Id").GetInt32() > 0, "The binding is not tied to the registration's connection.");
        Assert.Equal("25", PbxSipStack.HeaderValues(ok.Text, "Flow-Timer").Single());

        // Flow-Timer 25: the stack pings the flow with CRLFCRLF and expects pongs (RFC 5626 section 4.4.1); the
        // registration stays up and the flow does not fail.
        long pings = stack.Stack.Statistics.KeepAlivePingsSent;
        await Task.Delay(TimeSpan.FromSeconds(27), cancel.Token);
        scenario.Log($"keep-alive pings sent {pings} -> {stack.Stack.Statistics.KeepAlivePingsSent}, failures {stack.Stack.Statistics.KeepAliveFailures}");
        Assert.True(stack.Stack.Statistics.KeepAlivePingsSent > pings, "No keep-alive was sent within the Flow-Timer.");
        Assert.Equal(0, stack.Stack.Statistics.KeepAliveFailures);
        Assert.Equal(SipRegistrationState.Registered, registration.State);
        await registration.UnregisterAsync(cancel.Token);
    });

    [PbxFact(PbxKind.Any)]
    public Task Qualify_RegistrarOptionsAnswered() => PbxScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("registrar");
        var target = PbxRegistrationTarget.For(pbx, SipTransportProtocol.Udp);
        await using SipRegistration registration = stack.Stack.CreateRegistration(target.Options(TimeSpan.FromSeconds(120)));
        await registration.StartAsync(cancel.Token);

        // Asterisk qualify_frequency=15, FreeSWITCH ping-mean-interval 15, Kamailio natping_interval 15.
        SipTraceEntry options = await stack.WaitForAsync(SipTraceDirection.Received, t => PbxSipStack.IsRequest(t, "OPTIONS"), TimeSpan.FromSeconds(45), "OPTIONS from the registrar");
        SipTraceEntry answer = await stack.WaitForAsync(SipTraceDirection.Sent, t => PbxSipStack.IsResponse(t, 200, "OPTIONS"), TimeSpan.FromSeconds(5), "200 to OPTIONS");
        scenario.Log($"qualify: {PbxSipStack.StartLine(options.Text)} from {options.RemoteEndPoint} answered {PbxSipStack.StartLine(answer.Text)}; Allow: {PbxSipStack.HeaderValues(answer.Text, "Allow").FirstOrDefault()}");
        Assert.Equal(options.RemoteEndPoint, answer.RemoteEndPoint);
        if (pbx.Kind == PbxKind.Asterisk)
        {
            // Asterisk marks the contact reachable after the qualify.
            string contacts = await PbxControl.AsteriskCommandAsync(pbx, $"pjsip show contacts", cancel.Token);
            scenario.Log(contacts.Split('\n').FirstOrDefault(l => l.Contains(target.AorKey + "/", StringComparison.Ordinal)) ?? contacts);
        }
    });

    [PbxFact(PbxKind.Any)]
    public Task OptionsPinger_UpThenDownWhileContainerPaused() => PbxScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("pinger");
        SipOptionsPinger pinger = scenario.Own(stack.Stack.CreateOptionsPinger(new SipOptionsPingerOptions
        {
            Target = PbxUris.Server(pbx.Host, pbx.SipPort),
            From = PbxUris.Address($"sip:{pbx.Endpoint("hpd")}@{PbxUris.Host(pbx.MediaAddress)}"),
            Interval = TimeSpan.FromSeconds(1),
            Timeout = TimeSpan.FromSeconds(1),
            FailureThreshold = 2,
            RecoveryThreshold = 1
        }));

        DateTime started = DateTime.UtcNow;
        await WaitForHealthAsync(pinger, SipPeerHealth.Up, TimeSpan.FromSeconds(15), cancel.Token);
        scenario.Log($"Up after {(DateTime.UtcNow - started).TotalSeconds:0.0} s, round trip {pinger.LastRoundTrip?.TotalMilliseconds:0.0} ms, response {pinger.LastResponse?.StatusCode}");

        await PbxControl.DockerAsync("pause", pbx.Container, cancel.Token);
        try
        {
            DateTime paused = DateTime.UtcNow;
            await WaitForHealthAsync(pinger, SipPeerHealth.Down, TimeSpan.FromSeconds(30), cancel.Token);
            scenario.Log($"Down {(DateTime.UtcNow - paused).TotalSeconds:0.0} s after pausing {pbx.Container}");
        }
        finally
        {
            await PbxControl.DockerAsync("unpause", pbx.Container, CancellationToken.None);
        }

        DateTime resumed = DateTime.UtcNow;
        await WaitForHealthAsync(pinger, SipPeerHealth.Up, TimeSpan.FromSeconds(30), cancel.Token);
        scenario.Log($"Up again {(DateTime.UtcNow - resumed).TotalSeconds:0.0} s after unpausing");
    });

    private static void AssertGranted(SipRegistration registration, int seconds)
    {
        // Asterisk lists the remaining lifetime in the Contact's expires (119 for a 120 s binding a moment old).
        Assert.NotNull(registration.Granted);
        Assert.InRange(registration.Granted!.Value.TotalSeconds, seconds - 2, seconds);
    }

    private static async Task WaitForHealthAsync(SipOptionsPinger pinger, SipPeerHealth wanted, TimeSpan timeout, CancellationToken cancellationToken)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (pinger.State != wanted)
        {
            Assert.True(DateTime.UtcNow < deadline, $"The pinger did not report {wanted} within {timeout.TotalSeconds:0} s (state {pinger.State}).");
            await Task.Delay(100, cancellationToken);
        }
    }

    private static string? Parameter(string header, string name)
    {
        foreach (string part in header.Split(';').Skip(1))
        {
            string[] pair = part.Split('=', 2);
            if (pair[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
            {
                return pair.Length > 1 ? pair[1].Trim() : string.Empty;
            }
        }

        return null;
    }
}
