#nullable enable

using HPD.Media.Tests.Shared.Sip;

namespace HPD.Media.Sip.Tests.Oracle;

/// <summary>
/// The stack as user agent client against the independent scripted peer over real UDP (design section 13.5): every
/// assertion is on the bytes the peer receives. Basic call, early media, forked 2xx, the CANCEL race, digest challenges,
/// and a reliable provisional without RSeq.
/// </summary>
public sealed class OracleUacTests
{
    [Fact]
    public async Task BasicCallInviteAckByeOnTheWire()
    {
        await using OracleRig rig = await OracleRig.StartAsync();
        var descriptions = new OracleDescriptions();
        SipInviteSession session = rig.Call(descriptions);
        var events = new OracleEvents(session);
        Task<SipInviteOutcome> outcome = session.InviteAsync().AsTask();

        SipWireMessage invite = await rig.RequestAsync("INVITE");
        Wire.AssertWellFormedRequest(invite);
        Assert.Equal(rig.PeerTarget().ToString(), invite.RequestUri);
        Assert.Equal("70", invite.Get("Max-Forwards"));
        Assert.Null(invite.ToTag);
        Assert.Equal(OracleDescriptions.StackSdp, invite.Body);
        Assert.Equal("application/sdp", invite.Get("Content-Type"));
        Assert.Contains($"127.0.0.1:{rig.StackEndPoint.Port}", Wire.UriOf(invite.Get("Contact")!), StringComparison.Ordinal);
        string allow = string.Join(",", invite.GetAll("Allow"));
        foreach (string method in new[] { "INVITE", "ACK", "BYE", "CANCEL", "OPTIONS" })
        {
            Assert.Contains(method, allow, StringComparison.Ordinal);
        }

        await rig.SendAsync(rig.Peer.CreateResponse(invite, rig.To, 100, "Trying", null));
        await rig.SendAsync(rig.Peer.CreateResponse(invite, rig.To, 180, "Ringing", "callee"));
        SipWireMessage ok = rig.Peer.CreateResponse(invite, rig.To, 200, "OK", "callee", Wire.PeerSdp);
        await rig.SendAsync(ok);

        // RFC 3261 section 13.2.2.4: the ACK is a new transaction (new branch) with the INVITE's CSeq number, sent to the
        // remote target (the 2xx Contact), in the dialog the 2xx created.
        SipWireMessage ack = await rig.RequestAsync("ACK", invite.CallId);
        Wire.AssertWellFormedRequest(ack);
        Assert.NotEqual(invite.TopVia!.Branch, ack.TopVia!.Branch);
        Assert.Equal(invite.CSeqNumber, ack.CSeqNumber);
        Assert.Equal(Wire.UriOf(rig.Peer.ContactHeader), ack.RequestUri);
        Assert.Equal(invite.FromTag, ack.FromTag);
        Assert.Equal("callee", ack.ToTag);
        Assert.Equal(string.Empty, ack.Body);

        SipInviteOutcome result = await outcome.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SipInviteOutcomeKind.Connected, result.Kind);
        Assert.Contains(descriptions.Applied, a => !a.Context.Provisional && a.Answer.GetText() == Wire.PeerSdp);

        // A retransmitted 2xx gets the same ACK again, byte for byte (section 13.2.2.4; design 7.5).
        await rig.SendAsync(ok);
        ScriptedSipDatagram again = await rig.TakeAsync(m => m.IsRequest("ACK", invite.CallId));
        Assert.Equal(rig.Peer.All(m => m.IsRequest("ACK", invite.CallId))[0].Text, again.Text);

        Task end = session.EndAsync().AsTask();
        SipWireMessage bye = await rig.RequestAsync("BYE", invite.CallId);
        Wire.AssertWellFormedRequest(bye);
        Assert.Equal(invite.FromTag, bye.FromTag);
        Assert.Equal("callee", bye.ToTag);
        Assert.Equal(Wire.UriOf(rig.Peer.ContactHeader), bye.RequestUri);
        Assert.True(bye.CSeqNumber > invite.CSeqNumber, "The BYE's CSeq follows the INVITE's (RFC 3261 section 12.2.1.1).");
        await rig.SendAsync(rig.Peer.CreateResponse(bye, rig.To, 200, "OK", null));
        await end.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SipInviteSessionState.Terminated, session.State);
        await rig.AssertHealthyAsync();
    }
    [Fact]
    public async Task EarlyMediaAnswerIn183IsAppliedAndThe2xxConfirms()
    {
        await using OracleRig rig = await OracleRig.StartAsync();
        var descriptions = new OracleDescriptions();
        SipInviteSession session = rig.Call(descriptions);
        var events = new OracleEvents(session);
        Task<SipInviteOutcome> outcome = session.InviteAsync().AsTask();
        SipWireMessage invite = await rig.RequestAsync("INVITE");

        await rig.SendAsync(rig.Peer.CreateResponse(invite, rig.To, 183, "Session Progress", "callee", Wire.PeerSdp));
        await WaitUntilAsync(() => events.OfType<SipSessionEvent.Provisional>().Any(p => p.Response.StatusCode == 183));
        SipSessionEvent.Provisional progress = events.OfType<SipSessionEvent.Provisional>().Single(p => p.Response.StatusCode == 183);
        Assert.True(progress.HasBody);
        Assert.Equal("callee", progress.RemoteTag);
        Assert.Equal(SipInviteSessionState.Early, session.State);
        Assert.Contains(descriptions.Applied, a => a.Context.Provisional && a.Answer.GetText() == Wire.PeerSdp);

        // An unreliable 183 is never acknowledged: no PRACK (RFC 3262 applies only to reliable provisionals).
        await rig.SendAsync(rig.Peer.CreateResponse(invite, rig.To, 200, "OK", "callee", Wire.PeerSdp));
        SipWireMessage ack = await rig.RequestAsync("ACK", invite.CallId);
        Assert.Equal(invite.CSeqNumber, ack.CSeqNumber);
        Assert.Equal("callee", ack.ToTag);
        Assert.Equal(SipInviteOutcomeKind.Connected, (await outcome.WaitAsync(TimeSpan.FromSeconds(10))).Kind);
        Assert.Empty(rig.Peer.All(m => m.IsRequest("PRACK", invite.CallId)));
        await EndAsync(rig, session, invite.CallId);
    }

    [Fact]
    public async Task ForkedSecond2xxWithAnotherToTagIsAcknowledgedThenEnded()
    {
        await using OracleRig rig = await OracleRig.StartAsync();
        SipInviteSession session = rig.Call(new OracleDescriptions());
        Task<SipInviteOutcome> outcome = session.InviteAsync().AsTask();
        SipWireMessage invite = await rig.RequestAsync("INVITE");

        // Two forks answer the one INVITE (no proxy merges them: a second To tag on the same branch).
        await rig.SendAsync(rig.Peer.CreateResponse(invite, rig.To, 180, "Ringing", "fork-a"));
        await rig.SendAsync(rig.Peer.CreateResponse(invite, rig.To, 200, "OK", "fork-a", Wire.PeerSdp));
        SipWireMessage ackA = (await rig.TakeAsync(m => m.IsRequest("ACK", invite.CallId) && m.ToTag == "fork-a")).Wire;
        SipInviteOutcome result = await outcome.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SipInviteOutcomeKind.Connected, result.Kind);

        await rig.SendAsync(rig.Peer.CreateResponse(invite, rig.To, 200, "OK", "fork-b", Wire.PeerSdp));

        // RFC 3261 section 13.2.2.4 and decision 24: the later 2xx is acknowledged, then its dialog is ended with BYE.
        ScriptedSipDatagram ackB = await rig.TakeAsync(m => m.IsRequest("ACK", invite.CallId) && m.ToTag == "fork-b");
        ScriptedSipDatagram byeB = await rig.TakeAsync(m => m.IsRequest("BYE", invite.CallId) && m.ToTag == "fork-b");
        Assert.True(ackB.Sequence < byeB.Sequence, "The second fork's ACK precedes its BYE.");
        Assert.Equal(invite.CSeqNumber, ackB.Wire.CSeqNumber);
        Assert.NotEqual(ackA.TopVia!.Branch, ackB.Wire.TopVia!.Branch);
        Assert.Equal(invite.FromTag, byeB.Wire.FromTag);
        Assert.True(byeB.Wire.CSeqNumber > invite.CSeqNumber);
        await rig.SendAsync(rig.Peer.CreateResponse(byeB.Wire, rig.To, 200, "OK", null));

        // The first fork's dialog is untouched.
        Assert.Equal(SipInviteSessionState.Confirmed, session.State);
        Assert.Equal("fork-a", session.Dialog!.Id.RemoteTag);
        await Task.Delay(200);
        Assert.Empty(rig.Peer.All(m => m.IsRequest("BYE", invite.CallId) && m.ToTag == "fork-a"));
        await EndAsync(rig, session, invite.CallId);
    }

    [Fact]
    public async Task CancelRacing200IsAcknowledgedThenEndedWithReason487()
    {
        await using OracleRig rig = await OracleRig.StartAsync();
        SipInviteSession session = rig.Call(new OracleDescriptions());
        var events = new OracleEvents(session);
        Task<SipInviteOutcome> outcome = session.InviteAsync().AsTask();
        SipWireMessage invite = await rig.RequestAsync("INVITE");
        await rig.SendAsync(rig.Peer.CreateResponse(invite, rig.To, 180, "Ringing", "callee"));
        await WaitUntilAsync(() => session.State == SipInviteSessionState.Early);

        Task cancelling = session.CancelAsync(new SipReason("SIP", 487, "caller hung up")).AsTask();
        SipWireMessage cancel = await rig.RequestAsync("CANCEL", invite.CallId);

        // RFC 3261 section 9.1: the CANCEL copies the INVITE's Request-URI, Call-ID, From, To (no tag), CSeq number, top Via.
        Assert.Equal(invite.RequestUri, cancel.RequestUri);
        Assert.Equal(invite.TopVia!.Branch, cancel.TopVia!.Branch);
        Assert.Equal(invite.CSeqNumber, cancel.CSeqNumber);
        Assert.Equal(invite.Get("From"), cancel.Get("From"));
        Assert.Null(cancel.ToTag);
        Assert.Null(cancel.Get("Authorization"));

        // The callee answered before it saw the CANCEL: the 200 to the INVITE crosses it; the CANCEL then gets 200 too.
        SipWireMessage ok = rig.Peer.CreateResponse(invite, rig.To, 200, "OK", "callee", Wire.PeerSdp);
        await rig.SendAsync(ok);
        await rig.SendAsync(rig.Peer.CreateResponse(cancel, rig.To, 200, "OK", null));

        // The dialog is confirmed by protocol: ACK it, then BYE with Reason SIP;cause=487 (design 8.3, decision 37).
        ScriptedSipDatagram ack = await rig.TakeAsync(m => m.IsRequest("ACK", invite.CallId));
        ScriptedSipDatagram bye = await rig.TakeAsync(m => m.IsRequest("BYE", invite.CallId));
        Assert.True(ack.Sequence < bye.Sequence, "ACK precedes BYE.");
        Assert.Equal(invite.CSeqNumber, ack.Wire.CSeqNumber);
        Assert.Equal("callee", ack.Wire.ToTag);
        Assert.Equal("callee", bye.Wire.ToTag);
        Wire.AssertReason(bye.Wire, 487);
        await rig.SendAsync(rig.Peer.CreateResponse(bye.Wire, rig.To, 200, "OK", null));

        SipInviteOutcome result = await outcome.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SipInviteOutcomeKind.Cancelled, result.Kind);
        await cancelling.WaitAsync(TimeSpan.FromSeconds(10));
        await events.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SipSessionEndCause.LocalCancel, events.Terminated!.Cause);
        Assert.Single(rig.Peer.All(m => m.IsRequest("BYE", invite.CallId)));
        await rig.AssertHealthyAsync();
    }

    [Fact]
    public async Task CancelIsHeldUntilTheFirstProvisionalAnd487EndsTheCall()
    {
        await using OracleRig rig = await OracleRig.StartAsync();
        SipInviteSession session = rig.Call(new OracleDescriptions());
        Task<SipInviteOutcome> outcome = session.InviteAsync().AsTask();
        SipWireMessage invite = await rig.RequestAsync("INVITE");

        // Design 8.3: before any provisional the CANCEL is held (RFC 3261 section 9.1 forbids sending it earlier).
        await session.CancelAsync();
        Assert.Empty(await rig.Peer.CollectAsync(m => m.IsRequest("CANCEL", invite.CallId), TimeSpan.FromMilliseconds(300)));

        await rig.SendAsync(rig.Peer.CreateResponse(invite, rig.To, 100, "Trying", null));
        SipWireMessage cancel = await rig.RequestAsync("CANCEL", invite.CallId);
        Assert.Equal(invite.TopVia!.Branch, cancel.TopVia!.Branch);
        await rig.SendAsync(rig.Peer.CreateResponse(cancel, rig.To, 200, "OK", null));
        SipWireMessage terminated = rig.Peer.CreateResponse(invite, rig.To, 487, "Request Terminated", "callee");
        await rig.SendAsync(terminated);

        // The 487 is acknowledged by the INVITE transaction: same branch, To from the response (RFC 3261 section 17.1.1.3).
        SipWireMessage ack = await rig.RequestAsync("ACK", invite.CallId);
        Assert.Equal(invite.TopVia.Branch, ack.TopVia!.Branch);
        Assert.Equal("callee", ack.ToTag);
        Assert.Equal(invite.RequestUri, ack.RequestUri);
        Assert.Equal(SipInviteOutcomeKind.Cancelled, (await outcome.WaitAsync(TimeSpan.FromSeconds(10))).Kind);
        Assert.Empty(rig.Peer.All(m => m.IsRequest("BYE", invite.CallId)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DigestChallengeWithAStaticNonceIsAnsweredAndTheAckCarriesTheCredentials(bool proxy)
    {
        // 401 offers qop=auth with MD5; 407 uses the RFC 2069 form (no qop, no algorithm parameter).
        var challenger = proxy
            ? new StaticNonceDigestChallenger("proxy.oracle.test", "c3RhdGljLW5vbmNlLTQwNw", qop: null, algorithm: null, opaque: "0paque")
            : new StaticNonceDigestChallenger("oracle.test", "c3RhdGljLW5vbmNlLTQwMQ", qop: "auth", algorithm: "MD5");
        await using OracleRig rig = await OracleRig.StartAsync();
        SipInviteSession session = rig.Call(new OracleDescriptions(), o => o with
        {
            Credentials = [new SipCredentials { UserName = "alice", Password = "s3cret!" }]
        });
        Task<SipInviteOutcome> outcome = session.InviteAsync().AsTask();
        SipWireMessage first = await rig.RequestAsync("INVITE");
        Assert.Null(first.Get(proxy ? "Proxy-Authorization" : "Authorization"));

        SipWireMessage challenge = challenger.Challenge(first, rig.To, proxy, "challenger");
        await rig.SendAsync(challenge);
        SipWireMessage challengeAck = await rig.RequestAsync("ACK", first.CallId);
        Assert.Equal(first.TopVia!.Branch, challengeAck.TopVia!.Branch);
        Assert.Equal("challenger", challengeAck.ToTag);
        Assert.Null(challengeAck.Get("Authorization"));
        Assert.Null(challengeAck.Get("Proxy-Authorization"));

        // RFC 3261 section 22.2: same Call-ID and From tag, CSeq + 1, a new branch, and the credentials.
        SipWireMessage second = await rig.RequestAsync("INVITE", first.CallId);
        Assert.Equal(first.FromTag, second.FromTag);
        Assert.Equal(first.CSeqNumber + 1, second.CSeqNumber);
        Assert.NotEqual(first.TopVia.Branch, second.TopVia!.Branch);
        Assert.Null(second.ToTag);
        DigestCheck check = challenger.Verify(second, proxy, "alice", "s3cret!");
        Assert.True(check.Valid, check.Failure);
        Assert.Null(second.Get(proxy ? "Authorization" : "Proxy-Authorization"));
        if (!proxy)
        {
            Assert.Equal("00000001", check["nc"]);
            Assert.Equal("MD5", check["algorithm"]);
        }
        else
        {
            Assert.Null(check["algorithm"]);
            Assert.Equal("0paque", check["opaque"]);
        }

        SipWireMessage ok = rig.Peer.CreateResponse(second, rig.To, 200, "OK", "callee", Wire.PeerSdp);
        await rig.SendAsync(ok);

        // Design 7.5: the ACK for the 2xx carries the INVITE's Authorization / Proxy-Authorization.
        SipWireMessage ack = await rig.RequestAsync("ACK", first.CallId);
        Assert.Equal(second.CSeqNumber, ack.CSeqNumber);
        string header = proxy ? "Proxy-Authorization" : "Authorization";
        Assert.Equal(second.Get(header), ack.Get(header));
        Assert.Equal(SipInviteOutcomeKind.Connected, (await outcome.WaitAsync(TimeSpan.FromSeconds(10))).Kind);
        await EndAsync(rig, session, first.CallId);
    }

    [Fact]
    public async Task DigestWithAWrongPasswordIsRetriedOnceThenFails()
    {
        var challenger = new StaticNonceDigestChallenger("oracle.test", "c3RhdGljLW5vbmNl");
        await using OracleRig rig = await OracleRig.StartAsync();
        SipInviteSession session = rig.Call(new OracleDescriptions(), o => o with
        {
            Credentials = [new SipCredentials { UserName = "alice", Password = "wrong" }]
        });
        Task<SipInviteOutcome> outcome = session.InviteAsync().AsTask();
        SipWireMessage first = await rig.RequestAsync("INVITE");
        await rig.SendAsync(challenger.Challenge(first, rig.To, proxy: false, "c1"));
        SipWireMessage second = await rig.RequestAsync("INVITE", first.CallId);
        Assert.False(challenger.Verify(second, false, "alice", "s3cret!").Valid);

        // The same realm challenges again without stale=true: the credentials were rejected (design 9.2), no third INVITE.
        await rig.SendAsync(challenger.Challenge(second, rig.To, proxy: false, "c2"));
        SipInviteOutcome result = await outcome.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.NotEqual(SipInviteOutcomeKind.Connected, result.Kind);
        Assert.Equal(401, result.StatusCode);
        Assert.Empty(await rig.Peer.CollectAsync(m => m.IsRequest && m.Method == "INVITE" && m.CSeqNumber > second.CSeqNumber, TimeSpan.FromMilliseconds(300)));
        Assert.Equal(2, rig.Peer.All(m => m.IsRequest("ACK", first.CallId)).Count);
    }

    [Fact]
    public async Task Reliable183WithoutRSeqIsNotAcknowledgedButStillProcessed()
    {
        await using OracleRig rig = await OracleRig.StartAsync();
        var descriptions = new OracleDescriptions();
        SipInviteSession session = rig.Call(descriptions);
        var events = new OracleEvents(session);
        Task<SipInviteOutcome> outcome = session.InviteAsync().AsTask();
        SipWireMessage invite = await rig.RequestAsync("INVITE");
        Assert.Contains("100rel", string.Join(",", invite.GetAll("Supported")), StringComparison.Ordinal);

        // Require: 100rel without RSeq (design 8.8, pjsip sip_100rel.c:267-280): no PRACK, the response is otherwise a
        // plain provisional (early dialog, early answer).
        await rig.SendAsync(rig.Peer.CreateReliableProvisional(invite, rig.To, 183, "Session Progress", "callee", rseq: null, Wire.PeerSdp));
        await WaitUntilAsync(() => events.OfType<SipSessionEvent.Provisional>().Any(p => p.Response.StatusCode == 183));
        Assert.Empty(await rig.Peer.CollectAsync(m => m.IsRequest("PRACK", invite.CallId), TimeSpan.FromMilliseconds(500)));
        Assert.Equal(SipInviteSessionState.Early, session.State);
        Assert.DoesNotContain(descriptions.Applied, a => a.Context.Reliable);

        // A correct reliable 183 from the same fork afterwards is acknowledged: the session was not left confused.
        await rig.SendAsync(rig.Peer.CreateReliableProvisional(invite, rig.To, 183, "Session Progress", "callee", rseq: 7, Wire.PeerSdp));
        SipWireMessage prack = await rig.RequestAsync("PRACK", invite.CallId);
        Assert.Equal($"7 {invite.CSeqNumber} INVITE", prack.Get("RAck"));
        Assert.Equal("callee", prack.ToTag);
        await rig.SendAsync(rig.Peer.CreateResponse(prack, rig.To, 200, "OK", null));

        await rig.SendAsync(rig.Peer.CreateResponse(invite, rig.To, 200, "OK", "callee", Wire.PeerSdp));
        await rig.RequestAsync("ACK", invite.CallId);
        Assert.Equal(SipInviteOutcomeKind.Connected, (await outcome.WaitAsync(TimeSpan.FromSeconds(10))).Kind);
        await EndAsync(rig, session, invite.CallId);
    }

    private static async Task EndAsync(OracleRig rig, SipInviteSession session, string callId)
    {
        Task end = session.EndAsync().AsTask();
        SipWireMessage bye = await rig.RequestAsync("BYE", callId);
        await rig.SendAsync(rig.Peer.CreateResponse(bye, rig.To, 200, "OK", null));
        await end.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SipInviteSessionState.Terminated, session.State);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(condition))] string? what = null)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("Timed out waiting for " + what);
            }

            await Task.Delay(5);
        }
    }
}
