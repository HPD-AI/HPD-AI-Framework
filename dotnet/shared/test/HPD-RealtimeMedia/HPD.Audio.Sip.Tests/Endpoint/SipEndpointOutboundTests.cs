#nullable enable

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using HPD.Audio.Calls;
using HPD.Audio.Sip.Tests.Calls;
using HPD.Media.Sip;
using static HPD.Audio.Sip.Tests.Endpoint.EndpointKit;

namespace HPD.Audio.Sip.Tests.Endpoint;

/// <summary>
/// Design 12.2, outbound calls placed by <see cref="SipEndpoint.PlaceCallAsync"/> (design section 6.2): every failure row of
/// section 8 against a raw SIP stack, the ringing timeout, digest, limits (concurrency, calls-per-second pacing and its wait
/// timeout), digits after answer, direct SIP URI calls, and request validation.
/// </summary>
public sealed class SipEndpointOutboundTests
{
    [Theory]
    [InlineData(486, AudioCallFailure.RemoteBusy)]
    [InlineData(600, AudioCallFailure.RemoteBusy)]
    [InlineData(408, AudioCallFailure.NoAnswer)]
    [InlineData(480, AudioCallFailure.NoAnswer)]
    [InlineData(603, AudioCallFailure.Declined)]
    [InlineData(403, AudioCallFailure.Declined)]
    [InlineData(404, AudioCallFailure.NotFound)]
    [InlineData(410, AudioCallFailure.NotFound)]
    [InlineData(484, AudioCallFailure.NotFound)]
    [InlineData(604, AudioCallFailure.NotFound)]
    [InlineData(488, AudioCallFailure.NotAcceptable)]
    [InlineData(606, AudioCallFailure.NotAcceptable)]
    [InlineData(500, AudioCallFailure.Unreachable)]
    [InlineData(503, AudioCallFailure.Unreachable)]
    [InlineData(420, AudioCallFailure.Unreachable)]
    public async Task FinalResponse_MapsToTheFailure_AndReleasesTheTrunkSlot(int status, AudioCallFailure expected)
    {
        await using CallStack peer = await CallStack.StartAsync("peer");
        peer.Stack.IncomingInvite = async (invite, _) => await invite.RejectAsync(status);
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [TrunkTo(peer)] });

        SipAudioCall call = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(expected, await OutcomeAsync(call));
        Assert.Equal(status, call.Termination?.StatusCode);
        await ClosedAsync(call);
        Assert.Equal(AudioCallEnd.Failed, call.End);
        await DrainedAsync(caller);
        Assert.Equal(0, caller.Endpoint.Trunks[0].ActiveCalls);
    }

    [Fact]
    public async Task NoListener_FailsUnreachable()
    {
        int closedPort;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            closedPort = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        var trunk = new SipTrunk { Name = "gone", Outbound = new SipOutboundTrunk { Address = $"127.0.0.1:{closedPort}", Transport = SipTransportProtocol.Tcp, Numbers = ["+15551110000"] } };
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", SipTransportProtocol.Tcp, o => o with { Trunks = [trunk] });

        SipAudioCall call = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(AudioCallFailure.Unreachable, await OutcomeAsync(call));
        await DrainedAsync(caller);
    }

    [Fact]
    public async Task RingingTimeout_CancelsAndFailsNoAnswer()
    {
        await using CallStack peer = await CallStack.StartAsync("peer");
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [TrunkTo(peer)] });

        SipAudioCall call = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000") with { RingingTimeout = TimeSpan.FromSeconds(1) });
        SipAudioCall ringing = CallKit.Incoming(await peer.NextInviteAsync());
        await ringing.RingAsync(TimeSpan.FromMinutes(1));

        Assert.Equal(AudioCallFailure.NoAnswer, await OutcomeAsync(call));
        await ClosedAsync(ringing);
        Assert.Equal(AudioCallEnd.RemoteHungUp, ringing.End);
        Assert.Contains(caller.Sent(text => CallKit.IsRequest(text, "CANCEL")), _ => true);
        await DrainedAsync(caller);
    }

    [Fact]
    public async Task Digest_TrunkCredentialsAnswerTheChallenge_WrongOnesFailAuthenticationFailed()
    {
        var digest = new SipDigestServer(new SipDigestServerOptions { Realm = "peer.test", Key = RandomNumberGenerator.GetBytes(32) });
        await using CallStack peer = await CallStack.StartAsync("peer", options => options with
        {
            InboundAuthentication = new SipInboundAuthenticationOptions
            {
                Server = digest,
                Lookup = (user, _, _) => ValueTask.FromResult(user == "acme" ? new SipDigestSecret { Password = "right" } : null)
            }
        });
        SipTrunk right = TrunkTo(peer, "right") with { Outbound = TrunkTo(peer).Outbound! with { Credentials = Credentials("acme", "right") } };
        SipTrunk wrong = TrunkTo(peer, "wrong") with { Outbound = TrunkTo(peer).Outbound! with { Credentials = Credentials("acme", "wrong") } };
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [right, wrong] });

        SipAudioCall good = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000", "right"));
        SipAudioCall answered = CallKit.Incoming(await peer.NextInviteAsync());
        await answered.AnswerAsync();
        await good.WaitForConnectedAsync().WithTimeout();
        await good.HangUpAsync();

        SipAudioCall bad = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000", "wrong"));
        Assert.Equal(AudioCallFailure.AuthenticationFailed, await OutcomeAsync(bad));
        await DrainedAsync(caller);
    }

    [Fact]
    public async Task ConcurrencyLimit_SecondCallBusy_SlotReturnsAfterTheFirstEnds()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [LoopbackInbound()] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with
        {
            Trunks = [callee.TrunkTo(configure: outbound => outbound with { MaxConcurrentCalls = 1 })]
        });

        SipAudioCall first = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        await first.WaitForConnectedAsync().WithTimeout();
        AudioCallException busy = await Assert.ThrowsAsync<AudioCallException>(async () => await caller.Endpoint.PlaceCallAsync(Dial("+15552220001")));
        Assert.Equal(AudioCallFailure.Busy, busy.Reason);
        SipTrunkStatus status = caller.Endpoint.Trunks[0];
        Assert.Equal(1, status.ActiveCalls);
        Assert.Equal(1, status.RefusedCalls);
        Assert.Equal(1, status.MaxConcurrentCalls);

        await first.HangUpAsync();
        await DrainedAsync(caller);
        SipAudioCall third = await caller.Endpoint.PlaceCallAsync(Dial("+15552220002"));
        await third.WaitForConnectedAsync().WithTimeout();
        await third.HangUpAsync();
    }

    [Fact]
    public async Task CallsPerSecond_PacesTheNextCall_AndRefusesBeyondTheWait()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [LoopbackInbound()] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with
        {
            Trunks = [callee.TrunkTo(configure: outbound => outbound with { MaxCallsPerSecond = 2, CallsPerSecondWait = TimeSpan.FromMilliseconds(600) })]
        });

        SipAudioCall first = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        var clock = Stopwatch.StartNew();
        Task<SipAudioCall> second = caller.Endpoint.PlaceCallAsync(Dial("+15552220001")).AsTask();
        await CallKit.EventuallyAsync(() => caller.Endpoint.Trunks[0].WaitingCalls == 1, "the second call waits for its slot");

        // The third call's slot is 1 s after the first, beyond the 600 ms wait.
        AudioCallException refused = await Assert.ThrowsAsync<AudioCallException>(async () => await caller.Endpoint.PlaceCallAsync(Dial("+15552220002")));
        Assert.Equal(AudioCallFailure.Busy, refused.Reason);
        SipAudioCall paced = await second.WithTimeout();
        Assert.True(clock.Elapsed >= TimeSpan.FromMilliseconds(400), $"the second call started after {clock.Elapsed.TotalMilliseconds} ms");
        await first.WaitForConnectedAsync().WithTimeout();
        await paced.WaitForConnectedAsync().WithTimeout();
        Assert.Equal(1, caller.Endpoint.Trunks[0].RefusedCalls);
        await first.HangUpAsync();
        await paced.HangUpAsync();
        await DrainedAsync(caller);
    }

    [Fact]
    public async Task DigitsAfterAnswer_SentOnConnectWithPauses()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [LoopbackInbound()] });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with { Trunks = [callee.TrunkTo()] });
        Task<List<DtmfEvent>>? reading = null;
        callee.OnCall = async (call, token) =>
        {
            reading = CallKit.ReadDigitsAsync(call, 3, TimeSpan.FromSeconds(10));
            await Task.Delay(Timeout.Infinite, token);
        };

        SipAudioCall call = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000") with { DigitsAfterAnswer = "12w3" });
        await callee.NextCallAsync();
        await call.WaitForConnectedAsync().WithTimeout();
        await CallKit.EventuallyAsync(() => reading is not null, "the handler reads digits");
        List<DtmfEvent> digits = await reading!.WithTimeout();
        Assert.Equal([DtmfDigit.One, DtmfDigit.Two, DtmfDigit.Three], digits.Select(digit => digit.Digit));
        Assert.All(digits, digit => Assert.Equal(DtmfSource.Rfc4733, digit.Source));
        TimeSpan pause = digits[2].StartedAt - digits[1].StartedAt;
        Assert.True(pause >= TimeSpan.FromMilliseconds(450), $"the 'w' pause was {pause.TotalMilliseconds} ms");
        await call.HangUpAsync();
    }

    [Fact]
    public async Task DirectSipUri_WithoutATrunk_ReachesTheTargetWithIdentity()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { AcceptCallsWithoutTrunk = true });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller");

        SipAudioCall call = await caller.Endpoint.PlaceCallAsync(new SipDialRequest { To = callee.Uri("bob"), From = "alice", DisplayName = "Alice Example" });
        SipAudioCall incoming = await callee.NextSipCallAsync();
        await call.WaitForConnectedAsync().WithTimeout();
        Assert.Null(call.Info.Trunk);
        Assert.Equal("bob", incoming.Info.CalledUri.User);
        Assert.Equal("alice", incoming.Info.CallerUri.User);
        Assert.Equal("Alice Example", incoming.Info.CallerDisplayName);
        await call.HangUpAsync();

        SipAudioCall hidden = await caller.Endpoint.PlaceCallAsync(new SipDialRequest { To = callee.Uri("bob"), Anonymous = true, Headers = new Dictionary<string, string> { ["X-Case"] = "7" } });
        SipAudioCall anonymous = await callee.NextSipCallAsync();
        await hidden.WaitForConnectedAsync().WithTimeout();
        Assert.True(anonymous.Info.IsPrivate);
        Assert.Equal("7", anonymous.Info.Request.Headers.GetAll("X-Case").Single());
        await hidden.HangUpAsync();

        SipAudioCall nameless = await caller.Endpoint.PlaceCallAsync(new SipDialRequest { To = callee.Uri("bob") });
        SipAudioCall noUser = await callee.NextSipCallAsync();
        await nameless.WaitForConnectedAsync().WithTimeout();
        Assert.Null(noUser.Info.CallerUri.User);
        Assert.Equal("127.0.0.1", noUser.Info.CallerUri.Host);
        await nameless.HangUpAsync();
    }

    [Fact]
    public async Task InvalidRequests_AreRefusedBeforeAnythingIsSent()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with { Trunks = [LoopbackInbound()] });
        var unstarted = new SipEndpoint(callee.Host, Options(SipTransportProtocol.Udp));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await unstarted.PlaceCallAsync(Dial("sip:bob@127.0.0.1")));

        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with
        {
            Trunks = [callee.TrunkTo("a"), callee.TrunkTo("b")]
        });

        await Assert.ThrowsAsync<ArgumentException>(async () => await caller.Endpoint.PlaceCallAsync(Dial("+15552220000", "a") with { Headers = new Dictionary<string, string> { ["Contact"] = "<sip:x@y>" } }));
        await Assert.ThrowsAsync<ArgumentException>(async () => await caller.Endpoint.PlaceCallAsync(Dial("+15552220000", "a") with { From = "+15550009999" }));
        await Assert.ThrowsAsync<ArgumentException>(async () => await caller.Endpoint.PlaceCallAsync(Dial("+15552220000", "nope")));
        await Assert.ThrowsAsync<ArgumentException>(async () => await caller.Endpoint.PlaceCallAsync(Dial("+15552220000")));
        await Assert.ThrowsAsync<ArgumentException>(async () => await caller.Endpoint.PlaceCallAsync(Dial("+15552220000", "a") with { DigitsAfterAnswer = "12x" }));
        await Assert.ThrowsAsync<ArgumentException>(async () => await caller.Endpoint.PlaceCallAsync(Dial(" ")));
        Assert.Equal(0, caller.Endpoint.Trunks[0].ActiveCalls);
        Assert.Equal(0, caller.Host.ActiveCalls);
        Assert.Empty(caller.Sent(text => CallKit.IsRequest(text, "INVITE")));

        await caller.Endpoint.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await caller.Endpoint.PlaceCallAsync(Dial("+15552220000", "a")));
        await unstarted.DisposeAsync();
    }

    [Fact]
    public void InvalidOptions_AreRefusedWhenTheEndpointIsCreated()
    {
        var host = new AudioCallHost((_, _) => Task.CompletedTask);
        SipEndpointOptions valid = Options(SipTransportProtocol.Udp);
        Assert.Throws<ArgumentException>(() => new SipEndpoint(host, valid with { Listeners = [] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipEndpoint(host, valid with { RingingTimeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipEndpoint(host, valid with { DecisionTimeout = TimeSpan.FromMinutes(1) }));
        Assert.Throws<ArgumentException>(() => new SipEndpoint(host, valid with { DigestKey = new byte[8] }));
        Assert.Throws<ArgumentException>(() => new SipEndpoint(host, valid with { Trunks = [LoopbackInbound("x"), LoopbackInbound("X")] }));
        Assert.Throws<ArgumentException>(() => new SipEndpoint(host, valid with { Trunks = [LoopbackInbound("x"), LoopbackInbound("y")] }));
        Assert.Throws<ArgumentException>(() => new SipEndpoint(host, valid with
        {
            Trunks = [new SipTrunk { Name = "bad", Outbound = new SipOutboundTrunk { Address = "127.0.0.1", Numbers = ["not a number"] } }]
        }));
    }

    private static SipTrunk TrunkTo(CallStack peer, string name = "peer") =>
        new() { Name = name, Outbound = new SipOutboundTrunk { Address = $"127.0.0.1:{peer.Port}", Numbers = ["+15551110000"] } };
}
