#nullable enable

using System.Net;
using HPD.Media.Sip.Tests.Transport;
using static HPD.Media.Sip.Tests.Transactions.TransactionHarness;

namespace HPD.Media.Sip.Tests.Transactions;

/// <summary>
/// Client and server transaction layers talking through the loop transport with loss, duplication, and reordering (design
/// 13.2 and risk 2): every transaction ends with the final response the server chose, every request reaches the server's
/// transaction user exactly once, and both layers end with empty tables and no armed timers.
/// </summary>
public sealed class SipTransactionStressTests
{
    [Fact]
    public void TenThousandTransactionsUnderLossDuplicationAndReorderAllTerminateWithoutLeaks()
    {
        Run(count: 10_000, seed: 20261129, exact: true, new SipLoopImpairment(LossRate: 0.1, DuplicateRate: 0.1, ReorderRate: 0.1, Latency: TimeSpan.FromMilliseconds(5), ReorderDelay: TimeSpan.FromMilliseconds(40)));
    }

    [Theory]
    [InlineData(1, 0.3, 0.0, 0.0)]
    [InlineData(2, 0.0, 0.5, 0.0)]
    [InlineData(3, 0.0, 0.0, 0.5)]
    [InlineData(4, 0.25, 0.25, 0.25)]
    public void HeavyImpairmentsStillCompleteEveryTransaction(int seed, double loss, double duplicate, double reorder)
    {
        // Under 30% loss a non-INVITE answered 100 first is retransmitted only every T2 and can rightly time out (408).
        Run(count: 300, seed, exact: false, new SipLoopImpairment(loss, duplicate, reorder, TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(120)));
    }

    private static void Run(int count, int seed, bool exact, SipLoopImpairment impairment)
    {
        var harness = new TransactionHarness(seed);
        harness.Network.Impairment = impairment;
        var random = new Random(seed);
        var server = new SessionLikeServer(harness.Clock);
        var client = new AckingClient();
        SipTransactionLayer bob = harness.Layer(Bob, server, protocols: [SipTransportProtocol.Udp]);
        SipTransactionLayer alice = harness.Layer(Alice, client, protocols: [SipTransportProtocol.Udp]);
        client.Layer = alice;
        server.Layer = bob;

        var expected = new Dictionary<string, int>(count);
        var transactions = new List<(string CallId, ISipClientTransaction Transaction)>(count);
        var pendingInvites = new List<(SipRequest Request, ISipClientTransaction Transaction)>();
        int launched = 0;
        while (launched < count || pendingInvites.Count > 0 || harness.Clock.Elapsed < TimeSpan.FromSeconds(20))
        {
            for (int i = 0; i < 20 && launched < count; i++, launched++)
            {
                string callId = "stress-" + launched.ToString(System.Globalization.CultureInfo.InvariantCulture);
                int kind = random.Next(10);
                SipMethod method = kind < 6 ? SipMethod.Invite : kind < 8 ? SipMethod.Options : SipMethod.Message;
                int status = method == SipMethod.Invite ? (kind < 4 ? 200 : 486) : (kind == 8 ? 200 : 202);
                int delayMs = random.Next(3) == 0 ? random.Next(50, 400) : 0;
                server.Plan[callId] = (status, delayMs);
                expected[callId] = status;
                SipRequest request = Request(method, callId: callId);
                ISipClientTransaction transaction = alice.SendRequest(request, null);
                transactions.Add((callId, transaction));
                if (method == SipMethod.Invite && status == 200)
                {
                    pendingInvites.Add((request, transaction));
                }
            }

            harness.Clock.Advance(TimeSpan.FromMilliseconds(20));

            // The session layer's job above the transaction: acknowledge every 2xx received (RFC 3261 section 13.2.2.4).
            for (int i = pendingInvites.Count - 1; i >= 0; i--)
            {
                (SipRequest request, ISipClientTransaction transaction) = pendingInvites[i];
                foreach (SipResponse response in Drain(transaction))
                {
                    if (response.IsSuccess)
                    {
                        client.Acknowledge(request, response);
                    }
                }

                if (transaction.State == SipClientTransactionState.Terminated)
                {
                    pendingInvites.RemoveAt(i);
                }
            }
        }

        harness.Clock.Advance(TimeSpan.FromSeconds(120));
        int timeouts = 0;

        foreach ((string callId, ISipClientTransaction transaction) in transactions)
        {
            Assert.True(transaction.FinalResponse.IsCompleted, $"{callId} has no final response.");
            int status = transaction.FinalResponse.Result.StatusCode;
            if (status != expected[callId])
            {
                Assert.False(exact, $"{callId} {transaction.Request.Method}: expected {expected[callId]}, got {status}.");
                Assert.Equal(408, status);
                timeouts++;
            }

            Assert.Equal(SipClientTransactionState.Terminated, transaction.State);
        }

        Assert.True(timeouts <= count / 20, $"{timeouts} timeouts");
        Assert.Equal(server.Delivered.Count, server.Delivered.Distinct().Count());   // never delivered twice
        Assert.True(exact ? server.Delivered.Count == count : server.Delivered.Count >= count - timeouts);
        Assert.True(alice.TablesEmpty, $"client tables: {alice.TableSizes}");
        Assert.True(bob.TablesEmpty, $"server tables: {bob.TableSizes}");
        Assert.Equal(0, harness.Clock.ArmedTimers);
        Assert.Empty(server.Failures);
        if (impairment.LossRate > 0)
        {
            Assert.True(alice.Statistics.RetransmissionsSent > 0);
        }

        if (impairment.DuplicateRate > 0)
        {
            Assert.True(bob.Statistics.RetransmissionsAbsorbed > 0);
        }
    }

    /// <summary>
    /// Answers each request as planned (optionally after a provisional and a delay) and, like the session layer, retransmits
    /// a 2xx at T1 doubling to T2 until its ACK arrives (RFC 3261 section 13.3.1.4; decision 16).
    /// </summary>
    private sealed class SessionLikeServer(TransactionClock clock) : ISipTransactionUser
    {
        private readonly HashSet<ISipServerTransaction> acked = [];

        public SipTransactionLayer? Layer { get; set; }

        public Dictionary<string, (int Status, int DelayMs)> Plan { get; } = [];

        public List<string> Delivered { get; } = [];

        public List<SipServerTransactionFailure> Failures { get; } = [];

        public void OnRequest(ISipServerTransaction transaction)
        {
            string callId = transaction.Request.CallId;
            Delivered.Add(callId);
            (int status, int delay) = Plan[callId];
            if (delay == 0)
            {
                Answer(transaction, status);
                return;
            }

            Respond(transaction, transaction.Request.Method == SipMethod.Invite ? 180 : 100);
            ITimer? timer = null;
            timer = clock.CreateTimer(
                _ =>
                {
                    timer!.Dispose();
                    Answer(transaction, status);
                },
                null,
                TimeSpan.FromMilliseconds(delay),
                Timeout.InfiniteTimeSpan);
        }

        public bool OnAck(SipRequest ack, ISipServerTransaction? inviteTransaction)
        {
            if (inviteTransaction is not null)
            {
                acked.Add(inviteTransaction);
            }

            return true;
        }

        public bool OnUnmatchedResponse(SipResponse response) => false;

        public void OnServerTransactionFailed(ISipServerTransaction transaction, SipServerTransactionFailure failure) => Failures.Add(failure);

        private void Answer(ISipServerTransaction transaction, int status)
        {
            Respond(transaction, status);
            if (status != 200 || transaction.Request.Method != SipMethod.Invite)
            {
                return;
            }

            TimeSpan interval = TimeSpan.FromMilliseconds(500);
            TimeSpan elapsed = TimeSpan.Zero;
            ITimer? timer = null;
            timer = clock.CreateTimer(
                _ =>
                {
                    elapsed += interval;
                    if (acked.Contains(transaction) || elapsed >= TimeSpan.FromSeconds(32) || transaction.State != SipServerTransactionState.Accepted)
                    {
                        timer!.Dispose();
                        return;
                    }

                    transaction.ResendFinalResponseAsync(default).AsTask().GetAwaiter().GetResult();
                    interval = interval * 2 < TimeSpan.FromSeconds(4) ? interval * 2 : TimeSpan.FromSeconds(4);
                    timer!.Change(interval, Timeout.InfiniteTimeSpan);
                },
                null,
                interval,
                Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>Acknowledges 2xx responses, including those that arrive after Timer M (unmatched).</summary>
    private sealed class AckingClient : ISipTransactionUser
    {
        private readonly Dictionary<string, SipRequest> invites = [];

        public SipTransactionLayer? Layer { get; set; }

        public void Acknowledge(SipRequest invite, SipResponse response)
        {
            invites[invite.CallId] = invite;
            SipRequest ack = SipRequest.Create(
                SipMethod.Ack,
                invite.RequestUri,
                invite.From,
                response.To,
                invite.CallId,
                new SipCSeq(invite.CSeq.Number, SipMethod.Ack));
            Layer!.SendAckAsync(ack, null, default).AsTask().GetAwaiter().GetResult();
        }

        public void OnRequest(ISipServerTransaction transaction)
        {
        }

        public bool OnAck(SipRequest ack, ISipServerTransaction? inviteTransaction) => false;

        public bool OnUnmatchedResponse(SipResponse response)
        {
            if (response.IsSuccess && invites.TryGetValue(response.CallId, out SipRequest? invite))
            {
                Acknowledge(invite, response);
                return true;
            }

            return false;
        }

        public void OnServerTransactionFailed(ISipServerTransaction transaction, SipServerTransactionFailure failure)
        {
        }
    }
}
