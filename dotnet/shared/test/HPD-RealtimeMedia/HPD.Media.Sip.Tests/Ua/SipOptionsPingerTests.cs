#nullable enable

using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Ua;

/// <summary>The OPTIONS pinger (design 10.2, decision 30): any final response is alive; timeouts and transport failures are not.</summary>
public sealed class SipOptionsPingerTests
{
    private static readonly SipUri Target = SipUri.Parse("sip:192.0.2.10");

    [Theory]
    [InlineData(200)]
    [InlineData(403)]
    [InlineData(404)]
    [InlineData(405)]
    [InlineData(501)]
    public async Task AnyFinalResponseMeansUp(int status)
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method == "OPTIONS" ? [LoopPeer.Respond(m.Request, status, "p")] : [];
        SipOptionsPinger pinger = harness.Stack.CreateOptionsPinger(new SipOptionsPingerOptions { Target = Target, Interval = TimeSpan.FromSeconds(30) });
        await UaWait.UntilAsync(() => pinger.State == SipPeerHealth.Up);
        Assert.NotNull(pinger.LastRoundTrip);
        Assert.Equal(status, pinger.LastResponse!.StatusCode);

        SipRequest ping = harness.Peer.Requests("OPTIONS").First().Request;
        Assert.Equal(Target, ping.RequestUri);
        Assert.Equal(Target, ping.To.Uri);
        Assert.NotNull(ping.From.Tag);
        Assert.Equal("application/sdp, multipart/mixed", string.Join(", ", ping.Headers.GetAll("Accept")));
        await pinger.DisposeAsync();
    }

    [Fact]
    public async Task ChallengeCountsAsAliveAndIsAnsweredWithCredentials()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Peer.Reply = m => m.Method != "OPTIONS"
            ? []
            : m.Request.Headers.Contains("Authorization")
                ? [LoopPeer.Respond(m.Request, 200, "p")]
                : [LoopPeer.Respond(m.Request, 401, "p", "WWW-Authenticate: Digest realm=\"sbc\", nonce=\"x1\"")];
        await using SipOptionsPinger pinger = harness.Stack.CreateOptionsPinger(new SipOptionsPingerOptions
        {
            Target = Target,
            Credentials = new SipCredentials { UserName = "trunk", Password = "pw" }
        });
        await UaWait.UntilAsync(() => pinger.State == SipPeerHealth.Up && pinger.LastResponse?.StatusCode == 200);
        Assert.Contains(harness.Peer.Requests("OPTIONS"), m => m.Request.Headers.Contains("Authorization"));
    }

    [Fact]
    public async Task SilentPeerGoesDownAfterTheThresholdAndRecovers()
    {
        var clock = new ConcurrentManualTime();
        await using StackHarness harness = StackHarness.Create(time: clock);
        bool answer = false;
        harness.Peer.Reply = m => m.Method == "OPTIONS" && Volatile.Read(ref answer) ? [LoopPeer.Respond(m.Request, 200, "p")] : [];
        SipOptionsPinger pinger = harness.Stack.CreateOptionsPinger(new SipOptionsPingerOptions
        {
            Target = Target,
            Interval = TimeSpan.FromSeconds(10),
            Timeout = TimeSpan.FromSeconds(2),
            FailureThreshold = 3,
            RecoveryThreshold = 2
        });
        var states = new List<SipPeerHealth>();
        IAsyncEnumerator<SipPeerHealth> reader = pinger.ReadStateChangesAsync().GetAsyncEnumerator();
        Assert.True(await reader.MoveNextAsync());
        states.Add(reader.Current);

        // Three silent pings: 2 s timeouts at 0, 10, 20 s.
        await harness.AdvanceAsync(TimeSpan.FromSeconds(23), TimeSpan.FromMilliseconds(250));
        await harness.PumpUntilAsync(() => pinger.State == SipPeerHealth.Down);
        Assert.True(harness.Peer.Requests("OPTIONS").Count() >= 3);
        Assert.True(harness.Stack.Statistics.OptionsPingFailures >= 3);

        // Two answered pings bring it back up.
        Volatile.Write(ref answer, true);
        await harness.AdvanceAsync(TimeSpan.FromSeconds(21), TimeSpan.FromMilliseconds(250));
        await harness.PumpUntilAsync(() => pinger.State == SipPeerHealth.Up);

        Assert.True(await reader.MoveNextAsync());
        states.Add(reader.Current);
        Assert.True(await reader.MoveNextAsync());
        states.Add(reader.Current);
        Assert.Equal([SipPeerHealth.Unknown, SipPeerHealth.Down, SipPeerHealth.Up], states);
        await pinger.DisposeAsync();
        Assert.False(await reader.MoveNextAsync());
    }

    [Fact]
    public async Task TransportFailureCountsAsAFailure()
    {
        await using StackHarness harness = StackHarness.Create();
        harness.Network.FailSendsTo(StackHarness.PeerEndPoint);
        await using SipOptionsPinger pinger = harness.Stack.CreateOptionsPinger(new SipOptionsPingerOptions
        {
            Target = Target,
            Interval = TimeSpan.FromMilliseconds(20),
            FailureThreshold = 2
        });
        await UaWait.UntilAsync(() => pinger.State == SipPeerHealth.Down);
    }

    [Fact]
    public void OptionsAreValidated()
    {
        Assert.Throws<ArgumentException>(() => new SipOptionsPingerOptions { Target = SipUri.Parse("tel:+1555") }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipOptionsPingerOptions { Target = Target, Interval = TimeSpan.Zero }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipOptionsPingerOptions { Target = Target, FailureThreshold = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipOptionsPingerOptions { Target = Target, RecoveryThreshold = 0 }.Validate());
    }
}
