#nullable enable

using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using HPD.Audio.Calls;
using HPD.Audio.Sip.Tests.Calls;
using HPD.Media.Sip;
using static HPD.Audio.Sip.Tests.Endpoint.EndpointKit;
using SipNameAddress = HPD.Media.Sip.SipNameAddress;

namespace HPD.Audio.Sip.Tests.Endpoint;

/// <summary>
/// Design 12.2, the endpoint's lifecycle and shared machinery: registration trunks (one endpoint acting as a digest registrar),
/// disposal with calls in every state, the 32 s rejection cache, and one handler serving both directions on a shared host.
/// </summary>
public sealed class SipEndpointLifecycleTests
{
    [Fact]
    public async Task RegistrationTrunk_RegistersWithDigest_TakesCallsToItsContact_PlacesCallsThroughTheRegistrar_UnregistersOnDispose()
    {
        SipCredentials extension = Credentials("1001", "ext-secret");
        var digest = new SipDigestServer(new SipDigestServerOptions { Realm = "pbx.test", Key = RandomNumberGenerator.GetBytes(32) });
        var registers = new ConcurrentQueue<(SipUri Contact, uint Expires)>();
        int challenges = 0;
        await using EndpointNode pbx = await EndpointNode.StartAsync("pbx", configure: o => o with
        {
            Trunks = [LoopbackInbound("extension", inbound => inbound with { Authentication = extension })]
        });
        pbx.Endpoint.Stack.MapRequest(SipMethod.Register, async (request, token) =>
        {
            SipDigestVerification verification = await digest.VerifyAsync(
                request.Request,
                (user, _, _) => ValueTask.FromResult(user == "1001" ? new SipDigestSecret { Password = "ext-secret" } : null),
                cancellationToken: token);
            if (!verification.IsValid)
            {
                Interlocked.Increment(ref challenges);
                SipResponse challenge = digest.CreateChallenge(request.Request, stale: verification.ChallengeStale);
                SipResponse unauthorized = request.CreateResponse(401);
                foreach (string authenticate in challenge.Headers.GetAll(SipHeaderNames.WwwAuthenticate))
                {
                    unauthorized.Headers.Add(SipHeaderNames.WwwAuthenticate, authenticate);
                }

                await request.SendResponseAsync(unauthorized, token);
                return;
            }

            uint headerExpires = request.Request.Headers.GetAll("Expires") is [var value] ? uint.Parse(value, System.Globalization.CultureInfo.InvariantCulture) : 3600;
            SipResponse ok = request.CreateResponse(200);
            foreach (SipContact contact in request.Request.Contact)
            {
                uint expires = contact.Expires ?? headerExpires;
                registers.Enqueue((contact.Address!.Uri, expires));
                if (expires > 0)
                {
                    ok.Headers.Add(SipHeaderNames.Contact, contact.Address + ";expires=" + expires.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }
            }

            await request.SendResponseAsync(ok, token);
        });

        var trunk = new SipTrunk
        {
            Name = "pbx",
            Registration = new SipTrunkRegistration
            {
                Registrar = SipUri.Parse($"sip:127.0.0.1:{pbx.Port}"),
                AddressOfRecord = SipNameAddress.Parse("<sip:1001@pbx.test>"),
                Credentials = extension,
                Expires = TimeSpan.FromSeconds(300)
            }
        };
        EndpointNode phone = await EndpointNode.StartAsync("phone", configure: o => o with { Trunks = [trunk] });
        try
        {
            await CallKit.EventuallyAsync(() => phone.Endpoint.Trunks[0].RegistrationState == SipRegistrationState.Registered, "the trunk registers");
            Assert.True(challenges >= 1, "the registrar challenged the REGISTER");
            SipUri contact = registers.Last(entry => entry.Expires > 0).Contact;

            // Inbound: the registrar delivers a call to the registered contact; it matches the registration trunk.
            SipAudioCall fromPbx = await pbx.Endpoint.PlaceCallAsync(new SipDialRequest { To = contact.ToString(), From = "2000" });
            Assert.Same(fromPbx, await pbx.NextCallAsync());
            SipAudioCall atPhone = await phone.NextSipCallAsync();
            await fromPbx.WaitForConnectedAsync().WithTimeout();
            Assert.Equal("pbx", atPhone.Info.Trunk?.Name);
            await fromPbx.HangUpAsync();
            await ClosedAsync(atPhone);

            // Outbound: through the registrar's host, as the address of record, answering the registrar's digest challenge.
            SipAudioCall toPbx = await phone.Endpoint.PlaceCallAsync(Dial("1002", "pbx"));
            Assert.Same(toPbx, await phone.NextCallAsync());
            SipAudioCall atPbx = await pbx.NextSipCallAsync();
            await toPbx.WaitForConnectedAsync().WithTimeout();
            Assert.Equal("extension", atPbx.Info.Trunk?.Name);
            Assert.Equal("1002", atPbx.Info.CalledUri.User);
            Assert.Equal("1001", atPbx.Info.CallerUri.User);
            Assert.Equal("pbx.test", atPbx.Info.CallerUri.Host);
            Assert.NotEmpty(pbx.Sent(text => CallKit.IsResponse(text, 401, "INVITE")));
            await toPbx.HangUpAsync();
            await ClosedAsync(atPbx);
        }
        finally
        {
            await phone.DisposeAsync();
        }

        Assert.Contains(registers, entry => entry.Expires == 0);
        Assert.Equal(SipRegistrationState.Unregistered, phone.Endpoint.Trunks[0].RegistrationState);
    }

    [Fact]
    public async Task RegistrationFailure_IsReportedInTrunks_NotThrown()
    {
        await using EndpointNode registrar = await EndpointNode.StartAsync("registrar", configure: o => o with { Trunks = [LoopbackInbound()] });
        registrar.Endpoint.Stack.MapRequest(SipMethod.Register, (request, token) => request.RespondAsync(403, cancellationToken: token));
        var trunk = new SipTrunk
        {
            Name = "pbx",
            Registration = new SipTrunkRegistration
            {
                Registrar = SipUri.Parse($"sip:127.0.0.1:{registrar.Port}"),
                AddressOfRecord = SipNameAddress.Parse("<sip:1001@pbx.test>"),
                Credentials = Credentials("1001", "x")
            }
        };

        await using EndpointNode phone = await EndpointNode.StartAsync("phone", configure: o => o with { Trunks = [trunk] });
        await CallKit.EventuallyAsync(() => phone.Endpoint.Trunks[0].RegistrationState == SipRegistrationState.Failed, "the registration fails");
        Assert.Equal(403, phone.Endpoint.Trunks[0].RegistrationFailureStatus);
    }

    [Fact]
    public async Task Dispose_EndsCallsInEveryStateHostStopped_AndLeavesOtherEndpointsCalls()
    {
        // The endpoint under test shares its host with a bystander endpoint whose call must survive.
        var handled = new ConcurrentBag<AudioCall>();
        await using var host = new AudioCallHost(async (call, token) =>
        {
            handled.Add(call);
            await Task.Delay(Timeout.Infinite, token);
        }, new AudioCallHostOptions { HandlerStart = AudioCallHandlerStart.Admitted });
        await using EndpointNode far = await EndpointNode.StartAsync("far", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            IncomingCall = (incoming, _) => ValueTask.FromResult(incoming.CalledNumber!.ToString().EndsWith('9') ? SipCallDecision.Ring : SipCallDecision.Answer)
        }, handlerStart: AudioCallHandlerStart.Admitted);
        var hookEntered = new TaskCompletionSource();
        EndpointNode subject = await EndpointNode.StartAsync("subject", host: host, configure: o => o with
        {
            Trunks = [LoopbackInbound("in"), far.TrunkTo("out")],
            IncomingCall = async (incoming, token) =>
            {
                string called = incoming.CalledNumber!.ToString();
                if (called.EndsWith('8'))
                {
                    hookEntered.TrySetResult();
                    await Task.Delay(Timeout.Infinite, token);
                }

                return called.EndsWith('9') ? SipCallDecision.Ring : SipCallDecision.Answer;
            }
        });
        await using EndpointNode bystander = await EndpointNode.StartAsync("bystander", host: host, configure: o => o with { Trunks = [LoopbackInbound()] });
        SipTrunk toSubject = new() { Name = "subject", Outbound = new SipOutboundTrunk { Address = subject.Address, Numbers = ["+15551110000"] } };
        SipTrunk toBystander = new() { Name = "bystander", Outbound = new SipOutboundTrunk { Address = bystander.Address, Numbers = ["+15551110000"] } };
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [toSubject, toBystander] });

        // Incoming connected, incoming ringing, incoming still being decided.
        SipAudioCall inConnected = await caller.Endpoint.PlaceCallAsync(Dial("+15552220001", "subject"));
        await inConnected.WaitForConnectedAsync().WithTimeout();
        SipAudioCall inRinging = await caller.Endpoint.PlaceCallAsync(Dial("+15552220009", "subject"));
        await CallKit.EventuallyAsync(() => inRinging.Progress == SipCallProgress.Ringing, "the incoming call rings");
        SipAudioCall inDeciding = await caller.Endpoint.PlaceCallAsync(Dial("+15552220008", "subject"));
        await hookEntered.Task.WithTimeout();

        // Outbound connected and outbound ringing.
        SipAudioCall outConnected = await subject.Endpoint.PlaceCallAsync(Dial("+15553330001", "out"));
        await outConnected.WaitForConnectedAsync().WithTimeout();
        SipAudioCall outRinging = await subject.Endpoint.PlaceCallAsync(Dial("+15553330009", "out"));
        await CallKit.EventuallyAsync(() => outRinging.Progress == SipCallProgress.Ringing, "the outbound call rings");

        // A call of another endpoint on the same host.
        SipAudioCall other = await caller.Endpoint.PlaceCallAsync(Dial("+15554440000", "bystander"));
        await other.WaitForConnectedAsync().WithTimeout();
        SipAudioCall farConnected = await far.NextSipCallAsync();
        SipAudioCall farRinging = await far.NextSipCallAsync();
        await CallKit.EventuallyAsync(() => subject.Endpoint.ActiveCallCount == 4, "the subject holds four calls");
        SipAudioCall[] own = handled.OfType<SipAudioCall>().Where(call => call.Info.Trunk?.Name is "in" or "out").ToArray();
        Assert.Equal(4, own.Length);

        await subject.DisposeAsync();

        Assert.All(own, call => Assert.Equal(AudioCallEnd.HostStopped, call.End));
        Assert.All(own, call => Assert.Equal(AudioCallState.Closed, call.State));
        Assert.Equal(0, subject.Endpoint.ActiveCallCount);

        // The peers saw BYE with Q.850 cause 16, 503 for the unanswered incoming calls, and CANCEL for the ringing outbound call.
        await ClosedAsync(inConnected);
        Assert.Equal(AudioCallEnd.RemoteHungUp, inConnected.End);
        Assert.Contains("cause=16", inConnected.Termination?.Reason?.ToString(), StringComparison.Ordinal);
        Assert.Equal(AudioCallFailure.Unreachable, await OutcomeAsync(inRinging));
        Assert.Equal(503, inRinging.Termination?.StatusCode);
        Assert.Equal(AudioCallFailure.Unreachable, await OutcomeAsync(inDeciding));
        Assert.Equal(503, inDeciding.Termination?.StatusCode);
        await ClosedAsync(farConnected);
        Assert.Equal(AudioCallEnd.RemoteHungUp, farConnected.End);
        Assert.Contains("cause=16", farConnected.Termination?.Reason?.ToString(), StringComparison.Ordinal);
        await ClosedAsync(farRinging);
        Assert.Equal(SipSessionEndCause.RemoteCancel, farRinging.Termination?.Cause);

        // The bystander's call on the same host goes on.
        Assert.Equal(AudioCallState.Connected, other.State);
        Assert.Equal(1, bystander.Endpoint.ActiveCallCount);
        await CallKit.EventuallyAsync(() => host.ActiveCalls == 1, "only the bystander's call is left on the host");
        await other.HangUpAsync();
        await DrainedAsync(bystander);

        // Disposed: no more calls, and disposing again is harmless.
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await subject.Endpoint.PlaceCallAsync(Dial("+15553330001", "out")));
        await subject.Endpoint.DisposeAsync();
    }

    [Fact]
    public async Task RejectionCache_ReplaysTheFinalResponseToARetryOfTheSameInvite()
    {
        int decisions = 0;
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            IncomingCall = (incoming, _) =>
            {
                Interlocked.Increment(ref decisions);
                return ValueTask.FromResult(incoming.CalledNumber!.ToString().EndsWith('1') ? SipCallDecision.Reject(486) : SipCallDecision.Ring);
            }
        }, handlerStart: AudioCallHandlerStart.Admitted);
        callee.OnCall = async (call, token) =>
        {
            await ((SipAudioCall)call).RejectAsync(480, cancellationToken: token);
            await Task.Delay(Timeout.Infinite, token);
        };
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { BindAddress = IPAddress.Loopback, Manual = true });
        var target = new IPEndPoint(IPAddress.Loopback, callee.Port);

        // A decision's rejection.
        string uri = $"sip:+15552220001@127.0.0.1:{callee.Port}";
        SipWireMessage first = peer.CreateInvite(uri, sdp: null);
        Assert.Equal(486, await SendAsync(first));
        Assert.Equal(486, await SendAsync(Retry(first)));
        Assert.Equal(1, decisions);

        // Another From tag is another INVITE: decided again.
        SipWireMessage other = peer.CreateInvite(uri, sdp: null, callId: first.CallId);
        Assert.Equal(486, await SendAsync(other));
        Assert.Equal(2, decisions);

        // A ringing call the handler refused is replayed too.
        SipWireMessage rung = peer.CreateInvite($"sip:+15552220002@127.0.0.1:{callee.Port}", sdp: null);
        Assert.Equal(480, await SendAsync(rung));
        await DrainedAsync(callee);
        Assert.Equal(480, await SendAsync(Retry(rung)));
        Assert.Equal(3, decisions);
        await callee.NextCallAsync();
        Assert.False(await callee.AnyCallAsync(TimeSpan.FromMilliseconds(100)), "the replayed retry was never admitted");
        Assert.Equal(3, callee.Endpoint.CachedRejectionCount);

        async Task<int> SendAsync(SipWireMessage invite)
        {
            string branch = invite.TopVia!.Branch!;
            await peer.SendRawAsync(invite.ToBytes(), target);
            ScriptedSipDatagram response = await peer.TakeAsync(message => !message.IsRequest && message.StatusCode >= 300 && message.TopVia?.Branch == branch);
            await peer.SendRawAsync(peer.CreateAck(invite, response.Wire).ToBytes(), target);
            return response.Wire.StatusCode;
        }

        static SipWireMessage Retry(SipWireMessage invite)
        {
            Assert.True(SipWireMessage.TryParse(invite.ToString(), out SipWireMessage? copy, out _));
            // A provider's retry is a new transaction: a new branch and the next CSeq (the same CSeq on a new branch while the
            // first transaction lives is a merged request, which the stack answers 482 itself, RFC 3261 section 8.2.2.2).
            string branch = invite.TopVia!.Branch!;
            return copy!
                .Set("Via", invite.Get("Via")!.Replace(branch, SipWireMessage.NewBranch(), StringComparison.Ordinal))
                .Set("CSeq", (invite.CSeqNumber + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " INVITE");
        }
    }

    [Fact]
    public async Task OneHandler_ServesIncomingAndOutboundCallsOfTwoEndpointsOnOneHost()
    {
        var directions = new ConcurrentQueue<(string Id, AudioCallDirection Direction, string? Trunk)>();
        await using var host = new AudioCallHost(async (call, token) =>
        {
            var sip = (SipAudioCall)call;
            directions.Enqueue((call.Id, call.Direction, sip.Info.Trunk?.Name));

            // The same code for both kinds of call: wait for the connection, play a tone, then wait for the end.
            await call.WaitForConnectedAsync(token);
            _ = CallKit.SendToneAsync(call, call.Direction == AudioCallDirection.Inbound ? 700 : 500, TimeSpan.FromSeconds(10), token);
            await Task.Delay(Timeout.Infinite, token);
        });
        await using EndpointNode west = await EndpointNode.StartAsync("west", host: host, configure: o => o with { Trunks = [LoopbackInbound("from-east")] });
        await using EndpointNode east = await EndpointNode.StartAsync("east", host: host, configure: o => o with
        {
            Trunks = [LoopbackInbound("from-west") with { Outbound = new SipOutboundTrunk { Address = west.Address, Numbers = ["+15551110000"] } }]
        });

        SipAudioCall outgoing = await east.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        await outgoing.WaitForConnectedAsync().WithTimeout();
        await CallKit.EventuallyAsync(() => directions.Count == 2, "the handler runs both calls");
        Assert.Contains(directions, entry => entry.Id == outgoing.Id && entry.Direction == AudioCallDirection.Outbound && entry.Trunk == "from-west");
        Assert.Contains(directions, entry => entry.Direction == AudioCallDirection.Inbound && entry.Trunk == "from-east");
        Assert.Equal(2, host.ActiveCalls);

        // Each side hears the tone the handler played on the other.
        await using (AudioTap atEast = AudioTap.Of(outgoing))
        {
            Assert.True(await atEast.WaitForToneAsync(700, TimeSpan.FromSeconds(5)), "the outbound side did not hear the inbound side's tone");
        }

        await outgoing.HangUpAsync();
        await CallKit.EventuallyAsync(() => host.ActiveCalls == 0, "both calls leave the host");
        await DrainedAsync(east);
        await DrainedAsync(west);
    }
}
