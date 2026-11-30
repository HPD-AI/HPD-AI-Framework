#nullable enable

using HPD.Audio.Calls;
using HPD.Audio.Sip.Tests.Calls;
using HPD.Media.Sip;
using static HPD.Audio.Sip.Tests.Endpoint.EndpointKit;

namespace HPD.Audio.Sip.Tests.Endpoint;

/// <summary>
/// Design 12.2, transfers that reach a <see cref="SipEndpoint"/> (design section 5.3): an incoming REFER accepted (a new call
/// placed through the handler, NOTIFY progress, the original call transferred) and refused, an attended transfer whose REFER
/// carries Replaces, and incoming INVITEs with Replaces (answered, 481, 486).
/// </summary>
public sealed class SipEndpointTransferTests
{
    [Fact]
    public async Task IncomingRefer_Accepted_PlacesTheNewCallReportsProgressAndTransfersTheOriginal()
    {
        SipTransferRequest? asked = null;
        await using EndpointNode target = await EndpointNode.StartAsync("target", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            IncomingCall = (_, _) => ValueTask.FromResult(SipCallDecision.Ring)
        }, handlerStart: AudioCallHandlerStart.Admitted);
        target.OnCall = async (call, token) =>
        {
            await Task.Delay(300, token);
            await ((SipAudioCall)call).AnswerAsync(token);
            await Task.Delay(Timeout.Infinite, token);
        };
        await using EndpointNode transferee = await EndpointNode.StartAsync("transferee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            TransferRequested = (request, _) =>
            {
                asked = request;
                return ValueTask.FromResult(true);
            }
        }, handlerStart: AudioCallHandlerStart.Admitted);
        await using EndpointNode referrer = await EndpointNode.StartAsync("referrer", configure: o => o with { Trunks = [transferee.TrunkTo()] });

        SipAudioCall outgoing = await referrer.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipAudioCall original = await transferee.NextSipCallAsync();
        await outgoing.WaitForConnectedAsync().WithTimeout();

        SipTransferOutcome outcome = await outgoing.TransferAsync(target.Uri("agent")).AsTask().WithTimeout();
        Assert.Equal(SipTransferOutcomeKind.Succeeded, outcome.Kind);

        // The new call went through the transferee's handler, outbound, transferred from the original.
        SipAudioCall placed = await transferee.NextSipCallAsync();
        Assert.Equal(AudioCallDirection.Outbound, placed.Direction);
        Assert.Same(original, placed.Info.TransferredFrom);

        // A transferred call is a new call with its own identity: to the Refer-To target, on the original call's route.
        Assert.Equal(original.Route, placed.Route);
        Assert.Equal("sip:loopback", placed.Route);
        Assert.StartsWith("sip:agent@127.0.0.1:", placed.To!.Uri, StringComparison.Ordinal);
        Assert.Null(placed.To.Number);
        Assert.NotEqual(original.To, placed.To);
        SipAudioCall reached = await target.NextSipCallAsync();
        Assert.Equal("agent", reached.Info.CalledUri.User);
        Assert.NotNull(reached.Info.Request.Headers.GetAll(SipHeaderNames.ReferredBy).SingleOrDefault());
        await placed.WaitForConnectedAsync().WithTimeout();
        Assert.Equal("agent", asked?.Target.User);
        Assert.Same(original, asked?.Call);

        await ClosedAsync(original);
        Assert.Equal(AudioCallEnd.Transferred, original.End);
        await ClosedAsync(outgoing);
        Assert.Equal(AudioCallEnd.Transferred, outgoing.End);

        // NOTIFY progress: 100 Trying (on acceptance), 180 Ringing, 200 OK.
        IReadOnlyList<string> notifies = referrer.Received(text => CallKit.IsRequest(text, "NOTIFY"));
        List<string> frags = notifies.Select(CallKit.Body).Distinct().ToList();
        Assert.Contains(frags, body => body.StartsWith("SIP/2.0 100", StringComparison.Ordinal));
        Assert.Contains(frags, body => body.StartsWith("SIP/2.0 180", StringComparison.Ordinal));
        Assert.Contains(frags, body => body.StartsWith("SIP/2.0 200", StringComparison.Ordinal));
        Assert.True(frags.FindIndex(body => body.StartsWith("SIP/2.0 180", StringComparison.Ordinal)) < frags.FindIndex(body => body.StartsWith("SIP/2.0 200", StringComparison.Ordinal)));

        await placed.HangUpAsync();
        await ClosedAsync(reached);
        await DrainedAsync(transferee);
    }

    [Fact]
    public async Task IncomingRefer_TargetBusy_ReportsTheFailureAndTheOriginalGoesOn()
    {
        await using EndpointNode target = await EndpointNode.StartAsync("target", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            IncomingCall = (_, _) => ValueTask.FromResult(SipCallDecision.Reject(486))
        });
        await using EndpointNode transferee = await EndpointNode.StartAsync("transferee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            TransferRequested = (_, _) => ValueTask.FromResult(true)
        }, handlerStart: AudioCallHandlerStart.Admitted);
        await using EndpointNode referrer = await EndpointNode.StartAsync("referrer", configure: o => o with { Trunks = [transferee.TrunkTo()] });

        SipAudioCall outgoing = await referrer.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipAudioCall original = await transferee.NextSipCallAsync();
        await outgoing.WaitForConnectedAsync().WithTimeout();

        SipTransferOutcome outcome = await outgoing.TransferAsync(target.Uri("agent")).AsTask().WithTimeout();
        Assert.Equal(SipTransferOutcomeKind.Failed, outcome.Kind);
        Assert.Equal(486, outcome.StatusCode);
        SipAudioCall placed = await transferee.NextSipCallAsync();
        await ClosedAsync(placed);
        Assert.Equal(AudioCallFailure.RemoteBusy, placed.Failure);

        Assert.Equal(AudioCallState.Connected, original.State);
        Assert.Equal(AudioCallState.Connected, outgoing.State);
        await outgoing.HangUpAsync();
        await ClosedAsync(original);
        Assert.Equal(AudioCallEnd.RemoteHungUp, original.End);
    }

    [Fact]
    public async Task IncomingRefer_RefusedByDefault603_CallGoesOn()
    {
        await using EndpointNode transferee = await EndpointNode.StartAsync("transferee", configure: o => o with { Trunks = [LoopbackInbound()] });
        await using EndpointNode referrer = await EndpointNode.StartAsync("referrer", configure: o => o with { Trunks = [transferee.TrunkTo()] });

        SipAudioCall outgoing = await referrer.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipAudioCall original = await transferee.NextSipCallAsync();
        await outgoing.WaitForConnectedAsync().WithTimeout();

        SipTransferOutcome outcome = await outgoing.TransferAsync("sip:agent@127.0.0.1:9").AsTask().WithTimeout();
        Assert.Equal(SipTransferOutcomeKind.Rejected, outcome.Kind);
        Assert.Equal(603, outcome.StatusCode);
        Assert.Equal(AudioCallState.Connected, original.State);
        Assert.Equal(AudioCallState.Connected, outgoing.State);
        Assert.False(await transferee.AnyCallAsync(TimeSpan.FromMilliseconds(100)), "a refused transfer places no call");
        await outgoing.HangUpAsync();
        await ClosedAsync(original);
    }

    [Fact]
    public async Task AttendedTransfer_ReferWithReplaces_TheTargetReplacesItsCall()
    {
        await using EndpointNode target = await EndpointNode.StartAsync("target", configure: o => o with { Trunks = [LoopbackInbound()] });
        await using EndpointNode transferee = await EndpointNode.StartAsync("transferee", configure: o => o with
        {
            Trunks = [LoopbackInbound()],
            TransferRequested = (_, _) => ValueTask.FromResult(true)
        });
        await using EndpointNode referrer = await EndpointNode.StartAsync("referrer", configure: o => o with
        {
            Trunks = [transferee.TrunkTo("transferee"), target.TrunkTo("target")]
        });

        SipAudioCall toTransferee = await referrer.Endpoint.PlaceCallAsync(Dial("+15552220000", "transferee"));
        SipAudioCall atTransferee = await transferee.NextSipCallAsync();
        SipAudioCall toTarget = await referrer.Endpoint.PlaceCallAsync(Dial("+15553330000", "target"));
        SipAudioCall atTarget = await target.NextSipCallAsync();
        await toTransferee.WaitForConnectedAsync().WithTimeout();
        await toTarget.WaitForConnectedAsync().WithTimeout();

        SipTransferOutcome outcome = await toTransferee.TransferAsync(toTarget).AsTask().WithTimeout();
        Assert.Equal(SipTransferOutcomeKind.Succeeded, outcome.Kind);

        SipAudioCall placed = await transferee.NextSipCallAsync();
        SipAudioCall replacing = await target.NextSipCallAsync();
        Assert.Same(atTarget, replacing.Info.Replaces);
        Assert.Same(atTransferee, placed.Info.TransferredFrom);
        await placed.WaitForConnectedAsync().WithTimeout();
        await replacing.WaitForConnectedAsync().WithTimeout();

        await ClosedAsync(atTarget);
        Assert.Equal(AudioCallEnd.Transferred, atTarget.End);
        await ClosedAsync(atTransferee);
        Assert.Equal(AudioCallEnd.Transferred, atTransferee.End);
        await ClosedAsync(toTransferee);
        await ClosedAsync(toTarget);
        Assert.Equal(AudioCallEnd.Transferred, toTransferee.End);
        Assert.Equal(AudioCallEnd.Transferred, toTarget.End);

        // The transferee and the target now talk to each other.
        await using (AudioTap atReplacing = AudioTap.Of(replacing))
        {
            Assert.True(await CallKit.CarriesToneAsync(placed, atReplacing, 520));
        }

        await placed.HangUpAsync();
        await ClosedAsync(replacing);
    }

    [Fact]
    public async Task IncomingReplaces_AnswersAndEndsTheReplacedCallTransferred()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [LoopbackInbound()] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        SipAudioCall first = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipAudioCall replaced = await callee.NextSipCallAsync();
        await first.WaitForConnectedAsync().WithTimeout();
        SipDialogId id = replaced.SipSession.Dialog!.Id;

        SipAudioCall second = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000") with
        {
            Headers = new Dictionary<string, string> { [SipHeaderNames.Replaces] = new SipReplaces(id.CallId, id.LocalTag, id.RemoteTag!).ToString() }
        });
        SipAudioCall replacing = await callee.NextSipCallAsync();
        await second.WaitForConnectedAsync().WithTimeout();
        Assert.Same(replaced, replacing.Info.Replaces);

        await ClosedAsync(replaced);
        Assert.Equal(AudioCallEnd.Transferred, replaced.End);
        await ClosedAsync(first);
        Assert.Equal(AudioCallEnd.RemoteHungUp, first.End);
        Assert.Equal(AudioCallState.Connected, replacing.State);
        await second.HangUpAsync();
        await ClosedAsync(replacing);
    }

    [Fact]
    public async Task IncomingReplaces_UnknownDialog481_EarlyOnlyOnAConfirmedDialog486()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [LoopbackInbound()] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });

        SipAudioCall unknown = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000") with
        {
            Headers = new Dictionary<string, string> { [SipHeaderNames.Replaces] = "no-such-call;to-tag=a;from-tag=b" }
        });
        Assert.Equal(AudioCallFailure.Unreachable, await OutcomeAsync(unknown));
        Assert.Equal(481, unknown.Termination?.StatusCode);

        SipAudioCall first = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        SipAudioCall confirmed = await callee.NextSipCallAsync();
        await first.WaitForConnectedAsync().WithTimeout();
        SipDialogId id = confirmed.SipSession.Dialog!.Id;
        SipAudioCall earlyOnly = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000") with
        {
            Headers = new Dictionary<string, string> { [SipHeaderNames.Replaces] = new SipReplaces(id.CallId, id.LocalTag, id.RemoteTag!, EarlyOnly: true).ToString() }
        });
        Assert.Equal(AudioCallFailure.RemoteBusy, await OutcomeAsync(earlyOnly));
        Assert.Equal(486, earlyOnly.Termination?.StatusCode);
        Assert.Equal(AudioCallState.Connected, confirmed.State);
        await first.HangUpAsync();
    }
}
