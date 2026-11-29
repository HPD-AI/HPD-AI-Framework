#nullable enable

using HPD.Media.Sip.Tests.Transport;
using HPD.Media.Tests.Shared.Sip;

namespace HPD.Media.Sip.Tests.Oracle;

/// <summary>
/// re-INVITE glare against the independent scripted peer over real UDP (design 8.7, decision 23): the peer's re-INVITE
/// crossing ours gets 491; our 491 is retried in the RFC 3261 section 14.1 window (2.1-4 s when we own the Call-ID, else
/// 0-2 s, measured on a manual clock); a re-INVITE before the initial ACK gets 491; a re-INVITE before our final response to the
/// first INVITE gets 500 with Retry-After 0-10.
/// </summary>
public sealed class OracleGlareTests
{
    [Fact]
    public async Task CrossedReinvitesCallIdOwnerAnswers491AndRetriesIn2100To4000Ms()
    {
        await using OracleRig rig = await OracleRig.StartAsync(clock: new ConcurrentManualTime());
        var descriptions = new OracleDescriptions();
        SipInviteSession session = rig.Call(descriptions);
        Task<SipInviteOutcome> outcome = session.InviteAsync().AsTask();
        SipWireMessage invite = await rig.RequestAsync("INVITE");
        SipWireMessage ok = rig.Peer.CreateResponse(invite, rig.To, 200, "OK", "callee", Wire.PeerSdp);
        await rig.SendAsync(ok);
        await rig.RequestAsync("ACK", invite.CallId);
        Assert.Equal(SipInviteOutcomeKind.Connected, (await outcome.WaitAsync(TimeSpan.FromSeconds(10))).Kind);

        await RunGlareAsync(rig, session, descriptions, invite.CallId, ScriptedDialog.FromUas(invite, "callee"), TimeSpan.FromMilliseconds(2100), TimeSpan.FromMilliseconds(4000));
    }

    [Fact]
    public async Task CrossedReinvitesNonOwnerAnswers491AndRetriesWithin2000Ms()
    {
        await using OracleRig rig = await OracleRig.StartAsync(clock: new ConcurrentManualTime());
        var descriptions = new OracleDescriptions();
        SipWireMessage invite = rig.Peer.CreateInvite(rig.StackUri(), Wire.PeerSdp);
        await rig.SendAsync(invite);
        SipIncomingInvite incoming = await rig.NextInviteAsync();
        SipInviteSession session = incoming.Accept(descriptions);
        Task accept = session.AcceptAsync().AsTask();
        SipWireMessage ok = await rig.ResponseAsync(200, "INVITE", invite.CallId);
        await rig.SendAsync(rig.Peer.CreateAck(invite, ok));
        await accept.WaitAsync(TimeSpan.FromSeconds(10));

        await RunGlareAsync(rig, session, descriptions, invite.CallId, ScriptedDialog.FromUac(invite, ok), TimeSpan.Zero, TimeSpan.FromMilliseconds(2000));
    }

    [Fact]
    public async Task ReinviteBeforeTheInitialAckGets491()
    {
        await using OracleRig rig = await OracleRig.StartAsync();
        SipWireMessage invite = rig.Peer.CreateInvite(rig.StackUri(), Wire.PeerSdp);
        await rig.SendAsync(invite);
        SipIncomingInvite incoming = await rig.NextInviteAsync();
        SipInviteSession session = incoming.Accept(new OracleDescriptions());
        Task accept = session.AcceptAsync().AsTask();
        SipWireMessage ok = await rig.ResponseAsync(200, "INVITE", invite.CallId);

        // The 2xx is not acknowledged yet (UAS Connecting): RFC 5407 section 3.1.5 / design 8.7 answer a re-INVITE 491.
        ScriptedDialog dialog = ScriptedDialog.FromUac(invite, ok);
        SipWireMessage reinvite = rig.Peer.CreateInDialogRequest(dialog, "INVITE", Wire.PeerSdp);
        await rig.SendAsync(reinvite);
        SipWireMessage pending = (await rig.TakeAsync(m => m.IsResponse(491, "INVITE", invite.CallId) && m.CSeqNumber == reinvite.CSeqNumber)).Wire;
        Assert.Equal(reinvite.TopVia!.Branch, pending.TopVia!.Branch);
        await rig.SendAsync(rig.Peer.CreateAck(reinvite, pending));

        await rig.SendAsync(rig.Peer.CreateAck(invite, ok));
        await accept.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SipInviteSessionState.Confirmed, session.State);

        // Once confirmed, the same peer's next re-INVITE is answered normally.
        SipWireMessage next = rig.Peer.CreateInDialogRequest(dialog, "INVITE", Wire.PeerSdp);
        await rig.SendAsync(next);
        SipWireMessage accepted = (await rig.TakeAsync(m => m.IsResponse(200, "INVITE", invite.CallId) && m.CSeqNumber == next.CSeqNumber)).Wire;
        Assert.True(accepted.HasSdp);
        await rig.SendAsync(rig.Peer.CreateAck(next, accepted));
    }

    [Fact]
    public async Task ReinviteBeforeOurFinalToTheFirstInviteGets500WithRetryAfterUpTo10()
    {
        await using OracleRig rig = await OracleRig.StartAsync();
        SipWireMessage invite = rig.Peer.CreateInvite(rig.StackUri(), Wire.PeerSdp);
        await rig.SendAsync(invite);
        SipIncomingInvite incoming = await rig.NextInviteAsync();
        SipInviteSession session = incoming.Accept(new OracleDescriptions());
        await session.SendProvisionalAsync(180);
        SipWireMessage ringing = await rig.ResponseAsync(180, "INVITE", invite.CallId);

        // RFC 3261 section 14.2: an INVITE in the (early) dialog before our final response to the first one gets 500 with
        // Retry-After, a random 0-10 s (design 8.7, decision 23).
        ScriptedDialog dialog = ScriptedDialog.FromUac(invite, ringing);
        SipWireMessage second = rig.Peer.CreateInDialogRequest(dialog, "INVITE", Wire.PeerSdp);
        Assert.True(second.CSeqNumber > invite.CSeqNumber);
        await rig.SendAsync(second);
        SipWireMessage busy = (await rig.TakeAsync(m => m.IsResponse(500, "INVITE", invite.CallId) && m.CSeqNumber == second.CSeqNumber)).Wire;
        Assert.Equal(second.TopVia!.Branch, busy.TopVia!.Branch);
        string retryAfter = busy.Get("Retry-After") ?? throw new Xunit.Sdk.XunitException("500 without Retry-After");
        int seconds = int.Parse(retryAfter.Split(';', '(')[0].Trim(), System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(seconds, 0, 10);
        await rig.SendAsync(rig.Peer.CreateAck(second, busy));
        Assert.Equal(SipInviteSessionState.Early, session.State);

        // The first INVITE is unaffected: it still completes normally.
        Task accept = session.AcceptAsync().AsTask();
        SipWireMessage ok = await rig.ResponseAsync(200, "INVITE", invite.CallId);
        Assert.Equal(invite.CSeqNumber, ok.CSeqNumber);
        await rig.SendAsync(rig.Peer.CreateAck(invite, ok));
        await accept.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SipInviteSessionState.Confirmed, session.State);
    }

    /// <summary>
    /// The stack re-INVITEs; the peer's own re-INVITE crosses it and gets 491; the peer answers ours 491 too; the stack
    /// retries with a fresh offer inside [<paramref name="earliest"/>, <paramref name="latest"/>] after the 491.
    /// </summary>
    private static async Task RunGlareAsync(OracleRig rig, SipInviteSession session, OracleDescriptions descriptions, string callId, ScriptedDialog dialog, TimeSpan earliest, TimeSpan latest)
    {
        int offersBefore = descriptions.Offers.Count;
        Task<SipModifyOutcome> modify = session.ModifyAsync().AsTask();
        SipWireMessage ours = await rig.RequestAsync("INVITE", callId);
        Assert.Equal(dialog.RemoteTag, ours.FromTag);
        Assert.True(ours.HasSdp);
        await rig.SendAsync(rig.Peer.CreateResponse(ours, rig.To, 100, "Trying", null));

        // The peer's re-INVITE crosses ours: RFC 3261 section 14.2 answers it 491.
        SipWireMessage theirs = rig.Peer.CreateInDialogRequest(dialog, "INVITE", Wire.PeerSdp);
        await rig.SendAsync(theirs);
        SipWireMessage rejected = (await rig.TakeAsync(m => m.IsResponse(491, "INVITE", callId) && m.CSeqNumber == theirs.CSeqNumber)).Wire;
        Assert.Equal(theirs.TopVia!.Branch, rejected.TopVia!.Branch);
        await rig.SendAsync(rig.Peer.CreateAck(theirs, rejected));

        // The peer answers ours 491 as well; the stack acknowledges it in the transaction.
        SipWireMessage pending = rig.Peer.CreateResponse(ours, rig.To, 491, "Request Pending", null);
        await rig.SendAsync(pending);
        SipWireMessage ack = await rig.RequestAsync("ACK", callId);
        Assert.Equal(ours.TopVia!.Branch, ack.TopVia!.Branch);
        Assert.Equal(ours.CSeqNumber, ack.CSeqNumber);
        await Task.Delay(100);
        TimeSpan origin = rig.Clock!.Elapsed;

        // RFC 3261 section 14.1: the retry comes after the random delay window, as a new transaction with a new offer.
        Func<SipWireMessage, bool> isRetry = m => m.IsRequest("INVITE", callId) && m.CSeqNumber > ours.CSeqNumber;
        if (earliest > TimeSpan.Zero)
        {
            long mark = rig.Peer.Mark();
            await rig.AdvanceToAsync(origin + earliest - TimeSpan.FromMilliseconds(1));
            await Task.Delay(50);
            Assert.Empty(rig.Peer.Since(mark, isRetry));
        }

        ScriptedSipDatagram retry = await TakeByAsync(rig, origin + latest, isRetry);
        TimeSpan sentAt = rig.Clock.Elapsed - origin;
        Assert.InRange(sentAt, earliest - TimeSpan.FromMilliseconds(1), latest);
        SipWireMessage again = retry.Wire;
        Assert.NotEqual(ours.TopVia.Branch, again.TopVia!.Branch);
        Assert.True(again.HasSdp);
        Assert.True(descriptions.Offers.Count >= offersBefore + 2, "The retry asks the description handler for a new offer.");

        SipWireMessage accepted = rig.Peer.CreateResponse(again, rig.To, 200, "OK", null, Wire.PeerSdp);
        await rig.SendAsync(accepted);
        SipWireMessage ack2 = (await rig.TakeAsync(m => m.IsRequest("ACK", callId) && m.CSeqNumber == again.CSeqNumber)).Wire;
        Assert.NotEqual(again.TopVia.Branch, ack2.TopVia!.Branch);
        SipModifyOutcome result = await modify.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(SipModifyOutcomeKind.Accepted, result.Kind);
        Assert.Single(rig.Peer.All(m => m.IsResponse(491, "INVITE", callId)));
    }

    /// <summary>
    /// Advances the manual clock in 10 ms steps until the message arrives, never past <paramref name="deadline"/>; at the
    /// deadline it only waits, so the clock reading when the message is seen bounds the moment it was sent.
    /// </summary>
    private static async Task<ScriptedSipDatagram> TakeByAsync(OracleRig rig, TimeSpan deadline, Func<SipWireMessage, bool> predicate)
    {
        while (true)
        {
            if (rig.Peer.All(predicate).Count > 0)
            {
                return await rig.TakeAsync(predicate);
            }

            if (rig.Clock!.Elapsed >= deadline)
            {
                return await rig.TakeAsync(predicate, TimeSpan.FromSeconds(5));
            }

            TimeSpan step = deadline - rig.Clock.Elapsed;
            rig.Clock.Advance(step < TimeSpan.FromMilliseconds(10) ? step : TimeSpan.FromMilliseconds(10));
            await Task.Delay(10);
        }
    }
}
