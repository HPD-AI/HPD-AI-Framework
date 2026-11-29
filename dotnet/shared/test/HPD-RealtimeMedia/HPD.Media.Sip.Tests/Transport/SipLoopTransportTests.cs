#nullable enable

using System.Net;
using HPD.Media.Diagnostics;
using HPD.Media.Tests.Shared;

namespace HPD.Media.Sip.Tests.Transport;

public sealed class SipLoopTransportTests
{
    private static readonly IPEndPoint AliceEndPoint = new(IPAddress.Parse("192.0.2.1"), 5060);
    private static readonly IPEndPoint BobEndPoint = new(IPAddress.Parse("192.0.2.2"), 5060);

    [Fact]
    public async Task DeliversThroughTimersOnly()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var network = new SipLoopNetwork(time) { Impairment = new SipLoopImpairment(Latency: TimeSpan.FromMilliseconds(20)) };
        (SipLoopTransport alice, RecordingSink _, SipLoopTransport _, RecordingSink bobSink) = Pair(network);

        SipSendRoute route = await alice.SendRequestAsync(new SipSendTarget(SipTransportProtocol.Udp, BobEndPoint), TransportTest.Tail(), TransportTest.ViaEncoder, default);
        Assert.Equal("192.0.2.1", route.SentByHost);
        Assert.Equal(5060, route.SentByPort);
        Assert.Empty(bobSink.Messages);
        time.Advance(TimeSpan.FromMilliseconds(19));
        Assert.Empty(bobSink.Messages);
        time.Advance(TimeSpan.FromMilliseconds(1));
        RecordingSink.Received received = Assert.Single(bobSink.Messages);
        Assert.Contains("Via: SIP/2.0/UDP 192.0.2.1:5060;", received.Text);
        Assert.Equal(AliceEndPoint, received.Source.RemoteEndPoint);
        Assert.Equal(BobEndPoint, received.Source.LocalEndPoint);
    }

    [Fact]
    public async Task RepliesToTheSource()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var network = new SipLoopNetwork(time);
        (SipLoopTransport alice, RecordingSink aliceSink, SipLoopTransport bob, RecordingSink bobSink) = Pair(network);
        await alice.SendAsync(new SipSendTarget(SipTransportProtocol.Udp, BobEndPoint), TransportTest.Bytes(TransportTest.Request()), default);
        time.Advance(TimeSpan.Zero);
        RecordingSink.Received request = Assert.Single(bobSink.Messages);
        await bob.SendToSourceAsync(request.Source, TransportTest.Bytes("SIP/2.0 200 OK\r\n\r\n"), default);
        time.Advance(TimeSpan.Zero);
        Assert.Equal("SIP/2.0 200 OK\r\n\r\n", Assert.Single(aliceSink.Messages).Text);
    }

    [Fact]
    public async Task ImpairmentsAreDeterministicPerSeed()
    {
        static async Task<string[]> RunAsync(int seed)
        {
            var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
            var network = new SipLoopNetwork(time, seed)
            {
                Impairment = new SipLoopImpairment(LossRate: 0.2, DuplicateRate: 0.2, ReorderRate: 0.3, Latency: TimeSpan.FromMilliseconds(10), ReorderDelay: TimeSpan.FromMilliseconds(50))
            };
            (SipLoopTransport alice, RecordingSink _, SipLoopTransport _, RecordingSink bobSink) = Pair(network);
            for (int i = 0; i < 200; i++)
            {
                await alice.SendAsync(new SipSendTarget(SipTransportProtocol.Udp, BobEndPoint), TransportTest.Bytes(TransportTest.Request(callId: $"m{i}")), default);
                time.Advance(TimeSpan.FromMilliseconds(5));
            }

            time.Advance(TimeSpan.FromSeconds(1));
            return bobSink.Messages.Select(m => m.Text).ToArray();
        }

        string[] first = await RunAsync(7);
        string[] second = await RunAsync(7);
        string[] other = await RunAsync(8);
        Assert.Equal(first, second);
        Assert.NotEqual(first, other);

        string[] ids = first.Select(t => t.Split("Call-ID: ")[1].Split("\r\n")[0]).ToArray();
        Assert.True(ids.Length is > 120 and < 260, $"{ids.Length} delivered");
        Assert.True(ids.Distinct().Count() < ids.Length, "some duplicates");
        Assert.True(ids.Distinct().Count() < 200, "some losses");
        Assert.False(ids.SequenceEqual(ids.OrderBy(id => int.Parse(id[1..]))), "some reordering");
    }

    [Fact]
    public async Task IdentityImpairmentsDependOnTheSeedAndThePacketNotOnSendOrder()
    {
        // Two senders whose packets reach the network in different interleavings, as concurrent executors would send them:
        // with ImpairByPacketIdentity each packet keeps its fate. The CSeq number (random for a new INVITE) and the branch do
        // not enter the identity; a retransmission (the same identity again) draws anew.
        static async Task<Dictionary<string, bool>> RunAsync(int seed, bool interleaveReversed)
        {
            var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
            var network = new SipLoopNetwork(time, seed) { ImpairByPacketIdentity = true, Impairment = new SipLoopImpairment(LossRate: 0.3) };
            (SipLoopTransport alice, RecordingSink _, SipLoopTransport bob, RecordingSink _) = Pair(network);
            var random = new Random(seed + (interleaveReversed ? 1 : 0));
            var sends = new List<(SipLoopTransport From, IPEndPoint To, string Text, string Key)>();
            for (int i = 0; i < 150; i++)
            {
                for (int copy = 0; copy < 2; copy++)
                {
                    string cseq = random.Next(1, int.MaxValue).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    string request = TransportTest.Request(callId: $"a{i}").Replace("CSeq: 1 ", $"CSeq: {cseq} ", StringComparison.Ordinal);
                    sends.Add((alice, BobEndPoint, request, $"alice a{i} #{copy}"));
                    sends.Add((bob, AliceEndPoint, TransportTest.Request(callId: $"b{i}"), $"bob b{i} #{copy}"));
                }
            }

            // Per sender the order of one identity's copies is kept; across senders the interleaving differs.
            IEnumerable<(SipLoopTransport From, IPEndPoint To, string Text, string Key)> order = interleaveReversed
                ? sends.Where(s => s.From == bob).Concat(sends.Where(s => s.From == alice))
                : sends;
            var fates = new Dictionary<string, bool>();
            foreach ((SipLoopTransport from, IPEndPoint to, string text, string key) in order)
            {
                await from.SendAsync(new SipSendTarget(SipTransportProtocol.Udp, to), TransportTest.Bytes(text), default);
                fates[key] = network.Log[^1].Dropped;
            }

            return fates;
        }

        Dictionary<string, bool> first = await RunAsync(11, interleaveReversed: false);
        Dictionary<string, bool> reordered = await RunAsync(11, interleaveReversed: true);
        Dictionary<string, bool> other = await RunAsync(12, interleaveReversed: false);
        Assert.Equal(first.OrderBy(p => p.Key), reordered.OrderBy(p => p.Key));
        Assert.NotEqual(first.OrderBy(p => p.Key), other.OrderBy(p => p.Key));
        Assert.InRange(first.Values.Count(dropped => dropped), 130, 230);
        Assert.Contains(Enumerable.Range(0, 150), i => first[$"alice a{i} #0"] != first[$"alice a{i} #1"]);
    }

    [Fact]
    public async Task ReliableProtocolsAreNeitherLostNorReordered()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var network = new SipLoopNetwork(time, seed: 3)
        {
            Impairment = new SipLoopImpairment(LossRate: 0.5, DuplicateRate: 0.5, ReorderRate: 0.5, Latency: TimeSpan.FromMilliseconds(10), ReorderDelay: TimeSpan.FromMilliseconds(50))
        };
        SipLoopTransport alice = network.CreateTransport(AliceEndPoint, SipTransportProtocol.Tcp);
        alice.Start(new RecordingSink());
        SipLoopTransport bob = network.CreateTransport(BobEndPoint, SipTransportProtocol.Tcp);
        var bobSink = new RecordingSink();
        bob.Start(bobSink);
        for (int i = 0; i < 50; i++)
        {
            SipSendRoute route = await alice.SendAsync(new SipSendTarget(SipTransportProtocol.Tcp, BobEndPoint), TransportTest.Bytes(TransportTest.Request(callId: $"t{i}")), default);
            Assert.True(route.IsReliable);
        }

        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(Enumerable.Range(0, 50).Select(i => $"t{i}"), bobSink.Messages.Select(m => m.Text.Split("Call-ID: ")[1].Split("\r\n")[0]));
        Assert.All(bobSink.Messages, m => Assert.True(m.Source.IsReliable));
    }

    [Fact]
    public async Task InjectedFailuresAndDropRules()
    {
        var time = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var network = new SipLoopNetwork(time);
        (SipLoopTransport alice, RecordingSink _, SipLoopTransport _, RecordingSink bobSink) = Pair(network);

        network.FailSendsTo(BobEndPoint, SipTransportError.SendFailed);
        SipTransportException failure = await Assert.ThrowsAsync<SipTransportException>(
            async () => await alice.SendAsync(new SipSendTarget(SipTransportProtocol.Udp, BobEndPoint), TransportTest.Bytes("x"), default));
        Assert.Equal(SipTransportError.SendFailed, failure.Error);
        network.ClearFailure(BobEndPoint);

        network.DropRule = packet => packet.Text.Contains("Call-ID: drop-me");
        await alice.SendAsync(new SipSendTarget(SipTransportProtocol.Udp, BobEndPoint), TransportTest.Bytes(TransportTest.Request(callId: "drop-me")), default);
        await alice.SendAsync(new SipSendTarget(SipTransportProtocol.Udp, BobEndPoint), TransportTest.Bytes(TransportTest.Request(callId: "keep")), default);
        time.Advance(TimeSpan.Zero);
        Assert.Contains("Call-ID: keep", Assert.Single(bobSink.Messages).Text);
        Assert.Equal([true, true, false], network.Log.Select(p => p.Dropped));

        // TCP to a node without TCP fails like a refused connect; UDP to nobody is silently lost.
        SipTransportException refused = await Assert.ThrowsAsync<SipTransportException>(
            async () => await alice.SendAsync(new SipSendTarget(SipTransportProtocol.Tcp, BobEndPoint), TransportTest.Bytes("x"), default));
        Assert.Equal(SipTransportError.SendFailed, refused.Error);   // alice itself has no TCP listener
        await alice.SendAsync(new SipSendTarget(SipTransportProtocol.Udp, new IPEndPoint(IPAddress.Parse("192.0.2.99"), 5060)), TransportTest.Bytes("x"), default);
        Assert.True(network.Log[^1].Dropped);
    }

    private static (SipLoopTransport Alice, RecordingSink AliceSink, SipLoopTransport Bob, RecordingSink BobSink) Pair(SipLoopNetwork network)
    {
        SipLoopTransport alice = network.CreateTransport(AliceEndPoint);
        var aliceSink = new RecordingSink();
        alice.Start(aliceSink);
        SipLoopTransport bob = network.CreateTransport(BobEndPoint);
        var bobSink = new RecordingSink();
        bob.Start(bobSink);
        return (alice, aliceSink, bob, bobSink);
    }
}
