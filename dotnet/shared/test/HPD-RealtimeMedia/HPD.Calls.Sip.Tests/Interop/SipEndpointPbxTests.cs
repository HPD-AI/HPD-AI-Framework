#nullable enable

using System.Diagnostics;
using HPD.Calls;
using HPD.Media.Sip;
using Xunit.Abstractions;
using static HPD.Calls.Sip.Tests.Interop.PbxEndpointWait;

namespace HPD.Calls.Sip.Tests.Interop;

/// <summary>
/// T-S7 PBX interop through <see cref="SipEndpoint"/> and trunk configuration (design 12.3), first half: the PBX as an IP
/// trunk (inbound and outbound calls, echo SNR, DTMF both ways), the PBX extension through
/// <see cref="SipTrunkRegistration"/>, failure outcomes from the dialplan, ring then answer from the handler, early media
/// from us, and capacity (503 with Retry-After, the caller's retry; the trunk's concurrency limit). Real RTP and the T-S5
/// SNR measurement throughout. The second half is <see cref="SipEndpointPbxFeatureTests"/>.
/// </summary>
[Trait("Category", "Pbx")]
[Collection("Pbx")]
public sealed class SipEndpointPbxTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(150);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [PbxFact(PbxKind.Any)]
    public Task IpTrunk_OutboundCalls_EchoSnr_DtmfBothWays_ByeBothWays() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxEndpointNode node = await scenario.StartNodeAsync("caller", o => o with { Trunks = [PbxTrunks.IpTrunk(pbx)] });

        // Echo by its E.164 alias: sip:+15550001000@<pbx> through the trunk (Kamailio challenges with 407, relays to Asterisk).
        var dialed = Stopwatch.StartNew();
        SipCall call = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.EchoNumber));
        Assert.Equal(CallDirection.Outbound, call.Direction);
        Assert.Null(await OutcomeAsync(call, Wait));
        TimeSpan setup = dialed.Elapsed;
        SipTraceEntry invite = node.OfCall(call, SipTraceDirection.Sent, t => IsRequest(t, "INVITE")).First();
        scenario.Log($"INVITE {StartLine(invite.Text)}; From {Header(invite.Text, "From")}");
        Assert.StartsWith($"INVITE sip:{PbxTrunks.EchoNumber}@{PbxTrunks.Address(pbx)}", invite.Text, StringComparison.Ordinal);
        if (pbx.Kind == PbxKind.Kamailio)
        {
            Assert.NotEmpty(node.OfCall(call, SipTraceDirection.Received, t => IsResponse(t, 407, "INVITE")));
            Assert.NotEmpty(call.SipSession.Dialog!.RouteSet);
        }

        double snr = await node.Audio(call).MeasureEchoSnrAsync(cancel.Token);
        scenario.Log($"outbound echo median SNR {snr:0.0} dB, setup {setup.TotalMilliseconds:0} ms");
        Assert.True(snr >= 30, $"Echo SNR {snr:0.0} dB is below 30 dB.");
        await call.HangUpAsync();
        await ClosedAsync(call);
        Assert.Equal(CallEnd.HungUp, call.End);
        await node.WaitForAsync(SipTraceDirection.Received, t => IsResponse(t, 200, "BYE") && t.Contains(call.SipSession.CallId, StringComparison.Ordinal), Wait, "200 to our BYE");

        // DTMF both ways: we send 1234# (RFC 4733); the dialplan reads it and sends it back followed by '#', then hangs up.
        SipCall dtmf = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.DtmfNumber));
        Assert.Null(await OutcomeAsync(dtmf, Wait));
        Task<List<DtmfEvent>> reading = ReadDigitsAsync(dtmf, 5, TimeSpan.FromSeconds(30));
        await Task.Delay(1500, cancel.Token);
        await dtmf.Dtmf.SendAsync("1234#", cancellationToken: cancel.Token);
        List<DtmfEvent> digits = await reading;
        scenario.Log($"digits back: {Digits(digits)} ({string.Join(", ", digits.Select(d => d.Source).Distinct())})");
        Assert.Equal("1234#", Digits(digits));
        Assert.All(digits, digit => Assert.Equal(DtmfSource.Rfc4733, digit.Source));
        await ClosedAsync(dtmf, TimeSpan.FromSeconds(15));
        Assert.Equal(CallEnd.RemoteHungUp, dtmf.End);
        Assert.Equal(SipSessionEndedBy.Remote, dtmf.Termination?.EndedBy);
        // The slot returns when the call's teardown is done, which the endpoint's watch sees only after the call is Closed.
        await UntilAsync(() => node.Endpoint.Trunks[0].ActiveCalls == 0, Wait, "the trunk slot to return");
        Assert.Equal(0, node.Endpoint.Trunks[0].ActiveCalls);
    });

    [PbxFact(PbxKind.Pbx)]
    public Task IpTrunk_InboundCalls_MatchedBySource_EchoSnr_DtmfBothWays() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        SipIncomingCall? seen = null;
        PbxEndpointNode node = await scenario.StartNodeAsync("callee", o => o with
        {
            Trunks = [PbxTrunks.IpTrunk(pbx)],
            IncomingCall = (incoming, _) =>
            {
                seen = incoming;
                return ValueTask.FromResult(SipCallDecision.Answer);
            }
        });

        var originated = Stopwatch.StartNew();
        await PbxOriginate.ToExtensionAsync(pbx, node.Uri("hpd"), "echo", cancel.Token);
        SipCall call = await node.NextInboundAsync(Wait);
        Assert.Null(await OutcomeAsync(call, Wait));
        scenario.Log($"answered {originated.Elapsed.TotalMilliseconds:0} ms after originate; source {seen!.Source.RemoteEndPoint} over {seen.Source.Protocol}, trunk {call.Info.Trunk?.Name}, caller {call.Info.CallerUri}");
        Assert.Equal(CallDirection.Inbound, call.Direction);
        Assert.Equal("pbx", call.Info.Trunk?.Name);
        double snr = await node.Audio(call).MeasureEchoSnrAsync(cancel.Token);
        scenario.Log($"inbound echo median SNR {snr:0.0} dB");
        Assert.True(snr >= 30, $"Echo SNR {snr:0.0} dB is below 30 dB.");
        await call.HangUpAsync();
        await ClosedAsync(call);
        await node.WaitForAsync(SipTraceDirection.Received, t => IsResponse(t, 200, "BYE") && t.Contains(call.SipSession.CallId, StringComparison.Ordinal), Wait, "200 to our BYE");

        // The PBX calls us into its DTMF extension: we send 1234#, it reads and sends 1234# back, then hangs up.
        await PbxOriginate.ToExtensionAsync(pbx, node.Uri("hpd"), "dtmf", cancel.Token);
        SipCall dtmf = await node.NextInboundAsync(Wait);
        Assert.Null(await OutcomeAsync(dtmf, Wait));
        Task<List<DtmfEvent>> reading = ReadDigitsAsync(dtmf, 5, TimeSpan.FromSeconds(30));
        await Task.Delay(1500, cancel.Token);
        await dtmf.Dtmf.SendAsync("1234#", cancellationToken: cancel.Token);
        List<DtmfEvent> digits = await reading;
        scenario.Log($"digits back on the inbound call: {Digits(digits)}");
        Assert.Equal("1234#", Digits(digits));
        await ClosedAsync(dtmf, TimeSpan.FromSeconds(15));
        Assert.Equal(CallEnd.RemoteHungUp, dtmf.End);
    });

    [PbxFact(PbxKind.Any)]
    public Task RegistrationTrunk_InboundToTheContact_OutboundThroughTheRegistrar_Echo_Unregisters() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxEndpointNode node = await scenario.StartNodeAsync("extension", o => o with { Trunks = [PbxTrunks.RegistrationTrunk(pbx)] });
        await UntilAsync(() => node.Endpoint.Trunks[0].RegistrationState == SipRegistrationState.Registered, Wait,
            $"the registration (state {node.Endpoint.Trunks[0].RegistrationState}, last failure {node.Endpoint.Trunks[0].RegistrationFailureStatus})");
        string key = PbxTrunks.RegistrationKey(pbx);
        string contactKey = $"{node.Listener(SipTransportProtocol.Udp).BoundEndPoint.Address}:{node.Listener(SipTransportProtocol.Udp).BoundEndPoint.Port}";
        IReadOnlyList<string> bindings = await PbxBindings.GetAsync(pbx, key, cancel.Token);
        scenario.Log($"registered; bindings of {key}: {string.Join(" | ", bindings)}");

        // Inbound: the PBX calls its extension (Kamailio: Asterisk calls the address of record through Kamailio).
        await PbxOriginate.ToRegisteredAsync(pbx, "echo", cancel.Token);
        SipCall inbound = await node.NextInboundAsync(Wait);
        Assert.Null(await OutcomeAsync(inbound, Wait));
        scenario.Log($"inbound to the registered contact: {inbound.Info.CalledUri}, trunk {inbound.Info.Trunk?.Name}");
        Assert.Equal("extension", inbound.Info.Trunk?.Name);
        double inboundSnr = await node.Audio(inbound).MeasureEchoSnrAsync(cancel.Token);
        scenario.Log($"inbound echo median SNR {inboundSnr:0.0} dB");
        Assert.True(inboundSnr >= 30, $"Echo SNR {inboundSnr:0.0} dB is below 30 dB.");
        await inbound.HangUpAsync();
        await ClosedAsync(inbound);

        // Outbound through the registrar: the number goes to the registrar's host, From is the address of record, and the
        // registration's credentials answer the challenge (Asterisk 401, Kamailio 407; FreeSWITCH's profile does not challenge).
        SipCall outbound = await node.Endpoint.PlaceCallAsync(new SipDialRequest { To = PbxTrunks.EchoNumber, Trunk = "extension" });
        Assert.Null(await OutcomeAsync(outbound, Wait));
        SipTraceEntry invite = node.OfCall(outbound, SipTraceDirection.Sent, t => IsRequest(t, "INVITE")).Last();
        scenario.Log($"outbound {StartLine(invite.Text)}; From {Header(invite.Text, "From")}");
        Assert.Contains("@" + PbxTrunks.Address(pbx), StartLine(invite.Text), StringComparison.Ordinal);
        Assert.Contains(PbxRegistrationTarget.For(pbx, SipTransportProtocol.Udp).AddressOfRecord.Uri.User!, Header(invite.Text, "From")!, StringComparison.Ordinal);
        double outboundSnr = await node.Audio(outbound).MeasureEchoSnrAsync(cancel.Token);
        scenario.Log($"outbound echo median SNR {outboundSnr:0.0} dB");
        Assert.True(outboundSnr >= 30, $"Echo SNR {outboundSnr:0.0} dB is below 30 dB.");
        await outbound.HangUpAsync();
        await ClosedAsync(outbound);

        // Stopping the endpoint unregisters: the binding is gone.
        await node.Endpoint.DisposeAsync();
        IReadOnlyList<string> after = await PbxBindings.WaitAsync(pbx, key, list => PbxBindings.Count(list, contactKey) == 0, TimeSpan.FromSeconds(10), cancel.Token);
        scenario.Log($"after stop, bindings of {key}: {string.Join(" | ", after)}");
        Assert.Equal(0, PbxBindings.Count(after, contactKey));
    });

    /// <summary>The final responses the dialplans give (design section 8): busy 486, unavailable 480, declined 603, unknown 404.</summary>
    [PbxTheory(PbxKind.Any)]
    [InlineData("busy", 486, CallFailure.RemoteBusy)]
    [InlineData("unavailable", 480, CallFailure.NoAnswer)]
    [InlineData("declined", 603, CallFailure.Declined)]
    [InlineData("nobody", 404, CallFailure.NotFound)]
    public Task FailureOutcome_FromTheDialplan(string extension, int status, CallFailure expected) => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        PbxEnvironment pbx = scenario.Pbx;
        PbxEndpointNode node = await scenario.StartNodeAsync("caller", o => o with { Trunks = [PbxTrunks.IpTrunk(pbx)] });
        var dialed = Stopwatch.StartNew();
        SipCall call = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.Extension(pbx, extension)));
        CallFailure? failure = await OutcomeAsync(call, Wait);
        scenario.Log($"{extension}: {call.Termination?.StatusCode} {call.Termination?.Response?.ReasonPhrase} (Reason {call.Termination?.Reason}) -> {failure} after {dialed.Elapsed.TotalMilliseconds:0} ms");
        Assert.Equal(expected, failure);
        Assert.Equal(status, call.Termination?.StatusCode);
        await ClosedAsync(call);
        Assert.Equal(CallEnd.Failed, call.End);
        // The slot returns when the call's teardown is done, which the endpoint's watch sees only after the call is Closed.
        await UntilAsync(() => node.Endpoint.Trunks[0].ActiveCalls == 0, Wait, "the trunk slot to return");
        Assert.Equal(0, node.Endpoint.Trunks[0].ActiveCalls);
    });

    [PbxFact(PbxKind.Any)]
    public Task FailureOutcome_NoAnswer_RingingTimeoutCancels() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        PbxEnvironment pbx = scenario.Pbx;
        PbxEndpointNode node = await scenario.StartNodeAsync("caller", o => o with { Trunks = [PbxTrunks.IpTrunk(pbx)] });
        var dialed = Stopwatch.StartNew();
        SipCall call = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.Extension(pbx, "noanswer")) with { RingingTimeout = TimeSpan.FromSeconds(4) });
        await UntilAsync(() => call.Progress == SipCallProgress.Ringing || call.State != CallState.Connecting, Wait, "ringing");
        Assert.Equal(CallFailure.NoAnswer, await OutcomeAsync(call, Wait));
        scenario.Log($"no answer after {dialed.Elapsed.TotalMilliseconds:0} ms; final {call.Termination?.StatusCode} ({call.Termination?.Cause})");
        await node.WaitForAsync(SipTraceDirection.Received, t => IsResponse(t, 200, "CANCEL") && t.Contains(call.SipSession.CallId, StringComparison.Ordinal), Wait, "200 to our CANCEL");
        await node.WaitForAsync(SipTraceDirection.Received, t => IsResponse(t, 487, "INVITE") && t.Contains(call.SipSession.CallId, StringComparison.Ordinal), Wait, "487 to the cancelled INVITE");
        await ClosedAsync(call);
        Assert.Equal(CallEnd.Failed, call.End);
    });

    [PbxFact(PbxKind.Any)]
    public Task FailureOutcome_Unreachable_PeerStopped() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        PbxEnvironment pbx = scenario.Pbx;
        // T1 = 250 ms puts Timer B (64 * T1) at 16 s instead of 32 s.
        PbxEndpointNode node = await scenario.StartNodeAsync("caller", o => o with
        {
            Trunks = [PbxTrunks.IpTrunk(pbx)],
            Stack = o.Stack! with { Timers = new SipTimerOptions { T1 = TimeSpan.FromMilliseconds(250) } }
        });
        await PbxControl.DockerAsync("stop", pbx.Container, cancel.Token);
        try
        {
            var dialed = Stopwatch.StartNew();
            SipCall call = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.EchoNumber));
            CallFailure? failure = await OutcomeAsync(call, TimeSpan.FromSeconds(40));
            scenario.Log($"{pbx.Container} stopped: {failure} after {dialed.Elapsed.TotalSeconds:0.0} s ({call.Termination?.Cause}, status {call.Termination?.StatusCode})");
            Assert.Equal(CallFailure.Unreachable, failure);
            await ClosedAsync(call);
            Assert.Equal(CallEnd.Failed, call.End);
        }
        finally
        {
            await PbxControl.DockerAsync("start", pbx.Container, CancellationToken.None);
            await WaitUntilReachableAsync(scenario, pbx);
        }
    });

    [PbxFact(PbxKind.Pbx)]
    public Task RingThenAnswer_FromTheHandler_Echo() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxEndpointNode node = await scenario.StartNodeAsync("callee", o => o with
        {
            Trunks = [PbxTrunks.IpTrunk(pbx)],
            IncomingCall = (_, _) => ValueTask.FromResult(SipCallDecision.Ring)
        });
        var progress = new List<SipCallProgress>();
        CallState stateAtHandler = CallState.Closed;
        node.OnCall = async (call, token) =>
        {
            // The endpoint admits the call before its 180 goes out (admission never waits on signaling, design finding 2),
            // so the handler may first see None; Ringing follows when the 180 is sent.
            stateAtHandler = call.State;
            progress.Add(call.Progress);
            if (call.Progress != SipCallProgress.Ringing)
            {
                using var ringing = CancellationTokenSource.CreateLinkedTokenSource(token);
                ringing.CancelAfter(TimeSpan.FromSeconds(5));
                await foreach (SipCallProgress step in call.ReadProgressAsync(ringing.Token))
                {
                    progress.Add(step);
                    if (step == SipCallProgress.Ringing)
                    {
                        break;
                    }
                }
            }

            await Task.Delay(1500, token);
            await call.AnswerAsync(token);
            await Task.Delay(System.Threading.Timeout.Infinite, token);
        };

        await PbxOriginate.ToExtensionAsync(pbx, node.Uri("hpd"), "echo", cancel.Token);
        SipCall call = await node.NextInboundAsync(Wait);
        Assert.Null(await OutcomeAsync(call, Wait));
        SipTraceEntry ringing = node.OfCall(call, SipTraceDirection.Sent, t => IsResponse(t, 180, "INVITE")).First();
        SipTraceEntry answered = node.OfCall(call, SipTraceDirection.Sent, t => IsResponse(t, 200, "INVITE")).First();
        TimeSpan rang = answered.Timestamp - ringing.Timestamp;
        scenario.Log($"progress at the handler: {string.Join(", ", progress)}; 180 -> 200 {rang.TotalMilliseconds:0} ms");
        Assert.Equal(CallState.Connecting, stateAtHandler);
        Assert.Equal(SipCallProgress.Ringing, progress.Last());
        Assert.True(rang >= TimeSpan.FromMilliseconds(1400), $"The 200 followed the 180 after {rang.TotalMilliseconds:0} ms.");
        double snr = await node.Audio(call).MeasureEchoSnrAsync(cancel.Token);
        scenario.Log($"echo median SNR {snr:0.0} dB after the handler answered");
        Assert.True(snr >= 30, $"Echo SNR {snr:0.0} dB is below 30 dB.");
        await call.HangUpAsync();
        await ClosedAsync(call);
    });

    [PbxFact(PbxKind.Pbx)]
    public Task EarlyMediaFromUs_ReachesTheCallerBeforeTheAnswer_ThenAudioBothWays() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        // Our outbound call dials the relay extension, which calls back into this endpoint and bridges the two calls. The
        // inbound leg rings, starts early media (183 with SDP) and plays 700 Hz, then answers after 4 s; the PBX passes the
        // early media to the outbound leg, which hears the tone while still connecting.
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxEndpointNode node = await scenario.StartNodeAsync("both", o => o with
        {
            Trunks = [PbxTrunks.IpTrunk(pbx)],
            IncomingCall = (_, _) => ValueTask.FromResult(SipCallDecision.Ring)
        });
        var answeredLeg = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        node.OnCall = async (call, token) =>
        {
            if (call.Direction == CallDirection.Inbound)
            {
                await call.StartEarlyMediaAsync(token);
                using var tone = CancellationTokenSource.CreateLinkedTokenSource(token);
                Task playing = node.Audio(call).SendToneAsync(700, tone.Token);
                await Task.Delay(4000, token);
                await tone.CancelAsync();
                await playing;
                await call.AnswerAsync(token);
                answeredLeg.TrySetResult();
            }

            await Task.Delay(System.Threading.Timeout.Infinite, token);
        };

        SipCall outbound = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.Extension(pbx, "relay")) with
        {
            Headers = new Dictionary<string, string> { ["X-HPD-Target"] = node.Uri("hpd-early") }
        });
        SipCall inbound = await node.NextInboundAsync(Wait);
        await UntilAsync(() => outbound.Progress == SipCallProgress.EarlyMedia, Wait, $"early media on the outbound leg (progress {outbound.Progress})");
        bool heardEarly = await node.Audio(outbound).Recorder.WaitForToneAsync(700, TimeSpan.FromSeconds(4), cancel.Token);
        CallState stateWhileHearing = outbound.State;
        SipTraceEntry ours = node.OfCall(inbound, SipTraceDirection.Sent, t => IsResponse(t, 183, "INVITE")).First();
        scenario.Log($"our 183 has SDP: {Body(ours.Text).Contains("m=audio", StringComparison.Ordinal)}; outbound leg heard 700 Hz early: {heardEarly} (state {stateWhileHearing})");
        Assert.Contains("m=audio", Body(ours.Text), StringComparison.Ordinal);
        Assert.True(heardEarly, "The outbound leg did not hear the early media.");
        Assert.Equal(CallState.Connecting, stateWhileHearing);

        await answeredLeg.Task.WaitAsync(Wait, cancel.Token);
        Assert.Null(await OutcomeAsync(outbound, Wait));
        Assert.Null(await OutcomeAsync(inbound, Wait));
        double forward = await CallAudio.MeasureSnrAsync(node.Audio(outbound), node.Audio(inbound), cancel.Token);
        double backward = await CallAudio.MeasureSnrAsync(node.Audio(inbound), node.Audio(outbound), cancel.Token);
        scenario.Log($"through the PBX bridge: outbound -> inbound {forward:0.0} dB, inbound -> outbound {backward:0.0} dB");
        Assert.True(forward >= 30 && backward >= 30, $"SNR {forward:0.0} / {backward:0.0} dB is below 30 dB.");
        await outbound.HangUpAsync();
        await ClosedAsync(outbound);
        await ClosedAsync(inbound);
        Assert.Equal(CallEnd.RemoteHungUp, inbound.End);
    });

    [PbxFact(PbxKind.Any)]
    public Task Capacity_InboundRefusedWith503RetryAfter_CallerRetrySucceeds() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        bool registered = pbx.Kind == PbxKind.Kamailio;
        PbxEndpointNode node = await scenario.StartNodeAsync("full", o => o with
        {
            Trunks = [registered ? PbxTrunks.RegistrationTrunk(pbx) : PbxTrunks.IpTrunk(pbx)]
        }, maxCalls: 1);
        if (registered)
        {
            await UntilAsync(() => node.Endpoint.Trunks[0].RegistrationState == SipRegistrationState.Registered, Wait, "the registration");
        }

        Func<Task> originate = () => registered
            ? PbxOriginate.ToRegisteredAsync(pbx, "echo", cancel.Token)
            : PbxOriginate.ToExtensionAsync(pbx, node.Uri("hpd"), "echo", cancel.Token);
        await originate();
        SipCall first = await node.NextInboundAsync(Wait);
        Assert.Null(await OutcomeAsync(first, Wait));

        await originate();
        SipTraceEntry refused = await node.WaitForAsync(SipTraceDirection.Sent, t => IsResponse(t, 503, "INVITE"), Wait, "503 to the second INVITE");
        scenario.Log($"second call: {StartLine(refused.Text)}, Retry-After: {Header(refused.Text, "Retry-After")}");
        Assert.Equal("5", Header(refused.Text, "Retry-After"));
        Assert.False(await node.AnyInboundAsync(TimeSpan.FromSeconds(1)), "The refused call reached the handler.");

        // The caller retries once the first call ends.
        await first.HangUpAsync();
        await ClosedAsync(first);
        await UntilAsync(() => node.Host.ActiveCalls == 0, Wait, "the host to free the slot");
        await originate();
        SipCall retried = await node.NextInboundAsync(Wait);
        Assert.Null(await OutcomeAsync(retried, Wait));
        Assert.True(await node.Audio(retried).HearsEchoAsync(600, cancel.Token), "No echo on the retried call.");
        scenario.Log("the retry was admitted and echoes");
        await retried.HangUpAsync();
        await ClosedAsync(retried);
    });

    [PbxFact(PbxKind.Any)]
    public Task Capacity_TrunkConcurrencyLimit_SecondCallBusy_SlotReturns() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxEndpointNode node = await scenario.StartNodeAsync("caller", o => o with
        {
            Trunks = [PbxTrunks.IpTrunk(pbx, configure: outbound => outbound with { MaxConcurrentCalls = 1 })]
        });
        SipCall first = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.EchoNumber));
        Assert.Null(await OutcomeAsync(first, Wait));
        CallException busy = await Assert.ThrowsAsync<CallException>(async () => await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.EchoNumber)));
        scenario.Log($"second call while the trunk is full: {busy.Reason} ({busy.Message}); refused so far {node.Endpoint.Trunks[0].RefusedCalls}");
        Assert.Equal(CallFailure.Busy, busy.Reason);
        await first.HangUpAsync();
        await ClosedAsync(first);
        await UntilAsync(() => node.Endpoint.Trunks[0].ActiveCalls == 0, Wait, "the trunk slot to return");
        SipCall third = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.EchoNumber));
        Assert.Null(await OutcomeAsync(third, Wait));
        Assert.True(await node.Audio(third).HearsEchoAsync(600, cancel.Token), "No echo on the call after the slot returned.");
        await third.HangUpAsync();
        await ClosedAsync(third);
    });

    /// <summary>Waits until the restarted peer answers OPTIONS again (FreeSWITCH, emulated, takes up to a minute).</summary>
    internal static async Task WaitUntilReachableAsync(PbxEndpointScenario scenario, PbxEnvironment pbx)
    {
        var waited = Stopwatch.StartNew();
        string? reason = "not probed";
        while (waited.Elapsed < TimeSpan.FromSeconds(120))
        {
            reason = PbxEnvironment.Probe(pbx, pbx.Sip, pbx.ControlPort, pbx.Name);
            if (reason is null)
            {
                scenario.Log($"{pbx.Container} answers again after {waited.Elapsed.TotalSeconds:0} s");
                // Asterisk loads its dialplan and endpoints just before it answers; give the rest a moment.
                await Task.Delay(TimeSpan.FromSeconds(2));
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(2));
        }

        throw new TimeoutException($"{pbx.Container} did not come back within 120 s: {reason}");
    }
}
