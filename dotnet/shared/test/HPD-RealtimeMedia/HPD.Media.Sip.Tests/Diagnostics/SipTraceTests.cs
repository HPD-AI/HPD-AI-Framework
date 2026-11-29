#nullable enable

using System.Collections.Concurrent;
using HPD.Media.Sip.Tests.Ua;

namespace HPD.Media.Sip.Tests.Tracing;

/// <summary>The message trace hook (design 12.2) and the stack statistics (design 12.3), through a stack on the loop network.</summary>
public sealed class SipTraceTests
{
    [Fact]
    public async Task ReceivedAndSentMessagesAreTracedWithEndpoints()
    {
        var entries = new ConcurrentQueue<SipTraceEntry>();
        await using StackHarness harness = StackHarness.Create(o => o with { Trace = entries.Enqueue });
        harness.SendToStack(StackHarness.Request("OPTIONS", callId: "trace-1"));
        await harness.Peer.WaitForAsync(m => m.Status == 200);
        await UaWait.UntilAsync(() => entries.Any(e => e.Direction == SipTraceDirection.Sent));

        SipTraceEntry received = entries.First(e => e.Direction == SipTraceDirection.Received);
        Assert.Equal(SipTransportProtocol.Udp, received.Protocol);
        Assert.Equal(StackHarness.PeerEndPoint, received.RemoteEndPoint);
        Assert.StartsWith("OPTIONS sip:ua@192.0.2.1 SIP/2.0", received.Text, StringComparison.Ordinal);
        Assert.Null(received.Error);
        Assert.Null(received.ConnectionId);

        SipTraceEntry sent = entries.First(e => e.Direction == SipTraceDirection.Sent);
        Assert.StartsWith("SIP/2.0 200 ", sent.Text, StringComparison.Ordinal);
        Assert.Equal(StackHarness.PeerEndPoint, sent.RemoteEndPoint);
        Assert.Contains("OPTIONS", sent.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task OutgoingRequestsAreTracedWithCredentialsRedacted()
    {
        var entries = new ConcurrentQueue<SipTraceEntry>();
        await using StackHarness harness = StackHarness.Create(o => o with { Trace = entries.Enqueue });
        int count = 0;
        harness.Peer.Reply = m => m.Method != "MESSAGE"
            ? []
            : Interlocked.Increment(ref count) == 1
                ? [LoopPeer.Respond(m.Request, 401, "p", "WWW-Authenticate: Digest realm=\"r\", nonce=\"n1\", qop=\"auth\"")]
                : [LoopPeer.Respond(m.Request, 200, "p")];
        SipRequest request = harness.Stack.CreateRequest(SipMethod.Message, SipUri.Parse("sip:bob@192.0.2.10"), SipNameAddress.Parse("<sip:alice@example.com>"), SipNameAddress.Parse("<sip:bob@example.com>"));
        SipResponse response = await harness.Stack.SendRequestAsync(request, new SipSendOptions { Credentials = new SipCredentials { UserName = "alice", Password = "pw" } }).WithTimeout();
        Assert.Equal(200, response.StatusCode);

        await UaWait.UntilAsync(() => entries.Count(e => e.Direction == SipTraceDirection.Sent && e.Text.StartsWith("MESSAGE", StringComparison.Ordinal)) == 2);
        SipTraceEntry authorized = entries.Last(e => e.Direction == SipTraceDirection.Sent && e.Text.StartsWith("MESSAGE", StringComparison.Ordinal));
        Assert.Contains("Authorization: Digest username=\"alice\"", authorized.Text, StringComparison.Ordinal);
        Assert.Contains("response=\"***\"", authorized.Text, StringComparison.Ordinal);
        Assert.Contains("cnonce=\"***\"", authorized.Text, StringComparison.Ordinal);

        // What went on the wire was not redacted.
        string wire = harness.Peer.Requests("MESSAGE").Last().Text;
        Assert.DoesNotContain("response=\"***\"", wire, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MalformedMessagesAreTracedWithTheParseError()
    {
        var entries = new ConcurrentQueue<SipTraceEntry>();
        await using StackHarness harness = StackHarness.Create(o => o with { Trace = entries.Enqueue });
        harness.SendToStack("OPTIONS sip:ua@192.0.2.1 SIP/2.0\nVia: SIP/2.0/UDP 192.0.2.10:5060;branch=z9hG4bKmal\nCall-ID: bad\nContent-Length: 0\n\n");
        await UaWait.UntilAsync(() => entries.Any(e => e.Direction == SipTraceDirection.Received));
        SipTraceEntry entry = entries.First(e => e.Direction == SipTraceDirection.Received);
        Assert.NotNull(entry.Error);
        Assert.Contains("MissingHeader", entry.Error, StringComparison.Ordinal);
        await UaWait.UntilAsync(() => harness.Stack.Statistics.ParseFailures == 1);
    }

    [Fact]
    public async Task AThrowingTracerDoesNotBreakTheStack()
    {
        await using StackHarness harness = StackHarness.Create(o => o with { Trace = _ => throw new InvalidOperationException("tracer bug") });
        harness.SendToStack(StackHarness.Request("OPTIONS", callId: "trace-throw"));
        Assert.Equal(200, (await harness.Peer.WaitForAsync(m => m.Status >= 200)).Status);
    }

    [Fact]
    public async Task RedactionNoneTracesSecretsForLocalDebugging()
    {
        var entries = new ConcurrentQueue<SipTraceEntry>();
        await using StackHarness harness = StackHarness.Create(o => o with { Trace = entries.Enqueue, TraceRedaction = SipRedaction.None });
        harness.SendToStack(StackHarness.Request("OPTIONS", callId: "nored", extraHeaders: "Authorization: Digest username=\"x\", response=\"deadbeef\""));
        await UaWait.UntilAsync(() => entries.Any(e => e.Direction == SipTraceDirection.Received));
        Assert.Contains("deadbeef", entries.First().Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StatisticsCountMessagesPerMethodAndClass()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request("OPTIONS", callId: "s1"));
        harness.SendToStack(StackHarness.Request("FOO", callId: "s2"));
        harness.SendToStack(StackHarness.Request("INVITE", callId: "s3"));
        await harness.Peer.WaitForCountAsync(m => m.Status >= 200, 3);

        SipStackStatistics statistics = harness.Stack.Statistics;
        await UaWait.UntilAsync(() => statistics.GetResponsesSent(2) == 1 && statistics.GetResponsesSent(4) == 1 && statistics.GetResponsesSent(5) == 1);
        Assert.Equal(1, statistics.GetRequestsReceived(SipMethod.Options));
        Assert.Equal(1, statistics.GetRequestsReceived(SipMethod.Invite));
        Assert.Equal(1, statistics.GetRequestsReceived(SipMethod.Parse("FOO")));
        Assert.Equal(1, statistics.GetResponsesSent(1));   // 100 Trying
        Assert.Equal(1, statistics.GetCoreResponses(200));
        Assert.Equal(1, statistics.GetCoreResponses(480));
        Assert.Equal(1, statistics.GetCoreResponses(501));
        Assert.Throws<ArgumentOutOfRangeException>(() => statistics.GetResponsesSent(7));
        Assert.Throws<ArgumentOutOfRangeException>(() => statistics.GetCoreResponses(99));
    }

    [Fact]
    public async Task StatisticsCountOutgoingRequestsAndResponses()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "OPTIONS" ? [LoopPeer.Respond(m.Request, 404, "p")] : [];
        SipRequest request = harness.Stack.CreateRequest(SipMethod.Options, SipUri.Parse("sip:192.0.2.10"), SipNameAddress.Parse("<sip:a@example.com>"), SipNameAddress.Parse("<sip:192.0.2.10>"));
        SipResponse response = await harness.Stack.SendRequestAsync(request).WithTimeout();
        Assert.Equal(404, response.StatusCode);
        Assert.Equal(1, harness.Stack.Statistics.GetRequestsSent(SipMethod.Options));
        Assert.Equal(1, harness.Stack.Statistics.GetResponsesReceived(4));
    }
}
