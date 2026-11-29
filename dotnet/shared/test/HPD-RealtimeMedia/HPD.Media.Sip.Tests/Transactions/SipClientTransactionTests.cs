#nullable enable

using System.Net;
using HPD.Media.Diagnostics;
using static HPD.Media.Sip.Tests.Transactions.TransactionHarness;

namespace HPD.Media.Sip.Tests.Transactions;

/// <summary>
/// Client transaction behavior: pjsip's UAC scenarios (<c>pjt/tsx_uac_test.c:35-74</c>, TEST2-TEST9), the ACK for a non-2xx,
/// CANCEL timing and races (decision 37), forked 2xx, and the stateless ACK for a 2xx.
/// </summary>
public sealed class SipClientTransactionTests
{
    private static (TransactionHarness Harness, SipTransactionLayer Alice, RecordingUser User, RawPeer Bob) Setup(SipTransactionLayerOptions? options = null)
    {
        var harness = new TransactionHarness();
        var user = new RecordingUser();
        SipTransactionLayer alice = harness.Layer(Alice, user, options);
        RawPeer bob = harness.Peer(Bob);
        return (harness, alice, user, bob);
    }

    [Fact]
    public void TheTopViaNamesTheRouteWithANewBranchAndRport()
    {
        (TransactionHarness harness, SipTransactionLayer alice, _, RawPeer bob) = Setup();
        ISipClientTransaction first = alice.SendRequest(Request(SipMethod.Options, callId: "v1"), null);
        ISipClientTransaction second = alice.SendRequest(Request(SipMethod.Options, callId: "v2"), null);
        harness.Clock.Advance(TimeSpan.Zero);

        SipVia via1 = bob.Received[0].Request.TopVia!;
        SipVia via2 = bob.Received[1].Request.TopVia!;
        Assert.Equal("UDP", via1.Transport);
        Assert.Equal("192.0.2.1", via1.Host);
        Assert.Equal(5060, via1.Port);
        Assert.True(via1.HasRport);
        Assert.True(via1.HasRfc3261Branch);
        Assert.Equal(33, via1.Branch!.Length);   // z9hG4bK + 128 bits in base32
        Assert.NotEqual(via1.Branch, via2.Branch);
        Assert.Equal(via1.Branch, first.Request.TopVia!.Branch);
        Assert.Equal("70", bob.Received[0].Request.Headers.Get("Max-Forwards"));
        Assert.Equal(SipTransportProtocol.Udp, second.Transport!.Protocol);
        Assert.Equal(Bob, second.Transport.RemoteEndPoint);
    }

    [Fact]
    public void UnresolvableNextHopCompletesWith503()
    {
        // pjsip UAC TEST2.
        (_, SipTransactionLayer alice, _, _) = Setup();
        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Options, "sip:bob@unknown.invalid"), null);
        Assert.Equal(503, Final(transaction).StatusCode);
        Assert.Equal(SipClientTransactionFailure.ResolutionFailed, transaction.Failure);
        Assert.Equal(SipClientTransactionState.Terminated, transaction.State);
        Assert.True(alice.TablesEmpty);
    }

    [Fact]
    public async Task DisposingWhileResolvingCompletesWithDisposed()
    {
        // pjsip UAC TEST3 (terminated while the resolver runs) and TEST5 (terminated by the user).
        (TransactionHarness harness, SipTransactionLayer alice, _, _) = Setup();
        harness.Resolver.Pending = new TaskCompletionSource<IReadOnlyList<SipTarget>>();
        ISipClientTransaction resolving = alice.SendRequest(Request(SipMethod.Options, "sip:bob@example.com"), null);
        harness.Resolver.Pending = null;
        ISipClientTransaction running = alice.SendRequest(Request(SipMethod.Invite, callId: "other"), null);
        harness.Clock.Advance(TimeSpan.FromSeconds(2));

        await alice.DisposeAsync();
        SipResponse final = await resolving.FinalResponse.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(503, final.StatusCode);
        Assert.Equal(SipClientTransactionFailure.Disposed, resolving.Failure);
        Assert.Equal(SipClientTransactionFailure.Disposed, running.Failure);
        Assert.Equal(SipClientTransactionState.Terminated, running.State);
        // The resolver's cancellation completes on the thread pool; the transaction leaves the tables right after its final.
        Assert.True(SpinWait.SpinUntil(() => alice.TablesEmpty, TimeSpan.FromSeconds(5)), alice.TableSizes.ToString());
        Assert.Equal(0, harness.Clock.ArmedTimers);
        Assert.Throws<ObjectDisposedException>(() => alice.SendRequest(Request(SipMethod.Options), null));
    }

    [Fact]
    public void TransportFailureAfterRetransmissionsCompletesWith503()
    {
        // pjsip UAC TEST4.
        (TransactionHarness harness, SipTransactionLayer alice, _, _) = Setup();
        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Options), null);
        harness.Clock.Advance(TimeSpan.FromSeconds(1.6));
        harness.Network.FailSendsTo(Bob);
        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(503, Final(transaction).StatusCode);
        Assert.Equal(SipClientTransactionFailure.TransportError, transaction.Failure);
        Assert.Single(harness.Resolver.Failures);
        Assert.True(alice.TablesEmpty);
    }

    [Fact]
    public void ProvisionalsThenFinalReachTheReaderInOrder()
    {
        // pjsip UAC TEST7 and TEST9.
        (TransactionHarness harness, SipTransactionLayer alice, _, RawPeer bob) = Setup();
        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Invite), null);
        harness.Clock.Advance(TimeSpan.Zero);
        RawReceived invite = bob.Received[0];
        bob.Reply(invite, RawPeer.Respond(invite, 100, toTag: null));
        bob.Reply(invite, RawPeer.Respond(invite, 180));
        bob.Reply(invite, RawPeer.Respond(invite, 183));
        harness.Clock.Advance(TimeSpan.FromSeconds(40));
        Assert.Equal(SipClientTransactionState.Proceeding, transaction.State);   // no Timer B after a provisional
        Assert.Single(harness.Sent(Alice, "INVITE "));
        bob.Reply(invite, RawPeer.Respond(invite, 404));
        harness.Clock.Advance(TimeSpan.Zero);

        Assert.Equal([100, 180, 183, 404], Drain(transaction).Select(r => r.StatusCode));
    }

    [Fact]
    public void TheAckForANon2xxFollowsRfc3261Section17113()
    {
        // pjsip UAC TEST8: the peer receives the ACK.
        (TransactionHarness harness, SipTransactionLayer alice, _, RawPeer bob) = Setup();
        SipRequest request = Request(SipMethod.Invite);
        request.Headers.Add("Route", "<sip:192.0.2.2;lr>");
        request.Headers.Add("Authorization", "Digest username=\"alice\"");
        request.SetBody(SipBody.Sdp("v=0\r\n"));
        alice.SendRequest(request, null);
        harness.Clock.Advance(TimeSpan.Zero);
        RawReceived invite = bob.Received[0];
        bob.Reply(invite, RawPeer.Respond(invite, 488, "busy-tag"));
        harness.Clock.Advance(TimeSpan.Zero);

        SipRequest ack = Assert.Single(bob.Requests("ACK")).Request;
        Assert.Equal(invite.Request.RequestUri, ack.RequestUri);
        Assert.Equal(invite.Request.TopVia!.ToString(), ack.TopVia!.ToString());
        Assert.Single(ack.Via);
        Assert.Equal("busy-tag", ack.To.Tag);
        Assert.Equal(invite.Request.From.ToString(), ack.From.ToString());
        Assert.Equal(invite.Request.CallId, ack.CallId);
        Assert.Equal(new SipCSeq(1, SipMethod.Ack), ack.CSeq);
        Assert.Equal("<sip:192.0.2.2;lr>", ack.Headers.Get("Route"));
        Assert.Equal(70, ack.MaxForwards);
        Assert.False(ack.Headers.Contains("Authorization"));
        Assert.True(ack.Body.IsEmpty);
    }

    [Fact]
    public void CancelIsHeldUntilAProvisionalArrives()
    {
        (TransactionHarness harness, SipTransactionLayer alice, _, RawPeer bob) = Setup();
        SipRequest request = Request(SipMethod.Invite);
        request.Headers.Add("Route", "<sip:192.0.2.2;lr>");
        request.Headers.Add("Proxy-Authorization", "Digest username=\"alice\"");
        ISipClientTransaction transaction = alice.SendRequest(request, null);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        transaction.CancelAsync(new SipReason("Q.850", 16, "Normal call clearing")).AsTask().GetAwaiter().GetResult();
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(bob.Requests("CANCEL"));

        RawReceived invite = bob.Received[0];
        bob.Reply(invite, RawPeer.Respond(invite, 180));
        harness.Clock.Advance(TimeSpan.Zero);

        SipRequest cancel = Assert.Single(bob.Requests("CANCEL")).Request;
        Assert.Equal(invite.Request.TopVia!.Branch, cancel.TopVia!.Branch);
        Assert.Equal(new SipCSeq(1, SipMethod.Cancel), cancel.CSeq);
        Assert.Null(cancel.To.Tag);
        Assert.Equal(invite.Request.RequestUri, cancel.RequestUri);
        Assert.Equal("<sip:192.0.2.2;lr>", cancel.Headers.Get("Route"));
        Assert.Contains("cause=16", cancel.Headers.Get("Reason"));
        Assert.False(cancel.Headers.Contains("Proxy-Authorization"));   // never authenticated (decision 37)

        RawReceived cancelReceived = bob.Requests("CANCEL").Single();
        bob.Reply(cancelReceived, RawPeer.Respond(cancelReceived, 200, toTag: null));
        bob.Reply(invite, RawPeer.Respond(invite, 487));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(487, Final(transaction).StatusCode);
        Assert.Single(bob.Requests("ACK"));
        harness.Clock.Advance(TimeSpan.FromSeconds(40));
        Assert.True(alice.TablesEmpty);
    }

    [Fact]
    public void CancelOverUdpIsRetransmittedLikeAnyNonInvite()
    {
        (TransactionHarness harness, SipTransactionLayer alice, _, RawPeer bob) = Setup();
        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Invite), null);
        harness.Clock.Advance(TimeSpan.Zero);
        bob.Reply(bob.Received[0], RawPeer.Respond(bob.Received[0], 180));
        harness.Clock.Advance(TimeSpan.Zero);
        transaction.CancelAsync(null).AsTask().GetAwaiter().GetResult();
        harness.Clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal([0, 0.5, 1.5], Instants(harness.Sent(Alice, "CANCEL ")));
        Assert.DoesNotContain("Reason:", bob.Requests("CANCEL").First().Text);
    }

    [Fact]
    public void WithoutAFinalAfterTheCancelTheInviteEndsAfter64T1()
    {
        // RFC 3261 section 9.1; decision 37.
        (TransactionHarness harness, SipTransactionLayer alice, _, RawPeer bob) = Setup();
        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Invite), null);
        harness.Clock.Advance(TimeSpan.Zero);
        bob.Reply(bob.Received[0], RawPeer.Respond(bob.Received[0], 180));
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(10));
        transaction.CancelAsync(null).AsTask().GetAwaiter().GetResult();
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(41.999));
        Assert.False(transaction.FinalResponse.IsCompleted);
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(42));
        Assert.Equal(408, Final(transaction).StatusCode);
        Assert.Equal(SipClientTransactionFailure.Timeout, transaction.Failure);
        harness.Clock.Advance(TimeSpan.FromSeconds(40));
        Assert.True(alice.TablesEmpty);
    }

    [Fact]
    public void CancelAfterTheFinalSendsNothing()
    {
        (TransactionHarness harness, SipTransactionLayer alice, _, RawPeer bob) = Setup();
        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Invite), null);
        harness.Clock.Advance(TimeSpan.Zero);
        bob.Reply(bob.Received[0], RawPeer.Respond(bob.Received[0], 200));
        harness.Clock.Advance(TimeSpan.Zero);
        transaction.CancelAsync(null).AsTask().GetAwaiter().GetResult();
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(bob.Requests("CANCEL"));
    }

    [Fact]
    public void AFinalArrivingWhileACancelIsHeldCancelsNothing()
    {
        (TransactionHarness harness, SipTransactionLayer alice, _, RawPeer bob) = Setup();
        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Invite), null);
        harness.Clock.Advance(TimeSpan.Zero);
        transaction.CancelAsync(null).AsTask().GetAwaiter().GetResult();
        bob.Reply(bob.Received[0], RawPeer.Respond(bob.Received[0], 200));
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(bob.Requests("CANCEL"));
        Assert.Equal(200, Final(transaction).StatusCode);   // the session layer ACKs and BYEs a 2xx after CANCEL
    }

    [Fact]
    public void OnlyAnInviteCanBeCancelled()
    {
        (_, SipTransactionLayer alice, _, _) = Setup();
        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Options), null);
        Assert.Throws<InvalidOperationException>(() => transaction.CancelAsync(null).AsTask().GetAwaiter().GetResult());
    }

    [Fact]
    public void ResponsesWithMoreThanOneViaAreDropped()
    {
        // RFC 3261 section 18.1.2; RFC 4475 3.3.10 (bcast).
        (TransactionHarness harness, SipTransactionLayer alice, RecordingUser user, RawPeer bob) = Setup();
        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Options), null);
        harness.Clock.Advance(TimeSpan.Zero);
        RawReceived request = bob.Received[0];
        string twoVias = RawPeer.Respond(request, 200).Replace("Via: ", "Via: SIP/2.0/UDP 192.0.2.9:5060;branch=z9hG4bKextra\r\nVia: ", StringComparison.Ordinal);
        bob.Reply(request, twoVias);
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.False(transaction.FinalResponse.IsCompleted);
        Assert.Empty(user.Unmatched);
        Assert.Equal(1, alice.Statistics.UnmatchedResponses);
    }

    [Fact]
    public void UnmatchedResponsesGoToTheTransactionUserOrAreDropped()
    {
        (TransactionHarness harness, SipTransactionLayer alice, RecordingUser user, RawPeer bob) = Setup();
        user.TakeUnmatched = false;
        bob.Send(Alice, "SIP/2.0 200 OK\r\nVia: SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKnobody\r\nFrom: <sip:a@b>;tag=1\r\nTo: <sip:c@d>;tag=2\r\nCall-ID: lost\r\nCSeq: 1 INVITE\r\nContent-Length: 0\r\n\r\n");
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Single(user.Unmatched);
        Assert.Equal(1, alice.Statistics.UnmatchedResponses);
    }

    [Fact]
    public void ALooseRouterIsTheNextHopAndAStrictRouterIsAlreadyTheRequestUri()
    {
        (TransactionHarness harness, SipTransactionLayer alice, _, RawPeer bob) = Setup();
        RawPeer proxy = harness.Peer(new IPEndPoint(IPAddress.Parse("192.0.2.30"), 5060));

        SipRequest loose = Request(SipMethod.Options, "sip:bob@192.0.2.99", callId: "loose");
        loose.Headers.Add("Route", "<sip:192.0.2.30;lr>");
        alice.SendRequest(loose, null);

        SipRequest strict = Request(SipMethod.Options, "sip:192.0.2.2", callId: "strict");
        strict.Headers.Add("Route", "<sip:192.0.2.30>");
        alice.SendRequest(strict, null);

        alice.SendRequest(Request(SipMethod.Options, "sip:bob@192.0.2.99", callId: "preloaded"), new SipSendOptions { Route = [SipUri.Parse("sip:192.0.2.30;lr")] });
        harness.Clock.Advance(TimeSpan.Zero);

        Assert.Equal(["loose", "preloaded"], proxy.Received.Select(r => r.Request.CallId));
        Assert.Equal("<sip:192.0.2.30;lr>", proxy.Received[1].Request.Headers.Get("Route"));
        Assert.Equal("strict", Assert.Single(bob.Received).Request.CallId);
    }

    [Fact]
    public void SendOptionsTransportAndTargetSteerTheNextHop()
    {
        (TransactionHarness harness, SipTransactionLayer alice, _, RawPeer bob) = Setup();
        RawPeer other = harness.Peer(new IPEndPoint(IPAddress.Parse("192.0.2.40"), 5080));
        alice.SendRequest(Request(SipMethod.Options, callId: "tcp"), new SipSendOptions { Transport = SipTransportProtocol.Tcp });
        alice.SendRequest(Request(SipMethod.Options, callId: "target"), new SipSendOptions { Target = FakeResolver.Udp("192.0.2.40", 5080) });
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(SipTransportProtocol.Tcp, Assert.Single(bob.Received).Source.Protocol);
        Assert.Equal("target", Assert.Single(other.Received).Request.CallId);
        Assert.Equal(1, harness.Resolver.Resolutions);
    }

    [Fact]
    public void ReaderBacklogDropsProvisionalsButNeverTheFinal()
    {
        (TransactionHarness harness, SipTransactionLayer alice, _, RawPeer bob) = Setup(new SipTransactionLayerOptions { ResponseQueueCapacity = 4 });
        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Invite), null);
        harness.Clock.Advance(TimeSpan.Zero);
        for (int i = 0; i < 10; i++)
        {
            bob.Reply(bob.Received[0], RawPeer.Respond(bob.Received[0], 180));
        }

        bob.Reply(bob.Received[0], RawPeer.Respond(bob.Received[0], 200));
        harness.Clock.Advance(TimeSpan.Zero);
        List<SipResponse> responses = Drain(transaction);
        Assert.Equal([180, 180, 180, 180, 200], responses.Select(r => r.StatusCode));
        Assert.Equal(6, alice.Statistics.ResponsesDropped);
    }

    [Fact]
    public void TheClientTransactionLimitCompletesWith503()
    {
        (_, SipTransactionLayer alice, _, _) = Setup(new SipTransactionLayerOptions { MaxClientTransactions = 1 });
        alice.SendRequest(Request(SipMethod.Options, callId: "1"), null);
        ISipClientTransaction second = alice.SendRequest(Request(SipMethod.Options, callId: "2"), null);
        Assert.Equal(503, Final(second).StatusCode);
        Assert.Equal(SipClientTransactionFailure.LimitReached, second.Failure);
    }

    [Fact]
    public void InvalidRequestsAreRejected()
    {
        (_, SipTransactionLayer alice, _, _) = Setup();
        Assert.Throws<ArgumentException>(() => alice.SendRequest(Request(SipMethod.Ack), null));
        SipRequest mismatched = new(SipMethod.Options, SipUri.Parse("sip:bob@192.0.2.2"));
        mismatched.Headers.Add("CSeq", "1 INVITE");
        Assert.Throws<ArgumentException>(() => alice.SendRequest(mismatched, null));
        Assert.Throws<ArgumentException>(() => alice.SendAckAsync(Request(SipMethod.Options), null, default).AsTask().GetAwaiter().GetResult());
    }

    [Fact]
    public void AckForA2xxIsSentOnceAndKeepsItsBranchWhenResent()
    {
        // RFC 3261 section 13.2.2.4: the ACK for a 2xx is its own transaction-less request, re-sent for each 2xx.
        (TransactionHarness harness, SipTransactionLayer alice, _, RawPeer bob) = Setup();
        SipRequest ack = Request(SipMethod.Ack);
        alice.SendAckAsync(ack, null, default).AsTask().GetAwaiter().GetResult();
        harness.Clock.Advance(TimeSpan.FromSeconds(5));
        alice.SendAckAsync(ack, null, default).AsTask().GetAwaiter().GetResult();
        harness.Clock.Advance(TimeSpan.FromSeconds(5));

        RawReceived[] acks = bob.Requests("ACK").ToArray();
        Assert.Equal(2, acks.Length);
        Assert.True(acks[0].Request.TopVia!.HasRfc3261Branch);
        Assert.Equal(acks[0].Request.TopVia!.Branch, acks[1].Request.TopVia!.Branch);
        Assert.True(alice.TablesEmpty);
    }

    [Fact]
    public void AckFailoverSkipsAFailedTarget()
    {
        (TransactionHarness harness, SipTransactionLayer alice, _, _) = Setup();
        RawPeer second = harness.Peer(new IPEndPoint(IPAddress.Parse("192.0.2.12"), 5060), SipTransportProtocol.Tcp);
        harness.Resolver.Add("pool.example.com", FakeResolver.Tcp("192.0.2.11"), FakeResolver.Tcp("192.0.2.12"));
        alice.SendAckAsync(Request(SipMethod.Ack, "sip:bob@pool.example.com"), null, default).AsTask().GetAwaiter().GetResult();
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Single(second.Received);
        Assert.Single(harness.Resolver.Failures);
    }

    [Fact]
    public async Task ReadResponsesAsyncYieldsEveryResponseAndEndsWhenTheTransactionTerminates()
    {
        (TransactionHarness harness, SipTransactionLayer alice, _, RawPeer bob) = Setup();
        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Options, "sip:bob@192.0.2.2;transport=tcp"), null);
        harness.Clock.Advance(TimeSpan.Zero);
        bob.Reply(bob.Received[0], RawPeer.Respond(bob.Received[0], 100, toTag: null));
        bob.Reply(bob.Received[0], RawPeer.Respond(bob.Received[0], 200));
        harness.Clock.Advance(TimeSpan.Zero);

        var statuses = new List<int>();
        await foreach (SipResponse response in transaction.ReadResponsesAsync(default))
        {
            statuses.Add(response.StatusCode);
        }

        Assert.Equal([100, 200], statuses);
        Assert.Equal(200, (await transaction.FinalResponse).StatusCode);
    }
}
