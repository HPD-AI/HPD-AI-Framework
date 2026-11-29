#nullable enable

using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Ua;

/// <summary>
/// <see cref="SipIncomingInvite.Drop"/>: the INVITE gets no final response, its server transaction is removed at once, and a
/// retransmission of the same INVITE (same branch) arrives as a new request that meets the INVITE handler again.
/// </summary>
public sealed class SipIncomingInviteDropTests
{
    [Fact]
    public async Task DroppedInviteGetsNoFinalResponseAndItsRetransmissionArrivesAsANewRequest()
    {
        var clock = new ConcurrentManualTime();
        await using StackHarness harness = StackHarness.Create(time: clock);
        int seen = 0;
        var firstDropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRejected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Stack.IncomingInvite = async (invite, token) =>
        {
            if (Interlocked.Increment(ref seen) == 1)
            {
                invite.Drop();
                Assert.Throws<InvalidOperationException>(() => invite.Drop());
                await Assert.ThrowsAsync<InvalidOperationException>(async () => await invite.RejectAsync(486));
                firstDropped.TrySetResult();
                return;
            }

            await invite.RejectAsync(486);
            secondRejected.TrySetResult();
        };

        // One INVITE text, so the retransmission carries the same branch, Call-ID, and CSeq.
        string invite = StackHarness.Request("INVITE", callId: "cdrop");
        harness.SendToStack(invite);
        await harness.PumpUntilAsync(() => firstDropped.Task.IsCompleted);
        await harness.PumpUntilAsync(() => harness.Stack.Statistics.ServerTransactions == 0);

        // Well past Timer H (64·T1): a dropped transaction has no timers left, so nothing final is ever sent.
        await harness.AdvanceAsync(TimeSpan.FromSeconds(40), TimeSpan.FromMilliseconds(500));
        Assert.DoesNotContain(harness.Peer.Responses, m => m.Status >= 200 && m.Response.CallId == "cdrop");
        Assert.Equal(0, harness.Stack.Statistics.ServerTransactions);
        Assert.Equal(1, Volatile.Read(ref seen));

        // The retransmission is not absorbed by a transaction: it reaches the handler as a new INVITE.
        harness.SendToStack(invite);
        await harness.PumpUntilAsync(() => secondRejected.Task.IsCompleted);
        Assert.Equal(2, Volatile.Read(ref seen));
        await harness.PumpUntilAsync(() => harness.Peer.Responses.Any(m => m.Status == 486 && m.Response.CallId == "cdrop"));
        Assert.Single(harness.Peer.Responses, m => m.Status >= 200 && m.Response.CallId == "cdrop");
    }
}
