#nullable enable

using System.Net;
using HPD.Media.Sdes;
using HPD.Media.Sip;
using Xunit.Abstractions;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;

namespace HPD.Calls.Sip.Tests.Interop;

/// <summary>Where a scenario calls, as whom, and with which credentials, per peer.</summary>
internal sealed record PbxCallTarget(SipUri Target, SipNameAddress From, SipCredentials? Credentials)
{
    /// <summary>
    /// A call to a dialplan extension. <paramref name="profile"/> is the Asterisk endpoint (picked by the From user);
    /// <paramref name="authenticated"/> calls the challenging entry point: Asterisk endpoint hpd-auth (401), the FreeSWITCH
    /// hpd-auth profile on 5090 (407; also session timers and 100rel), Kamailio itself (407, then relayed to Asterisk).
    /// </summary>
    public static PbxCallTarget For(PbxEnvironment pbx, string extension, string profile = "hpd", bool authenticated = false, SipTransportProtocol protocol = SipTransportProtocol.Udp)
    {
        string? transport = protocol switch
        {
            SipTransportProtocol.Tcp => "tcp",
            SipTransportProtocol.Tls => "tls",
            _ => null
        };
        string local = PbxUris.Host(pbx.MediaAddress);
        switch (pbx.Kind)
        {
            case PbxKind.Asterisk:
            {
                int port = protocol == SipTransportProtocol.Tls ? pbx.AsteriskTlsPort : pbx.AsteriskSipPort;
                string user = authenticated ? "hpd-auth" : profile;
                return new(PbxUris.At(extension, pbx.Host, port, transport), PbxUris.Address($"sip:{user}@{local}"), authenticated ? PbxCredentials.AsteriskCalls : null);
            }

            case PbxKind.FreeSwitch:
            {
                int port = protocol == SipTransportProtocol.Tls ? pbx.FreeSwitchTlsPort : authenticated ? pbx.FreeSwitchAuthPort : pbx.FreeSwitchSipPort;
                return authenticated
                    ? new(PbxUris.At(extension, pbx.Host, port, transport), PbxUris.Address("sip:1000@hpd.test"), PbxCredentials.FreeSwitchUser)
                    : new(PbxUris.At(extension, pbx.Host, port, transport), PbxUris.Address($"sip:hpd@{local}"), null);
            }

            default:
            {
                int port = protocol == SipTransportProtocol.Tls ? pbx.KamailioTlsPort : pbx.KamailioSipPort;
                return new(PbxUris.At(extension, pbx.Host, port, transport), PbxUris.Address("sip:hpd-kam@hpd.test"), PbxCredentials.KamailioCaller);
            }
        }
    }

    public SipInviteOptions Options(SipTransportProtocol? transport = null) => new()
    {
        Target = Target,
        From = From,
        Credentials = Credentials is null ? null : [Credentials],
        Transport = transport
    };
}

/// <summary>A call the stack placed or answered, with its media and event monitor.</summary>
internal sealed record PbxCall(SipInviteSession Session, SipStackMediaHandler Media, SessionMonitor Monitor, SipInviteOutcome? Outcome);

/// <summary>Placing and answering calls in PBX scenarios.</summary>
internal static class PbxCalls
{
    public static async Task<PbxCall> PlaceAsync(PbxScenario scenario, PbxSipStack stack, PbxCallTarget target, CancellationToken cancellationToken, SipMediaOptions? media = null, SipTransportProtocol? transport = null)
    {
        SipStackMediaHandler handler = scenario.CreateMedia(media);
        SipInviteSession session = stack.Stack.CreateInvite(target.Options(transport), handler);
        scenario.Own(session);
        var monitor = new SessionMonitor(session, handler);
        SipInviteOutcome outcome = await session.InviteAsync(cancellationToken);
        scenario.Log($"INVITE {target.Target} -> {outcome.Kind} {outcome.StatusCode}");
        return new PbxCall(session, handler, monitor, outcome);
    }

    public static async Task<PbxCall> PlaceConnectedAsync(PbxScenario scenario, PbxSipStack stack, PbxCallTarget target, CancellationToken cancellationToken, SipMediaOptions? media = null, SipTransportProtocol? transport = null)
    {
        PbxCall call = await PlaceAsync(scenario, stack, target, cancellationToken, media, transport);
        Assert.True(call.Outcome!.Kind == SipInviteOutcomeKind.Connected, $"The INVITE to {target.Target} ended {call.Outcome.Kind} {call.Outcome.StatusCode} ({call.Outcome.Termination?.Cause}).");
        await call.Media.FirstMedia.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        return call;
    }

    /// <summary>Accepts the next incoming INVITE: 180, then 200 after <paramref name="ring"/>; completes on the ACK.</summary>
    public static async Task<PbxCall> AnswerNextAsync(PbxScenario scenario, PbxSipStack stack, TimeSpan timeout, CancellationToken cancellationToken, SipMediaOptions? media = null, TimeSpan? ring = null)
    {
        SipIncomingInvite invite = await stack.NextInviteAsync(timeout);
        scenario.Log($"{stack.Name}: INVITE {invite.Request.RequestUri} over {invite.Source.Protocol} from {invite.Source.RemoteEndPoint}" +
                     (invite.Source.ConnectionId is null ? string.Empty : $" [{invite.Source.ConnectionId}]"));
        SipStackMediaHandler handler = scenario.CreateMedia(media);
        SipInviteSession session = scenario.Own(invite.Accept(handler));
        var monitor = new SessionMonitor(session, handler);
        await session.SendProvisionalAsync(180, cancellationToken: cancellationToken);
        if (ring is { } delay)
        {
            await Task.Delay(delay, cancellationToken);
        }

        await session.AcceptAsync(cancellationToken);
        await monitor.WaitForAsync<SipSessionEvent.Connected>(TimeSpan.FromSeconds(5));
        return new PbxCall(session, handler, monitor, null);
    }

    /// <summary>Ends the call with BYE and checks the peer answered it with 200.</summary>
    public static async Task ByeAsync(PbxScenario scenario, PbxSipStack stack, PbxCall call)
    {
        await call.Session.EndAsync();
        SipSessionEvent.Terminated terminated = await call.Monitor.TerminatedAsync(TimeSpan.FromSeconds(10));
        scenario.Log($"BYE from us: {terminated.Termination.Cause}, {terminated.Termination.EndedBy}");
        Assert.Equal(SipSessionEndCause.LocalBye, terminated.Termination.Cause);
        await stack.WaitForAsync(SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 200, "BYE") && t.Contains(call.Session.CallId, StringComparison.Ordinal), TimeSpan.FromSeconds(5), "200 to our BYE");
    }

    /// <summary>The trace entries of one call (by Call-ID).</summary>
    public static IEnumerable<SipTraceEntry> OfCall(PbxSipStack stack, SipInviteSession session, SipTraceDirection direction, Func<string, bool> match) =>
        stack.Find(direction, t => t.Contains(session.CallId, StringComparison.Ordinal) && match(t));
}

/// <summary>
/// T-S6 PBX interop, calls (design 13.6): calls driven by <see cref="SipStack"/> with real RTP through
/// <see cref="SipStackMediaHandler"/> (T-S5's <c>SipSdpNegotiator</c> and <c>SipRtpMedia</c>): digest-challenged outbound
/// calls with echo SNR and BYE both ways, inbound calls to the registered contact over UDP and TCP (Kamailio: forked to
/// two registrations), SIP over TLS with SDES, CANCEL while ringing and racing the answer, 100rel early media, session
/// timers both ways, a PBX-initiated hold, REFER both ways, and a large re-INVITE that switches to TCP.
/// </summary>
[Trait("Category", "Pbx")]
[Collection("Pbx")]
public sealed class SipStackCallTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(120);

    private static SipMediaOptions Plain => new() { Sdes = SdesMode.Off };

    [PbxFact(PbxKind.Any)]
    public Task OutboundCall_DigestChallenged_EchoSnr_ByeFromUsAndFromPbx() => PbxScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("caller");

        DateTime dialed = DateTime.UtcNow;
        PbxCall call = await PbxCalls.PlaceConnectedAsync(scenario, stack, PbxCallTarget.For(pbx, "echo", authenticated: true), cancel.Token, Plain);
        TimeSpan setup = DateTime.UtcNow - dialed;
        int challenge = pbx.Kind == PbxKind.Asterisk ? 401 : 407;
        SipTraceEntry challenged = PbxCalls.OfCall(stack, call.Session, SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, challenge, "INVITE")).First();
        string header = challenge == 401 ? "WWW-Authenticate" : "Proxy-Authenticate";
        scenario.Log($"challenge {challenge}: {header}: {PbxDigestFormats.Redact(PbxSipStack.HeaderValues(challenged.Text, header).First())}");
        Assert.Contains(PbxCalls.OfCall(stack, call.Session, SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "INVITE") &&
            PbxSipStack.HeaderValues(t, challenge == 401 ? "Authorization" : "Proxy-Authorization").Any()), _ => true);
        if (pbx.Kind == PbxKind.Kamailio)
        {
            // Kamailio record-routes (double: host-facing and internal socket); our ACK and BYE follow the route set.
            scenario.Log($"route set: {string.Join(", ", call.Session.Dialog!.RouteSet)}");
            Assert.NotEmpty(call.Session.Dialog!.RouteSet);
        }

        double snr = await StackAudio.MeasureEchoSnrAsync(call.Media, cancel.Token);
        scenario.Log($"echo median SNR {snr:0.0} dB, call setup {setup.TotalMilliseconds:0} ms");
        Assert.True(snr >= 30, $"Echo SNR {snr:0.0} dB is below 30 dB.");
        await PbxCalls.ByeAsync(scenario, stack, call);
        if (pbx.Kind == PbxKind.Kamailio)
        {
            SipTraceEntry bye = PbxCalls.OfCall(stack, call.Session, SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "BYE")).First();
            Assert.Contains(PbxSipStack.HeaderValues(bye.Text, "Route"), route => route.Contains("lr", StringComparison.Ordinal));
        }

        // The 'hangup' extension answers, echoes 6 s, and hangs up: the PBX's BYE ends the session.
        PbxCall second = await PbxCalls.PlaceConnectedAsync(scenario, stack, PbxCallTarget.For(pbx, "hangup", authenticated: true), cancel.Token, Plain);
        Assert.True(await StackAudio.HearsEchoAsync(second.Media, 440, cancel.Token), "No echo on the second call.");
        SipSessionEvent.Terminated ended = await second.Monitor.TerminatedAsync(TimeSpan.FromSeconds(20));
        scenario.Log($"BYE from the PBX: {ended.Termination.Cause}, {ended.Termination.EndedBy}");
        Assert.Equal(SipSessionEndCause.RemoteBye, ended.Termination.Cause);
        await stack.WaitForAsync(SipTraceDirection.Sent, t => PbxSipStack.IsResponse(t, 200, "BYE") && t.Contains(second.Session.CallId, StringComparison.Ordinal), TimeSpan.FromSeconds(5), "our 200 to the PBX's BYE");
    });

    [PbxTheory(PbxKind.Any)]
    [InlineData(SipTransportProtocol.Udp)]
    [InlineData(SipTransportProtocol.Tcp)]
    public Task InboundCall_ToRegisteredContact_OverRegistrationFlow_Echo(SipTransportProtocol protocol) => PbxScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        if (pbx.Kind == PbxKind.Kamailio)
        {
            await InboundForkedAsync(scenario, protocol, cancel.Token);
            return;
        }

        PbxSipStack stack = await scenario.StartStackAsync("callee");
        var target = PbxRegistrationTarget.For(pbx, protocol);
        SipRegistration registration = scenario.Own(stack.Stack.CreateRegistration(target.Options(TimeSpan.FromSeconds(120))));
        await registration.StartAsync(cancel.Token);
        scenario.Log($"registered {registration.Contact} over {protocol}");

        DateTime originated = DateTime.UtcNow;
        Task<PbxCall> answering = PbxCalls.AnswerNextAsync(scenario, stack, TimeSpan.FromSeconds(20), cancel.Token, Plain);
        if (pbx.Kind == PbxKind.Asterisk)
        {
            await PbxControl.AmiOriginateAsync(pbx, $"PJSIP/{target.AorKey}", "Echo", null, cancel.Token);
        }
        else
        {
            await PbxControl.EslBackgroundAsync(pbx, "originate {origination_caller_id_number=pbx}user/1000@hpd.test &echo()", cancel.Token);
        }

        PbxCall call = await answering;
        scenario.Log($"answered {(DateTime.UtcNow - originated).TotalMilliseconds:0} ms after originate");
        AssertArrivedOnRegistrationFlow(stack, call.Session, protocol);
        double snr = await StackAudio.MeasureEchoSnrAsync(call.Media, cancel.Token);
        scenario.Log($"echo median SNR {snr:0.0} dB");
        Assert.True(snr >= 30, $"Echo SNR {snr:0.0} dB is below 30 dB.");
        await PbxCalls.ByeAsync(scenario, stack, call);
    });

    private static async Task InboundForkedAsync(PbxScenario scenario, SipTransportProtocol protocol, CancellationToken cancellationToken)
    {
        // Two registrations of the address of record hpd-fork (two stacks); Asterisk calls it through Kamailio, which
        // forks to both contacts in parallel. The first stack answers; Kamailio CANCELs the other branch.
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack first = await scenario.StartStackAsync("fork-a");
        PbxSipStack second = await scenario.StartStackAsync("fork-b");
        var target = PbxRegistrationTarget.For(pbx, protocol);
        SipRegistration a = scenario.Own(first.Stack.CreateRegistration(target.Options(TimeSpan.FromSeconds(120))));
        SipRegistration b = scenario.Own(second.Stack.CreateRegistration(target.Options(TimeSpan.FromSeconds(120))));
        await a.StartAsync(cancellationToken);
        await b.StartAsync(cancellationToken);
        IReadOnlyList<string> bindings = await PbxBindings.WaitAsync(pbx, target.AorKey,
            list => PbxBindings.Count(list, PbxBindings.Key(a.Contact!)) == 1 && PbxBindings.Count(list, PbxBindings.Key(b.Contact!)) == 1,
            TimeSpan.FromSeconds(5), cancellationToken);
        scenario.Log($"bindings: {string.Join(" | ", bindings)}");

        Task<PbxCall> answering = PbxCalls.AnswerNextAsync(scenario, first, TimeSpan.FromSeconds(20), cancellationToken, Plain, ring: TimeSpan.FromMilliseconds(500));
        Task<SipIncomingInvite> ringing = second.NextInviteAsync(TimeSpan.FromSeconds(20));
        await PbxControl.AmiOriginateAsync(pbx, "PJSIP/kamailio/sip:hpd-fork@172.29.250.12:5068", "Echo", null, cancellationToken);

        SipIncomingInvite other = await ringing;
        SipStackMediaHandler otherMedia = scenario.CreateMedia(Plain);
        SipInviteSession otherSession = scenario.Own(other.Accept(otherMedia));
        var otherMonitor = new SessionMonitor(otherSession, otherMedia);
        await otherSession.SendProvisionalAsync(180, cancellationToken: cancellationToken);

        PbxCall call = await answering;
        AssertArrivedOnRegistrationFlow(first, call.Session, protocol);
        SipSessionEvent.Terminated cancelled = await otherMonitor.TerminatedAsync(TimeSpan.FromSeconds(10));
        scenario.Log($"other fork: {cancelled.Termination.Cause} ({cancelled.Termination.EndedBy})");
        Assert.Equal(SipSessionEndCause.RemoteCancel, cancelled.Termination.Cause);
        await second.WaitForAsync(SipTraceDirection.Sent, t => PbxSipStack.IsResponse(t, 487, "INVITE"), TimeSpan.FromSeconds(5), "487 to the cancelled INVITE");
        SipTraceEntry inviteA = first.Find(SipTraceDirection.Received, t => PbxSipStack.IsRequest(t, "INVITE")).First();
        scenario.Log($"Record-Route of the forked INVITE: {string.Join(", ", PbxSipStack.HeaderValues(inviteA.Text, "Record-Route"))}");
        Assert.NotEmpty(PbxSipStack.HeaderValues(inviteA.Text, "Record-Route"));

        double snr = await StackAudio.MeasureEchoSnrAsync(call.Media, cancellationToken);
        scenario.Log($"echo median SNR {snr:0.0} dB on the winning fork");
        Assert.True(snr >= 30, $"Echo SNR {snr:0.0} dB is below 30 dB.");
        await PbxCalls.ByeAsync(scenario, first, call);
    }

    private static void AssertArrivedOnRegistrationFlow(PbxSipStack stack, SipInviteSession session, SipTransportProtocol protocol)
    {
        SipTraceEntry register = stack.Find(SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "REGISTER")).Last();
        SipTraceEntry invite = PbxCalls.OfCall(stack, session, SipTraceDirection.Received, t => PbxSipStack.IsRequest(t, "INVITE")).First();
        Assert.Equal(protocol, invite.Protocol);
        if (protocol != SipTransportProtocol.Udp)
        {
            // The PBX reached us over the connection we registered on (design risk 6).
            Assert.NotNull(register.ConnectionId);
            Assert.Equal(register.ConnectionId, invite.ConnectionId);
        }
        else
        {
            // Through Docker's NAT: the INVITE comes from the address our REGISTER went to.
            Assert.Equal(register.RemoteEndPoint, invite.RemoteEndPoint);
        }
    }

    [PbxFact(PbxKind.Pbx)]
    public Task TlsCall_SdesRequired_Echo() => PbxScenario.RunAsync(output, async scenario =>
    {
        Assert.True(PbxSipStack.HasTestCa, "TLS needs the test CA: run Interop/pbx/make-certs.sh and recreate the containers.");
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("caller", tls: true);
        var media = new SipMediaOptions { Sdes = SdesMode.Required, CryptoSuites = [SdesCryptoSuite.AesCm128HmacSha1_80] };
        PbxCall call = await PbxCalls.PlaceConnectedAsync(scenario, stack, PbxCallTarget.For(pbx, "echo", "hpd-tls", protocol: SipTransportProtocol.Tls), cancel.Token, media, SipTransportProtocol.Tls);

        Assert.All(stack.Traces, entry => Assert.Equal(SipTransportProtocol.Tls, entry.Protocol));
        Assert.Equal(SdesCryptoSuite.AesCm128HmacSha1_80, call.Media.Current!.Suite);
        Assert.Contains("RTP/SAVP", call.Media.LastRemote!, StringComparison.Ordinal);
        // The SDES keys never appear in the trace (redacted by default).
        Assert.DoesNotContain(stack.Traces, entry => entry.Text.Contains("inline:", StringComparison.Ordinal) && !entry.Text.Contains("inline:***", StringComparison.Ordinal));
        double snr = await StackAudio.MeasureEchoSnrAsync(call.Media, cancel.Token);
        scenario.Log($"SIP over TLS, SRTP {SdesCryptoSuites.GetName(call.Media.Current.Suite!.Value)}, echo median SNR {snr:0.0} dB");
        Assert.True(snr >= 30, $"Echo SNR {snr:0.0} dB is below 30 dB.");
        await PbxCalls.ByeAsync(scenario, stack, call);
    });

    [PbxFact(PbxKind.Any)]
    public Task Cancel_WhileRinging_487() => PbxScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("caller");
        PbxCallTarget target = PbxCallTarget.For(pbx, "ring", authenticated: pbx.Kind == PbxKind.Kamailio);
        SipStackMediaHandler media = scenario.CreateMedia(Plain);
        SipInviteSession session = scenario.Own(stack.Stack.CreateInvite(target.Options(), media));
        var monitor = new SessionMonitor(session, media);
        Task<SipInviteOutcome> inviting = session.InviteAsync(cancel.Token).AsTask();
        SipSessionEvent.Provisional ringing = await monitor.WaitForAsync<SipSessionEvent.Provisional>(TimeSpan.FromSeconds(15), p => p.Response.StatusCode == 180, "180 Ringing");
        scenario.Log($"ringing ({ringing.Response.StatusCode}), cancelling");
        await session.CancelAsync(new SipReason("SIP", 487, "test cancels while ringing"));

        SipInviteOutcome outcome = await inviting;
        scenario.Log($"outcome {outcome.Kind} {outcome.StatusCode}");
        Assert.Equal(SipInviteOutcomeKind.Cancelled, outcome.Kind);
        Assert.Equal(487, outcome.StatusCode);
        Assert.Contains(PbxCalls.OfCall(stack, session, SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "CANCEL")), _ => true);
        Assert.Contains(PbxCalls.OfCall(stack, session, SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 200, "CANCEL")), _ => true);
        // The 487 is acknowledged hop by hop (ACK for a non-2xx, RFC 3261 section 17.1.1.3).
        await stack.WaitForAsync(SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "ACK") && t.Contains(session.CallId, StringComparison.Ordinal), TimeSpan.FromSeconds(5), "ACK for the 487");
        SipSessionEvent.Terminated terminated = await monitor.TerminatedAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(SipSessionEndCause.LocalCancel, terminated.Termination.Cause);
    });

    [PbxFact(PbxKind.Any)]
    public Task Cancel_RacingTheAnswer_EndsCleanly() => PbxScenario.RunAsync(output, async scenario =>
    {
        // Best effort (the deterministic race is in the scripted-peer tests): the 'race' extension rings and answers
        // 200 ms later; the CANCEL goes out 140 to 260 ms after the 180. Either the 487 wins, or the 2xx crosses the
        // CANCEL and the stack ACKs and BYEs it; both must leave nothing behind.
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("caller");
        var outcomes = new List<string>();
        for (int attempt = 0; attempt < 7; attempt++)
        {
            PbxCallTarget target = PbxCallTarget.For(pbx, "race", authenticated: pbx.Kind == PbxKind.Kamailio);
            SipStackMediaHandler media = scenario.CreateMedia(Plain);
            SipInviteSession session = scenario.Own(stack.Stack.CreateInvite(target.Options(), media));
            var monitor = new SessionMonitor(session, media);
            Task<SipInviteOutcome> inviting = session.InviteAsync(cancel.Token).AsTask();
            await monitor.WaitForAsync<SipSessionEvent.Provisional>(TimeSpan.FromSeconds(10), p => p.Response.StatusCode == 180, "180 Ringing");
            await Task.Delay(140 + (attempt * 20), cancel.Token);
            bool answeredFirst = inviting.IsCompleted;
            await session.CancelAsync();
            SipInviteOutcome outcome = await inviting;
            if (outcome.Kind == SipInviteOutcomeKind.Connected)
            {
                // A 2xx that crossed the CANCEL is ended by the stack itself within a moment.
                await Task.Delay(1000, cancel.Token);
            }

            bool sentCancel = PbxCalls.OfCall(stack, session, SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "CANCEL")).Any();
            if (session.State == SipInviteSessionState.Confirmed)
            {
                // The 2xx was processed before CancelAsync ran: CANCEL does nothing after a final response; hang up.
                Assert.False(sentCancel, "A CANCEL went out, the 2xx crossed it, and the session stayed up.");
                outcomes.Add($"2xx before CancelAsync (completed first: {answeredFirst}); ended with BYE");
                await session.EndAsync();
                Assert.Equal(SipSessionEndCause.LocalBye, (await monitor.TerminatedAsync(TimeSpan.FromSeconds(10))).Termination.Cause);
                continue;
            }

            SipSessionEvent.Terminated terminated = await monitor.TerminatedAsync(TimeSpan.FromSeconds(15));
            bool sawOk = PbxCalls.OfCall(stack, session, SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 200, "INVITE")).Any();
            bool sentBye = !sawOk || await stack.WaitForAsync(SipTraceDirection.Sent, t => t.Contains(session.CallId, StringComparison.Ordinal) && PbxSipStack.IsRequest(t, "BYE"),
                TimeSpan.FromSeconds(5), "BYE for the 2xx that crossed the CANCEL").ContinueWith(t => t.IsCompletedSuccessfully);
            outcomes.Add($"{outcome.Kind} {outcome.StatusCode} / {terminated.Termination.Cause} (CANCEL {sentCancel}, 2xx {sawOk}{(sawOk ? $", BYE {sentBye}" : string.Empty)})");
            Assert.Equal(SipInviteSessionState.Terminated, session.State);
            if (sawOk)
            {
                // RFC 3261 section 9.1: a 2xx that crosses the CANCEL is ACKed and ended with BYE.
                Assert.True(sentBye, "A 2xx crossed the CANCEL but no BYE was sent.");
                Assert.Contains(PbxCalls.OfCall(stack, session, SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "ACK")), _ => true);
            }
            else
            {
                Assert.Equal(SipInviteOutcomeKind.Cancelled, outcome.Kind);
            }
        }

        scenario.Log("race outcomes: " + string.Join("; ", outcomes));
    });

    [PbxFact(PbxKind.Pbx)]
    public Task ReliableProvisional_183EarlyMedia_Prack_200() => PbxScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("caller");
        PbxCallTarget target = pbx.Kind == PbxKind.Asterisk
            ? PbxCallTarget.For(pbx, "early", "hpd-100rel")
            : PbxCallTarget.For(pbx, "early", authenticated: true);
        SipStackMediaHandler media = scenario.CreateMedia(Plain);
        SipInviteSession session = scenario.Own(stack.Stack.CreateInvite(target.Options(), media));
        var monitor = new SessionMonitor(session, media);
        Task<SipInviteOutcome> inviting = session.InviteAsync(cancel.Token).AsTask();

        // The 1000 Hz tone of the early media arrives before the 200.
        await media.FirstMedia.WaitAsync(TimeSpan.FromSeconds(15), cancel.Token);
        bool earlyTone = await media.Inbound.WaitForToneAsync(1000, TimeSpan.FromSeconds(10), cancel.Token);
        bool answeredBeforeTone = inviting.IsCompleted;
        SipInviteOutcome outcome = await inviting;
        Assert.Equal(SipInviteOutcomeKind.Connected, outcome.Kind);
        Assert.True(earlyTone, "No early media tone.");
        Assert.False(answeredBeforeTone, "The call was answered before the early media played.");

        SipTraceEntry reliable = PbxCalls.OfCall(stack, session, SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 183, "INVITE")).First();
        string rseq = PbxSipStack.HeaderValues(reliable.Text, "RSeq").Single();
        Assert.Contains(PbxSipStack.HeaderValues(reliable.Text, "Require"), value => value.Contains("100rel", StringComparison.OrdinalIgnoreCase));
        SipTraceEntry prack = PbxCalls.OfCall(stack, session, SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "PRACK")).First();
        string rack = PbxSipStack.HeaderValues(prack.Text, "RAck").Single();
        scenario.Log($"183 RSeq {rseq}; PRACK RAck {rack}");
        Assert.StartsWith(rseq + " ", rack, StringComparison.Ordinal);
        Assert.Contains(PbxCalls.OfCall(stack, session, SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 200, "PRACK")), _ => true);
        Assert.True(await StackAudio.HearsEchoAsync(media, 440, cancel.Token), "No echo after the answer.");
        await PbxCalls.ByeAsync(scenario, stack, new PbxCall(session, media, monitor, outcome));
    });

    [PbxFact(PbxKind.Pbx)]
    public Task SessionTimer_PbxRefreshesWithin90Seconds() => SessionTimerAsync(pbxRefreshes: true);

    [PbxFact(PbxKind.Pbx)]
    public Task SessionTimer_WeRefreshAsRefresher() => SessionTimerAsync(pbxRefreshes: false);

    /// <summary>
    /// RFC 4028 with 90 s sessions, refreshed at half. Who refreshes depends on the PBX, so each role picks the call
    /// direction that gives it: Asterisk (timers=always) names itself refresher as UAS of our INVITE (refresher=uas) and
    /// sends refresher-less Session-Expires as UAC, which we, as UAS with PreferredRefresher Uas, take on ourselves.
    /// FreeSWITCH (enable-timer) always names the UAC: refresher=uac in its INVITEs and in its 2xx to ours.
    /// </summary>
    private Task SessionTimerAsync(bool pbxRefreshes) => PbxScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(150));
        PbxEnvironment pbx = scenario.Pbx;
        bool weCall = pbx.Kind == PbxKind.Asterisk ? pbxRefreshes : !pbxRefreshes;
        PbxSipStack stack = await scenario.StartStackAsync(weCall ? "caller" : "callee", options => options with
        {
            SessionTimers = new SipSessionTimerOptions { PreferredRefresher = SipSessionRefresher.Uas }
        });
        PbxCall call;
        string sessionExpires;
        if (weCall)
        {
            // Our INVITE requests no timer (Supported mode, RFC 4028 section 7.1); the PBX adds one in its 2xx.
            PbxCallTarget target = pbx.Kind == PbxKind.Asterisk ? PbxCallTarget.For(pbx, "echo", "hpd-timers") : PbxCallTarget.For(pbx, "echo", authenticated: true);
            call = await PbxCalls.PlaceConnectedAsync(scenario, stack, target, cancel.Token, Plain);
            SipTraceEntry ok = PbxCalls.OfCall(stack, call.Session, SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 200, "INVITE")).First();
            sessionExpires = PbxSipStack.HeaderValues(ok.Text, "Session-Expires", "x").FirstOrDefault() ?? "(none)";
            scenario.Log($"PBX 2xx Session-Expires: {sessionExpires}; Require: {string.Join(",", PbxSipStack.HeaderValues(ok.Text, "Require"))}");
        }
        else
        {
            Task<PbxCall> answering = PbxCalls.AnswerNextAsync(scenario, stack, TimeSpan.FromSeconds(20), cancel.Token, Plain);
            if (pbx.Kind == PbxKind.Asterisk)
            {
                await PbxControl.AmiOriginateAsync(pbx, $"PJSIP/hpd-timers/{stack.Uri("hpd")}", "Echo", null, cancel.Token);
            }
            else
            {
                await PbxControl.EslBackgroundAsync(pbx, $"originate {{origination_caller_id_number=pbx}}sofia/hpd-auth/{stack.Uri("hpd")} &echo()", cancel.Token);
            }

            call = await answering;
            SipTraceEntry invite = PbxCalls.OfCall(stack, call.Session, SipTraceDirection.Received, t => PbxSipStack.IsRequest(t, "INVITE")).First();
            SipTraceEntry ok = PbxCalls.OfCall(stack, call.Session, SipTraceDirection.Sent, t => PbxSipStack.IsResponse(t, 200, "INVITE")).First();
            sessionExpires = PbxSipStack.HeaderValues(ok.Text, "Session-Expires", "x").FirstOrDefault() ?? "(none)";
            scenario.Log($"PBX INVITE Session-Expires: {PbxSipStack.HeaderValues(invite.Text, "Session-Expires", "x").FirstOrDefault() ?? "(none)"}, " +
                         $"Min-SE: {PbxSipStack.HeaderValues(invite.Text, "Min-SE").FirstOrDefault() ?? "(none)"}; our 2xx: {sessionExpires}");
        }

        // The refresher is the side named in the 2xx: uac is the caller, uas the callee.
        bool uacRefreshes = sessionExpires.Contains("refresher=uac", StringComparison.OrdinalIgnoreCase);
        Assert.True(uacRefreshes || sessionExpires.Contains("refresher=uas", StringComparison.OrdinalIgnoreCase), $"No refresher in {sessionExpires}.");
        Assert.Equal(pbxRefreshes, weCall != uacRefreshes);
        await ExpectRefreshAsync(scenario, stack, call, fromPbx: pbxRefreshes, cancel.Token);
    });

    private static async Task ExpectRefreshAsync(PbxScenario scenario, PbxSipStack stack, PbxCall call, bool fromPbx, CancellationToken cancellationToken)
    {
        DateTime connected = DateTime.UtcNow;
        SipTraceDirection direction = fromPbx ? SipTraceDirection.Received : SipTraceDirection.Sent;
        int initial = PbxCalls.OfCall(stack, call.Session, direction, t => PbxSipStack.IsRequest(t, "INVITE") || PbxSipStack.IsRequest(t, "UPDATE")).Count();
        SipTraceEntry? refresh = null;
        while (refresh is null && DateTime.UtcNow - connected < TimeSpan.FromSeconds(90))
        {
            refresh = PbxCalls.OfCall(stack, call.Session, direction, t => PbxSipStack.IsRequest(t, "INVITE") || PbxSipStack.IsRequest(t, "UPDATE")).Skip(initial).FirstOrDefault();
            await Task.Delay(250, cancellationToken);
        }

        Assert.True(refresh is not null, "No session refresh within 90 s.");
        TimeSpan after = DateTime.UtcNow - connected;
        string method = PbxSipStack.StartLine(refresh!.Text).Split(' ')[0];
        scenario.Log($"refresh {method} {(fromPbx ? "from the PBX" : "from us")} {after.TotalSeconds:0.0} s after connect; Session-Expires {PbxSipStack.HeaderValues(refresh.Text, "Session-Expires", "x").FirstOrDefault()}");
        await stack.WaitForAsync(fromPbx ? SipTraceDirection.Sent : SipTraceDirection.Received,
            t => t.Contains(call.Session.CallId, StringComparison.Ordinal) && PbxSipStack.IsResponse(t, 200, method), TimeSpan.FromSeconds(5), $"200 to the {method} refresh");
        if (!fromPbx)
        {
            await call.Monitor.WaitForAsync<SipSessionEvent.SessionRefreshed>(TimeSpan.FromSeconds(5));
        }

        Assert.Equal(SipInviteSessionState.Confirmed, call.Session.State);
        Assert.True(await StackAudio.HearsEchoAsync(call.Media, 600, cancellationToken), "No echo after the refresh.");
        await PbxCalls.ByeAsync(scenario, stack, call);
    }

    [PbxFact(PbxKind.FreeSwitch)]
    public Task PbxInitiatedHold_SendOnlyReInvite_ThenResume() => PbxScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("callee");
        string uuid = Guid.NewGuid().ToString();
        Task<PbxCall> answering = PbxCalls.AnswerNextAsync(scenario, stack, TimeSpan.FromSeconds(20), cancel.Token, Plain);
        await PbxControl.EslBackgroundAsync(pbx, $"originate {{origination_uuid={uuid},origination_caller_id_number=pbx}}sofia/hpd/{stack.Uri("hpd")} &echo()", cancel.Token);
        PbxCall call = await answering;
        Assert.True(await StackAudio.HearsEchoAsync(call.Media, 440, cancel.Token), "No echo before hold.");

        string hold = await PbxControl.EslApiAsync(pbx, $"uuid_hold {uuid}", cancel.Token);
        scenario.Log($"uuid_hold: {hold.Trim()}");
        await call.Monitor.WaitForAsync<SipSessionEvent.RemoteModified>(TimeSpan.FromSeconds(10), m => m.Kind == SipOfferKind.Reinvite, "hold re-INVITE");
        string holdOffer = call.Media.LastRemote!;
        string holdAnswer = call.Media.LocalDescriptions.Last();
        scenario.Log($"hold offer direction {Direction(holdOffer)}, our answer {Direction(holdAnswer)}");
        Assert.Matches("a=(sendonly|inactive)", holdOffer);
        Assert.Matches("a=(recvonly|inactive)", holdAnswer);
        // The PBX holds us (sendonly): we only receive (the music on hold, here its echo of nothing).
        Assert.False(call.Media.Current!.MediaMap.CanSend);
        Assert.True(call.Media.Current.MediaMap.CanReceive);

        // FreeSWITCH acknowledges the 2xx of its hold re-INVITE from the call's media thread, which (emulated, with no
        // RTP arriving while we are held) wakes only on its read timeout: the ACK, and with it the resume re-INVITE,
        // can take 10-20 s; our 2xx is retransmitted meanwhile (RFC 3261 section 13.3.1.4).
        string resume = await PbxControl.EslApiAsync(pbx, $"uuid_hold off {uuid}", cancel.Token);
        scenario.Log($"uuid_hold off: {resume.Trim()}");
        DateTime deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (call.Monitor.Events.OfType<SipSessionEvent.RemoteModified>().Count() < 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100, cancel.Token);
        }

        SipTraceEntry[] acks = PbxCalls.OfCall(stack, call.Session, SipTraceDirection.Received, t => PbxSipStack.IsRequest(t, "ACK")).ToArray();
        int okSent = PbxCalls.OfCall(stack, call.Session, SipTraceDirection.Sent, t => PbxSipStack.IsResponse(t, 200, "INVITE")).Count();
        scenario.Log($"2xx to INVITE sent {okSent} times (initial, hold, resume, retransmissions); ACKs received at " +
                     string.Join(", ", acks.Select(ack => ack.Timestamp.ToString("HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture))));
        scenario.Log($"resume offer direction {Direction(call.Media.LastRemote!)}, our answer {Direction(call.Media.LocalDescriptions.Last())}");
        Assert.True(call.Media.Current!.MediaMap.CanReceive && call.Media.Current.MediaMap.CanSend, "The call did not resume.");
        Assert.True(await StackAudio.HearsEchoAsync(call.Media, 600, cancel.Token), "No echo after resume.");
        await PbxCalls.ByeAsync(scenario, stack, call);
    });

    [PbxFact(PbxKind.Pbx)]
    public Task Refer_FromPbx_BlindTransferAccepted_NotifySipfragSent() => PbxScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("transferee");
        var referred = new TaskCompletionSource<SipReferRequest>(TaskCreationOptions.RunContinuationsAsynchronously);
        PbxCall original;
        if (pbx.Kind == PbxKind.Asterisk)
        {
            // The 'transfer' extension answers, waits 2 s, and sends REFER (Transfer()).
            SipStackMediaHandler media = scenario.CreateMedia(Plain);
            PbxCallTarget target = PbxCallTarget.For(pbx, "transfer");
            SipInviteSession session = scenario.Own(stack.Stack.CreateInvite(target.Options(), media));
            session.ReferHandler = (refer, _) => Accept(refer);
            var monitor = new SessionMonitor(session, media);
            SipInviteOutcome outcome = await session.InviteAsync(cancel.Token);
            Assert.Equal(SipInviteOutcomeKind.Connected, outcome.Kind);
            original = new PbxCall(session, media, monitor, outcome);
        }
        else
        {
            // FreeSWITCH calls us, then uuid_deflect sends REFER on the answered call.
            string uuid = Guid.NewGuid().ToString();
            Task<SipIncomingInvite> incoming = stack.NextInviteAsync(TimeSpan.FromSeconds(20));
            await PbxControl.EslBackgroundAsync(pbx, $"originate {{origination_uuid={uuid},origination_caller_id_number=pbx}}sofia/hpd/{stack.Uri("hpd")} &echo()", cancel.Token);
            SipIncomingInvite invite = await incoming;
            SipStackMediaHandler media = scenario.CreateMedia(Plain);
            SipInviteSession session = scenario.Own(invite.Accept(media));
            session.ReferHandler = (refer, _) => Accept(refer);
            var monitor = new SessionMonitor(session, media);
            await session.AcceptAsync(cancel.Token);
            original = new PbxCall(session, media, monitor, null);
            await Task.Delay(500, cancel.Token);
            string deflect = await PbxControl.EslApiAsync(pbx, $"uuid_deflect {uuid} sip:echo@{PbxUris.Host(pbx.Host)}:{pbx.FreeSwitchSipPort}", cancel.Token);
            scenario.Log($"uuid_deflect: {deflect.Trim()}");
        }

        SipReferRequest request = await referred.Task.WaitAsync(TimeSpan.FromSeconds(15), cancel.Token);
        scenario.Log($"REFER Refer-To {request.Target} (subscription {(request.NoSubscription ? "off" : "on")})");

        // Place the referred call, report its outcome in NOTIFY sipfrag (RFC 3515 section 2.4.5).
        var target2 = new PbxCallTarget(request.Target, PbxUris.Address($"sip:{pbx.Endpoint("hpd")}@{PbxUris.Host(pbx.MediaAddress)}"), null);
        PbxCall transferred = await PbxCalls.PlaceAsync(scenario, stack, target2, cancel.Token, Plain);
        int status = transferred.Outcome!.Kind == SipInviteOutcomeKind.Connected ? 200 : Math.Max(transferred.Outcome.StatusCode, 500);
        await request.NotifyAsync(status, status == 200 ? "OK" : null, cancel.Token);
        Assert.Equal(SipInviteOutcomeKind.Connected, transferred.Outcome.Kind);

        // NotifyAsync hands the NOTIFY to the session; wait until the final one is on the wire.
        await stack.WaitForAsync(SipTraceDirection.Sent, t => t.Contains(original.Session.CallId, StringComparison.Ordinal) && PbxSipStack.IsRequest(t, "NOTIFY") &&
            t.Contains("SIP/2.0 200", StringComparison.Ordinal), TimeSpan.FromSeconds(5), "the final NOTIFY");
        IEnumerable<SipTraceEntry> notifies = PbxCalls.OfCall(stack, original.Session, SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "NOTIFY"));
        scenario.Log("NOTIFY bodies sent: " + string.Join(" | ", notifies.Select(n => n.Text[(n.Text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..].Trim())));
        Assert.Contains(notifies, n => n.Text.Contains("message/sipfrag", StringComparison.OrdinalIgnoreCase) && n.Text.Contains("SIP/2.0 200", StringComparison.Ordinal));
        await stack.WaitForAsync(SipTraceDirection.Received, t => t.Contains(original.Session.CallId, StringComparison.Ordinal) && PbxSipStack.IsResponse(t, 200, "NOTIFY"), TimeSpan.FromSeconds(5), "200 to the final NOTIFY");

        // The PBX ends the transferred-away call; the new call carries audio.
        SipSessionEvent.Terminated ended = await original.Monitor.TerminatedAsync(TimeSpan.FromSeconds(15));
        scenario.Log($"original call: {ended.Termination.Cause} ({ended.Termination.EndedBy})");
        Assert.True(await StackAudio.HearsEchoAsync(transferred.Media, 440, cancel.Token), "No echo on the transferred call.");
        await PbxCalls.ByeAsync(scenario, stack, transferred);

        async ValueTask Accept(SipReferRequest refer)
        {
            await refer.AcceptAsync();
            referred.TrySetResult(refer);
        }
    });

    [PbxFact(PbxKind.Pbx)]
    public Task Refer_FromUs_BlindTransfer_NotifyReceived() => PbxScenario.RunAsync(output, async scenario =>
    {
        // The 'bridge' extension bridges us to a local echo; our REFER blind-transfers the other side of the bridge.
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("transferor");
        PbxCall call = await PbxCalls.PlaceConnectedAsync(scenario, stack, PbxCallTarget.For(pbx, "bridge"), cancel.Token, Plain);
        Assert.True(await StackAudio.HearsEchoAsync(call.Media, 440, cancel.Token), "No echo through the bridge.");

        // Asterisk reports progress when the transferee joins a bridge, so its target dials (xfer-target); FreeSWITCH
        // transfers the bridged leg to the echo extension.
        SipUri referTo = PbxUris.At(pbx.Kind == PbxKind.Asterisk ? "xfer-target" : "echo", pbx.Host, pbx.SipPort);
        SipReferProgress progress = await call.Session.ReferAsync(referTo, cancellationToken: cancel.Token);
        scenario.Log($"REFER -> {progress.Response.StatusCode}");
        Assert.True(progress.Response.IsSuccess, $"REFER answered {progress.Response.StatusCode}.");
        SipReferResult result = await progress.Completion.WaitAsync(TimeSpan.FromSeconds(30), cancel.Token);
        scenario.Log($"REFER outcome {result.Outcome}, final {result.FinalStatus} {result.FinalReason}; NOTIFYs received: " +
                     string.Join(" | ", PbxCalls.OfCall(stack, call.Session, SipTraceDirection.Received, t => PbxSipStack.IsRequest(t, "NOTIFY"))
                         .Select(n => PbxSipStack.HeaderValues(n.Text, "Subscription-State").FirstOrDefault() + " " + n.Text[(n.Text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..].Trim())));
        Assert.Equal(SipReferOutcome.Succeeded, result.Outcome);
        SipSessionEvent.Terminated ended = await call.Monitor.TerminatedAsync(TimeSpan.FromSeconds(5)).ContinueWith(t => t.IsCompletedSuccessfully ? t.Result : null!);
        scenario.Log($"our call after the transfer: {(ended is null ? "still up; we hang up (RFC 5589 section 6.1: the transferor ends it)" : ended.Termination.Cause.ToString())}");
        if (ended is null)
        {
            await PbxCalls.ByeAsync(scenario, stack, call);
        }
    });

    [PbxFact(PbxKind.Pbx)]
    public Task LargeReInvite_EightSdesSuites_SwitchesToTcp() => PbxScenario.RunAsync(output, async scenario =>
    {
        // The PBX calls our UDP listener with SDES; we answer with one crypto line (small, UDP). Our re-INVITE offers all
        // eight suites (> 1,300 bytes), so RFC 3261 section 18.1.1 moves it to TCP toward the same address and port.
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxSipStack stack = await scenario.StartStackAsync("callee");
        SdesCryptoSuite[] all =
        [
            SdesCryptoSuite.AesCm128HmacSha1_80, SdesCryptoSuite.AesCm128HmacSha1_32, SdesCryptoSuite.Aes256CmHmacSha1_80, SdesCryptoSuite.Aes256CmHmacSha1_32,
            SdesCryptoSuite.Aes192CmHmacSha1_80, SdesCryptoSuite.Aes192CmHmacSha1_32, SdesCryptoSuite.AeadAes128Gcm, SdesCryptoSuite.AeadAes256Gcm
        ];
        var media = new SipMediaOptions { Sdes = SdesMode.Required, CryptoSuites = all };
        Task<PbxCall> answering = PbxCalls.AnswerNextAsync(scenario, stack, TimeSpan.FromSeconds(20), cancel.Token, media);
        if (pbx.Kind == PbxKind.Asterisk)
        {
            await PbxControl.AmiOriginateAsync(pbx, $"PJSIP/hpd-srtp/{stack.Uri("hpd")}", "Echo", null, cancel.Token);
        }
        else
        {
            await PbxControl.EslBackgroundAsync(pbx, $"originate {{rtp_secure_media_outbound=true:AES_CM_128_HMAC_SHA1_80,origination_caller_id_number=pbx}}sofia/hpd/{stack.Uri("hpd")} &echo()", cancel.Token);
        }

        PbxCall call = await answering;
        Assert.Equal(SipTransportProtocol.Udp, PbxCalls.OfCall(stack, call.Session, SipTraceDirection.Received, t => PbxSipStack.IsRequest(t, "INVITE")).First().Protocol);
        Assert.True(await StackAudio.HearsEchoAsync(call.Media, 440, cancel.Token), "No echo before the re-INVITE.");

        string pbxContact = call.Session.Dialog!.RemoteTarget.ToString();
        SipModifyOutcome modified = await call.Session.ModifyAsync(cancellationToken: cancel.Token);
        SipTraceEntry reinvite = PbxCalls.OfCall(stack, call.Session, SipTraceDirection.Sent, t => PbxSipStack.IsRequest(t, "INVITE")).Last();
        // The trace masks the SDES keys, so the size on the wire is the header part plus the Content-Length.
        int headerBytes = reinvite.Text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
        int wireBytes = headerBytes + int.Parse(PbxSipStack.HeaderValues(reinvite.Text, "Content-Length", "l").Single(), System.Globalization.CultureInfo.InvariantCulture);
        scenario.Log($"re-INVITE of {wireBytes} bytes to {pbxContact} went over {reinvite.Protocol} to {reinvite.RemoteEndPoint} -> {modified.Kind} {modified.StatusCode}");
        Assert.True(wireBytes >= 1300, $"The re-INVITE is only {wireBytes} bytes.");
        Assert.DoesNotContain("transport=", pbxContact, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SipTransportProtocol.Tcp, reinvite.Protocol);
        Assert.Equal(SipModifyOutcomeKind.Accepted, modified.Kind);
        Assert.Contains(PbxCalls.OfCall(stack, call.Session, SipTraceDirection.Received, t => PbxSipStack.IsResponse(t, 200, "INVITE")), entry => entry.Protocol == SipTransportProtocol.Tcp);
        scenario.Log($"suite after the re-INVITE: {call.Media.Current!.Suite}");
        Assert.True(await StackAudio.HearsEchoAsync(call.Media, 600, cancel.Token), "No echo after the re-INVITE.");
        await PbxCalls.ByeAsync(scenario, stack, call);
    });

    private static string Direction(string sdp) =>
        sdp.Split('\n').Select(line => line.Trim()).FirstOrDefault(line => line is "a=sendrecv" or "a=sendonly" or "a=recvonly" or "a=inactive") ?? "(sendrecv by default)";
}
