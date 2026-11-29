#nullable enable

namespace HPD.Media.Sip.Tests.Sessions.Invite;

/// <summary>
/// Dialog usages (RFC 5057; design 7.4) and the honest Allow (decision 20): a timed-out subscription request ends only its
/// usage, a timed-out INVITE-usage request ends the call with BYE, subscription usages outlive the BYE, and Allow lists
/// REFER only while the session has a REFER handler.
/// </summary>
public sealed class SipInviteSessionUsageTests
{
    [Fact]
    public async Task Timed_out_NOTIFY_does_not_end_the_call()
    {
        await using var h = new SessionHarness();
        (SipInviteSession caller, ScriptedPeer peer) = await CallPeerAsync(h);
        peer.AutoReply = r => r.Message is SipRequest { Method.Name: "NOTIFY" } ? null : null;

        // RFC 5057 section 5.1: a NOTIFY's 408 ends that subscription usage only.
        SipResponse response = await h.RunAsync(caller.SendRequestAsync(SipMethod.Notify, decorate: r =>
        {
            r.Headers.Set(SipHeaderNames.Event, "refer");
            r.Headers.Set(SipHeaderNames.SubscriptionState, "active;expires=60");
        }).AsTask(), TimeSpan.FromSeconds(40));
        Assert.Equal(408, response.StatusCode);
        await h.RunAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(SipInviteSessionState.Confirmed, caller.State);
        Assert.Empty(peer.Requests("BYE"));
    }

    [Fact]
    public async Task Timed_out_INFO_ends_the_call_with_BYE()
    {
        await using var h = new SessionHarness();
        (SipInviteSession caller, ScriptedPeer peer) = await CallPeerAsync(h);
        SipResponse response = await h.RunAsync(caller.SendRequestAsync(SipMethod.Info).AsTask(), TimeSpan.FromSeconds(40));
        Assert.Equal(408, response.StatusCode);
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Terminated);
        Assert.Equal(SipSessionEndCause.Timeout, caller.Termination!.Cause);
        await h.RunUntilAsync(() => peer.Requests("BYE").Count > 0);
    }

    [Fact]
    public async Task Subscription_usage_outlives_the_BYE_and_the_dialog_ends_with_it()
    {
        await using var h = new SessionHarness();
        (SipInviteSession caller, ScriptedPeer peer) = await CallPeerAsync(h);
        SipDialog dialog = caller.Dialog!;
        await ((ISipSessionExtensionContext)caller).Executor.InvokeAsync(_ =>
        {
            dialog.AddUsage("refer;id=7");
            return ValueTask.CompletedTask;
        });

        await h.RunAsync(caller.EndAsync().AsTask());
        Assert.Equal(SipInviteSessionState.Terminated, caller.State);
        Assert.Equal(SipDialogState.Confirmed, dialog.State);
        Assert.Single(peer.Requests("BYE"));

        // A request that no extension takes, in the surviving dialog, gets what a terminated session answers.
        SipRequest bye = peer.Requests("BYE")[0].Request;
        peer.Send(SessionHarness.AliceEndPoint, InDialogFromPeer(peer, "INFO", 900, bye));
        await h.RunUntilAsync(() => peer.Responses(481).Count > 0);

        await ((ISipSessionExtensionContext)caller).Executor.InvokeAsync(_ =>
        {
            dialog.RemoveUsage("refer;id=7");
            return ValueTask.CompletedTask;
        });
        Assert.Equal(SipDialogState.Terminated, dialog.State);
    }

    [Fact]
    public async Task Allow_lists_REFER_only_with_a_REFER_handler()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice(new SipReferExtensionFactory());
        ScriptedPeer peer = h.Peer();
        SipInviteSession first = h.Call(alice, peer.Uri(), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = first.InviteAsync().AsTask();
        await h.RunUntilAsync(() => peer.Requests("INVITE").Count == 1);
        IReadOnlyList<string> allow = peer.Requests("INVITE")[0].Request.Headers.GetAll(SipHeaderNames.Allow);
        Assert.DoesNotContain("REFER", allow);
        Assert.Contains("NOTIFY", allow);

        SipInviteSession second = h.Call(alice, peer.Uri(), new TestDescriptions("alice"));
        second.ReferHandler = (_, _) => ValueTask.CompletedTask;
        Task<SipInviteOutcome> invite2 = second.InviteAsync().AsTask();
        await h.RunUntilAsync(() => peer.Requests("INVITE").Count == 2);
        Assert.Contains("REFER", peer.Requests("INVITE")[1].Request.Headers.GetAll(SipHeaderNames.Allow));
        Assert.DoesNotContain("INFO", peer.Requests("INVITE")[1].Request.Headers.GetAll(SipHeaderNames.Allow));
    }

    private static async Task<(SipInviteSession Caller, ScriptedPeer Peer)> CallPeerAsync(SessionHarness h)
    {
        SessionNode alice = h.Alice();
        ScriptedPeer peer = h.Peer();
        SipInviteSession caller = h.Call(alice, peer.Uri(), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => peer.Requests("INVITE").Count > 0);
        ScriptedPeer.Received request = peer.Requests("INVITE")[0];
        peer.Send(request, peer.Respond(request, 200, "peer", TestDescriptions.Sdp("peer", 1)));
        Assert.Equal(SipInviteOutcomeKind.Connected, (await h.RunAsync(invite)).Kind);
        peer.AutoReply = r => r.Message is SipRequest { Method.Name: "BYE" } ? peer.Respond(r, 200, toTag: null) : null;
        return (caller, peer);
    }

    private static string InDialogFromPeer(ScriptedPeer peer, string method, uint cseq, SipRequest fromAlice)
    {
        var request = SipRequest.Create(SipMethod.Parse(method), SipUri.Parse("sip:alice@192.0.2.1:5060"), fromAlice.To, fromAlice.From, fromAlice.CallId, new SipCSeq(cseq, SipMethod.Parse(method)));
        request.Headers.Insert(0, SipHeaderNames.Via, "SIP/2.0/UDP 192.0.2.9:5060;branch=z9hG4bKpeer" + method + cseq);
        request.Headers.Set(SipHeaderNames.MaxForwards, "70");
        return request.ToString();
    }
}
