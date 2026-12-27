#nullable enable

using System.Net;
using HPD.Media.Transport;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit.Tests;

/// <summary>The seeded loss the LiveKit interop tests put on a peer connection's selected path (design V-S2 section 12.4).</summary>
public sealed class SeededLossDatagramPathTests
{
    private const int Packets = 20000;

    [Fact]
    public async Task Outbound_DropsAboutTheAskedFractionOfSrtp_AndLetsEverythingElsePass()
    {
        var inner = new ScriptedPath();
        await using var path = new SeededLossDatagramPath(inner, outboundLoss: 0.05, inboundLoss: 0, seed: 7);
        for (int i = 0; i < Packets; i++)
        {
            await path.SendAsync(Rtp(i));
            await path.SendAsync(Rtcp());
            await path.SendAsync(Stun());
            await path.SendAsync(Dtls());
        }

        Assert.Equal(Packets, path.OutboundSeen);
        Assert.InRange(path.OutboundDropped / (double)Packets, 0.04, 0.06);
        Assert.Equal((3 * Packets) + (Packets - path.OutboundDropped), inner.Sent);
        Assert.Equal(0, path.InboundDropped);
    }

    [Fact]
    public async Task Inbound_DropsAboutTheAskedFractionOfSrtp_AndNeverControlTraffic()
    {
        var inner = new ScriptedPath();
        for (int i = 0; i < Packets; i++)
        {
            inner.Incoming.Enqueue(Rtp(i));
            inner.Incoming.Enqueue(Rtcp());
            inner.Incoming.Enqueue(Stun());
            inner.Incoming.Enqueue(Dtls());
        }

        await using var path = new SeededLossDatagramPath(inner, outboundLoss: 0, inboundLoss: 0.05, seed: 7);
        var buffer = new byte[1500];
        int rtp = 0, other = 0;
        while (inner.Incoming.Count > 0)
        {
            DatagramReceiveResult result = await path.ReceiveAsync(buffer);
            if (SeededLossDatagramPath.IsSrtp(buffer.AsSpan(0, result.BytesWritten)))
            {
                rtp++;
            }
            else
            {
                other++;
            }
        }

        Assert.Equal(Packets, path.InboundSeen);
        Assert.InRange(path.InboundDropped / (double)Packets, 0.04, 0.06);
        Assert.Equal(Packets - path.InboundDropped, rtp);
        Assert.Equal(3 * Packets, other);
    }

    [Fact]
    public async Task TheSameSeed_DropsTheSamePackets_AndAnotherSeedDoesNot()
    {
        bool[] a = await DroppedAsync(seed: 11);
        Assert.Equal(a, await DroppedAsync(seed: 11));
        Assert.NotEqual(a, await DroppedAsync(seed: 12));
    }

    private static async Task<bool[]> DroppedAsync(int seed)
    {
        var inner = new ScriptedPath();
        await using var path = new SeededLossDatagramPath(inner, outboundLoss: 0.05, inboundLoss: 0, seed);
        var dropped = new bool[2000];
        for (int i = 0; i < dropped.Length; i++)
        {
            long before = path.OutboundDropped;
            await path.SendAsync(Rtp(i));
            dropped[i] = path.OutboundDropped != before;
        }

        return dropped;
    }

    private static byte[] Rtp(int sequence) => [0x80, 111, (byte)(sequence >> 8), (byte)sequence, 0, 0, 0, 0, 0, 0, 0, 1, 9, 9, 9, 9, 9, 9, 9, 9];

    private static byte[] Rtcp() => [0x81, 205, 0, 2, 0, 0, 0, 1, 0, 0, 0, 2, 0, 0, 0, 0];

    private static byte[] Stun() => [0x00, 0x01, 0, 0, 0x21, 0x12, 0xA4, 0x42, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12];

    private static byte[] Dtls() => [22, 0xFE, 0xFD, 0, 0, 0, 0, 0, 0, 0, 0, 0, 3, 1, 2, 3];

    private sealed class ScriptedPath : IDatagramPath
    {
        public Queue<byte[]> Incoming { get; } = new();

        public long Sent { get; private set; }

        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 1);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 2);

        public PathState State => PathState.Ready;

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<PathStateChange?>(null);

        public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (!Incoming.TryDequeue(out byte[]? next))
            {
                return ValueTask.FromResult(new DatagramReceiveResult { HasDatagram = false });
            }

            next.CopyTo(destination);
            return ValueTask.FromResult(new DatagramReceiveResult { HasDatagram = true, BytesWritten = next.Length });
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            Sent++;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
