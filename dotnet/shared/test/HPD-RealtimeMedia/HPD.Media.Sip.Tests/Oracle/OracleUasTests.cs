#nullable enable

using HPD.Media.Sip.Tests.Transport;
using HPD.Media.Tests.Shared.Sip;

namespace HPD.Media.Sip.Tests.Oracle;

/// <summary>
/// The stack as user agent server against the independent scripted peer over real UDP (design section 13.5): basic call,
/// early media, the peer's CANCEL at chosen moments, the ACK timeout, and misbehaving ACKs (new branch, wrong CSeq,
/// missing). Timer behavior runs on a manual clock so retransmission instants are exact.
/// </summary>
public sealed class OracleUasTests
{
    private static readonly TimeSpan T1 = TimeSpan.FromMilliseconds(500);

    /// <summary>RFC 3261 Timer G / 2xx retransmission instants with the default T1 = 0.5 s and T2 = 4 s, up to 64·T1.</summary>
    private static readonly double[] RetransmitSeconds = [0.5, 1.5, 3.5, 7.5, 11.5, 15.5, 19.5, 23.5, 27.5, 31.5];

    [Fact]
    public async Task BasicCallTryingRingingOkAckBye()
    {
        await using OracleRig rig = await OracleRig.StartAsync();
        SipWireMessage invite = rig.Peer.CreateInvite(rig.StackUri(), Wire.PeerSdp);
        await rig.SendAsync(invite);

        // 100 Trying at once (decision 19), with the top Via stamped for RFC 3581 symmetric response routing.
        SipWireMessage trying = await rig.ResponseAsync(100, "INVITE", invite.CallId);
        Assert.Null(trying.ToTag);
        Assert.Equal(invite.TopVia!.Branch, trying.TopVia!.Branch);
        Assert.Equal(rig.Peer.LocalEndPoint.Port, trying.TopVia.Rport);
        Assert.Equal("127.0.0.1", trying.TopVia.Received);

        SipIncomingInvite incoming = await rig.NextInviteAsync();
        var descriptions = new OracleDescriptions();
        SipInviteSession session = incoming.Accept(descriptions);
        var events = new OracleEvents(session);
        await session.SendProvisionalAsync(180);
        SipWireMessage ringing = await rig.ResponseAsync(180, "INVITE", invite.CallId);
        string? tag = ringing.ToTag;
        Assert.False(string.IsNullOrEmpty(tag));
        Assert.NotNull(ringing.Get("Contact"));
        Assert.Equal(string.Empty, ringing.Body);   // a 180 carries no SDP unless asked (design 8.4)

        Task accept = session.AcceptAsync().AsTask();
        SipWireMessage ok = await rig.ResponseAsync(200, "INVITE", invite.CallId);
        Assert.Equal(tag, ok.ToTag);
        Assert.Equal(OracleDescriptions.StackSdp, ok.Body);
        Assert.Contains($"127.0.0.1:{rig.StackEndPoint.Port}", Wire.UriOf(ok.Get("Contact")!), StringComparison.Ordinal);
        Assert.Contains("INVITE", string.Join(",", ok.GetAll("Allow")), StringComparison.Ordinal);
        Assert.Equal(invite.TopVia.Branch, ok.TopVia!.Branch);
        Assert.Single(descriptions.Answered);

        await rig.SendAsync(rig.Peer.CreateAck(invite, ok));
        await accept.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SipInviteSessionState.Confirmed, session.State);

        ScriptedDialog dialog = ScriptedDialog.FromUac(invite, ok);
        SipWireMessage bye = rig.Peer.CreateInDialogRequest(dialog, "BYE");
        await rig.SendAsync(bye);
        SipWireMessage byeOk = await rig.ResponseAsync(200, "BYE", invite.CallId);
        Assert.Equal(bye.TopVia!.Branch, byeOk.TopVia!.Branch);
        await events.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SipSessionEndCause.RemoteBye, events.Terminated!.Cause);
        await rig.AssertHealthyAsync();
    }

    [Fact]
    public async Task EarlyMediaPreviewAnswerIsRepeatedByteForByteInThe2xx()
    {
        await using OracleRig rig = await OracleRig.StartAsync();
        SipWireMessage invite = rig.Peer.CreateInvite(rig.StackUri(), Wire.PeerSdp);
        await rig.SendAsync(invite);
        SipIncomingInvite incoming = await rig.NextInviteAsync();
        var descriptions = new OracleDescriptions();
        SipInviteSession session = incoming.Accept(descriptions);

        await session.SendProvisionalAsync(183, includeBody: true);
        ScriptedSipDatagram progress = await rig.TakeAsync(m => m.IsResponse(183, "INVITE", invite.CallId));
        Assert.True(progress.Wire.HasSdp);
        Assert.Null(progress.Wire.Get("Require"));   // unreliable: the peer did not ask for 100rel

        Task accept = session.AcceptAsync().AsTask();
        ScriptedSipDatagram ok = await rig.TakeAsync(m => m.IsResponse(200, "INVITE", invite.CallId));
        Assert.Equal(progress.Wire.Body, ok.Wire.Body);   // RFC 6337 section 3.1: the 2xx repeats the preview answer exactly
        Assert.Equal(progress.Wire.ToTag, ok.Wire.ToTag);
        Assert.Single(descriptions.Answered);              // answered once, the cached answer reused

        await rig.SendAsync(rig.Peer.CreateAck(invite, ok.Wire));
        await accept.WaitAsync(TimeSpan.FromSeconds(10));
        Task end = session.EndAsync().AsTask();
        SipWireMessage bye = await rig.RequestAsync("BYE", invite.CallId);
        await rig.SendAsync(rig.Peer.CreateResponse(bye, rig.To, 200, "OK", null));
        await end.WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task PeerCancelWhileRingingGets200Then487AndTheAckStopsRetransmission()
    {
        await using OracleRig rig = await OracleRig.StartAsync(o => o with { Timers = OracleRig.FastTimers });
        SipWireMessage invite = rig.Peer.CreateInvite(rig.StackUri(), Wire.PeerSdp);
        await rig.SendAsync(invite);
        SipIncomingInvite incoming = await rig.NextInviteAsync();
        SipInviteSession session = incoming.Accept(new OracleDescriptions());
        var events = new OracleEvents(session);
        await session.SendProvisionalAsync(180);
        SipWireMessage ringing = await rig.ResponseAsync(180, "INVITE", invite.CallId);

        SipWireMessage cancel = ScriptedSipPeer.CreateCancel(invite);
        await rig.SendAsync(cancel);

        // RFC 3261 section 9.2: 200 to the CANCEL (its own transaction, same branch), then 487 to the INVITE in the dialog.
        SipWireMessage cancelOk = await rig.ResponseAsync(200, "CANCEL", invite.CallId);
        Assert.Equal(invite.TopVia!.Branch, cancelOk.TopVia!.Branch);
        Assert.Equal(invite.CSeqNumber, cancelOk.CSeqNumber);
        SipWireMessage terminated = await rig.ResponseAsync(487, "INVITE", invite.CallId);
        Assert.Equal(ringing.ToTag, terminated.ToTag);
        Assert.Equal(invite.CSeqNumber, terminated.CSeqNumber);

        await rig.SendAsync(rig.Peer.CreateAck(invite, terminated));
        await events.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SipSessionEndCause.RemoteCancel, events.Terminated!.Cause);

        // Timer G (T1 = 50 ms) would retransmit the 487 within the window; the ACK matched the transaction and stopped it.
        await Task.Delay(150);
        IReadOnlyList<ScriptedSipDatagram> late = await rig.Peer.CollectAsync(m => m.IsResponse(487, "INVITE", invite.CallId), TimeSpan.FromMilliseconds(800));
        Assert.Empty(late);
        Assert.Empty(rig.Peer.All(m => m.IsResponse(200, "INVITE", invite.CallId)));
        await rig.AssertHealthyAsync();
    }

    [Fact]
    public async Task PeerCancelCrossingThe2xxGets200AndChangesNothing()
    {
        await using OracleRig rig = await OracleRig.StartAsync();
        SipWireMessage invite = rig.Peer.CreateInvite(rig.StackUri(), Wire.PeerSdp);
        await rig.SendAsync(invite);
        SipIncomingInvite incoming = await rig.NextInviteAsync();
        SipInviteSession session = incoming.Accept(new OracleDescriptions());
        Task accept = session.AcceptAsync().AsTask();
        SipWireMessage ok = await rig.ResponseAsync(200, "INVITE", invite.CallId);

        // The peer's CANCEL crossed our 2xx: the INVITE has its final response, so the CANCEL gets 200 and nothing else
        // (RFC 3261 section 9.2: no effect on a transaction that already sent a final response).
        await rig.SendAsync(ScriptedSipPeer.CreateCancel(invite));
        await rig.ResponseAsync(200, "CANCEL", invite.CallId);
        await rig.SendAsync(rig.Peer.CreateAck(invite, ok));
        await accept.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SipInviteSessionState.Confirmed, session.State);
        Assert.Empty(rig.Peer.All(m => m.IsResponse(487, "INVITE", invite.CallId)));

        SipWireMessage bye = rig.Peer.CreateInDialogRequest(ScriptedDialog.FromUac(invite, ok), "BYE");
        await rig.SendAsync(bye);
        await rig.ResponseAsync(200, "BYE", invite.CallId);
    }

    [Fact]
    public async Task CancelWithoutAMatchingInviteGets481()
    {
        await using OracleRig rig = await OracleRig.StartAsync();
        SipWireMessage invite = rig.Peer.CreateInvite(rig.StackUri(), Wire.PeerSdp);
        SipWireMessage cancel = ScriptedSipPeer.CreateCancel(invite);   // the INVITE is never sent
        await rig.SendAsync(cancel);
        SipWireMessage response = await rig.ResponseAsync(481, "CANCEL", invite.CallId);
        Assert.Equal(cancel.TopVia!.Branch, response.TopVia!.Branch);
        await rig.AssertHealthyAsync();
    }

    [Fact]
    public async Task WithheldAckEndsTheCallWithByeAt64T1AndReason408()
    {
        await using OracleRig rig = await OracleRig.StartAsync(clock: new ConcurrentManualTime());
        SipWireMessage invite = rig.Peer.CreateInvite(rig.StackUri(), Wire.PeerSdp);
        await rig.SendAsync(invite);
        await rig.ResponseAsync(100, "INVITE", invite.CallId);
        SipIncomingInvite incoming = await rig.NextInviteAsync();
        SipInviteSession session = incoming.Accept(new OracleDescriptions());
        Task accept = session.AcceptAsync().AsTask();
        SipWireMessage first = await rig.ResponseAsync(200, "INVITE", invite.CallId);
        TimeSpan origin = rig.Clock!.Elapsed;

        // RFC 3261 section 13.3.1.4: the 2xx is retransmitted at T1 doubling to T2 while the ACK is withheld.
        foreach (double seconds in RetransmitSeconds)
        {
            ScriptedSipDatagram again = await rig.ExpectAtAsync(origin, TimeSpan.FromSeconds(seconds), m => m.IsResponse(200, "INVITE", invite.CallId));
            Assert.Equal(first.ToString(), again.Wire.ToString());
        }

        // No ACK within 64·T1: confirmed by protocol and ended with BYE, Reason SIP;cause=408 (design 8.6).
        ScriptedSipDatagram bye = await rig.ExpectAtAsync(origin, 64 * T1, m => m.IsRequest("BYE", invite.CallId));
        Wire.AssertReason(bye.Wire, 408);
        Assert.Equal(first.ToTag, bye.Wire.FromTag);
        Assert.Equal(invite.FromTag, bye.Wire.ToTag);
        Assert.Equal(Wire.UriOf(invite.Get("Contact")!), bye.Wire.RequestUri);
        await rig.SendAsync(rig.Peer.CreateResponse(bye.Wire, rig.To, 200, "OK", null));

        SipSessionException failure = await Assert.ThrowsAsync<SipSessionException>(() => accept.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(SipSessionEndCause.AckTimeout, failure.Cause);
        Assert.Equal(RetransmitSeconds.Length + 1, rig.Peer.All(m => m.IsResponse(200, "INVITE", invite.CallId)).Count);
    }

    [Fact]
    public async Task NonSuccessAckWithANewBranchIsAbsorbed()
    {
        await using OracleRig rig = await OracleRig.StartAsync(clock: new ConcurrentManualTime());
        (SipWireMessage invite, SipWireMessage busy) = await RejectWithBusyAsync(rig);
        TimeSpan origin = rig.Clock!.Elapsed;
        await rig.ExpectAtAsync(origin, TimeSpan.FromSeconds(0.5), m => m.IsResponse(486, "INVITE", invite.CallId));

        // Decision 18: some phones ACK a non-2xx final with a new branch; the (Call-ID, From tag, To tag, CSeq) index absorbs it.
        SipWireMessage ack = rig.Peer.CreateAck(invite, busy, newBranch: true);
        Assert.NotEqual(invite.TopVia!.Branch, ack.TopVia!.Branch);
        await rig.SendAsync(ack);
        await Task.Delay(200);
        long mark = rig.Peer.Mark();
        await rig.AdvanceToAsync(origin + TimeSpan.FromSeconds(40));
        await Task.Delay(50);
        Assert.Empty(rig.Peer.Since(mark, m => m.IsResponse(486, "INVITE", invite.CallId)));
        Assert.Empty(rig.Peer.All(m => !m.IsRequest && m.CSeqMethod == "ACK"));   // never a response to an ACK
        await rig.AssertHealthyAsync();
    }

    [Fact]
    public async Task NonSuccessAckWithANewBranchAndAForeignToTagIsNotAbsorbed()
    {
        await using OracleRig rig = await OracleRig.StartAsync(clock: new ConcurrentManualTime());
        (SipWireMessage invite, SipWireMessage busy) = await RejectWithBusyAsync(rig);
        TimeSpan origin = rig.Clock!.Elapsed;
        await rig.SendAsync(rig.Peer.CreateAck(invite, busy, newBranch: true, toTag: "someone-else"));
        await Task.Delay(200);

        foreach (double seconds in RetransmitSeconds)
        {
            await rig.ExpectAtAsync(origin, TimeSpan.FromSeconds(seconds), m => m.IsResponse(486, "INVITE", invite.CallId));
        }
    }

    [Fact]
    public async Task MissingNonSuccessAckRetransmitsOnTimerGUntilTimerH()
    {
        await using OracleRig rig = await OracleRig.StartAsync(clock: new ConcurrentManualTime());
        (SipWireMessage invite, _) = await RejectWithBusyAsync(rig);
        TimeSpan origin = rig.Clock!.Elapsed;

        // RFC 3261 section 17.2.1: Timer G (T1 doubling to T2) until Timer H (64·T1) gives up.
        foreach (double seconds in RetransmitSeconds)
        {
            await rig.ExpectAtAsync(origin, TimeSpan.FromSeconds(seconds), m => m.IsResponse(486, "INVITE", invite.CallId));
        }

        long mark = rig.Peer.Mark();
        await rig.AdvanceToAsync(origin + TimeSpan.FromSeconds(60));
        await Task.Delay(50);
        Assert.Empty(rig.Peer.Since(mark, m => m.IsResponse(486, "INVITE", invite.CallId)));
        await rig.AssertHealthyAsync();
    }

    [Fact]
    public async Task SuccessAckWithAnOlderCSeqIsIgnoredAndTheRightOneConfirms()
    {
        await using OracleRig rig = await OracleRig.StartAsync(clock: new ConcurrentManualTime());
        SipWireMessage invite = rig.Peer.CreateInvite(rig.StackUri(), Wire.PeerSdp, cseq: 10);
        await rig.SendAsync(invite);
        SipIncomingInvite incoming = await rig.NextInviteAsync();
        SipInviteSession session = incoming.Accept(new OracleDescriptions());
        Task accept = session.AcceptAsync().AsTask();
        SipWireMessage ok = await rig.ResponseAsync(200, "INVITE", invite.CallId);
        TimeSpan origin = rig.Clock!.Elapsed;

        // Design 8.6: the ACK is matched by dialog and CSeq number; one for an older CSeq is ignored.
        await rig.SendAsync(rig.Peer.CreateAck(invite, ok, cseq: 9));
        await Task.Delay(200);
        await rig.ExpectAtAsync(origin, TimeSpan.FromSeconds(0.5), m => m.IsResponse(200, "INVITE", invite.CallId));
        Assert.False(accept.IsCompleted);
        Assert.Equal(SipInviteSessionState.Connecting, session.State);

        await rig.SendAsync(rig.Peer.CreateAck(invite, ok));
        await accept.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SipInviteSessionState.Confirmed, session.State);
        long mark = rig.Peer.Mark();
        await rig.AdvanceToAsync(origin + TimeSpan.FromSeconds(40));
        await Task.Delay(50);
        Assert.Empty(rig.Peer.Since(mark, m => m.IsResponse(200, "INVITE", invite.CallId)));
        Assert.Empty(rig.Peer.Since(mark, m => m.IsRequest("BYE", invite.CallId)));
    }

    private static async Task<(SipWireMessage Invite, SipWireMessage Busy)> RejectWithBusyAsync(OracleRig rig)
    {
        SipWireMessage invite = rig.Peer.CreateInvite(rig.StackUri(), Wire.PeerSdp);
        await rig.SendAsync(invite);
        await rig.ResponseAsync(100, "INVITE", invite.CallId);
        SipIncomingInvite incoming = await rig.NextInviteAsync();
        Task reject = incoming.RejectAsync(486).AsTask();
        SipWireMessage busy = await rig.ResponseAsync(486, "INVITE", invite.CallId);
        await reject.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(string.IsNullOrEmpty(busy.ToTag));
        Assert.Equal(invite.TopVia!.Branch, busy.TopVia!.Branch);
        return (invite, busy);
    }
}
