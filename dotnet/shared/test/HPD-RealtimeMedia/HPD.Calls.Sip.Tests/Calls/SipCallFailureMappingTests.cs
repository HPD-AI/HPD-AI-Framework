#nullable enable

using System.Net;
using System.Net.Sockets;
using HPD.Calls;
using HPD.Media.Sip;

namespace HPD.Calls.Sip.Tests.Calls;

/// <summary>
/// Design section 8 and 12.2: every row of the failure table driven over the wire by a scripted peer (final responses,
/// Reason precedence, provider capacity markers), plus the rows without a response (no answer before Timer B, a refused
/// transport, refused credentials, a redirect not followed), and the unit table of <see cref="SipCallOutcomes"/>.
/// </summary>
public sealed class SipCallFailureMappingTests
{
    public static TheoryData<int, string, string?, string?, CallFailure> Rows => new()
    {
        { 486, "Busy Here", null, null, CallFailure.RemoteBusy },
        { 600, "Busy Everywhere", null, null, CallFailure.RemoteBusy },
        { 408, "Request Timeout", null, null, CallFailure.NoAnswer },
        { 480, "Temporarily Unavailable", null, null, CallFailure.NoAnswer },
        { 603, "Decline", null, null, CallFailure.Declined },
        { 403, "Forbidden", null, null, CallFailure.Declined },
        { 607, "Unwanted", null, null, CallFailure.Declined },
        { 404, "Not Found", null, null, CallFailure.NotFound },
        { 410, "Gone", null, null, CallFailure.NotFound },
        { 484, "Address Incomplete", null, null, CallFailure.NotFound },
        { 485, "Ambiguous", null, null, CallFailure.NotFound },
        { 604, "Does Not Exist Anywhere", null, null, CallFailure.NotFound },
        { 488, "Not Acceptable Here", null, null, CallFailure.NotAcceptable },
        { 606, "Not Acceptable", null, null, CallFailure.NotAcceptable },
        { 415, "Unsupported Media Type", null, null, CallFailure.NotAcceptable },
        { 406, "Not Acceptable", null, null, CallFailure.NotAcceptable },
        { 500, "Server Internal Error", null, null, CallFailure.Unreachable },
        { 502, "Bad Gateway", null, null, CallFailure.Unreachable },
        { 503, "Trunk CPS limit exceeded", null, null, CallFailure.Unreachable },
        { 400, "Bad Request", null, null, CallFailure.Unreachable },
        { 420, "Bad Extension", null, null, CallFailure.Unreachable },

        // The Reason's Q.850 cause wins over the status code (RFC 6432); cause 16 leaves the status to decide.
        { 500, "Server Internal Error", "Reason", "Q.850;cause=17", CallFailure.RemoteBusy },
        { 480, "Temporarily Unavailable", "Reason", "Q.850;cause=21", CallFailure.Declined },
        { 486, "Busy Here", "Reason", "Q.850;cause=34", CallFailure.Unreachable },
        { 503, "Service Unavailable", "Reason", "Q.850;cause=1", CallFailure.NotFound },
        { 404, "Not Found", "Reason", "Q.850;cause=16", CallFailure.NotFound },
        { 603, "Decline", "Reason", "Q.850;cause=19", CallFailure.NoAnswer },
        { 403, "Forbidden", "Reason", "Q.850;cause=88", CallFailure.NotAcceptable },
        // Not a Q.850 cause (Asterisk sends "603 Decline" with cause=0) or a cause the table does not list: the status decides.
        { 603, "Decline", "Reason", "Q.850;cause=0", CallFailure.Declined },
        { 486, "Busy Here", "Reason", "Q.850;cause=99", CallFailure.RemoteBusy },
        { 404, "Not Found", "Reason", "Q.850;cause=200", CallFailure.NotFound },

        // Capacity is not busy: provider markers on 486 and 403.
        { 486, "Busy Here", "X-Twilio-Error", "32011 Concurrent call limit exceeded", CallFailure.Unreachable },
        { 403, "D12", null, null, CallFailure.Unreachable },
        { 486, "Busy Here D56", null, null, CallFailure.Unreachable },
        { 403, "Forbidden", "Warning", "399 sip.telnyx.com \"D5 channel limit\"", CallFailure.Unreachable },
        { 486, "Busy Here", "Warning", "399 bandwidth \"no marker\"", CallFailure.RemoteBusy }
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task FinalResponse_MapsToFailure(int status, string reason, string? header, string? value, CallFailure expected)
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { Manual = true, BindAddress = IPAddress.Loopback });
        SipCall call = CallKit.Dial(a, SipUri.Parse($"sip:+15550001111@127.0.0.1:{peer.LocalEndPoint.Port}"), CallKit.Options with { FollowRedirects = false });
        _ = call.StartOutboundAsync(CallKit.Timeout);

        ScriptedSipDatagram invite = await peer.TakeAsync(m => m.IsRequest && m.Method == "INVITE");
        SipWireMessage response = peer.CreateResponse(invite.Wire, invite.Source, status, reason, "rejecting");
        if (header is not null)
        {
            response.Add(header, value!);
        }

        await peer.SendRawAsync(response.ToBytes(), invite.Source);
        await call.WaitForEndAsync().WithTimeout();
        Assert.Equal(CallEnd.Failed, call.End);
        Assert.Equal(expected, call.Failure);
        Assert.Equal(status, call.Termination!.StatusCode);
        CallException failure = await Assert.ThrowsAsync<CallException>(() => call.WaitForConnectedAsync());
        Assert.Equal(expected, failure.Reason);
        Assert.Null(call.GetPipeline(call.Audio));
    }

    [Fact]
    public async Task Redirect_NotFollowed_IsUnreachable()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { Manual = true, BindAddress = IPAddress.Loopback });
        SipCall call = CallKit.Dial(a, SipUri.Parse($"sip:x@127.0.0.1:{peer.LocalEndPoint.Port}"));
        _ = call.StartOutboundAsync(CallKit.Timeout);
        ScriptedSipDatagram invite = await peer.TakeAsync(m => m.IsRequest && m.Method == "INVITE");

        // A tel: Contact is not followed (only sip and sips are).
        await peer.SendRawAsync(peer.CreateResponse(invite.Wire, invite.Source, 302, "Moved Temporarily", "r").Add("Contact", "<tel:+15550002222>").ToBytes(), invite.Source);
        await call.WaitForEndAsync().WithTimeout();
        Assert.Equal(CallFailure.Unreachable, call.Failure);
        Assert.Equal(SipSessionEndCause.Redirected, call.Termination!.Cause);
    }

    [Fact]
    public async Task Challenge_WithoutCredentials_IsAuthenticationFailed()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { Manual = true, BindAddress = IPAddress.Loopback });
        SipCall call = CallKit.Dial(a, SipUri.Parse($"sip:x@127.0.0.1:{peer.LocalEndPoint.Port}"));
        _ = call.StartOutboundAsync(CallKit.Timeout);
        ScriptedSipDatagram invite = await peer.TakeAsync(m => m.IsRequest && m.Method == "INVITE");
        await peer.SendRawAsync(
            peer.CreateResponse(invite.Wire, invite.Source, 407, "Proxy Authentication Required", "auth")
                .Add("Proxy-Authenticate", "Digest realm=\"trunk.example\", nonce=\"abc123\", algorithm=MD5, qop=\"auth\"").ToBytes(),
            invite.Source);
        await call.WaitForEndAsync().WithTimeout();
        Assert.Equal(CallFailure.AuthenticationFailed, call.Failure);
    }

    [Fact]
    public async Task NoResponseBeforeTimerB_IsUnreachable()
    {
        await using CallStack a = await CallStack.StartAsync("a", options => options with { Timers = new SipTimerOptions { T1 = TimeSpan.FromMilliseconds(20), T2 = TimeSpan.FromMilliseconds(200) } });
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { Manual = true, BindAddress = IPAddress.Loopback });
        SipCall call = CallKit.Dial(a, SipUri.Parse($"sip:x@127.0.0.1:{peer.LocalEndPoint.Port}"));
        _ = call.StartOutboundAsync(CallKit.Timeout);

        await call.WaitForEndAsync().WithTimeout();
        Assert.Equal(CallFailure.Unreachable, call.Failure);
        Assert.Equal(SipSessionEndCause.Timeout, call.Termination!.Cause);
        Assert.True(peer.All(m => m.IsRequest && m.Method == "INVITE").Count > 1, "Timer A retransmitted the INVITE.");
    }

    [Fact]
    public async Task TransportRefused_IsUnreachable()
    {
        await using CallStack a = await CallStack.StartAsync("a", options => options with
        {
            Listeners = [.. options.Listeners, new SipListenerOptions { Protocol = SipTransportProtocol.Tcp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) }]
        });
        using var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        int closed = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        SipCall call = CallKit.Dial(a, SipUri.Parse($"sip:x@127.0.0.1:{closed};transport=tcp"), configure: invite => invite with { Transport = SipTransportProtocol.Tcp });
        _ = call.StartOutboundAsync(CallKit.Timeout);

        await call.WaitForEndAsync().WithTimeout();
        Assert.Equal(CallFailure.Unreachable, call.Failure);
        Assert.True(call.Termination!.Cause is SipSessionEndCause.TransportFailed or SipSessionEndCause.Timeout, $"Ended {call.Termination.Cause}.");
    }

    [Theory]
    [InlineData(486, CallFailure.RemoteBusy)]
    [InlineData(600, CallFailure.RemoteBusy)]
    [InlineData(408, CallFailure.NoAnswer)]
    [InlineData(480, CallFailure.NoAnswer)]
    [InlineData(603, CallFailure.Declined)]
    [InlineData(403, CallFailure.Declined)]
    [InlineData(699, CallFailure.Declined)]
    [InlineData(404, CallFailure.NotFound)]
    [InlineData(410, CallFailure.NotFound)]
    [InlineData(484, CallFailure.NotFound)]
    [InlineData(485, CallFailure.NotFound)]
    [InlineData(604, CallFailure.NotFound)]
    [InlineData(401, CallFailure.AuthenticationFailed)]
    [InlineData(407, CallFailure.AuthenticationFailed)]
    [InlineData(488, CallFailure.NotAcceptable)]
    [InlineData(606, CallFailure.NotAcceptable)]
    [InlineData(415, CallFailure.NotAcceptable)]
    [InlineData(406, CallFailure.NotAcceptable)]
    [InlineData(500, CallFailure.Unreachable)]
    [InlineData(503, CallFailure.Unreachable)]
    [InlineData(599, CallFailure.Unreachable)]
    [InlineData(302, CallFailure.Unreachable)]
    [InlineData(422, CallFailure.Unreachable)]
    public void StatusTable(int status, CallFailure expected) => Assert.Equal(expected, SipCallOutcomes.MapStatus(status));

    [Theory]
    [InlineData(17, CallFailure.RemoteBusy)]
    [InlineData(18, CallFailure.NoAnswer)]
    [InlineData(19, CallFailure.NoAnswer)]
    [InlineData(20, CallFailure.NoAnswer)]
    [InlineData(31, CallFailure.NoAnswer)]
    [InlineData(21, CallFailure.Declined)]
    [InlineData(1, CallFailure.NotFound)]
    [InlineData(2, CallFailure.NotFound)]
    [InlineData(3, CallFailure.NotFound)]
    [InlineData(22, CallFailure.NotFound)]
    [InlineData(28, CallFailure.NotFound)]
    [InlineData(65, CallFailure.NotAcceptable)]
    [InlineData(79, CallFailure.NotAcceptable)]
    [InlineData(88, CallFailure.NotAcceptable)]
    [InlineData(27, CallFailure.Unreachable)]
    [InlineData(34, CallFailure.Unreachable)]
    [InlineData(38, CallFailure.Unreachable)]
    [InlineData(41, CallFailure.Unreachable)]
    [InlineData(42, CallFailure.Unreachable)]
    [InlineData(47, CallFailure.Unreachable)]
    [InlineData(102, CallFailure.Unreachable)]
    [InlineData(111, CallFailure.Unreachable)]
    [InlineData(127, CallFailure.Unreachable)]
    public void Q850Table(int cause, CallFailure expected) => Assert.Equal(expected, SipCallOutcomes.MapQ850(cause));

    [Fact]
    public void Terminations_ClassifyToCallEnds()
    {
        static (CallEnd, CallFailure?) Of(SipSessionEndCause cause, int? status = null) =>
            SipCallOutcomes.Classify(new SipSessionTermination(cause, SipSessionEndedBy.Remote) { StatusCode = status });

        Assert.Equal((CallEnd.RemoteHungUp, null), Of(SipSessionEndCause.RemoteBye));
        Assert.Equal((CallEnd.RemoteHungUp, null), Of(SipSessionEndCause.RemoteCancel));
        Assert.Equal((CallEnd.Failed, CallFailure.RemoteBusy), Of(SipSessionEndCause.RemoteReject, 486));
        Assert.Equal((CallEnd.Failed, CallFailure.Unreachable), Of(SipSessionEndCause.Redirected, 302));
        Assert.Equal((CallEnd.Failed, CallFailure.AuthenticationFailed), Of(SipSessionEndCause.AuthenticationFailed, 401));
        Assert.Equal((CallEnd.Failed, CallFailure.NotAcceptable), Of(SipSessionEndCause.OfferAnswerFailed));
        Assert.Equal((CallEnd.RemoteHungUp, null), Of(SipSessionEndCause.DialogTerminated, 481));
        Assert.Equal((CallEnd.Failed, CallFailure.Unreachable), Of(SipSessionEndCause.DialogTerminated, 408));
        Assert.Equal((CallEnd.Failed, CallFailure.Unreachable), Of(SipSessionEndCause.Timeout));
        Assert.Equal((CallEnd.Failed, CallFailure.Unreachable), Of(SipSessionEndCause.TransportFailed));
        Assert.Equal((CallEnd.Failed, CallFailure.Unreachable), Of(SipSessionEndCause.AckTimeout));
        Assert.Equal((CallEnd.Failed, CallFailure.Unreachable), Of(SipSessionEndCause.SessionExpired));
        Assert.Equal((CallEnd.Failed, CallFailure.Unreachable), Of(SipSessionEndCause.PrackTimeout));
        Assert.Equal((CallEnd.HungUp, null), Of(SipSessionEndCause.LocalBye));
    }
}
