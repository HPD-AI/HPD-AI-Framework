#nullable enable

using System.Net;
using System.Net.Sockets;
using HPD.Audio.Calls;
using HPD.Media.Sip;

namespace HPD.Audio.Sip.Tests.Calls;

/// <summary>
/// Design section 8 and 12.2: every row of the failure table driven over the wire by a scripted peer (final responses,
/// Reason precedence, provider capacity markers), plus the rows without a response (no answer before Timer B, a refused
/// transport, refused credentials, a redirect not followed), and the unit table of <see cref="SipCallOutcomes"/>.
/// </summary>
public sealed class SipCallFailureMappingTests
{
    public static TheoryData<int, string, string?, string?, AudioCallFailure> Rows => new()
    {
        { 486, "Busy Here", null, null, AudioCallFailure.RemoteBusy },
        { 600, "Busy Everywhere", null, null, AudioCallFailure.RemoteBusy },
        { 408, "Request Timeout", null, null, AudioCallFailure.NoAnswer },
        { 480, "Temporarily Unavailable", null, null, AudioCallFailure.NoAnswer },
        { 603, "Decline", null, null, AudioCallFailure.Declined },
        { 403, "Forbidden", null, null, AudioCallFailure.Declined },
        { 607, "Unwanted", null, null, AudioCallFailure.Declined },
        { 404, "Not Found", null, null, AudioCallFailure.NotFound },
        { 410, "Gone", null, null, AudioCallFailure.NotFound },
        { 484, "Address Incomplete", null, null, AudioCallFailure.NotFound },
        { 485, "Ambiguous", null, null, AudioCallFailure.NotFound },
        { 604, "Does Not Exist Anywhere", null, null, AudioCallFailure.NotFound },
        { 488, "Not Acceptable Here", null, null, AudioCallFailure.NotAcceptable },
        { 606, "Not Acceptable", null, null, AudioCallFailure.NotAcceptable },
        { 415, "Unsupported Media Type", null, null, AudioCallFailure.NotAcceptable },
        { 406, "Not Acceptable", null, null, AudioCallFailure.NotAcceptable },
        { 500, "Server Internal Error", null, null, AudioCallFailure.Unreachable },
        { 502, "Bad Gateway", null, null, AudioCallFailure.Unreachable },
        { 503, "Trunk CPS limit exceeded", null, null, AudioCallFailure.Unreachable },
        { 400, "Bad Request", null, null, AudioCallFailure.Unreachable },
        { 420, "Bad Extension", null, null, AudioCallFailure.Unreachable },

        // The Reason's Q.850 cause wins over the status code (RFC 6432); cause 16 leaves the status to decide.
        { 500, "Server Internal Error", "Reason", "Q.850;cause=17", AudioCallFailure.RemoteBusy },
        { 480, "Temporarily Unavailable", "Reason", "Q.850;cause=21", AudioCallFailure.Declined },
        { 486, "Busy Here", "Reason", "Q.850;cause=34", AudioCallFailure.Unreachable },
        { 503, "Service Unavailable", "Reason", "Q.850;cause=1", AudioCallFailure.NotFound },
        { 404, "Not Found", "Reason", "Q.850;cause=16", AudioCallFailure.NotFound },
        { 603, "Decline", "Reason", "Q.850;cause=19", AudioCallFailure.NoAnswer },
        { 403, "Forbidden", "Reason", "Q.850;cause=88", AudioCallFailure.NotAcceptable },
        // Not a Q.850 cause (Asterisk sends "603 Decline" with cause=0) or a cause the table does not list: the status decides.
        { 603, "Decline", "Reason", "Q.850;cause=0", AudioCallFailure.Declined },
        { 486, "Busy Here", "Reason", "Q.850;cause=99", AudioCallFailure.RemoteBusy },
        { 404, "Not Found", "Reason", "Q.850;cause=200", AudioCallFailure.NotFound },

        // Capacity is not busy: provider markers on 486 and 403.
        { 486, "Busy Here", "X-Twilio-Error", "32011 Concurrent call limit exceeded", AudioCallFailure.Unreachable },
        { 403, "D12", null, null, AudioCallFailure.Unreachable },
        { 486, "Busy Here D56", null, null, AudioCallFailure.Unreachable },
        { 403, "Forbidden", "Warning", "399 sip.telnyx.com \"D5 channel limit\"", AudioCallFailure.Unreachable },
        { 486, "Busy Here", "Warning", "399 bandwidth \"no marker\"", AudioCallFailure.RemoteBusy }
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task FinalResponse_MapsToFailure(int status, string reason, string? header, string? value, AudioCallFailure expected)
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { Manual = true, BindAddress = IPAddress.Loopback });
        SipAudioCall call = CallKit.Dial(a, SipUri.Parse($"sip:+15550001111@127.0.0.1:{peer.LocalEndPoint.Port}"), CallKit.Options with { FollowRedirects = false });
        _ = call.StartOutboundAsync(CallKit.Timeout);

        ScriptedSipDatagram invite = await peer.TakeAsync(m => m.IsRequest && m.Method == "INVITE");
        SipWireMessage response = peer.CreateResponse(invite.Wire, invite.Source, status, reason, "rejecting");
        if (header is not null)
        {
            response.Add(header, value!);
        }

        await peer.SendRawAsync(response.ToBytes(), invite.Source);
        await call.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallEnd.Failed, call.End);
        Assert.Equal(expected, call.Failure);
        Assert.Equal(status, call.Termination!.StatusCode);
        AudioCallException failure = await Assert.ThrowsAsync<AudioCallException>(() => call.WaitForConnectedAsync());
        Assert.Equal(expected, failure.Reason);
        Assert.Null(call.Session);
    }

    [Fact]
    public async Task Redirect_NotFollowed_IsUnreachable()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { Manual = true, BindAddress = IPAddress.Loopback });
        SipAudioCall call = CallKit.Dial(a, SipUri.Parse($"sip:x@127.0.0.1:{peer.LocalEndPoint.Port}"));
        _ = call.StartOutboundAsync(CallKit.Timeout);
        ScriptedSipDatagram invite = await peer.TakeAsync(m => m.IsRequest && m.Method == "INVITE");

        // A tel: Contact is not followed (only sip and sips are).
        await peer.SendRawAsync(peer.CreateResponse(invite.Wire, invite.Source, 302, "Moved Temporarily", "r").Add("Contact", "<tel:+15550002222>").ToBytes(), invite.Source);
        await call.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallFailure.Unreachable, call.Failure);
        Assert.Equal(SipSessionEndCause.Redirected, call.Termination!.Cause);
    }

    [Fact]
    public async Task Challenge_WithoutCredentials_IsAuthenticationFailed()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { Manual = true, BindAddress = IPAddress.Loopback });
        SipAudioCall call = CallKit.Dial(a, SipUri.Parse($"sip:x@127.0.0.1:{peer.LocalEndPoint.Port}"));
        _ = call.StartOutboundAsync(CallKit.Timeout);
        ScriptedSipDatagram invite = await peer.TakeAsync(m => m.IsRequest && m.Method == "INVITE");
        await peer.SendRawAsync(
            peer.CreateResponse(invite.Wire, invite.Source, 407, "Proxy Authentication Required", "auth")
                .Add("Proxy-Authenticate", "Digest realm=\"trunk.example\", nonce=\"abc123\", algorithm=MD5, qop=\"auth\"").ToBytes(),
            invite.Source);
        await call.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallFailure.AuthenticationFailed, call.Failure);
    }

    [Fact]
    public async Task NoResponseBeforeTimerB_IsUnreachable()
    {
        await using CallStack a = await CallStack.StartAsync("a", options => options with { Timers = new SipTimerOptions { T1 = TimeSpan.FromMilliseconds(20), T2 = TimeSpan.FromMilliseconds(200) } });
        await using ScriptedSipPeer peer = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { Manual = true, BindAddress = IPAddress.Loopback });
        SipAudioCall call = CallKit.Dial(a, SipUri.Parse($"sip:x@127.0.0.1:{peer.LocalEndPoint.Port}"));
        _ = call.StartOutboundAsync(CallKit.Timeout);

        await call.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallFailure.Unreachable, call.Failure);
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
        SipAudioCall call = CallKit.Dial(a, SipUri.Parse($"sip:x@127.0.0.1:{closed};transport=tcp"), configure: invite => invite with { Transport = SipTransportProtocol.Tcp });
        _ = call.StartOutboundAsync(CallKit.Timeout);

        await call.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallFailure.Unreachable, call.Failure);
        Assert.True(call.Termination!.Cause is SipSessionEndCause.TransportFailed or SipSessionEndCause.Timeout, $"Ended {call.Termination.Cause}.");
    }

    [Theory]
    [InlineData(486, AudioCallFailure.RemoteBusy)]
    [InlineData(600, AudioCallFailure.RemoteBusy)]
    [InlineData(408, AudioCallFailure.NoAnswer)]
    [InlineData(480, AudioCallFailure.NoAnswer)]
    [InlineData(603, AudioCallFailure.Declined)]
    [InlineData(403, AudioCallFailure.Declined)]
    [InlineData(699, AudioCallFailure.Declined)]
    [InlineData(404, AudioCallFailure.NotFound)]
    [InlineData(410, AudioCallFailure.NotFound)]
    [InlineData(484, AudioCallFailure.NotFound)]
    [InlineData(485, AudioCallFailure.NotFound)]
    [InlineData(604, AudioCallFailure.NotFound)]
    [InlineData(401, AudioCallFailure.AuthenticationFailed)]
    [InlineData(407, AudioCallFailure.AuthenticationFailed)]
    [InlineData(488, AudioCallFailure.NotAcceptable)]
    [InlineData(606, AudioCallFailure.NotAcceptable)]
    [InlineData(415, AudioCallFailure.NotAcceptable)]
    [InlineData(406, AudioCallFailure.NotAcceptable)]
    [InlineData(500, AudioCallFailure.Unreachable)]
    [InlineData(503, AudioCallFailure.Unreachable)]
    [InlineData(599, AudioCallFailure.Unreachable)]
    [InlineData(302, AudioCallFailure.Unreachable)]
    [InlineData(422, AudioCallFailure.Unreachable)]
    public void StatusTable(int status, AudioCallFailure expected) => Assert.Equal(expected, SipCallOutcomes.MapStatus(status));

    [Theory]
    [InlineData(17, AudioCallFailure.RemoteBusy)]
    [InlineData(18, AudioCallFailure.NoAnswer)]
    [InlineData(19, AudioCallFailure.NoAnswer)]
    [InlineData(20, AudioCallFailure.NoAnswer)]
    [InlineData(31, AudioCallFailure.NoAnswer)]
    [InlineData(21, AudioCallFailure.Declined)]
    [InlineData(1, AudioCallFailure.NotFound)]
    [InlineData(2, AudioCallFailure.NotFound)]
    [InlineData(3, AudioCallFailure.NotFound)]
    [InlineData(22, AudioCallFailure.NotFound)]
    [InlineData(28, AudioCallFailure.NotFound)]
    [InlineData(65, AudioCallFailure.NotAcceptable)]
    [InlineData(79, AudioCallFailure.NotAcceptable)]
    [InlineData(88, AudioCallFailure.NotAcceptable)]
    [InlineData(27, AudioCallFailure.Unreachable)]
    [InlineData(34, AudioCallFailure.Unreachable)]
    [InlineData(38, AudioCallFailure.Unreachable)]
    [InlineData(41, AudioCallFailure.Unreachable)]
    [InlineData(42, AudioCallFailure.Unreachable)]
    [InlineData(47, AudioCallFailure.Unreachable)]
    [InlineData(102, AudioCallFailure.Unreachable)]
    [InlineData(111, AudioCallFailure.Unreachable)]
    [InlineData(127, AudioCallFailure.Unreachable)]
    public void Q850Table(int cause, AudioCallFailure expected) => Assert.Equal(expected, SipCallOutcomes.MapQ850(cause));

    [Fact]
    public void Terminations_ClassifyToCallEnds()
    {
        static (AudioCallEnd, AudioCallFailure?) Of(SipSessionEndCause cause, int? status = null) =>
            SipCallOutcomes.Classify(new SipSessionTermination(cause, SipSessionEndedBy.Remote) { StatusCode = status });

        Assert.Equal((AudioCallEnd.RemoteHungUp, null), Of(SipSessionEndCause.RemoteBye));
        Assert.Equal((AudioCallEnd.RemoteHungUp, null), Of(SipSessionEndCause.RemoteCancel));
        Assert.Equal((AudioCallEnd.Failed, AudioCallFailure.RemoteBusy), Of(SipSessionEndCause.RemoteReject, 486));
        Assert.Equal((AudioCallEnd.Failed, AudioCallFailure.Unreachable), Of(SipSessionEndCause.Redirected, 302));
        Assert.Equal((AudioCallEnd.Failed, AudioCallFailure.AuthenticationFailed), Of(SipSessionEndCause.AuthenticationFailed, 401));
        Assert.Equal((AudioCallEnd.Failed, AudioCallFailure.NotAcceptable), Of(SipSessionEndCause.OfferAnswerFailed));
        Assert.Equal((AudioCallEnd.RemoteHungUp, null), Of(SipSessionEndCause.DialogTerminated, 481));
        Assert.Equal((AudioCallEnd.Failed, AudioCallFailure.Unreachable), Of(SipSessionEndCause.DialogTerminated, 408));
        Assert.Equal((AudioCallEnd.Failed, AudioCallFailure.Unreachable), Of(SipSessionEndCause.Timeout));
        Assert.Equal((AudioCallEnd.Failed, AudioCallFailure.Unreachable), Of(SipSessionEndCause.TransportFailed));
        Assert.Equal((AudioCallEnd.Failed, AudioCallFailure.Unreachable), Of(SipSessionEndCause.AckTimeout));
        Assert.Equal((AudioCallEnd.Failed, AudioCallFailure.Unreachable), Of(SipSessionEndCause.SessionExpired));
        Assert.Equal((AudioCallEnd.Failed, AudioCallFailure.Unreachable), Of(SipSessionEndCause.PrackTimeout));
        Assert.Equal((AudioCallEnd.HungUp, null), Of(SipSessionEndCause.LocalBye));
    }
}
