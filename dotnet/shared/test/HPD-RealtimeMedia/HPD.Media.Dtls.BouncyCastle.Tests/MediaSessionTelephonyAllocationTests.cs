#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using Xunit.Abstractions;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// Steady-state allocation of sessions configured for SIP media: telephone-event negotiated, latching on, paths
/// that accept any source; plain and SDES-keyed. The payload-type demux, the per-SSRC SRTP stage, and latching must
/// keep the 160 B/frame gate of the plain session. Measured process-wide, so the collection runs alone; Release only.
/// </summary>
[Collection(AllocationCollection.Name)]
public sealed class MediaSessionTelephonyAllocationTests(ITestOutputHelper output)
{
    private const int WarmupFrames = 50;
    private const int MeasuredFrames = 500;

    [ReleaseOnlyTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SteadyAudio_WithTelephoneEventsAndLatching_AllocatesNothingPerFrame(bool srtp)
    {
        var atOfferer = new CountingFrameSink();
        var atAnswerer = new CountingFrameSink();
        await using LatchingPair pair = await LatchingPair.StartAsync(srtp, atOfferer, atAnswerer);

        await StreamBothAsync(pair, WarmupFrames);
        await WaitForAsync(atOfferer, atAnswerer, WarmupFrames);
        Assert.True(pair.Offerer.ReceivedRtcpPackets > 0 && pair.Answerer.ReceivedRtcpPackets > 0);

        long before = GC.GetTotalAllocatedBytes(precise: true);
        await StreamBothAsync(pair, MeasuredFrames);
        await WaitForAsync(atOfferer, atAnswerer, WarmupFrames + MeasuredFrames);
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        double perFrame = allocated / (2.0 * MeasuredFrames);
        output.WriteLine($"{allocated} bytes over {2 * MeasuredFrames} frames: {perFrame:F1} bytes per frame.");
        Assert.True(perFrame < 160, $"{perFrame:F1} bytes per frame.");
        Assert.Equal(0, pair.Offerer.DroppedRtpPackets);
        Assert.Equal(0, pair.Answerer.DroppedRtpPackets);
    }

    [ReleaseOnlyFact]
    public async Task PacketsFromAForeignSource_AllocateNothingAfterTheFirst()
    {
        // Initial mode locked onto one address: a stream of the same SSRC from another address takes the foreign-source
        // path (path cache, latch verdict, drop) on every packet.
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        await using var path = new UdpDatagramPath(socket, new IPEndPoint(IPAddress.Loopback, 9), new UdpDatagramPathOptions { AcceptAnySource = true }, ownsSocket: false);
        SdpMediaSection section = InboundKit.PcmuWithEvents();
        await using MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = path,
            Keying = RtpKeying.None,
            MediaMap = InboundKit.MapOf(section, section),
            Codecs = RtpAudioCodec.Pcmu().Factory,
            InboundAudioSink = new CountingFrameSink(),
            Latching = new RtpLatchingOptions { Mode = RtpLatchingMode.Initial },
            RtcpInterval = TimeSpan.FromSeconds(30)
        });
        var destination = (IPEndPoint)socket.LocalEndPoint!;
        await using var owner = new RawRtpPeer(0x1234) { Destination = destination };
        await using var foreign = new RawRtpPeer(0x1234) { Destination = destination };
        byte[] payload = new byte[160];
        owner.SendAudio(0, payload, 160);
        owner.SendAudio(0, payload, 160);
        await InboundKit.WaitUntilAsync(() => session.RemoteSwitches == 1, "The session did not latch.");

        // Packets prepared up front, so the sender allocates nothing while measuring.
        byte[][] packets = new byte[1000][];
        for (int i = 0; i < packets.Length; i++)
        {
            packets[i] = foreign.Build(0, (ushort)(owner.Sequence + i), (uint)(i * 160), payload);
        }

        for (int i = 0; i < 100; i++)
        {
            foreign.SendRaw(packets[i]);
        }

        await InboundKit.WaitUntilAsync(() => session.DroppedRtpPackets == 100, $"Dropped: {session.DroppedRtpPackets}.");
        long before = GC.GetTotalAllocatedBytes(precise: true);
        for (int i = 100; i < packets.Length; i++)
        {
            foreign.SendRaw(packets[i]);
            if (i % 50 == 0)
            {
                await Task.Delay(1);
            }
        }

        await InboundKit.WaitUntilAsync(() => session.DroppedRtpPackets == packets.Length, $"Dropped: {session.DroppedRtpPackets}.");
        long allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        double perPacket = allocated / (double)(packets.Length - 100);
        output.WriteLine($"{allocated} bytes over {packets.Length - 100} foreign packets: {perPacket:F1} bytes per packet.");
        Assert.True(perPacket < 32, $"{perPacket:F1} bytes per packet.");
        Assert.Equal(1, session.RemoteSwitches);
    }

    private static Task StreamBothAsync(LatchingPair pair, int frames) =>
        Task.WhenAll(StreamAsync(pair.Offerer.OutboundAudio!, frames), StreamAsync(pair.Answerer.OutboundAudio!, frames));

    private static async Task StreamAsync(IAudioSink sink, int frames)
    {
        // One reused buffer, so the producer itself allocates nothing per frame.
        const int Samples = 160;
        byte[] pcm = new byte[Samples * 2];
        for (int i = 0; i < Samples; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), (short)(Math.Sin(2 * Math.PI * 440 * i / 8000) * 10000));
        }

        var frame = new AudioFrame { Data = pcm, Format = sink.PreferredFormat!.Value, SamplesPerChannel = Samples };
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int i = 0; i < frames; i++)
        {
            await timer.WaitForNextTickAsync();
            Assert.True(sink.TryWrite(frame));
        }
    }

    private static async Task WaitForAsync(CountingFrameSink first, CountingFrameSink second, long frames)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (first.Frames < frames || second.Frames < frames)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"Frames received: {first.Frames} and {second.Frames} of {frames}.");
            await Task.Delay(20);
        }
    }

    /// <summary>Two PCMU sessions with telephone-event/8000, latching, and any-source UDP paths, signaled to each other.</summary>
    private sealed class LatchingPair : IAsyncDisposable
    {
        private readonly IDatagramPath[] paths;

        private LatchingPair(MediaSession offerer, MediaSession answerer, IDatagramPath[] paths)
        {
            Offerer = offerer;
            Answerer = answerer;
            this.paths = paths;
        }

        public MediaSession Offerer { get; }

        public MediaSession Answerer { get; }

        public static async Task<LatchingPair> StartAsync(bool srtp, IAudioFrameViewSink atOfferer, IAudioFrameViewSink atAnswerer)
        {
            var left = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            var right = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            left.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            right.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var anySource = new UdpDatagramPathOptions { AcceptAnySource = true };
            IDatagramPath leftPath = new UdpDatagramPath(left, (IPEndPoint)right.LocalEndPoint!, anySource, ownsSocket: true);
            IDatagramPath rightPath = new UdpDatagramPath(right, (IPEndPoint)left.LocalEndPoint!, anySource, ownsSocket: true);
            SdpMediaSection section = InboundKit.PcmuWithEvents();
            var material = InboundKit.Material();
            MediaSessionOptions Options(IDatagramPath path, RtpKeying keying, IAudioFrameViewSink sink) => new()
            {
                Path = path,
                Keying = keying,
                MediaMap = InboundKit.MapOf(section, section),
                Codecs = RtpAudioCodec.Pcmu().Factory,
                InboundAudioSink = sink,
                Latching = new RtpLatchingOptions(),
                RtcpInterval = TimeSpan.FromMilliseconds(200),
                TelephoneEventReceived = static _ => { }
            };

            MediaSession offerer = await MediaSession.StartAsync(Options(leftPath, srtp ? RtpKeying.Sdes(material) : RtpKeying.None, atOfferer));
            MediaSession answerer = await MediaSession.StartAsync(Options(rightPath, srtp ? RtpKeying.Sdes(InboundKit.Swap(material)) : RtpKeying.None, atAnswerer));
            return new LatchingPair(offerer, answerer, [leftPath, rightPath]);
        }

        public async ValueTask DisposeAsync()
        {
            await Offerer.DisposeAsync();
            await Answerer.DisposeAsync();
            foreach (IDatagramPath path in paths)
            {
                await path.DisposeAsync();
            }
        }
    }
}

/// <summary>A theory that runs only in Release builds, where async state machines are structs as they are in production.</summary>
public sealed class ReleaseOnlyTheoryAttribute : TheoryAttribute
{
    public ReleaseOnlyTheoryAttribute()
    {
#if DEBUG
        Skip = "Allocation measurements need a Release build; run dotnet test -c Release.";
#endif
    }
}
