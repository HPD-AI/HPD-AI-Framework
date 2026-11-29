#nullable enable

using System.Net;
using System.Text;
using static HPD.Media.Sip.Tests.Transactions.TransactionHarness;

namespace HPD.Media.Sip.Tests.Transactions;

/// <summary>Runs only in Release builds, where allocation gates are meaningful.</summary>
internal sealed class TransactionsReleaseFactAttribute : FactAttribute
{
    public TransactionsReleaseFactAttribute()
    {
#if DEBUG
        Skip = "Allocation gates run in Release builds; run dotnet test -c Release.";
#endif
    }
}

/// <summary>
/// Allocation gates of design 13.1 for the transaction layer (Release, <see cref="GC.GetAllocatedBytesForCurrentThread"/>
/// after warm-up): matching a retransmission by branch and absorbing it, re-sending the cached response, allocate nothing.
/// </summary>
public sealed class SipTransactionAllocationTests
{
    private const int Iterations = 2_000;

    private static (SipTransactionLayer Layer, ScriptedTransport Transport, TransactionClock Clock, RecordingUser User) Create()
    {
        var transport = new ScriptedTransport { RecordSends = false };
        var clock = new TransactionClock();
        var user = new RecordingUser();
        var layer = new SipTransactionLayer(transport, new FakeResolver(), new SipTransactionLayerOptions { TimeProvider = clock });
        layer.Start(user);
        return (layer, transport, clock, user);
    }

    private static readonly byte[] Invite = Encoding.UTF8.GetBytes(
        "INVITE sip:+15551234567@pbx.example.com SIP/2.0\r\n" +
        "Via: SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bK-524287-1---3b1d1f8a0c2e4f6a;rport\r\n" +
        "Max-Forwards: 70\r\n" +
        "From: \"Caller\" <sip:+15557654321@carrier.example.net>;tag=a73kszlfl\r\n" +
        "To: <sip:+15551234567@pbx.example.com>\r\n" +
        "Call-ID: 9b1a8c0e2d4f6a8b0c2e4f6a8b0c2e4f@192.0.2.1\r\n" +
        "CSeq: 1 INVITE\r\n" +
        "Contact: <sip:+15557654321@192.0.2.1:5060>\r\n" +
        "Allow: INVITE, ACK, CANCEL, BYE, OPTIONS\r\n" +
        "Content-Type: application/sdp\r\n" +
        "Content-Length: 11\r\n\r\n" +
        "v=0\r\no=- 1\r\n");

    [TransactionsReleaseFact]
    public void AbsorbingARetransmittedInviteAndResendingTheProvisionalAllocatesNothing()
    {
        (SipTransactionLayer layer, ScriptedTransport transport, _, RecordingUser user) = Create();
        SipTransportSource source = transport.SourceFrom(Alice);
        ISipTransportSink sink = layer;
        sink.OnMessage(Invite, source);
        Respond(user.Requests[0], 180);
        int before = transport.SendToSourceCount;

        long perMessage = Measure(() => sink.OnMessage(Invite, source));
        Assert.Equal(0, perMessage);
        Assert.Single(user.Requests);
        Assert.True(transport.SendToSourceCount - before >= Iterations, "every retransmission got the provisional again");
    }

    [TransactionsReleaseFact]
    public void AbsorbingAckRetransmissionsInConfirmedAllocatesNothing()
    {
        (SipTransactionLayer layer, ScriptedTransport transport, _, RecordingUser user) = Create();
        SipTransportSource source = transport.SourceFrom(Alice);
        ISipTransportSink sink = layer;
        sink.OnMessage(Invite, source);
        Respond(user.Requests[0], 486);
        string tag = user.Requests[0].LastResponse!.To.Tag!;
        byte[] ack = Encoding.UTF8.GetBytes(
            "ACK sip:+15551234567@pbx.example.com SIP/2.0\r\n" +
            "Via: SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bK-524287-1---3b1d1f8a0c2e4f6a;rport\r\n" +
            "Max-Forwards: 70\r\n" +
            "From: \"Caller\" <sip:+15557654321@carrier.example.net>;tag=a73kszlfl\r\n" +
            "To: <sip:+15551234567@pbx.example.com>;tag=" + tag + "\r\n" +
            "Call-ID: 9b1a8c0e2d4f6a8b0c2e4f6a8b0c2e4f@192.0.2.1\r\n" +
            "CSeq: 1 ACK\r\n" +
            "Content-Length: 0\r\n\r\n");
        sink.OnMessage(ack, source);
        Assert.Equal(SipServerTransactionState.Confirmed, user.Requests[0].State);

        long received = layer.Statistics.RequestsReceived;
        long perAck = Measure(() => sink.OnMessage(ack, source));
        Assert.Equal(received, layer.Statistics.RequestsReceived);   // never parsed
        Assert.Equal(0, perAck);
        Assert.Empty(user.Acks);
    }

    [TransactionsReleaseFact]
    public void AbsorbingRetransmittedFinalsOnTheClientAllocatesNothing()
    {
        (SipTransactionLayer layer, ScriptedTransport transport, _, _) = Create();
        transport.RecordSends = true;
        ISipClientTransaction options = layer.SendRequest(Request(SipMethod.Options, callId: "alloc-1"), new SipSendOptions { Target = FakeResolver.Udp("192.0.2.2") });
        ISipClientTransaction invite = layer.SendRequest(Request(SipMethod.Invite, callId: "alloc-2"), new SipSendOptions { Target = FakeResolver.Udp("192.0.2.2") });
        transport.RecordSends = false;
        byte[] ok = ResponseTo(transport.Sent[0].Text, 200);
        byte[] busy = ResponseTo(transport.Sent[1].Text, 486);
        SipTransportSource source = transport.SourceFrom(Bob);
        ISipTransportSink sink = layer;
        sink.OnMessage(ok, source);
        sink.OnMessage(busy, source);
        Assert.Equal(SipClientTransactionState.Completed, options.State);
        Assert.Equal(SipClientTransactionState.Completed, invite.State);

        Assert.Equal(0, Measure(() => sink.OnMessage(ok, source)));
        Assert.Equal(0, Measure(() => sink.OnMessage(busy, source)));   // each re-sends the cached ACK
    }

    [TransactionsReleaseFact]
    public void ComposingAKeyAndLookingItUpAllocatesNothing()
    {
        var table = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [SipTransactionKey.ToKeyString(buffer => SipTransactionKey.Server(buffer, "z9hG4bKabc", "192.0.2.1", 5060, "INVITE"))] = 1
        };
        Dictionary<string, int>.AlternateLookup<ReadOnlySpan<char>> lookup = table.GetAlternateLookup<ReadOnlySpan<char>>();
        byte[] branch = Encoding.ASCII.GetBytes("z9hG4bKABC");
        byte[] host = Encoding.ASCII.GetBytes("192.0.2.1");
        long perCall = Measure(() =>
        {
            Span<char> key = stackalloc char[SipTransactionKey.StackLength];
            int length = SipTransactionKey.Server(key, branch, host, 5060, "INVITE");
            if (!lookup.TryGetValue(key[..length], out int value) || value != 1)
            {
                throw new InvalidOperationException();
            }
        });
        Assert.Equal(0, perCall);
    }

    private static byte[] ResponseTo(string requestText, int status)
    {
        SipRequest request = (SipRequest)SipMessageParser.Parse(Encoding.UTF8.GetBytes(requestText), SipParseMode.Datagram).Message!;
        SipResponse response = SipResponse.Create(request, status);
        response.Headers.Set("To", request.Headers.Get("To") + ";tag=gate");
        return SipMessageWriter.ToArray(response);
    }

    private static long Measure(Action action)
    {
        for (int i = 0; i < 200; i++)
        {
            action();
        }

        return AllocationGate.Measure(() =>
        {
            for (int i = 0; i < Iterations; i++)
            {
                action();
            }
        }) / Iterations;
    }
}
