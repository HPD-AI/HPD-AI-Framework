#nullable enable

namespace HPD.Media.Sip.Tests.Sessions.Invite;

/// <summary>
/// Forking (RFC 3261 sections 12.2.1.2 and 13.2.2.4; decision 24; design 13.3): a scripted forking peer answers one
/// INVITE as three forks with different early answers, two of which send 2xx. The first 2xx wins; the second is
/// acknowledged and ended with BYE; the fork that never answered is abandoned when the INVITE transaction ends.
/// </summary>
public sealed class SipInviteSessionForkingTests
{
    [Fact]
    public async Task Three_forks_two_answers_first_2xx_wins_and_the_second_is_acknowledged_and_ended()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        ScriptedPeer forker = h.Peer();
        forker.AutoReply = r => r.Message is SipRequest { Method.Name: "BYE" } ? forker.Respond(r, 200, toTag: null) : null;
        var aliceSdp = new TestDescriptions("alice");
        SipInviteSession caller = h.Call(alice, forker.Uri(), aliceSdp);
        var events = new EventRecorder(caller);
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => forker.Requests("INVITE").Count > 0);
        ScriptedPeer.Received request = forker.Requests("INVITE")[0];

        forker.Send(request, forker.Respond(request, 183, "fork-a", TestDescriptions.Sdp("a", 1)));
        forker.Send(request, forker.Respond(request, 183, "fork-b", TestDescriptions.Sdp("b", 1)));
        forker.Send(request, forker.Respond(request, 180, "fork-c"));
        await h.RunUntilAsync(() => caller.EarlyDialogs.Count == 3);
        Assert.Equal(["apply InitialInvite provisional fork-a", "apply InitialInvite provisional fork-b"], aliceSdp.Log.Skip(1));

        forker.Send(request, forker.Respond(request, 200, "fork-a", TestDescriptions.Sdp("a", 1)));
        SipInviteOutcome outcome = await h.RunAsync(invite);
        Assert.Equal(SipInviteOutcomeKind.Connected, outcome.Kind);
        Assert.Equal("fork-a", caller.Dialog!.Id.RemoteTag);

        // Fork a's answer was the preview the handler had before fork b's: it is passed again as final, with a's tag.
        Assert.Equal("apply InitialInvite fork-a", aliceSdp.Log[^1]);

        forker.Send(request, forker.Respond(request, 200, "fork-c", TestDescriptions.Sdp("c", 1)));
        await h.RunUntilAsync(() => forker.Requests("BYE").Count > 0);
        IReadOnlyList<ScriptedPeer.Received> acks = forker.Requests("ACK");
        Assert.Equal(["fork-a", "fork-c"], acks.Select(a => a.Request.To.Tag));
        SipRequest bye = forker.Requests("BYE")[0].Request;
        Assert.Equal("fork-c", bye.To.Tag);
        Assert.True(forker.Requests("ACK")[1].At <= forker.Requests("BYE")[0].At);
        Assert.Equal(SipInviteSessionState.Confirmed, caller.State);
        Assert.Single(events.OfType<SipSessionEvent.Connected>());

        // Timer M ends the INVITE client transaction: fork b, which never answered, is abandoned (no BYE for it).
        await h.RunAsync(TimeSpan.FromSeconds(33));
        Assert.Empty(caller.EarlyDialogs);
        Assert.Single(forker.Requests("BYE"));
        Assert.Equal(3, events.OfType<SipSessionEvent.Provisional>().Count);
        h.AssertNoFaults();
    }

    [Fact]
    public async Task Retransmitted_2xx_of_the_winner_gets_the_cached_ACK()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        ScriptedPeer peer = h.Peer();
        SipInviteSession caller = h.Call(alice, peer.Uri(), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => peer.Requests("INVITE").Count > 0);
        ScriptedPeer.Received request = peer.Requests("INVITE")[0];
        string ok = peer.Respond(request, 200, "w", TestDescriptions.Sdp("peer", 1));
        peer.Send(request, ok);
        await h.RunAsync(invite);
        peer.Send(request, ok);
        await h.RunAsync(TimeSpan.FromSeconds(1));
        peer.Send(request, ok);
        await h.RunAsync(TimeSpan.FromSeconds(40));

        // After Timer M the 2xx arrives through the dialog layer's unmatched path; still the same ACK.
        peer.Send(request, ok);
        await h.RunUntilAsync(() => peer.Requests("ACK").Count == 4);
        Assert.Single(peer.Requests("ACK").Select(a => a.Request.TopVia!.Branch).Distinct());
        Assert.Empty(peer.Requests("BYE"));
    }

    [Fact]
    public async Task Early_fork_can_be_ended_with_BYE_without_cancelling_the_others()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        ScriptedPeer forker = h.Peer();
        SipInviteSession caller = h.Call(alice, forker.Uri(), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => forker.Requests("INVITE").Count > 0);
        ScriptedPeer.Received request = forker.Requests("INVITE")[0];
        forker.Send(request, forker.Respond(request, 183, "x", TestDescriptions.Sdp("x", 1)));
        forker.Send(request, forker.Respond(request, 183, "y", TestDescriptions.Sdp("y", 1)));
        await h.RunUntilAsync(() => caller.EarlyDialogs.Count == 2);

        Task bye = caller.ByeEarlyDialogAsync("x", new SipReason("SIP", 480, null)).AsTask();
        await h.RunUntilAsync(() => forker.Requests("BYE").Count > 0);
        forker.Send(forker.Requests("BYE")[0], forker.Respond(forker.Requests("BYE")[0], 200, toTag: null));
        await h.RunAsync(bye);
        Assert.Equal(["y"], caller.EarlyDialogs.Select(d => d.Id.RemoteTag));
        Assert.Empty(forker.Requests("CANCEL"));
        forker.Send(request, forker.Respond(request, 200, "y", TestDescriptions.Sdp("y", 1)));
        Assert.Equal(SipInviteOutcomeKind.Connected, (await h.RunAsync(invite)).Kind);
    }
}
