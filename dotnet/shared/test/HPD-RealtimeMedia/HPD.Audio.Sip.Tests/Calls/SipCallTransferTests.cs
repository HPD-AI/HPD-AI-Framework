#nullable enable

using System.Net;
using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip.Tests.Calls;

/// <summary>
/// Design 5.3 and 12.2: blind transfer outcomes (succeeded with the peer's BYE or ours after the wait, failed, rejected, timed
/// out, no subscription, body-less terminated NOTIFY, the call ending first, and a result inside the 1 s grace) and attended
/// transfer with Replaces between two calls.
/// </summary>
public sealed class SipCallTransferTests
{
    private static readonly SipTransferOptions Quick = new() { HangUpWait = TimeSpan.FromMilliseconds(400) };

    [Fact]
    public async Task Blind_Succeeded_PeerHangsUp_CallEndsTransferred()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall near, SipAudioCall far) = await CallKit.ConnectAsync(a, b);
        SipReferRequest? received = null;
        far.SipSession.ReferHandler = (refer, token) =>
        {
            received = refer;
            _ = Task.Run(async () =>
            {
                await refer.AcceptAsync();
                await refer.NotifyAsync(180, "Ringing");
                await refer.NotifyAsync(200, "OK");
                await Task.Delay(100);
                await far.HangUpAsync();
            });
            return ValueTask.CompletedTask;
        };

        SipTransferOutcome outcome = await near.TransferAsync("+15551234567", new SipTransferOptions()).AsTask().WithTimeout();
        Assert.Equal(SipTransferOutcomeKind.Succeeded, outcome.Kind);
        Assert.Equal(200, outcome.StatusCode);
        Assert.True(outcome.Transferred);
        await near.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.Transferred, near.End);
        Assert.Equal(SipSessionEndCause.RemoteBye, near.Termination!.Cause);
        Assert.Equal("+15551234567", received!.Target.User);
        Assert.Equal("127.0.0.1", received.Target.Host);
        Assert.Equal("caller", received.ReferredBy!.Uri.User);
    }

    [Fact]
    public async Task Blind_Succeeded_PeerStays_ThisSideByesAfterTheWait()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall near, SipAudioCall far) = await CallKit.ConnectAsync(a, b);
        far.SipSession.ReferHandler = (refer, token) =>
        {
            _ = Task.Run(async () =>
            {
                await refer.AcceptAsync();
                await refer.NotifyAsync(200, "OK");
            });
            return ValueTask.CompletedTask;
        };

        SipTransferOutcome outcome = await near.TransferAsync("sip:agent@example.com", Quick).AsTask().WithTimeout();
        Assert.Equal(SipTransferOutcomeKind.Succeeded, outcome.Kind);
        await far.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.Transferred, near.End);
        Assert.Equal(SipSessionEndCause.LocalBye, near.Termination!.Cause);
        Assert.Equal(AudioCallEnd.RemoteHungUp, far.End);
    }

    [Theory]
    [InlineData(486, SipTransferOutcomeKind.Failed)]
    [InlineData(0, SipTransferOutcomeKind.Rejected)]
    public async Task Blind_FailedOrRejected_CallContinuesWithAudio(int notifyStatus, SipTransferOutcomeKind expected)
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall near, SipAudioCall far) = await CallKit.ConnectAsync(a, b);
        await using AudioTap atFar = AudioTap.Of(far);
        if (notifyStatus != 0)
        {
            far.SipSession.ReferHandler = (refer, token) =>
            {
                _ = Task.Run(async () =>
                {
                    await refer.AcceptAsync();
                    await refer.NotifyAsync(notifyStatus, "Busy Here");
                });
                return ValueTask.CompletedTask;
            };
        }

        // Without a REFER handler the peer answers 405, like a trunk with transfers disabled.
        SipTransferOutcome outcome = await near.TransferAsync("sip:agent@example.com", Quick).AsTask().WithTimeout();
        Assert.Equal(expected, outcome.Kind);
        Assert.Equal(notifyStatus != 0 ? notifyStatus : 405, outcome.StatusCode);
        Assert.False(outcome.Transferred);
        Assert.Equal(AudioCallState.Connected, near.State);
        Assert.True(await CallKit.CarriesToneAsync(near, atFar, 520), "The call goes on after the failed transfer.");
        await near.HangUpAsync();
    }

    [Fact]
    public async Task Blind_NoFinalNotify_TimesOut_CallContinues()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall near, SipAudioCall far) = await CallKit.ConnectAsync(a, b);
        far.SipSession.ReferHandler = (refer, token) =>
        {
            _ = Task.Run(async () =>
            {
                await refer.AcceptAsync();
                await refer.NotifyAsync(100, "Trying");
            });
            return ValueTask.CompletedTask;
        };

        SipTransferOutcome outcome = await near.TransferAsync("sip:agent@example.com", Quick with { Timeout = TimeSpan.FromSeconds(1) }).AsTask().WithTimeout();
        Assert.Equal(SipTransferOutcomeKind.TimedOut, outcome.Kind);
        Assert.Equal(AudioCallState.Connected, near.State);
        await near.HangUpAsync();
    }

    [Fact]
    public async Task Blind_AcceptedWithoutSubscription_CountsAsTransferred()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall near, SipAudioCall far) = await CallKit.ConnectAsync(a, b);
        far.SipSession.ReferHandler = (refer, token) =>
        {
            Assert.True(refer.NoSubscription);
            _ = Task.Run(async () => await refer.AcceptAsync());
            return ValueTask.CompletedTask;
        };

        SipTransferOutcome outcome = await near.TransferAsync("sip:agent@example.com", Quick with { NoSubscription = true }).AsTask().WithTimeout();
        Assert.Equal(SipTransferOutcomeKind.NoSubscription, outcome.Kind);
        Assert.True(outcome.Transferred);
        await near.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.Transferred, near.End);
    }

    [Fact]
    public async Task Blind_PeerHangsUpWithoutResult_CallEnded()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall near, SipAudioCall far) = await CallKit.ConnectAsync(a, b);
        far.SipSession.ReferHandler = (refer, token) =>
        {
            _ = Task.Run(async () =>
            {
                await refer.AcceptAsync();
                await refer.NotifyAsync(100, "Trying");
                await far.HangUpAsync();
            });
            return ValueTask.CompletedTask;
        };

        SipTransferOutcome outcome = await near.TransferAsync("sip:agent@example.com", Quick).AsTask().WithTimeout();
        Assert.Equal(SipTransferOutcomeKind.CallEnded, outcome.Kind);
        await near.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.RemoteHungUp, near.End);
    }

    [Fact]
    public async Task Blind_ResultWithinGraceAfterPeerBye_StillSucceeds()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall near = CallKit.Dial(a, b.Uri("peer"));
        _ = near.StartOutboundAsync(CallKit.Timeout);
        await using PeerCall peer = await PeerCall.AnswerNextAsync(b);
        await near.WaitForConnectedAsync().WithTimeout();
        peer.Session.ReferHandler = (refer, token) =>
        {
            _ = Task.Run(async () =>
            {
                await refer.AcceptAsync();
                await refer.NotifyAsync(100, "Trying");

                // The peer hangs up first; the subscription keeps the dialog for the final NOTIFY (RFC 5057).
                await peer.Session.EndAsync(new SipReason("Q.850", 16, null));
                await Task.Delay(300);
                await refer.NotifyAsync(200, "OK");
            });
            return ValueTask.CompletedTask;
        };

        SipTransferOutcome outcome = await near.TransferAsync("sip:agent@example.com", Quick).AsTask().WithTimeout();
        Assert.Equal(SipTransferOutcomeKind.Succeeded, outcome.Kind);
        await near.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.Transferred, near.End);
    }

    [Fact]
    public async Task Blind_BodylessTerminatedNotify_IsUnknown()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { Manual = true, BindAddress = IPAddress.Loopback });
        await using var responder = new ScriptedResponder(peer, m => m.IsRequest && m.Method is "BYE" or "INFO" or "OPTIONS");
        SipAudioCall near = CallKit.Dial(a, SipUri.Parse($"sip:pbx@127.0.0.1:{peer.LocalEndPoint.Port}"));
        _ = near.StartOutboundAsync(CallKit.Timeout);
        ScriptedSipDatagram invite = await peer.TakeAsync(m => m.IsRequest && m.Method == "INVITE");
        await using var fork = new ScriptedFork(invite.Wire.Body);
        await peer.SendRawAsync(peer.CreateResponse(invite.Wire, invite.Source, 200, "OK", "pbx", await fork.AnswerAsync()).ToBytes(), invite.Source);
        await near.WaitForConnectedAsync().WithTimeout();
        var dialog = ScriptedDialog.FromUas(invite.Wire, "pbx");

        Task<SipTransferOutcome> transfer = near.TransferAsync("sip:agent@example.com", Quick).AsTask();
        ScriptedSipDatagram refer = await peer.TakeAsync(m => m.IsRequest && m.Method == "REFER");
        await peer.SendRawAsync(peer.CreateResponse(refer.Wire, refer.Source, 202, "Accepted", "pbx").ToBytes(), refer.Source);
        string eventValue = "refer;id=" + refer.Wire.CSeqNumber.ToString(System.Globalization.CultureInfo.InvariantCulture);
        SipWireMessage trying = peer.CreateInDialogRequest(dialog, "NOTIFY", sdp: "SIP/2.0 100 Trying\r\n")
            .Set("Content-Type", "message/sipfrag;version=2.0")
            .Add("Event", eventValue)
            .Add("Subscription-State", "active;expires=60");
        await peer.SendRawAsync(trying.ToBytes(), refer.Source);
        await peer.TakeAsync(m => !m.IsRequest && m.CSeqMethod == "NOTIFY");
        SipWireMessage terminated = peer.CreateInDialogRequest(dialog, "NOTIFY")
            .Add("Event", eventValue)
            .Add("Subscription-State", "terminated;reason=noresource");
        await peer.SendRawAsync(terminated.ToBytes(), refer.Source);

        SipTransferOutcome outcome = await transfer.WithTimeout();
        Assert.Equal(SipTransferOutcomeKind.Unknown, outcome.Kind);
        Assert.Equal(AudioCallState.Connected, near.State);
        await near.HangUpAsync();
    }

    [Fact]
    public async Task Attended_WithReplaces_BothCallsEndTransferred_PartiesConnected()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        await using CallStack c = await CallStack.StartAsync("c");
        (SipAudioCall toB, SipAudioCall atB) = await CallKit.ConnectAsync(a, b);
        (SipAudioCall toC, SipAudioCall atC) = await CallKit.ConnectAsync(a, c);
        SipAudioCall? bToC = null;
        SipAudioCall? cFromB = null;

        // C: an INVITE with Replaces names its dialog with A, which it ends once it answers the new call (RFC 3891).
        Task cSide = Task.Run(async () =>
        {
            SipIncomingInvite invite = await c.NextInviteAsync();
            Assert.True(c.Stack.TryFindDialogForReplaces(invite.Request, out SipDialog? replaced, out _), "C finds the dialog the Replaces names.");
            Assert.Same(atC.SipSession.Dialog, replaced);
            cFromB = CallKit.Incoming(invite);
            await cFromB.AnswerAsync();
            await atC.EndTransferredAsync(TimeSpan.Zero);
        });

        // B: the transferee calls C with the Replaces it was given, and reports the outcome.
        atB.SipSession.ReferHandler = (refer, token) =>
        {
            _ = Task.Run(async () =>
            {
                await refer.AcceptAsync();
                SipReplaces replaces = refer.Replaces!;
                bToC = CallKit.Dial(b, refer.Target.WithHeaders(SipParameters.Empty), configure: invite => invite with
                {
                    Decorate = request => request.Headers.Set(SipHeaderNames.Replaces, replaces.ToString())
                });
                _ = bToC.StartOutboundAsync(CallKit.Timeout);
                await bToC.WaitForConnectedAsync();
                await refer.NotifyAsync(200, "OK");
            });
            return ValueTask.CompletedTask;
        };

        SipTransferOutcome outcome = await toB.TransferAsync(toC, Quick).AsTask().WithTimeout();
        await cSide.WithTimeout();
        Assert.Equal(SipTransferOutcomeKind.Succeeded, outcome.Kind);
        await toB.WaitForEndAsync().WithTimeout();
        await toC.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.Transferred, toB.End);
        await atB.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.RemoteHungUp, atB.End);
        Assert.Equal(AudioCallEnd.Transferred, toC.End);
        Assert.Equal(AudioCallEnd.Transferred, atC.End);

        await using AudioTap hearsC = AudioTap.Of(cFromB!);
        await using AudioTap hearsB = AudioTap.Of(bToC!);
        Assert.True(await CallKit.CarriesToneAsync(bToC!, hearsC, 470), "B and C talk after the transfer.");
        Assert.True(await CallKit.CarriesToneAsync(cFromB!, hearsB, 970));
        await bToC!.HangUpAsync();
        await cFromB!.WaitForEndAsync().WithTimeout();
    }

    [Fact]
    public async Task Transfer_RequiresAConnectedCall()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        SipAudioCall call = CallKit.Dial(a, SipUri.Parse("sip:nobody@127.0.0.1:9"));
        AudioCallException failure = await Assert.ThrowsAsync<AudioCallException>(() => call.TransferAsync("sip:x@example.com").AsTask());
        Assert.Equal(AudioCallFailure.InvalidState, failure.Reason);
        await Assert.ThrowsAsync<ArgumentException>(() => call.TransferAsync(call).AsTask());
        await call.DisposeAsync();
    }
}
