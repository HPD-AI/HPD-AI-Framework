#nullable enable

using System.Net;
using System.Text;
using static HPD.Media.Sip.Tests.Transactions.TransactionHarness;

namespace HPD.Media.Sip.Tests.Transactions;

/// <summary>
/// Layer-level behavior: next-hop selection (strict routers, sips), keys, connection loss and pinning, RFC 5923 aliases,
/// framing errors, and matching when the fast path cannot read the keys.
/// </summary>
public sealed class SipTransactionLayerTests
{
    private static (SipTransactionLayer Layer, ScriptedTransport Transport, TransactionClock Clock, RecordingUser User, FakeResolver Resolver) Scripted()
    {
        var transport = new ScriptedTransport();
        var clock = new TransactionClock();
        var resolver = new FakeResolver();
        var user = new RecordingUser();
        var layer = new SipTransactionLayer(transport, resolver, new SipTransactionLayerOptions { TimeProvider = clock });
        layer.Start(user);
        return (layer, transport, clock, user, resolver);
    }

    private static byte[] ResponseTo(string requestText, int status, string toTag = "t1")
    {
        SipRequest request = (SipRequest)SipMessageParser.Parse(Encoding.UTF8.GetBytes(requestText), SipParseMode.Datagram).Message!;
        SipResponse response = SipResponse.Create(request, status);
        response.Headers.Set("To", request.Headers.Get("To") + ";tag=" + toTag);
        return SipMessageWriter.ToArray(response);
    }

    [Fact]
    public async Task NextHopOptionSendsToAStrictRouterInTheRequestUri()
    {
        // RFC 3261 sections 8.1.2 and 12.2.1.1: route set [strict, loose;lr] puts the strict router in the Request-URI
        // and the loose one first in Route; only the dialog knows the request goes to the strict router.
        var harness = new TransactionHarness();
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser());
        RawPeer strict = harness.Peer(new IPEndPoint(IPAddress.Parse("192.0.2.30"), 5060));
        RawPeer loose = harness.Peer(new IPEndPoint(IPAddress.Parse("192.0.2.40"), 5060));

        SipRequest viaDialog = Request(SipMethod.Bye, "sip:192.0.2.30", callId: "dialog");
        viaDialog.Headers.Add("Route", "<sip:192.0.2.40;lr>");
        viaDialog.Headers.Add("Route", "<sip:bob@192.0.2.2>");
        alice.SendRequest(viaDialog, new SipSendOptions { NextHop = viaDialog.RequestUri });

        SipRequest withoutOption = Request(SipMethod.Bye, "sip:192.0.2.30", callId: "plain");
        withoutOption.Headers.Add("Route", "<sip:192.0.2.40;lr>");
        alice.SendRequest(withoutOption, null);

        SipRequest ack = Request(SipMethod.Ack, "sip:192.0.2.30", callId: "ack");
        ack.Headers.Add("Route", "<sip:192.0.2.40;lr>");
        await alice.SendAckAsync(ack, new SipSendOptions { NextHop = ack.RequestUri }, default);
        harness.Clock.Advance(TimeSpan.Zero);

        Assert.Equal(["dialog", "ack"], strict.Received.Select(r => r.Request.CallId));
        Assert.Equal("plain", Assert.Single(loose.Received).Request.CallId);
    }

    [Theory]
    [InlineData("sips:bob@example.com", "<sip:proxy.example.com;lr>", true)]
    [InlineData("sip:bob@example.com", "<sips:proxy.example.com;lr>", true)]
    [InlineData("sip:bob@example.com", "<sip:proxy.example.com;lr>", false)]
    public void ASipsRequestUriAsksTheResolverForTlsWhateverTheNextHop(string requestUri, string route, bool secure)
    {
        // RFC 3261 sections 8.1.2 and 26.2: sips in the Request-URI requires TLS on every hop we control.
        (SipTransactionLayer layer, _, _, _, FakeResolver resolver) = Scripted();
        SipRequest request = Request(SipMethod.Options, requestUri);
        request.Headers.Add("Route", route);
        ISipClientTransaction transaction = layer.SendRequest(request, null);

        (SipUri uri, SipResolveRequest resolve) = Assert.Single(resolver.Requests);
        Assert.Equal("proxy.example.com", uri.Host);
        Assert.Equal(secure, resolve.Secure);
        Assert.Equal(SipClientTransactionFailure.ResolutionFailed, transaction.Failure);
    }

    [Fact]
    public void ALostConnectionFailsAPendingClientTransactionAndUnpinsIt()
    {
        (SipTransactionLayer layer, ScriptedTransport transport, TransactionClock clock, _, _) = Scripted();
        SipStreamConnection connection = transport.CreateConnection(Bob, inbound: false, clock);
        transport.ConnectionFor = target => target.Protocol == SipTransportProtocol.Tcp ? connection : null;

        ISipClientTransaction transaction = layer.SendRequest(Request(SipMethod.Options), new SipSendOptions { Target = FakeResolver.Tcp("192.0.2.2") });
        Assert.Equal(1, connection.Pins);
        Assert.Equal(connection.Id, transaction.Transport!.ConnectionId);

        layer.OnConnectionClosed(connection, SipConnectionCloseReason.RemoteClosed, null);
        Assert.Equal(503, Final(transaction).StatusCode);
        Assert.Equal(SipClientTransactionFailure.TransportError, transaction.Failure);
        Assert.Equal(0, connection.Pins);
        Assert.True(layer.TablesEmpty);
    }

    [Fact]
    public void AResponseThatOvertakesTheSend_StillFindsTheConnectionTheRequestWentOutOn()
    {
        // The final response completes the transaction before the send returns; a registration takes its flow from here.
        (SipTransactionLayer layer, ScriptedTransport transport, TransactionClock clock, _, _) = Scripted();
        SipStreamConnection connection = transport.CreateConnection(Bob, inbound: false, clock);
        transport.ConnectionFor = _ => connection;
        transport.BeforeSendReturns = text => transport.Sink!.OnMessage(ResponseTo(text, 200), transport.SourceFrom(Bob, SipTransportProtocol.Tcp));

        ISipClientTransaction transaction = layer.SendRequest(Request(SipMethod.Register), new SipSendOptions { Target = FakeResolver.Tcp("192.0.2.2") });

        Assert.Equal(200, Final(transaction).StatusCode);
        Assert.Equal(connection.Id, transaction.Transport?.ConnectionId);
    }

    [Fact]
    public void ALostConnectionBeforeAnyResponseFailsOverToTheNextTarget()
    {
        (SipTransactionLayer layer, ScriptedTransport transport, TransactionClock clock, _, FakeResolver resolver) = Scripted();
        SipStreamConnection first = transport.CreateConnection(new IPEndPoint(IPAddress.Parse("192.0.2.11"), 5060), inbound: false, clock);
        transport.ConnectionFor = target => target.EndPoint.Address.Equals(IPAddress.Parse("192.0.2.11")) ? first : null;
        resolver.Add("pool.example.com", FakeResolver.Tcp("192.0.2.11"), FakeResolver.Tcp("192.0.2.12"));

        ISipClientTransaction transaction = layer.SendRequest(Request(SipMethod.Invite, "sip:bob@pool.example.com"), null);
        layer.OnConnectionClosed(first, SipConnectionCloseReason.Error, null);

        Assert.Equal(2, transport.Sent.Count);
        Assert.Equal(IPAddress.Parse("192.0.2.12"), transport.Sent[1].Target.EndPoint.Address);
        Assert.False(transaction.FinalResponse.IsCompleted);
        Assert.Single(resolver.Failures);
    }

    [Fact]
    public void ALostConnectionInAcceptedIsAbsorbed()
    {
        (SipTransactionLayer layer, ScriptedTransport transport, TransactionClock clock, _, _) = Scripted();
        SipStreamConnection connection = transport.CreateConnection(Bob, inbound: false, clock);
        transport.ConnectionFor = _ => connection;
        ISipClientTransaction transaction = layer.SendRequest(Request(SipMethod.Invite), new SipSendOptions { Target = FakeResolver.Tcp("192.0.2.2") });
        transport.Sink!.OnMessage(ResponseTo(transport.Sent[0].Text, 200), transport.SourceFrom(Bob, SipTransportProtocol.Tcp));
        Assert.Equal(SipClientTransactionState.Accepted, transaction.State);

        layer.OnConnectionClosed(connection, SipConnectionCloseReason.RemoteClosed, null);
        Assert.Equal(SipClientTransactionState.Accepted, transaction.State);
        Assert.Equal(200, Final(transaction).StatusCode);
        clock.Advance(TimeSpan.FromSeconds(32));
        Assert.Equal(0, connection.Pins);
        Assert.True(layer.TablesEmpty);
    }

    [Fact]
    public void AnInboundConnectionIsPinnedByItsServerTransactionsAndAliasedOnce()
    {
        // RFC 5923: the first request's top Via with ;alias indexes the connection under its sent-by.
        (SipTransactionLayer layer, ScriptedTransport transport, TransactionClock clock, RecordingUser user, _) = Scripted();
        SipStreamConnection connection = transport.CreateConnection(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 40000), inbound: true, clock);
        string first = RawRequest("OPTIONS", "SIP/2.0/TCP 192.0.2.1:5060;branch=z9hG4bKa1;alias", callId: "a1");
        string second = RawRequest("OPTIONS", "SIP/2.0/TCP 192.0.2.1:5060;branch=z9hG4bKa2;alias", callId: "a2");
        transport.Sink!.OnMessage(Encoding.UTF8.GetBytes(first), connection.Source);
        transport.Sink!.OnMessage(Encoding.UTF8.GetBytes(second), connection.Source);

        (SipStreamConnection aliased, string host, int? port) = Assert.Single(transport.Aliases);
        Assert.Same(connection, aliased);
        Assert.Equal("192.0.2.1", host);
        Assert.Equal(5060, port);
        Assert.Equal(2, connection.Pins);

        Respond(user.Requests[0], 200);
        Respond(user.Requests[1], 200);
        Assert.Equal(0, connection.Pins);   // Timer J is zero over TCP
        Assert.Equal(2, transport.SendToSourceCount);
        Assert.True(layer.TablesEmpty);
    }

    [Theory]
    [InlineData((int)SipFramingError.MissingContentLength, 400)]
    [InlineData((int)SipFramingError.MultipleContentLength, 400)]
    [InlineData((int)SipFramingError.BodyTooLarge, 513)]
    public void FramingErrorsAreAnsweredThroughTheSource(int framingError, int status)
    {
        var error = (SipFramingError)framingError;
        (SipTransactionLayer layer, ScriptedTransport transport, _, _, _) = Scripted();
        string head = RawRequest("INVITE", "SIP/2.0/TCP 192.0.2.1:5060;branch=z9hG4bKframe").Replace("Content-Length: 0\r\n", string.Empty, StringComparison.Ordinal);
        layer.OnFramingError(error, Encoding.UTF8.GetBytes(head), transport.SourceFrom(Alice, SipTransportProtocol.Tcp));

        string sent = Assert.Single(transport.Sent).Text;
        Assert.StartsWith($"SIP/2.0 {status} ", sent);
        Assert.Contains("branch=z9hG4bKframe", sent);
        Assert.Contains("CSeq: 1 INVITE", sent);
        Assert.Matches(";tag=[0-9a-f]+", sent);
    }

    [Fact]
    public void AFramingErrorWithoutAViaIsNotAnswered()
    {
        (SipTransactionLayer layer, ScriptedTransport transport, _, _, _) = Scripted();
        layer.OnFramingError(SipFramingError.HeadTooLarge, Encoding.UTF8.GetBytes("INVITE sip:bob@x SIP/2.0\r\nFrom: <sip:a@b>;tag=1\r\n"), transport.SourceFrom(Alice, SipTransportProtocol.Tcp));
        Assert.Empty(transport.Sent);
    }

    [Theory]
    [InlineData((int)SipFramingError.HeadTooLarge, SipParseErrorKind.MessageTooLarge)]
    [InlineData((int)SipFramingError.BodyTooLarge, SipParseErrorKind.MessageTooLarge)]
    [InlineData((int)SipFramingError.MultipleContentLength, SipParseErrorKind.DuplicateHeader)]
    [InlineData((int)SipFramingError.MissingContentLength, SipParseErrorKind.InvalidContentLength)]
    [InlineData((int)SipFramingError.InvalidContentLength, SipParseErrorKind.InvalidContentLength)]
    public void FramingErrorsCountAsParseFailuresOfTheirKind(int framingError, SipParseErrorKind kind)
    {
        var error = (SipFramingError)framingError;
        (SipTransactionLayer layer, ScriptedTransport transport, _, _, _) = Scripted();
        string head = RawRequest("INVITE", "SIP/2.0/TCP 192.0.2.1:5060;branch=z9hG4bKkind").Replace("Content-Length: 0\r\n", string.Empty, StringComparison.Ordinal);
        layer.OnFramingError(error, Encoding.UTF8.GetBytes(head), transport.SourceFrom(Alice, SipTransportProtocol.Tcp));

        Assert.Equal(1, layer.Statistics.ParseFailures);
        Assert.Equal(1, layer.Statistics.GetParseFailures(kind));
        Assert.Equal(1, Enum.GetValues<SipParseErrorKind>().Sum(layer.Statistics.GetParseFailures));
    }

    [Fact]
    public void ARequestWhoseViaDoesNotParseGets400BackToItsSourceWithTheViaUnchanged()
    {
        // RFC 4475 section 3.1.2.1 (badinv01): extraneous separators make the Via unparseable, yet the request is answered
        // 400 (design 3.6). The Via goes back unchanged, to the address and port the datagram came from.
        (SipTransactionLayer layer, ScriptedTransport transport, _, RecordingUser user, _) = Scripted();
        string request = RawRequest("OPTIONS", "SIP/2.0/UDP 192.0.2.1;;,;,,");
        var source = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 40123);
        transport.Sink!.OnMessage(Encoding.UTF8.GetBytes(request), transport.SourceFrom(source));

        (string text, SipSendTarget target) = Assert.Single(transport.Sent);
        Assert.StartsWith("SIP/2.0 400 ", text, StringComparison.Ordinal);
        // Each non-empty element of the field goes back as received, one line per value like every Via the stack writes
        // (decision 7); the empty element after the last comma is no value (RFC 3261 section 7.3.1).
        Assert.Contains("\r\nVia: SIP/2.0/UDP 192.0.2.1;;\r\nVia: ;\r\nFrom:", text, StringComparison.Ordinal);
        Assert.Equal(source, target.EndPoint);
        Assert.Empty(user.Requests);
        Assert.Equal(1, layer.Statistics.ParseFailures);
        Assert.Equal(0, layer.Statistics.ReceiveFailures);
    }

    [Fact]
    public void AFailureWhileHandlingAMessageIsCountedAndNeverReachesTheTransport()
    {
        // Design 3.3: nothing thrown while handling a received message escapes into the receive loop.
        var transport = new ScriptedTransport();
        var user = new RecordingUser();
        bool throwing = true;
        var layer = new SipTransactionLayer(transport, new FakeResolver(), new SipTransactionLayerOptions
        {
            TimeProvider = new TransactionClock(),
            StatelessResponseFilter = (_, _) => throwing ? throw new InvalidOperationException("filter bug") : true
        });
        layer.Start(user);
        string malformed = RawRequest("OPTIONS", "SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bK");

        transport.Sink!.OnMessage(Encoding.UTF8.GetBytes(malformed), transport.SourceFrom(Alice));
        Assert.Equal(1, layer.Statistics.ReceiveFailures);
        Assert.Empty(transport.Sent);

        throwing = false;
        transport.Sink!.OnMessage(Encoding.UTF8.GetBytes(malformed), transport.SourceFrom(Alice));
        Assert.StartsWith("SIP/2.0 400 ", Assert.Single(transport.Sent).Text, StringComparison.Ordinal);
        Assert.Equal(1, layer.Statistics.ReceiveFailures);
    }

    [Fact]
    public void AFoldedViaIsMatchedThroughTheParsedPath()
    {
        // The raw-byte fast path skips folded headers (SipMessageParser.TryPeek); the parsed path matches instead.
        (SipTransactionLayer layer, ScriptedTransport transport, _, RecordingUser user, _) = Scripted();
        string folded = RawRequest("OPTIONS", "SIP/2.0/UDP 192.0.2.1:5060\r\n ;branch=z9hG4bKfolded");
        transport.Sink!.OnMessage(Encoding.UTF8.GetBytes(folded), transport.SourceFrom(Alice));
        transport.Sink!.OnMessage(Encoding.UTF8.GetBytes(folded), transport.SourceFrom(Alice));
        Assert.Single(user.Requests);
        Assert.Equal(1, layer.Statistics.RetransmissionsAbsorbed);
        Assert.Equal(2, layer.Statistics.RequestsReceived);
    }

    [Fact]
    public void AnAckReusingTheInviteBranchFor2xxReachesTheUserWithTheTransaction()
    {
        // RFC 2543 peers acknowledge a 2xx with the INVITE's Via.
        (SipTransactionLayer layer, ScriptedTransport transport, _, RecordingUser user, _) = Scripted();
        const string via = "SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKsame";
        transport.Sink!.OnMessage(Encoding.UTF8.GetBytes(RawRequest("INVITE", via)), transport.SourceFrom(Alice));
        Respond(user.Requests[0], 200);
        string tag = user.Requests[0].LastResponse!.To.Tag!;
        transport.Sink!.OnMessage(Encoding.UTF8.GetBytes(RawRequest("ACK", via, toTag: tag)), transport.SourceFrom(Alice));
        (_, ISipServerTransaction? invite) = Assert.Single(user.Acks);
        Assert.Same(user.Requests[0], invite);
    }

    [Fact]
    public void ServerKeysIgnoreCaseOfBranchAndHostAndIncludeSentBy()
    {
        Span<char> a = stackalloc char[SipTransactionKey.StackLength];
        Span<char> b = stackalloc char[SipTransactionKey.StackLength];
        int la = SipTransactionKey.Server(a, "z9hG4bKAbC", "Host.Example.COM", 5060, "INVITE");
        int lb = SipTransactionKey.Server(b, "Z9HG4BKabc", "host.example.com", 5060, "INVITE");
        Assert.True(a[..la].SequenceEqual(b[..lb]));
        lb = SipTransactionKey.Server(b, "z9hG4bKabc", "host.example.com", 5061, "INVITE");
        Assert.False(a[..la].SequenceEqual(b[..lb]));
        lb = SipTransactionKey.Server(b, "z9hG4bKabc", "other.example.com", 5060, "INVITE");
        Assert.False(a[..la].SequenceEqual(b[..lb]));
        lb = SipTransactionKey.Server(b, "z9hG4bKabc", "host.example.com", 5060, "CANCEL");
        Assert.False(a[..la].SequenceEqual(b[..lb]));

        int lc = SipTransactionKey.Server(b, "z9hG4bKabc"u8, "HOST.example.com"u8, 5060, "INVITE");
        Assert.True(a[..la].SequenceEqual(b[..lc]));
        Assert.Equal(SipMethod.Invite, SipTransactionKey.ServerMethod(SipMethod.Ack));
        Assert.Equal(SipMethod.Cancel, SipTransactionKey.ServerMethod(SipMethod.Cancel));
    }

    [Theory]
    [InlineData("z9hG4bK", false)]
    [InlineData("z9hG4bKx", true)]
    [InlineData("Z9HG4BKx", true)]
    [InlineData("1234", false)]
    [InlineData("", false)]
    public void Rfc3261BranchNeedsTheCookieAndMore(string branch, bool expected)
    {
        Assert.Equal(expected, SipTransactionKey.IsRfc3261Branch(branch.AsSpan()));
        Assert.Equal(expected, SipTransactionKey.IsRfc3261Branch(Encoding.ASCII.GetBytes(branch)));
    }

    [Fact]
    public void KeysLongerThanTheStackBufferStillWork()
    {
        string branch = "z9hG4bK" + new string('x', 2000);
        Span<char> small = stackalloc char[16];
        Assert.True(SipTransactionKey.Server(small, branch, "h", 1, "INVITE") < 0);
        string key = SipTransactionKey.ToKeyString(buffer => SipTransactionKey.Server(buffer, branch, "h", 1, "INVITE"));
        Assert.Equal(branch.Length + 1 + 3 + 1 + 6, key.Length);

        (SipTransactionLayer layer, ScriptedTransport transport, _, RecordingUser user, _) = Scripted();
        string request = RawRequest("OPTIONS", "SIP/2.0/UDP 192.0.2.1:5060;branch=" + branch);
        transport.Sink!.OnMessage(Encoding.UTF8.GetBytes(request), transport.SourceFrom(Alice));
        transport.Sink!.OnMessage(Encoding.UTF8.GetBytes(request), transport.SourceFrom(Alice));
        Assert.Single(user.Requests);
    }

    [Fact]
    public void Rfc2543KeysUseRequestUriTagsCallIdCSeqAndSentBy()
    {
        Span<char> a = stackalloc char[SipTransactionKey.StackLength];
        Span<char> b = stackalloc char[SipTransactionKey.StackLength];
        int la = SipTransactionKey.Server2543(a, "sip:bob@x", "f1", "c1", 1, "h", 5060, "INVITE");
        Assert.True(a[..la].SequenceEqual(b[..SipTransactionKey.Server2543(b, "sip:bob@x", "f1", "c1", 1, "H", 5060, "INVITE")]));
        Assert.False(a[..la].SequenceEqual(b[..SipTransactionKey.Server2543(b, "sip:carol@x", "f1", "c1", 1, "h", 5060, "INVITE")]));
        Assert.False(a[..la].SequenceEqual(b[..SipTransactionKey.Server2543(b, "sip:bob@x", "f2", "c1", 1, "h", 5060, "INVITE")]));
        Assert.False(a[..la].SequenceEqual(b[..SipTransactionKey.Server2543(b, "sip:bob@x", "f1", "C1", 1, "h", 5060, "INVITE")]));
        Assert.False(a[..la].SequenceEqual(b[..SipTransactionKey.Server2543(b, "sip:bob@x", "f1", "c1", 2, "h", 5060, "INVITE")]));
    }
}
