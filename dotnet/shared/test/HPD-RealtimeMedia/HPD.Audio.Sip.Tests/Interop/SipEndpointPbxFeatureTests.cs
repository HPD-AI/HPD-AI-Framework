#nullable enable

using HPD.Audio.Calls;
using HPD.Media.Sip;
using Xunit.Abstractions;
using static HPD.Audio.Sip.Tests.Interop.PbxEndpointWait;

namespace HPD.Audio.Sip.Tests.Interop;

/// <summary>
/// T-S7 PBX interop through <see cref="SipEndpoint"/> (design 12.3), second half: early media from the PBX, hold and resume
/// both ways (FreeSWITCH <c>uuid_hold</c>; Asterisk music on hold to the bridged side), blind and attended transfer from us,
/// REFER from the PBX accepted (a new call), SRTP <see cref="SipMediaEncryption.Required"/> over TLS and the
/// <see cref="SipMediaEncryption.BestEffort"/> 488 retry, and SIP INFO DTMF (FreeSWITCH <c>dtmf_type=info</c>).
/// </summary>
[Trait("Category", "Pbx")]
[Collection("Pbx")]
public sealed class SipEndpointPbxFeatureTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(150);
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(20);

    [PbxFact(PbxKind.Pbx)]
    public Task EarlyMediaFromThePbx_HeardBeforeTheAnswer_OurAudioGated_ThenEcho() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        // The 'early' extension: 183 with SDP and a 1000 Hz tone for 3 s, then 200 and echo.
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxEndpointNode node = await scenario.StartNodeAsync("caller", o => o with { Trunks = [PbxTrunks.IpTrunk(pbx)] });
        SipAudioCall call = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.Extension(pbx, "early")));
        CallAudio audio = node.Audio(call);

        // Our 1020 Hz tone runs from the start; the outbound gate keeps it off the wire until the 200 (design 3.5), so the
        // echo of it can only start after the answer.
        using var tone = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        Task sending = audio.SendToneAsync(CallAudio.EchoTone, tone.Token);
        await UntilAsync(() => call.Progress == SipCallProgress.EarlyMedia || call.State != AudioCallState.Connecting, Wait, "early media");
        bool heardEarly = await audio.Recorder.WaitForToneAsync(1000, TimeSpan.FromSeconds(3), cancel.Token);
        AudioCallState whileEarly = call.State;
        bool echoBeforeAnswer = audio.HeardRecently(CallAudio.EchoTone, TimeSpan.FromSeconds(1));
        scenario.Log($"progress {call.Progress}, heard the PBX's 1000 Hz early: {heardEarly} (state {whileEarly}); our tone echoed before the answer: {echoBeforeAnswer}");
        Assert.True(heardEarly, "No early media from the PBX.");
        Assert.Equal(AudioCallState.Connecting, whileEarly);
        Assert.False(echoBeforeAnswer, "Our audio reached the PBX before the answer.");

        Assert.Null(await OutcomeAsync(call, Wait));
        Assert.True(await audio.Recorder.WaitForToneAsync(CallAudio.EchoTone, TimeSpan.FromSeconds(10), cancel.Token), "No echo of our tone after the answer.");
        await tone.CancelAsync();
        await sending;
        double snr = await audio.MeasureEchoSnrAsync(cancel.Token);
        scenario.Log($"after the answer, echo median SNR {snr:0.0} dB");
        Assert.True(snr >= 30, $"Echo SNR {snr:0.0} dB is below 30 dB.");
        await call.HangUpAsync();
        await ClosedAsync(call);
    });

    [PbxFact(PbxKind.Pbx)]
    public Task Hold_FromUs_SendOnly_NoEchoWhileHeld_ThenResume() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxEndpointNode node = await scenario.StartNodeAsync("caller", o => o with { Trunks = [PbxTrunks.IpTrunk(pbx)] });
        SipAudioCall call = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.Extension(pbx, "hold")));
        Assert.Null(await OutcomeAsync(call, Wait));
        CallAudio audio = node.Audio(call);
        Assert.True(await audio.HearsEchoAsync(440, cancel.Token), "No echo before hold.");

        await call.HoldAsync(cancel.Token);
        Assert.True(call.IsOnHold);
        SipTraceEntry offer = node.OfCall(call, SipTraceDirection.Sent, t => IsRequest(t, "INVITE")).Last();
        SipTraceEntry answer = node.OfCall(call, SipTraceDirection.Received, t => IsResponse(t, 200, "INVITE")).Last();
        scenario.Log($"hold offer {Direction(offer.Text)}, the PBX answered {Direction(answer.Text)}");
        Assert.Contains("a=sendonly", Body(offer.Text), StringComparison.Ordinal);
        Assert.Matches("a=(recvonly|inactive)", Body(answer.Text));
        // Held: our audio stops (idle fill only), so nothing comes back.
        Assert.False(await audio.HearsEchoAsync(500, cancel.Token), "Echo while on hold.");

        await call.ResumeAsync(cancel.Token);
        Assert.False(call.IsOnHold);
        SipTraceEntry resume = node.OfCall(call, SipTraceDirection.Sent, t => IsRequest(t, "INVITE")).Last();
        Assert.Contains("a=sendrecv", Body(resume.Text), StringComparison.Ordinal);
        double snr = await audio.MeasureEchoSnrAsync(cancel.Token);
        scenario.Log($"resumed; echo median SNR {snr:0.0} dB");
        Assert.True(snr >= 30, $"Echo SNR {snr:0.0} dB is below 30 dB.");
        await call.HangUpAsync();
        await ClosedAsync(call);
    });

    [PbxFact(PbxKind.FreeSwitch)]
    public Task Hold_FromThePbx_UuidHold_ReportedAsRemoteHold_ThenResume() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxEndpointNode node = await scenario.StartNodeAsync("callee", o => o with { Trunks = [PbxTrunks.IpTrunk(pbx)] });
        // FreeSWITCH (emulated) acknowledges the 2xx of its own hold re-INVITE only when the call's session thread next
        // services signaling: 8-20 s with RTCP every 5 s (the default), but 37 s in every run with RTCP every 0.5-2 s on the
        // muxed port, past our 32 s wait for the ACK (RFC 3261 section 13.3.1.4), which then ends the call. It sends no RTP
        // (no hold music either) until that ACK.
        string uuid = Guid.NewGuid().ToString();
        await PbxOriginate.ToExtensionAsync(pbx, node.Uri("hpd"), "echo", cancel.Token, uuid);
        SipAudioCall call = await node.NextInboundAsync(Wait);
        Assert.Null(await OutcomeAsync(call, Wait));
        CallAudio audio = node.Audio(call);
        Assert.True(await audio.HearsEchoAsync(440, cancel.Token), "No echo before hold.");

        var changes = new List<SipHoldState>();
        using var watching = CancellationTokenSource.CreateLinkedTokenSource(cancel.Token);
        Task watch = Task.Run(async () =>
        {
            try
            {
                await foreach (SipHoldState state in call.ReadHoldChangesAsync(watching.Token))
                {
                    lock (changes)
                    {
                        changes.Add(state);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        scenario.Log($"uuid_hold: {(await PbxControl.EslApiAsync(pbx, $"uuid_hold {uuid}", cancel.Token)).Trim()}");
        await UntilAsync(() => call.IsRemoteHold, Wait, "the remote hold");
        Assert.False(call.IsOnHold);

        // FreeSWITCH acknowledges its hold re-INVITE from the media thread (T-S6: up to 10-20 s emulated), then resumes.
        scenario.Log($"uuid_hold off: {(await PbxControl.EslApiAsync(pbx, $"uuid_hold off {uuid}", cancel.Token)).Trim()}");
        await UntilAsync(() => !call.IsRemoteHold, TimeSpan.FromSeconds(40), "the resume");
        await watching.CancelAsync();
        await watch;
        lock (changes)
        {
            scenario.Log($"hold changes: {string.Join(", ", changes.Select(c => $"(held {c.IsOnHold}, remote {c.IsRemoteHold})"))}");
            Assert.Contains(changes, c => c.IsRemoteHold);
            Assert.False(changes[^1].IsRemoteHold);
        }

        // FreeSWITCH restarts its echo once it hears us again; emulated, that can take a few read timeouts.
        var resumed = System.Diagnostics.Stopwatch.StartNew();
        bool echo = false;
        for (int attempt = 0; attempt < 3 && !echo; attempt++)
        {
            echo = await audio.HearsEchoAsync(600, cancel.Token);
        }

        scenario.Log($"echo after the resume: {echo} after {resumed.Elapsed.TotalSeconds:0.0} s");
        Assert.True(echo, "No echo within 30 s of the resume.");
        double snr = await audio.MeasureEchoSnrAsync(cancel.Token);
        scenario.Log($"resumed by the PBX; echo median SNR {snr:0.0} dB");
        Assert.True(snr >= 30, $"Echo SNR {snr:0.0} dB is below 30 dB.");
        await call.HangUpAsync();
        await ClosedAsync(call);
    });

    [PbxFact(PbxKind.Asterisk)]
    public Task Hold_FromUs_PbxPlaysMusicOnHoldToTheBridgedSide_ThenResume() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        // Two calls of this endpoint bridged by Asterisk's relay extension: when the outbound leg holds, Asterisk plays
        // its music on hold (a 700 Hz tone, moh/hpd-moh.sln) to the inbound leg; on resume the legs hear each other again.
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxEndpointNode node = await scenario.StartNodeAsync("both", o => o with { Trunks = [PbxTrunks.IpTrunk(pbx)] });
        SipAudioCall holder = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.Extension(pbx, "relay")) with
        {
            Headers = new Dictionary<string, string> { ["X-HPD-Target"] = node.Uri("hpd-held") }
        });
        SipAudioCall held = await node.NextInboundAsync(Wait);
        Assert.Null(await OutcomeAsync(holder, Wait));
        Assert.Null(await OutcomeAsync(held, Wait));
        double before = await CallAudio.MeasureSnrAsync(node.Audio(holder), node.Audio(held), cancel.Token);
        scenario.Log($"bridged: {before:0.0} dB");

        await holder.HoldAsync(cancel.Token);
        bool music = await node.Audio(held).Recorder.WaitForToneAsync(700, TimeSpan.FromSeconds(5), cancel.Token);
        scenario.Log($"on hold: the bridged side hears the 700 Hz music on hold: {music}");
        Assert.True(music, "The bridged side heard no music on hold.");

        await holder.ResumeAsync(cancel.Token);
        await UntilAsync(() => !node.Audio(held).HeardRecently(700, TimeSpan.FromMilliseconds(500)), TimeSpan.FromSeconds(5), "the music on hold to stop");
        double after = await CallAudio.MeasureSnrAsync(node.Audio(holder), node.Audio(held), cancel.Token);
        scenario.Log($"resumed: {after:0.0} dB");
        Assert.True(after >= 30, $"SNR {after:0.0} dB after resume is below 30 dB.");
        await holder.HangUpAsync();
        await ClosedAsync(holder);
        await ClosedAsync(held);
    });

    [PbxFact(PbxKind.Pbx)]
    public Task BlindTransfer_FromUs_Succeeds_CallEndsTransferred() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        // The 'bridge' extension bridges us to a local echo; our REFER moves the other side to the target (Asterisk reports
        // progress when the transferee joins a bridge, so its target dials: xfer-target).
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxEndpointNode node = await scenario.StartNodeAsync("transferor", o => o with { Trunks = [PbxTrunks.IpTrunk(pbx)] });
        SipAudioCall call = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.Extension(pbx, "bridge")));
        Assert.Null(await OutcomeAsync(call, Wait));
        Assert.True(await node.Audio(call).HearsEchoAsync(440, cancel.Token), "No echo through the bridge.");

        string target = PbxTrunks.Extension(pbx, pbx.Kind == PbxKind.Asterisk ? "xfer-target" : "echo");
        SipTransferOutcome outcome = await call.TransferAsync(target, cancellationToken: cancel.Token);
        scenario.Log($"blind transfer to {target}: {outcome.Kind} {outcome.StatusCode} {outcome.ReasonPhrase}; NOTIFYs: {Notifies(node, call)}");
        Assert.Equal(SipTransferOutcomeKind.Succeeded, outcome.Kind);
        SipTraceEntry refer = node.OfCall(call, SipTraceDirection.Sent, t => IsRequest(t, "REFER")).First();
        scenario.Log($"Refer-To: {Header(refer.Text, "Refer-To")}; Referred-By: {Header(refer.Text, "Referred-By")}");
        await ClosedAsync(call);
        Assert.Equal(AudioCallEnd.Transferred, call.End);
    });

    [PbxFact(PbxKind.Pbx)]
    public Task AttendedTransfer_FromUs_ReplacesTheSecondCall_BothEndTransferred() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        // Two calls to the 'bridge' extension; REFER on the first with Refer-To: <second's remote target>?Replaces=<second's
        // dialog> asks the PBX to connect the two far sides to each other.
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        PbxEndpointNode node = await scenario.StartNodeAsync("transferor", o => o with { Trunks = [PbxTrunks.IpTrunk(pbx)] });
        SipAudioCall first = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.Extension(pbx, "bridge")));
        SipAudioCall second = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.Extension(pbx, "bridge")));
        Assert.Null(await OutcomeAsync(first, Wait));
        Assert.Null(await OutcomeAsync(second, Wait));
        Assert.True(await node.Audio(first).HearsEchoAsync(440, cancel.Token), "No echo on the first call.");
        Assert.True(await node.Audio(second).HearsEchoAsync(600, cancel.Token), "No echo on the second call.");

        SipTransferOutcome outcome = await first.TransferAsync(second, cancellationToken: cancel.Token);
        SipTraceEntry refer = node.OfCall(first, SipTraceDirection.Sent, t => IsRequest(t, "REFER")).First();
        scenario.Log($"attended transfer: {outcome.Kind} {outcome.StatusCode} {outcome.ReasonPhrase}; Refer-To: {Header(refer.Text, "Refer-To")}; NOTIFYs: {Notifies(node, first)}");
        Assert.Contains("Replaces=", Header(refer.Text, "Refer-To")!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(SipTransferOutcomeKind.Succeeded, outcome.Kind);
        await ClosedAsync(first);
        await ClosedAsync(second);
        scenario.Log($"first ended {first.End}, second ended {second.End} ({second.Termination?.Cause}, {second.Termination?.EndedBy})");
        Assert.Equal(AudioCallEnd.Transferred, first.End);
        Assert.Equal(AudioCallEnd.Transferred, second.End);
    });

    [PbxFact(PbxKind.Pbx)]
    public Task ReferFromThePbx_Accepted_NewCallPlaced_OriginalEndsTransferred() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        // Asterisk: our call to 'transfer' answers and sends REFER to sip:echo@<pbx>:5060 (Transfer()). FreeSWITCH: it calls
        // us, then uuid_deflect sends REFER to sip:echo@<pbx>:5080. The endpoint accepts (TransferRequested), places the new
        // call through the same trunk, reports its progress by NOTIFY, and ends the original call Transferred.
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        SipTransferRequest? asked = null;
        PbxEndpointNode node = await scenario.StartNodeAsync("transferee", o => o with
        {
            Trunks = [PbxTrunks.IpTrunk(pbx)],
            TransferRequested = (request, _) =>
            {
                asked = request;
                return ValueTask.FromResult(true);
            }
        });

        SipAudioCall original;
        if (pbx.Kind == PbxKind.Asterisk)
        {
            original = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.Extension(pbx, "transfer")));
            Assert.Null(await OutcomeAsync(original, Wait));
        }
        else
        {
            string uuid = Guid.NewGuid().ToString();
            await PbxOriginate.ToExtensionAsync(pbx, node.Uri("hpd"), "echo", cancel.Token, uuid);
            original = await node.NextInboundAsync(Wait);
            Assert.Null(await OutcomeAsync(original, Wait));
            await Task.Delay(500, cancel.Token);
            scenario.Log($"uuid_deflect: {(await PbxControl.EslApiAsync(pbx, $"uuid_deflect {uuid} sip:echo@{PbxUris.Host(pbx.Host)}:{pbx.FreeSwitchSipPort}", cancel.Token)).Trim()}");
        }

        await ClosedAsync(original, TimeSpan.FromSeconds(30));
        Assert.NotNull(asked);
        scenario.Log($"REFER Refer-To {asked!.Target}; original ended {original.End} ({original.Termination?.Cause}, {original.Termination?.EndedBy})");
        Assert.Equal(AudioCallEnd.Transferred, original.End);
        IReadOnlyList<SipTraceEntry> notifies = node.OfCall(original, SipTraceDirection.Sent, t => IsRequest(t, "NOTIFY"));
        scenario.Log($"NOTIFY sipfrags sent: {string.Join(" | ", notifies.Select(n => Body(n.Text).Trim()))}");
        Assert.Contains(notifies, n => Body(n.Text).StartsWith("SIP/2.0 200", StringComparison.Ordinal));

        await UntilAsync(() => node.Calls.Any(c => ReferenceEquals(c.Info.TransferredFrom, original)), Wait, "the call placed for the transfer");
        SipAudioCall transferred = node.Calls.Single(c => ReferenceEquals(c.Info.TransferredFrom, original));
        Assert.Same(original, transferred.Info.TransferredFrom);
        Assert.Null(await OutcomeAsync(transferred, Wait));
        double snr = await node.Audio(transferred).MeasureEchoSnrAsync(cancel.Token);
        scenario.Log($"the new call ({transferred.Info.CalledUri}) echoes at {snr:0.0} dB");
        Assert.True(snr >= 30, $"Echo SNR {snr:0.0} dB is below 30 dB.");
        await transferred.HangUpAsync();
        await ClosedAsync(transferred);
    });

    [PbxFact(PbxKind.Pbx)]
    public Task SrtpRequired_OverTls_Echo() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        Assert.True(PbxSipStack.HasTestCa, "TLS needs the test CA: run Interop/pbx/make-certs.sh and recreate the containers.");
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        var media = PbxEndpointNode.CallOptions(pbx) with { Encryption = SipMediaEncryption.Required };
        // Asterisk picks the TLS endpoint (hpd-tls, SDES required) by the From user, so that trunk presents no number.
        SipTrunk trunk = PbxTrunks.IpTrunk(pbx, "tls", protocol: SipTransportProtocol.Tls, media: media,
            configure: outbound => pbx.Kind == PbxKind.Asterisk ? outbound with { Numbers = [] } : outbound);
        PbxEndpointNode node = await scenario.StartNodeAsync("caller", o => o with { Trunks = [trunk] }, tls: true);
        SipAudioCall call = await node.Endpoint.PlaceCallAsync(new SipDialRequest
        {
            To = PbxTrunks.EchoNumber,
            From = pbx.Kind == PbxKind.Asterisk ? "hpd-tls" : null
        });
        Assert.Null(await OutcomeAsync(call, Wait));
        IReadOnlyList<SipTraceEntry> all = node.Traces;
        Assert.All(all, entry => Assert.Equal(SipTransportProtocol.Tls, entry.Protocol));
        SipTraceEntry offer = node.OfCall(call, SipTraceDirection.Sent, t => IsRequest(t, "INVITE")).First();
        SipTraceEntry answer = node.OfCall(call, SipTraceDirection.Received, t => IsResponse(t, 200, "INVITE")).First();
        Assert.Contains("RTP/SAVP", Body(offer.Text), StringComparison.Ordinal);
        Assert.Contains("RTP/SAVP", Body(answer.Text), StringComparison.Ordinal);
        string? suite = Body(answer.Text).Split("\r\n").FirstOrDefault(line => line.StartsWith("a=crypto:", StringComparison.Ordinal));
        Assert.DoesNotContain(all, entry => entry.Text.Contains("inline:", StringComparison.Ordinal) && !entry.Text.Contains("inline:***", StringComparison.Ordinal));
        double snr = await node.Audio(call).MeasureEchoSnrAsync(cancel.Token);
        scenario.Log($"SIP over TLS, answer {suite}; echo median SNR {snr:0.0} dB");
        Assert.True(snr >= 30, $"Echo SNR {snr:0.0} dB is below 30 dB.");
        await call.HangUpAsync();
        await ClosedAsync(call);
    });

    [PbxFact(PbxKind.Pbx)]
    public Task SrtpBestEffort_FreeSwitch488RetriedWithoutCrypto_AsteriskOptimisticAnswersSrtp() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        // Best effort over UDP (the trunk allows keys over insecure signaling, a private path): RTP/AVP with a=crypto.
        // Stock FreeSWITCH answers 488 and the endpoint retries once without crypto; Asterisk's hpd-srtp-optimistic
        // endpoint answers with crypto.
        using var cancel = new CancellationTokenSource(Timeout);
        PbxEnvironment pbx = scenario.Pbx;
        var media = PbxEndpointNode.CallOptions(pbx) with { Encryption = SipMediaEncryption.BestEffort, AllowKeysOverInsecureSignaling = true };
        SipTrunk trunk = PbxTrunks.IpTrunk(pbx, "best-effort", media: media,
            configure: outbound => pbx.Kind == PbxKind.Asterisk ? outbound with { Numbers = [] } : outbound);
        PbxEndpointNode node = await scenario.StartNodeAsync("caller", o => o with { Trunks = [trunk] });
        SipAudioCall call = await node.Endpoint.PlaceCallAsync(new SipDialRequest
        {
            To = PbxTrunks.EchoNumber,
            From = pbx.Kind == PbxKind.Asterisk ? "hpd-srtp-optimistic" : null
        });
        Assert.Null(await OutcomeAsync(call, Wait));
        IReadOnlyList<SipTraceEntry> invites = node.Find(SipTraceDirection.Sent, t => IsRequest(t, "INVITE") && Body(t).Contains("m=audio", StringComparison.Ordinal));
        IReadOnlyList<SipTraceEntry> rejected = node.Find(SipTraceDirection.Received, t => IsResponse(t, 488, "INVITE"));
        SipTraceEntry answer = node.Find(SipTraceDirection.Received, t => IsResponse(t, 200, "INVITE")).Last();
        scenario.Log($"{invites.Count} offers ({string.Join(", ", invites.Select(i => Body(i.Text).Contains("a=crypto", StringComparison.Ordinal) ? "with crypto" : "without crypto"))}), " +
                     $"{rejected.Count} x 488 ({string.Join("; ", rejected.Select(r => Header(r.Text, "Warning") ?? Header(r.Text, "Reason") ?? StartLine(r.Text)))}); " +
                     $"answer with crypto: {Body(answer.Text).Contains("a=crypto", StringComparison.Ordinal)}");
        Assert.Contains("a=crypto", Body(invites[0].Text), StringComparison.Ordinal);
        if (pbx.Kind == PbxKind.FreeSwitch)
        {
            Assert.Single(rejected);
            Assert.Equal(2, invites.Count);
            Assert.DoesNotContain("a=crypto", Body(invites[1].Text), StringComparison.Ordinal);
            Assert.DoesNotContain("a=crypto", Body(answer.Text), StringComparison.Ordinal);
            Assert.Equal(invites[0].Text.Split("\r\n").First(l => l.StartsWith("Call-ID:", StringComparison.OrdinalIgnoreCase)),
                invites[1].Text.Split("\r\n").First(l => l.StartsWith("Call-ID:", StringComparison.OrdinalIgnoreCase)));
        }
        else
        {
            Assert.Empty(rejected);
            Assert.Single(invites);
            Assert.Contains("a=crypto", Body(answer.Text), StringComparison.Ordinal);
        }

        double snr = await node.Audio(call).MeasureEchoSnrAsync(cancel.Token);
        scenario.Log($"echo median SNR {snr:0.0} dB");
        Assert.True(snr >= 30, $"Echo SNR {snr:0.0} dB is below 30 dB.");
        await call.HangUpAsync();
        await ClosedAsync(call);
    });

    [PbxFact(PbxKind.FreeSwitch)]
    public Task InfoDtmf_FromFreeSwitch_ReadAsSipInfo() => PbxEndpointScenario.RunAsync(output, async scenario =>
    {
        // 'dtmf-info' (dtmf_type=info): answers, then sends 1234# as INFO requests (application/dtmf-relay), then hangs up.
        PbxEnvironment pbx = scenario.Pbx;
        PbxEndpointNode node = await scenario.StartNodeAsync("caller", o => o with { Trunks = [PbxTrunks.IpTrunk(pbx)] });
        SipAudioCall call = await node.Endpoint.PlaceCallAsync(PbxTrunks.Dial(pbx, PbxTrunks.Extension(pbx, "dtmf-info")));
        Assert.Null(await OutcomeAsync(call, Wait));
        List<DtmfEvent> digits = await ReadDigitsAsync(call, 5, TimeSpan.FromSeconds(30));
        IReadOnlyList<SipTraceEntry> infos = node.OfCall(call, SipTraceDirection.Received, t => IsRequest(t, "INFO"));
        scenario.Log($"digits read: {Digits(digits)} ({string.Join(", ", digits.Select(d => d.Source).Distinct())}); {infos.Count} INFO requests, " +
                     $"first: {Header(infos.FirstOrDefault()?.Text ?? string.Empty, "Content-Type")} '{Body(infos.FirstOrDefault()?.Text ?? string.Empty).Trim().Replace("\r\n", "; ", StringComparison.Ordinal)}'");
        Assert.Equal("1234#", Digits(digits));
        Assert.All(digits, digit => Assert.Equal(DtmfSource.SipInfo, digit.Source));
        Assert.True(infos.Count >= 5, $"{infos.Count} INFO requests.");
        Assert.True(node.OfCall(call, SipTraceDirection.Sent, t => IsResponse(t, 200, "INFO")).Count >= infos.Count, "An INFO was not answered 200.");
        await ClosedAsync(call, TimeSpan.FromSeconds(15));
        Assert.Equal(AudioCallEnd.RemoteHungUp, call.End);
    });

    private static string Direction(string sdp) =>
        sdp.Contains("a=sendonly", StringComparison.Ordinal) ? "sendonly" :
        sdp.Contains("a=recvonly", StringComparison.Ordinal) ? "recvonly" :
        sdp.Contains("a=inactive", StringComparison.Ordinal) ? "inactive" : "sendrecv";

    private static string Notifies(PbxEndpointNode node, SipAudioCall call) =>
        string.Join(" | ", node.OfCall(call, SipTraceDirection.Received, t => IsRequest(t, "NOTIFY"))
            .Select(n => (Header(n.Text, "Subscription-State") ?? string.Empty) + " " + Body(n.Text).Trim()));
}
