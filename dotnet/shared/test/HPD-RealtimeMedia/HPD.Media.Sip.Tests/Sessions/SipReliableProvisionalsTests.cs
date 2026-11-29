#nullable enable

using System.Collections.Concurrent;
using HPD.Media.Sip.Tests.Dialogs;
using HPD.Media.Tests.Shared;

namespace HPD.Media.Sip.Tests.Sessions;

/// <summary>
/// RFC 3262 state logic: which side sends reliably, the user agent client's RSeq bookkeeping and PRACK construction, and
/// the user agent server's numbering, retransmission at T1 doubling, 64·T1 limit, PRACK matching, queueing, and 2xx hold
/// (design sections 8.8 and 13.3, "100rel").
/// </summary>
public sealed class SipReliableProvisionalsTests
{
    private static readonly SipTimerOptions Timers = new();

    [Theory]
    [InlineData(null, null, SipReliableProvisionals.WhenRequired, SipReliableProvisionalMode.Unreliable)]
    [InlineData("100rel", null, SipReliableProvisionals.WhenRequired, SipReliableProvisionalMode.Unreliable)]
    [InlineData("100rel", null, SipReliableProvisionals.WhenSupported, SipReliableProvisionalMode.Reliable)]
    [InlineData(null, "100rel", SipReliableProvisionals.WhenRequired, SipReliableProvisionalMode.Reliable)]
    [InlineData(null, "100rel", SipReliableProvisionals.WhenSupported, SipReliableProvisionalMode.Reliable)]
    [InlineData(null, "100rel", SipReliableProvisionals.Never, SipReliableProvisionalMode.Reject)]
    [InlineData("100rel", null, SipReliableProvisionals.Never, SipReliableProvisionalMode.Unreliable)]
    [InlineData("timer, 100REL", null, SipReliableProvisionals.WhenSupported, SipReliableProvisionalMode.Reliable)]
    [InlineData(null, null, SipReliableProvisionals.WhenSupported, SipReliableProvisionalMode.Unreliable)]
    public void DecideUas_FollowsTheInviteAndThePolicy(string? supported, string? require, SipReliableProvisionals policy, object expected)
    {
        string extra = (supported is null ? string.Empty : "Supported: " + supported + "\n") + (require is null ? string.Empty : "Require: " + require + "\n");
        SipRequest invite = DialogMessages.ParseRequest(
            "INVITE sip:bob@biloxi.com SIP/2.0\n" +
            "Via: SIP/2.0/UDP pc33.atlanta.com;branch=z9hG4bK776asdhds\n" +
            "Max-Forwards: 70\nTo: <sip:bob@biloxi.com>\nFrom: <sip:alice@atlanta.com>;tag=1\n" +
            "Call-ID: c1@atlanta.com\nCSeq: 1 INVITE\nContact: <sip:alice@pc33.atlanta.com>\n" + extra +
            "Content-Length: 0\n\n");

        Assert.Equal(expected, (object)SipReliableProvisionalRules.DecideUas(invite, policy));
    }

    [Fact]
    public void Advertise_AddsSupportedOnce()
    {
        SipRequest invite = DialogMessages.OutgoingInvite();
        invite.Headers.Add(SipHeaderNames.Supported, "timer");
        SipReliableProvisionalRules.Advertise(invite);
        SipReliableProvisionalRules.Advertise(invite);

        Assert.True(SipReliableProvisionalRules.PeerSupports(invite));
        Assert.Equal(["timer", "100rel"], invite.Headers.GetAll(SipHeaderNames.Supported));
    }

    [Fact]
    public void MarkReliable_AddsRequireAndRSeq_AndRefuses100()
    {
        SipResponse response = SipResponse.Create(DialogMessages.IncomingInvite(), 183);
        SipReliableProvisionalRules.MarkReliable(response, 4321);

        Assert.Equal("100rel", response.Headers.Get(SipHeaderNames.Require));
        Assert.Equal("4321", response.Headers.Get(SipHeaderNames.RSeq));
        Assert.Throws<ArgumentException>(() => SipReliableProvisionalRules.MarkReliable(SipResponse.Create(DialogMessages.IncomingInvite(), 100), 1));
        Assert.Throws<ArgumentException>(() => SipReliableProvisionalRules.MarkReliable(SipResponse.Create(DialogMessages.IncomingInvite(), 200), 1));
    }

    [Fact]
    public void InitialRSeq_IsInTheRfcRange()
    {
        for (int i = 0; i < 1000; i++)
        {
            uint rseq = SipReliableProvisionalRules.CreateInitialRSeq();
            Assert.InRange(rseq, 1u, (uint)int.MaxValue);
        }
    }

    [Fact]
    public void Receiver_AcknowledgesInOrder_DiscardsRetransmissionsAndGaps()
    {
        // RFC 3262 section 4; pjua/sip_100rel.c:302-321.
        var receiver = new SipReliableProvisionalReceiver();
        SipRequest invite = DialogMessages.OutgoingInvite();

        Assert.Equal(SipReliableProvisionalCheck.Acknowledge, receiver.Check(Reliable(invite, 180, "b1", 10), out uint rseq));
        Assert.Equal(10u, rseq);
        Assert.Equal(SipReliableProvisionalCheck.Retransmission, receiver.Check(Reliable(invite, 180, "b1", 10), out _));
        Assert.Equal(SipReliableProvisionalCheck.OutOfOrder, receiver.Check(Reliable(invite, 183, "b1", 12), out _));
        Assert.Equal(SipReliableProvisionalCheck.Acknowledge, receiver.Check(Reliable(invite, 183, "b1", 11), out rseq));
        Assert.Equal(11u, rseq);

        // The gap's response is accepted when the UAS retransmits it after the missing one was acknowledged.
        Assert.Equal(SipReliableProvisionalCheck.Acknowledge, receiver.Check(Reliable(invite, 183, "b1", 12), out rseq));
        Assert.Equal(12u, rseq);
        Assert.Equal(SipReliableProvisionalCheck.Retransmission, receiver.Check(Reliable(invite, 180, "b1", 11), out _));
        Assert.Equal(12u, receiver.LastRSeq("b1", invite.CSeq.Number));
    }

    [Fact]
    public void Receiver_KeepsOneSequencePerFork_AndRestartsOnANewInvite()
    {
        var receiver = new SipReliableProvisionalReceiver();
        SipRequest invite = DialogMessages.OutgoingInvite(cseq: 101);
        Assert.Equal(SipReliableProvisionalCheck.Acknowledge, receiver.Check(Reliable(invite, 180, "fork-a", 500), out _));
        Assert.Equal(SipReliableProvisionalCheck.Acknowledge, receiver.Check(Reliable(invite, 180, "fork-b", 7), out _));
        Assert.Equal(SipReliableProvisionalCheck.Acknowledge, receiver.Check(Reliable(invite, 183, "fork-a", 501), out _));

        // A digest or session retry (CSeq + 1) starts a new RSeq space even with a lower value (pjua/sip_100rel.c:302-306).
        SipRequest retry = DialogMessages.OutgoingInvite(cseq: 102);
        Assert.Equal(SipReliableProvisionalCheck.Acknowledge, receiver.Check(Reliable(retry, 180, "fork-a", 3), out uint rseq));
        Assert.Equal(3u, rseq);

        receiver.Reset();
        Assert.Null(receiver.LastRSeq("fork-b", 101));
    }

    [Fact]
    public void Receiver_IgnoresNonReliableAndInvalidResponses()
    {
        var receiver = new SipReliableProvisionalReceiver();
        SipRequest invite = DialogMessages.OutgoingInvite();

        // 100 with Require: 100rel is not reliable (RFC 3262 section 4).
        Assert.Equal(SipReliableProvisionalCheck.NotReliable, receiver.Check(Response(invite, 100, null, "Require: 100rel\nRSeq: 1"), out _));
        Assert.Equal(SipReliableProvisionalCheck.NotReliable, receiver.Check(Response(invite, 180, "b", "RSeq: 1"), out _));
        Assert.Equal(SipReliableProvisionalCheck.NotReliable, receiver.Check(Response(invite, 200, "b", "Require: 100rel\nRSeq: 1"), out _));
        Assert.Equal(SipReliableProvisionalCheck.Invalid, receiver.Check(Response(invite, 180, "b", "Require: 100rel"), out _));
        Assert.Equal(SipReliableProvisionalCheck.Invalid, receiver.Check(Response(invite, 180, "b", "Require: 100rel\nRSeq: 0"), out _));
        Assert.Equal(SipReliableProvisionalCheck.Invalid, receiver.Check(Response(invite, 180, null, "Require: 100rel\nRSeq: 5"), out _));
    }

    [Fact]
    public async Task CreatePrack_IsInTheForksDialogWithRAck()
    {
        var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.OutgoingInvite(cseq: 314);
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());
        SipResponse provisional = Response(invite, 183, "fork-b", "Require: 100rel\nRSeq: 77\nContact: <sip:bob@192.0.2.99:5070>");
        SipRequest prack = await DialogTestHelpers.OnExecutorAsync(set.Executor, () =>
        {
            SipDialogResponseResult result = set.ProcessResponse(provisional);
            return SipReliableProvisionalRules.CreatePrack(result.Dialog!, provisional, 77);
        });

        Assert.Equal(SipMethod.Prack, prack.Method);
        Assert.Equal("77 314 INVITE", prack.Headers.Get(SipHeaderNames.RAck));
        Assert.Equal("sip:bob@192.0.2.99:5070", prack.RequestUri.ToString());
        Assert.Equal("fork-b", prack.To.Tag);
        Assert.Equal(invite.CallId, prack.CallId);
        Assert.Equal(SipMethod.Prack, prack.CSeq.Method);
        Assert.True(prack.CSeq.Number > 314);
        await set.DisposeAsync();
        await layer.DisposeAsync();
    }

    [Fact]
    public async Task Sender_RetransmitsAtT1Doubling_UntilTimeoutAt64T1()
    {
        // RFC 3262 section 3: T1, doubling without the T2 cap; 5xx after 64·T1 (re/sipsess/reply.c:49-92).
        await using var harness = new SenderHarness(initialRSeq: 1000);
        SipReliableProvisional entry = await harness.SendAsync(183, body: false);
        Assert.Equal(1000u, entry.RSeq);
        Assert.Single(harness.FirstSends);

        double[] expected = [0.5, 1.5, 3.5, 7.5, 15.5, 31.5];
        foreach (double at in expected)
        {
            await harness.AdvanceToAsync(TimeSpan.FromSeconds(at) - TimeSpan.FromMilliseconds(1));
            int before = harness.Resends.Count;
            await harness.AdvanceToAsync(TimeSpan.FromSeconds(at));
            Assert.Equal(before + 1, harness.Resends.Count);
        }

        Assert.False(entry.IsCompleted);
        await harness.AdvanceToAsync(TimeSpan.FromSeconds(32));
        Assert.Equal(SipReliableProvisionalResult.TimedOut, await entry.Completion.WithTimeout());
        Assert.Single(harness.TimedOut);
        Assert.Equal(6, harness.Resends.Count);

        await harness.AdvanceToAsync(TimeSpan.FromSeconds(100));
        Assert.Equal(6, harness.Resends.Count);
    }

    [Fact]
    public async Task Sender_MatchesPrackByRAck()
    {
        // RFC 3262 section 3; pjua/sip_100rel.c:497-519.
        await using var harness = new SenderHarness(initialRSeq: 50);
        SipReliableProvisional entry = await harness.SendAsync(180, body: false);

        Assert.Equal(400, await harness.PrackAsync(null));
        Assert.Equal(400, await harness.PrackAsync("garbage"));
        Assert.Equal(481, await harness.PrackAsync("51 314159 INVITE"));
        Assert.Equal(481, await harness.PrackAsync("50 314158 INVITE"));
        Assert.Equal(481, await harness.PrackAsync("50 314159 UPDATE"));
        Assert.False(entry.IsCompleted);

        Assert.Equal(200, await harness.PrackAsync("50 314159 INVITE"));
        Assert.Equal(SipReliableProvisionalResult.Acknowledged, await entry.Completion.WithTimeout());

        // Already acknowledged: no longer an unacknowledged response (RFC 3262 section 3: 481).
        Assert.Equal(481, await harness.PrackAsync("50 314159 INVITE"));
        await harness.AdvanceToAsync(TimeSpan.FromSeconds(10));
        Assert.Empty(harness.Resends);
    }

    [Fact]
    public async Task Sender_QueuesLaterResponses_UntilThePreviousIsAcknowledged()
    {
        // RFC 3262 section 3: one unacknowledged reliable provisional at a time, RSeq + 1 each.
        await using var harness = new SenderHarness(initialRSeq: 7);
        SipReliableProvisional first = await harness.SendAsync(180, body: false);
        SipReliableProvisional second = await harness.SendAsync(183, body: true);
        Assert.Equal(8u, second.RSeq);
        Assert.Single(harness.FirstSends);
        Assert.False(second.Sent.IsCompleted);

        Assert.Equal(481, await harness.PrackAsync("8 314159 INVITE"));
        Assert.Equal(200, await harness.PrackAsync("7 314159 INVITE"));
        await harness.FlushAsync();
        Assert.Equal(2, harness.FirstSends.Count);
        Assert.Equal("8", harness.FirstSends[1].Headers.Get(SipHeaderNames.RSeq));
        await second.Sent.WithTimeout();
        Assert.Equal(SipReliableProvisionalResult.Acknowledged, await first.Completion.WithTimeout());
        Assert.Equal(200, await harness.PrackAsync("8 314159 INVITE"));
    }

    [Fact]
    public async Task Sender_HoldsThe2xxForAProvisionalWithBody()
    {
        // RFC 3262 sections 3 and 5; pjua/sip_100rel.c:787-802.
        await using var harness = new SenderHarness(initialRSeq: 1);
        await harness.SendAsync(183, body: true);
        Task<bool> wait = await harness.OnExecutor(() => harness.Sender.WaitForBodyAcknowledgementsAsync());
        Assert.False(wait.IsCompleted);

        Assert.Equal(200, await harness.PrackAsync("1 314159 INVITE"));
        Assert.True(await wait.WithTimeout());
    }

    [Fact]
    public async Task Sender_DoesNotHoldThe2xxForAProvisionalWithoutBody()
    {
        await using var harness = new SenderHarness(initialRSeq: 1);
        await harness.SendAsync(180, body: false);
        Task<bool> wait = await harness.OnExecutor(() => harness.Sender.WaitForBodyAcknowledgementsAsync());
        Assert.True(await wait.WithTimeout());
    }

    [Fact]
    public async Task Sender_HoldReportsFailure_WhenTheProvisionalTimesOut()
    {
        await using var harness = new SenderHarness(initialRSeq: 1);
        await harness.SendAsync(183, body: true);
        Task<bool> wait = await harness.OnExecutor(() => harness.Sender.WaitForBodyAcknowledgementsAsync());
        foreach (double at in new[] { 0.5, 1.5, 3.5, 7.5, 15.5, 31.5, 32 })
        {
            await harness.AdvanceToAsync(TimeSpan.FromSeconds(at));
        }

        Assert.False(await wait.WithTimeout());
        Assert.Single(harness.TimedOut);
    }

    [Fact]
    public async Task Sender_AfterTheFinalResponse_StopsRetransmitting_AbandonsQueued_AndStillAnswersPrack()
    {
        // RFC 3262 section 3: no new reliable provisional after a final; PRACKs for outstanding ones are still processed.
        await using var harness = new SenderHarness(initialRSeq: 20);
        SipReliableProvisional first = await harness.SendAsync(180, body: false);
        SipReliableProvisional queued = await harness.SendAsync(183, body: false);
        await harness.OnExecutor(() =>
        {
            harness.Sender.OnFinalResponseSent();
            return 0;
        });

        Assert.Equal(SipReliableProvisionalResult.Abandoned, await queued.Completion.WithTimeout());
        await harness.AdvanceToAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(harness.Resends);
        Assert.Equal(200, await harness.PrackAsync("20 314159 INVITE"));
        Assert.Equal(SipReliableProvisionalResult.Acknowledged, await first.Completion.WithTimeout());
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.SendAsync(183, body: false));
    }

    [Fact]
    public async Task Sender_AbandonsAResponseTheTransactionRefuses()
    {
        await using var harness = new SenderHarness(initialRSeq: 1) { FailSends = true };
        await Assert.ThrowsAsync<InvalidOperationException>(() => harness.SendAsync(180, body: false));
        await harness.AdvanceToAsync(TimeSpan.FromSeconds(5));
        Assert.Empty(harness.Resends);
        Assert.False(await harness.OnExecutor(() => harness.Sender.HasPending));
    }

    private static SipResponse Reliable(SipRequest invite, int status, string tag, uint rseq) =>
        Response(invite, status, tag, "Require: 100rel\nRSeq: " + rseq);

    internal static SipResponse Response(SipRequest invite, int status, string? toTag, string extra)
    {
        string text =
            $"SIP/2.0 {status} {SipStatusCodes.GetReasonPhrase(status)}\n" +
            "Via: SIP/2.0/UDP pc33.atlanta.com;branch=z9hG4bKnashds8\n" +
            $"From: {invite.From}\n" +
            (toTag is null ? $"To: {invite.To}\n" : $"To: {invite.To.WithTag(toTag)}\n") +
            $"Call-ID: {invite.CallId}\n" +
            $"CSeq: {invite.CSeq}\n" +
            (extra.Length == 0 ? string.Empty : extra + "\n") +
            "Content-Length: 0\n\n";
        return DialogMessages.ParseResponse(text);
    }

    /// <summary>A sender on a real executor and a manual clock; sends are recorded.</summary>
    private sealed class SenderHarness : IAsyncDisposable
    {
        private readonly ManualTimeProvider time = new(DateTimeOffset.UnixEpoch);
        private readonly SipSerialExecutor executor;
        private readonly SipRequest invite = DialogMessages.IncomingInvite();
        private TimeSpan elapsed;

        public SenderHarness(uint initialRSeq)
        {
            executor = new SipSerialExecutor(64, time);
            Sender = new SipReliableProvisionalSender(
                executor,
                time,
                Timers,
                invite,
                (response, _) =>
                {
                    if (FailSends)
                    {
                        throw new InvalidOperationException("A final response was already sent.");
                    }

                    FirstSends.Add(response);
                    return ValueTask.CompletedTask;
                },
                (response, _) =>
                {
                    Resends.Enqueue(response);
                    return ValueTask.CompletedTask;
                },
                (entry, _) =>
                {
                    TimedOut.Add(entry);
                    return ValueTask.CompletedTask;
                },
                initialRSeq);
        }

        public SipReliableProvisionalSender Sender { get; }

        public bool FailSends { get; init; }

        public List<SipResponse> FirstSends { get; } = [];

        public ConcurrentQueue<SipResponse> Resends { get; } = new();

        public List<SipReliableProvisional> TimedOut { get; } = [];

        public async Task<SipReliableProvisional> SendAsync(int status, bool body)
        {
            SipResponse response = SipResponse.Create(invite, status);
            response.Headers.Set(SipHeaderNames.To, response.To.WithTag("uas").ToString());
            if (body)
            {
                response.SetBody(SipBody.Sdp("v=0\r\n"));
            }

            return await executor.InvokeAsync(token => Sender.SendAsync(response, token)).WithTimeout();
        }

        public Task<T> OnExecutor<T>(Func<T> func) => DialogTestHelpers.OnExecutorAsync(executor, func);

        public async Task<int> PrackAsync(string? rack)
        {
            SipRequest prack = DialogMessages.IncomingInDialog("PRACK", 314160, localTag: "uas", extra: rack is null ? null : "RAck: " + rack);
            return await OnExecutor(() => Sender.OnPrack(prack, out _));
        }

        public Task FlushAsync() => DialogTestHelpers.FlushAsync(executor);

        public async Task AdvanceToAsync(TimeSpan target)
        {
            await FlushAsync();
            if (target > elapsed)
            {
                time.Advance(target - elapsed);
                elapsed = target;
            }

            await FlushAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await executor.InvokeAsync(_ =>
            {
                Sender.Dispose();
                return ValueTask.CompletedTask;
            });
            await executor.DisposeAsync();
        }
    }
}
