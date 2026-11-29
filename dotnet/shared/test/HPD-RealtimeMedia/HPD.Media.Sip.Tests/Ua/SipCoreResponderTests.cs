#nullable enable

using HPD.Media.Sip.Tests.Messages;
using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Ua;

/// <summary>
/// Every row of design table 10.6 through a stack over the loop network, the honest Allow (decision 20), the OPTIONS
/// answer (design 10.2), and the user agent outcomes of the RFC 4475 messages the message layer accepts.
/// </summary>
public sealed class SipCoreResponderTests
{
    private static async Task<PeerMessage> AnswerTo(StackHarness harness, string callId) =>
        await harness.Peer.WaitForAsync(m => !m.IsRequest && m.Status >= 200 && m.Response.CallId == callId);

    [Fact]
    public async Task UnknownMethodGets501()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request("FROBNICATE", callId: "c501"));
        PeerMessage answer = await AnswerTo(harness, "c501");
        Assert.Equal(501, answer.Status);
        Assert.Equal(1, harness.Stack.Statistics.GetCoreResponses(501));
    }

    [Theory]
    [InlineData("MESSAGE")]
    [InlineData("REGISTER")]
    [InlineData("SUBSCRIBE")]
    [InlineData("PUBLISH")]
    [InlineData("REFER")]
    [InlineData("INFO")]
    [InlineData("NOTIFY")]
    public async Task KnownMethodWithoutHandlerGets405WithAnHonestAllow(string method)
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request(method, callId: "c405"));
        PeerMessage answer = await AnswerTo(harness, "c405");
        Assert.Equal(405, answer.Status);
        string allow = Joined(answer.Response, "Allow")!;
        Assert.Equal("INVITE, ACK, BYE, CANCEL, OPTIONS, UPDATE, PRACK", allow);
        Assert.DoesNotContain(method, allow.Split(", "));
    }

    [Fact]
    public async Task MappedMethodIsServedAndAppearsInAllow()
    {
        await using StackHarness harness = StackHarness.Create();
        string? body = null;
        harness.Stack.MapRequest(SipMethod.Message, async (request, token) =>
        {
            body = request.Request.GetBody()?.GetText();
            await request.RespondAsync(202, cancellationToken: token);
        });
        harness.SendToStack(StackHarness.Request("MESSAGE", callId: "cmsg", body: "hello", contentType: "text/plain"));
        PeerMessage answer = await AnswerTo(harness, "cmsg");
        Assert.Equal(202, answer.Status);
        Assert.Equal("hello", body);
        Assert.Equal("HPD-Test", answer.Response.Headers.Get("Server"));

        harness.SendToStack(StackHarness.Request("OPTIONS", callId: "copt"));
        PeerMessage options = await AnswerTo(harness, "copt");
        Assert.Contains("MESSAGE", Joined(options.Response, "Allow")!.Split(", "));

        Assert.True(harness.Stack.UnmapRequest(SipMethod.Message));
        harness.SendToStack(StackHarness.Request("MESSAGE", callId: "cmsg2"));
        Assert.Equal(405, (await AnswerTo(harness, "cmsg2")).Status);
    }

    [Fact]
    public async Task CoreMethodsCannotBeMapped()
    {
        await using StackHarness harness = StackHarness.Create();
        foreach (SipMethod method in new[] { SipMethod.Invite, SipMethod.Ack, SipMethod.Cancel, SipMethod.Bye, SipMethod.Update, SipMethod.Prack })
        {
            Assert.Throws<ArgumentException>(() => harness.Stack.MapRequest(method, (_, _) => ValueTask.CompletedTask));
        }
    }

    [Theory]
    [InlineData("BYE")]
    [InlineData("UPDATE")]
    [InlineData("PRACK")]
    public async Task DialogOnlyMethodOutsideADialogGets481(string method)
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request(method, callId: "c481"));
        Assert.Equal(481, (await AnswerTo(harness, "c481")).Status);
    }

    [Fact]
    public async Task InDialogRequestForAnUnknownDialogGets481()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request("INFO", toTag: "nosuchdialog", callId: "c481b"));
        Assert.Equal(481, (await AnswerTo(harness, "c481b")).Status);
    }

    [Fact]
    public async Task UnsupportedRequireGets420WithUnsupported()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request("OPTIONS", callId: "c420", extraHeaders: "Require: newfeature1, replaces, newfeature2"));
        PeerMessage answer = await AnswerTo(harness, "c420");
        Assert.Equal(420, answer.Status);
        Assert.Equal("newfeature1, newfeature2", Joined(answer.Response, "Unsupported"));
    }

    [Fact]
    public async Task UnknownRequestUriSchemeGets416()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request("OPTIONS", requestUri: "nobodyknowsthisscheme:totallyopaquecontent", callId: "c416"));
        Assert.Equal(416, (await AnswerTo(harness, "c416")).Status);
    }

    [Fact]
    public async Task TelRequestUriIsAccepted()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request("OPTIONS", requestUri: "tel:+15551234567", callId: "ctel"));
        Assert.Equal(200, (await AnswerTo(harness, "ctel")).Status);
    }

    [Fact]
    public async Task ForeignRequestUriGets404OnlyWhenNotAcceptingAny()
    {
        await using (StackHarness open = StackHarness.Create())
        {
            open.SendToStack(StackHarness.Request("OPTIONS", requestUri: "sip:+15551234567@carrier.example.net", callId: "cany"));
            Assert.Equal(200, (await AnswerTo(open, "cany")).Status);
        }

        await using StackHarness strict = StackHarness.Create(o => o with { AcceptAnyRequestUri = false, LocalDomains = ["pbx.example.com"] });
        strict.SendToStack(StackHarness.Request("OPTIONS", requestUri: "sip:+15551234567@carrier.example.net", callId: "c404"));
        Assert.Equal(404, (await AnswerTo(strict, "c404")).Status);
        strict.SendToStack(StackHarness.Request("OPTIONS", requestUri: "sip:alice@PBX.example.com", callId: "cdom"));
        Assert.Equal(200, (await AnswerTo(strict, "cdom")).Status);
        strict.SendToStack(StackHarness.Request("OPTIONS", requestUri: "sip:alice@192.0.2.1", callId: "caddr"));
        Assert.Equal(200, (await AnswerTo(strict, "caddr")).Status);
    }

    [Fact]
    public async Task ContentEncodingOtherThanIdentityGets415WithAcceptEncoding()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Stack.MapRequest(SipMethod.Message, (request, token) => request.RespondAsync(200, cancellationToken: token));
        harness.SendToStack(StackHarness.Request("MESSAGE", callId: "c415e", extraHeaders: "Content-Encoding: gzip", body: "xx", contentType: "text/plain"));
        PeerMessage answer = await AnswerTo(harness, "c415e");
        Assert.Equal(415, answer.Status);
        Assert.Equal("identity", answer.Response.Headers.Get("Accept-Encoding"));
    }

    [Fact]
    public async Task InviteWithAnUnusableBodyTypeGets415WithAccept()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request("INVITE", callId: "c415", body: "<audio/>", contentType: "application/unknownformat"));
        PeerMessage answer = await AnswerTo(harness, "c415");
        Assert.Equal(415, answer.Status);
        Assert.Equal("application/sdp, multipart/mixed", Joined(answer.Response, "Accept"));
    }

    [Fact]
    public async Task InviteWhoseAcceptExcludesSessionTypesGets406()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request("INVITE", callId: "c406", extraHeaders: "Accept: text/nobodyKnowsThis"));
        PeerMessage answer = await AnswerTo(harness, "c406");
        Assert.Equal(406, answer.Status);
        Assert.StartsWith("399 ", answer.Response.Headers.Get("Warning"), StringComparison.Ordinal);
        Assert.Equal("application/sdp, multipart/mixed", Joined(answer.Response, "Accept"));
    }

    [Fact]
    public async Task InviteAcceptingAnyApplicationTypeIsProcessed()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request("INVITE", callId: "cacc", extraHeaders: "Accept: application/*"));
        Assert.Equal(480, (await AnswerTo(harness, "cacc")).Status);
    }

    [Fact]
    public async Task InviteWithTwoReplacesHeadersGets400()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request("INVITE", callId: "crep", extraHeaders: "Replaces: a@b;to-tag=1;from-tag=2\nReplaces: c@d;to-tag=3;from-tag=4"));
        Assert.Equal(400, (await AnswerTo(harness, "crep")).Status);
    }

    [Fact]
    public async Task InviteWithoutAnIncomingInviteHandlerGets480AfterTrying()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request("INVITE", callId: "c480"));
        Assert.Equal(480, (await AnswerTo(harness, "c480")).Status);

        // Loop deliveries on the system clock are separate timers, so the 100 may arrive after the 480 (UDP keeps no order).
        await harness.Peer.WaitForAsync(m => m.Status == 100 && m.Response.CallId == "c480");
    }

    [Fact]
    public async Task OptionsGetsTheCoreAnswer()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request("OPTIONS", callId: "c200"));
        SipResponse answer = (await AnswerTo(harness, "c200")).Response;
        Assert.Equal(200, answer.StatusCode);
        Assert.Equal("INVITE, ACK, BYE, CANCEL, OPTIONS, UPDATE, PRACK", Joined(answer, "Allow"));
        Assert.Equal("application/sdp, multipart/mixed", Joined(answer, "Accept"));
        Assert.Equal("identity", answer.Headers.Get("Accept-Encoding"));
        Assert.Equal("en", answer.Headers.Get("Accept-Language"));
        Assert.NotNull(Joined(answer, "Supported"));
        Assert.DoesNotContain("INFO", Joined(answer, "Allow")!);
        Assert.DoesNotContain("REFER", Joined(answer, "Allow")!);
        Assert.True(answer.Body.IsEmpty);
        Assert.NotNull(answer.To.Tag);
        Assert.Equal(1, harness.Stack.Statistics.GetCoreResponses(200));
    }

    [Fact]
    public async Task OptionsWithMaxForwardsZeroIsStillAnswered()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.SendToStack(StackHarness.Request("OPTIONS", callId: "cmf0").Replace("Max-Forwards: 70", "Max-Forwards: 0", StringComparison.Ordinal));
        Assert.Equal(200, (await AnswerTo(harness, "cmf0")).Status);
    }

    [Fact]
    public async Task MappedOptionsHandlerReplacesTheCoreAnswerAndKeepsCapabilities()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Stack.MapRequest(SipMethod.Options, (request, token) => request.RespondAsync(200, cancellationToken: token));
        harness.SendToStack(StackHarness.Request("OPTIONS", callId: "cown"));
        SipResponse answer = (await AnswerTo(harness, "cown")).Response;
        Assert.Equal(200, answer.StatusCode);
        Assert.NotNull(Joined(answer, "Allow"));
        Assert.NotNull(Joined(answer, "Accept"));
        Assert.Equal(0, harness.Stack.Statistics.GetCoreResponses(200));
    }

    [Fact]
    public async Task HandlerThatThrowsGets500()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Stack.MapRequest(SipMethod.Message, (_, _) => throw new InvalidOperationException("boom"));
        harness.SendToStack(StackHarness.Request("MESSAGE", callId: "c500"));
        Assert.Equal(500, (await AnswerTo(harness, "c500")).Status);
        await UaWait.UntilAsync(() => harness.Stack.Statistics.HandlerFailures == 1);
    }

    [Fact]
    public async Task FullInboundQueueAnswers503WithRetryAfter()
    {
        await using StackHarness harness = StackHarness.Create(o => o with { Limits = new SipLimits { InboundQueueCapacity = 1 } });
        var release = new TaskCompletionSource();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        harness.Stack.MapRequest(SipMethod.Message, async (request, token) =>
        {
            entered.TrySetResult();
            await release.Task;
            await request.RespondAsync(200, cancellationToken: token);
        });
        harness.SendToStack(StackHarness.Request("MESSAGE", callId: "q1"));
        // The first request is in its handler: the one in-flight slot (the queue capacity) is taken.
        await entered.Task.WithTimeout();
        harness.SendToStack(StackHarness.Request("MESSAGE", callId: "q2"));
        PeerMessage busy = await AnswerTo(harness, "q2");
        Assert.Equal(503, busy.Status);
        int retryAfter = int.Parse(busy.Response.Headers.Get("Retry-After")!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.InRange(retryAfter, 5, 15);
        Assert.Equal(1, harness.Stack.Statistics.InboundQueueRejections);
        release.SetResult();
        Assert.Equal(200, (await AnswerTo(harness, "q1")).Status);
    }

    /// <summary>The user agent outcome of every RFC 4475 message the message layer accepts (the UA column of design 3.6).</summary>
    public static TheoryData<string, int> Rfc4475UaOutcomes => new()
    {
        { "wsinv", 481 },      // 3.1.1.1 INVITE processed: it carries a To tag, so it is a re-INVITE for no dialog
        { "intmeth", 501 },    // 3.1.1.2
        { "esc01", 480 },      // 3.1.1.3 INVITE processed
        { "escnull", 405 },    // 3.1.1.4 REGISTER
        { "esc02", 501 },      // 3.1.1.5 RE%47IST%45R is not REGISTER
        { "lwsdisp", 200 },    // 3.1.1.6 OPTIONS
        { "longreq", 480 },    // 3.1.1.7 INVITE processed
        { "dblreq", 405 },     // 3.1.1.8 REGISTER
        { "semiuri", 200 },    // 3.1.1.9 OPTIONS
        { "transports", 200 }, // 3.1.1.10 OPTIONS
        { "mpart01", 405 },    // 3.1.1.11 MESSAGE without a handler
        { "baddate", 480 },    // 3.1.2.12 INVITE processed
        { "regbadct", 405 },   // 3.1.2.13 REGISTER
        { "unkscm", 416 },     // 3.3.2
        { "novelsc", 416 },    // 3.3.3
        { "unksm2", 405 },     // 3.3.4 REGISTER
        { "bext01", 420 },     // 3.3.5
        { "invut", 415 },      // 3.3.6
        { "regaut01", 405 },   // 3.3.7 REGISTER
        { "zeromf", 200 },     // 3.3.11 OPTIONS with Max-Forwards 0
        { "cparam01", 405 },   // 3.3.12 REGISTER
        { "cparam02", 405 },   // 3.3.13 REGISTER
        { "regescrt", 405 },   // 3.3.14 REGISTER
        { "sdp01", 406 },      // 3.3.15
        { "inv2543", 480 },    // 3.4.1 INVITE processed
    };

    [Theory]
    [MemberData(nameof(Rfc4475UaOutcomes))]
    public async Task Rfc4475MessagesGetTheUserAgentOutcome(string file, int status)
    {
        await using StackHarness harness = StackHarness.Create();
        byte[] bytes = SipMessageTestSupport.Rfc4475(file);
        SipRequest request = SipMessageTestSupport.ParseRequest(bytes);
        SipTransportProtocol protocol = request.TopVia!.Transport.Equals("UDP", StringComparison.OrdinalIgnoreCase) ? SipTransportProtocol.Udp : SipTransportProtocol.Tcp;
        harness.Peer.Send(StackHarness.StackEndPoint, bytes, protocol);
        await UaWait.UntilAsync(() => harness.Network.Log.Any(p => p.From.Equals(StackHarness.StackEndPoint) && IsFinal(p.Text, request.CallId)));
        SipLoopPacket answer = harness.Network.Log.First(p => p.From.Equals(StackHarness.StackEndPoint) && IsFinal(p.Text, request.CallId));
        Assert.StartsWith($"SIP/2.0 {status} ", answer.Text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Rfc4475ResponseWithTwoViasIsDiscarded()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Send(StackHarness.StackEndPoint, SipMessageTestSupport.Rfc4475("bcast"));
        await UaWait.UntilAsync(() => harness.Stack.Statistics.UnmatchedResponses == 1);
        Assert.DoesNotContain(harness.Network.Log, p => p.From.Equals(StackHarness.StackEndPoint));
    }

    private static string? Joined(SipResponse response, string name) =>
        response.Headers.GetAll(name) is { Count: > 0 } values ? string.Join(", ", values) : null;

    private static bool IsFinal(string text, string callId) =>
        text.StartsWith("SIP/2.0 ", StringComparison.Ordinal) && !text.StartsWith("SIP/2.0 1", StringComparison.Ordinal) &&
        text.Contains(callId, StringComparison.Ordinal);
}
