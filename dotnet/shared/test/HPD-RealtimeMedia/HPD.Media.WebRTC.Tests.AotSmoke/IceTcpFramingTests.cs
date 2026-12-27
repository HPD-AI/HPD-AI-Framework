#nullable enable

using System.Buffers.Binary;
using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using HPD.Media.Stun;
using HPD.Media.WebRTC;
using HPD.Media.Transport;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// RFC 4571 framing of ICE-TCP (RFC 6544 section 7.1): the frame reader, and a real connection reading frames that arrive
/// split across reads or several in one read, the largest frame, the null packet, a stream that ends mid-frame, a stream
/// out of sync, a first frame that is not STUN, and bounded sends that drop audio when the peer stops reading.
/// </summary>
public sealed class IceTcpFramingTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Fact]
    public void FrameLength_NeedsTheLengthField_ThenTheWholePayload()
    {
        Assert.Equal(IceTcpFrameStatus.NeedMoreData, IceTcpFraming.TryGetFrameLength([], out _));
        Assert.Equal(IceTcpFrameStatus.NeedMoreData, IceTcpFraming.TryGetFrameLength([0x00], out int none));
        Assert.Equal(0, none);
        Assert.Equal(IceTcpFrameStatus.NeedMoreData, IceTcpFraming.TryGetFrameLength([0x00, 0x03, 0xAA, 0xBB], out int partial));
        Assert.Equal(5, partial);
        Assert.Equal(IceTcpFrameStatus.Success, IceTcpFraming.TryGetFrameLength([0x00, 0x03, 0xAA, 0xBB, 0xCC, 0xFF], out int whole));
        Assert.Equal(5, whole);
        Assert.Equal(IceTcpFrameStatus.Success, IceTcpFraming.TryGetFrameLength([0x00, 0x00], out int nullPacket));
        Assert.Equal(2, nullPacket);
        Assert.Equal(IceTcpFrameStatus.NeedMoreData, IceTcpFraming.TryGetFrameLength([0xFF, 0xFF], out int largest));
        Assert.Equal(IceTcpFraming.MaxFrameLength, largest);
    }

    [Fact]
    public void WriteFrame_PrefixesTheBigEndianLength_AndRefusesWhatDoesNotFit()
    {
        byte[] destination = new byte[8];
        Assert.True(IceTcpFraming.TryWriteFrame([1, 2, 3], destination, out int written));
        Assert.Equal(5, written);
        Assert.Equal(new byte[] { 0, 3, 1, 2, 3 }, destination[..5]);
        Assert.False(IceTcpFraming.TryWriteFrame(new byte[7], destination, out _));
        Assert.False(IceTcpFraming.TryWriteFrame(new byte[IceTcpFraming.MaxPayloadLength + 1], new byte[IceTcpFraming.MaxFrameLength + 1], out _));
        Assert.True(IceTcpFraming.TryWriteFrame(new byte[IceTcpFraming.MaxPayloadLength], new byte[IceTcpFraming.MaxFrameLength], out int max));
        Assert.Equal(IceTcpFraming.MaxFrameLength, max);
    }

    [Fact]
    public async Task SplitAndMergedReads_YieldWholeFrames_InOrder_SkippingNullPackets()
    {
        await using var pair = await ConnectedPair.CreateAsync();
        byte[] stun = StunFrame();
        byte[] rtp = Frame(Rtp(1, 160));
        byte[] dtls = Frame([22, 254, 253, 0, 0, 0, 0, 0, 0, 0, 1]);
        byte[] nullPacket = [0, 0];
        byte[] all = [.. stun, .. nullPacket, .. rtp, .. dtls];

        // The STUN frame one byte at a time, then the rest in one write.
        for (int i = 0; i < stun.Length; i++)
        {
            await pair.Server.SendAsync(all.AsMemory(i, 1), SocketFlags.None);
            await Task.Delay(1);
        }

        await pair.Server.SendAsync(all.AsMemory(stun.Length), SocketFlags.None);

        byte[] buffer = new byte[2048];
        Assert.Equal(stun.Length - 2, await pair.Client.ReceiveAsync(buffer, CancellationToken.None).AsTask().WaitAsync(Timeout));
        Assert.Equal(StunMessageClass.SuccessResponse, Parse(buffer.AsSpan(0, stun.Length - 2)));
        Assert.Equal(rtp.Length - 2, await pair.Client.ReceiveAsync(buffer, CancellationToken.None).AsTask().WaitAsync(Timeout));
        Assert.Equal(rtp.AsSpan(2).ToArray(), buffer.AsSpan(0, rtp.Length - 2).ToArray());
        Assert.Equal(dtls.Length - 2, await pair.Client.ReceiveAsync(buffer, CancellationToken.None).AsTask().WaitAsync(Timeout));
        Assert.Equal(22, buffer[0]);
        Assert.False(pair.Client.IsLost);
    }

    [Fact]
    public async Task TheLargestFrame_IsRead_AndOneLargerThanTheReaderIsSkipped()
    {
        await using var pair = await ConnectedPair.CreateAsync();
        byte[] large = Rtp(2, IceTcpFraming.MaxPayloadLength - 12);
        byte[] small = Rtp(3, 20);
        await pair.Server.SendAsync(StunFrame(), SocketFlags.None);
        await pair.Server.SendAsync(Frame(large), SocketFlags.None);
        await pair.Server.SendAsync(Frame(small), SocketFlags.None);
        await pair.Server.SendAsync(Frame(large), SocketFlags.None);

        byte[] huge = new byte[IceTcpFraming.MaxPayloadLength];
        _ = await pair.Client.ReceiveAsync(huge, CancellationToken.None).AsTask().WaitAsync(Timeout);
        Assert.Equal(IceTcpFraming.MaxPayloadLength, await pair.Client.ReceiveAsync(huge, CancellationToken.None).AsTask().WaitAsync(Timeout));
        Assert.Equal(large, huge);

        // A 2048-byte reader skips the largest frame instead of truncating it.
        byte[] buffer = new byte[2048];
        Assert.Equal(small.Length, await pair.Client.ReceiveAsync(buffer, CancellationToken.None).AsTask().WaitAsync(Timeout));
        pair.Server.Shutdown(SocketShutdown.Send);
        Assert.Equal(0, await pair.Client.ReceiveAsync(buffer, CancellationToken.None).AsTask().WaitAsync(Timeout));
    }

    [Fact]
    public async Task AStreamThatEndsInsideAFrame_LosesTheConnection_WithTheReason()
    {
        await using var pair = await ConnectedPair.CreateAsync();
        await pair.Server.SendAsync(StunFrame(), SocketFlags.None);

        // A length that promises 400 bytes, then only 10 and the end of the stream.
        await pair.Server.SendAsync(new byte[] { 0x01, 0x90, 0x80, 0, 0, 1, 0, 0, 0, 0, 0, 0 }, SocketFlags.None);
        pair.Server.Shutdown(SocketShutdown.Send);

        await pair.Client.Lost.WaitAsync(Timeout);
        Assert.Contains("middle of a frame", pair.Client.LossReason, StringComparison.Ordinal);
        Assert.False(pair.Client.ClosedLocally);
    }

    [Fact]
    public async Task AFrameThatIsNeitherStunDtlsNorRtp_MeansTheStreamIsOutOfSync()
    {
        await using var pair = await ConnectedPair.CreateAsync();
        await pair.Server.SendAsync(StunFrame(), SocketFlags.None);
        await pair.Server.SendAsync(Frame([0x47, 0x45, 0x54, 0x20]), SocketFlags.None);

        await pair.Client.Lost.WaitAsync(Timeout);
        Assert.True(pair.Client.OutOfSync);
        Assert.Contains("out of sync", pair.Client.LossReason, StringComparison.Ordinal);
        Assert.Equal(1, pair.Logs.Count(5744));
    }

    [Fact]
    public async Task AFirstFrameThatIsNotStun_ClosesTheConnection()
    {
        await using var pair = await ConnectedPair.CreateAsync();
        await pair.Server.SendAsync(Frame(Rtp(1, 20)), SocketFlags.None);

        await pair.Client.Lost.WaitAsync(Timeout);
        Assert.Contains("RFC 6544 section 7.1", pair.Client.LossReason, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Sends_AreFramed_InOrder()
    {
        await using var pair = await ConnectedPair.CreateAsync();
        for (ushort sequence = 0; sequence < 50; sequence++)
        {
            Assert.True(pair.Client.TrySend(Rtp(sequence, 100)));
        }

        byte[] header = new byte[2];
        byte[] payload = new byte[112];
        for (ushort sequence = 0; sequence < 50; sequence++)
        {
            await ReadExactlyAsync(pair.Server, header);
            Assert.Equal(112, BinaryPrimitives.ReadUInt16BigEndian(header));
            await ReadExactlyAsync(pair.Server, payload);
            Assert.Equal(sequence, BinaryPrimitives.ReadUInt16BigEndian(payload.AsSpan(2)));
        }
    }

    [Fact]
    public async Task WhenThePeerStopsReading_AudioIsDroppedAndCounted_ControlKeepsHeadroom_AndDrainingIsLogged()
    {
        await using var pair = await ConnectedPair.CreateAsync(shrinkBuffers: true);

        // Far more than the kernel buffers and the bounded queue hold: the rest is dropped, never queued.
        int accepted = 0;
        int dropped = 0;
        for (int i = 0; i < 20_000; i++)
        {
            if (pair.Client.TrySend(Rtp((ushort)i, 1000)))
            {
                accepted++;
            }
            else
            {
                dropped++;
            }
        }

        Assert.True(dropped > 0, "Nothing was dropped.");
        Assert.Equal(dropped, pair.Client.DroppedFrames);
        Assert.Equal(dropped, pair.Context.DroppedPackets);
        Assert.True(pair.Logs.Count(5745) >= 1);

        // Audio is refused at the queue limit while STUN and DTLS still fit in the headroom.
        int refusedAt = 0;
        while (pair.Client.TrySend(Rtp(1, 1000)))
        {
            accepted++;
            Assert.True(++refusedAt < 10_000, "Audio was never refused.");
        }

        dropped++;
        Assert.True(pair.Client.TrySend(StunFrame().AsSpan(2)));
        Assert.Equal(dropped, pair.Client.DroppedFrames);

        // The peer reads again: everything accepted arrives, and the end of the backpressure is logged with the count.
        int expected = accepted + 1;
        int frames = 0;
        byte[] header = new byte[2];
        byte[] payload = new byte[2048];
        using var deadline = new CancellationTokenSource(Timeout);
        while (frames < expected)
        {
            await ReadExactlyAsync(pair.Server, header, deadline.Token);
            await ReadExactlyAsync(pair.Server, payload.AsMemory(0, BinaryPrimitives.ReadUInt16BigEndian(header)), deadline.Token);
            frames++;
        }

        Assert.Equal(expected, frames);
        // Logged once when each backpressure episode starts and once when it ends, never per packet.
        await WaitUntilAsync(() => pair.Logs.Count(5746) == pair.Logs.Count(5745));
        Assert.True(pair.Logs.Count(5745) < 20, "Backpressure was logged per packet.");
        Assert.False(pair.Client.IsLost);
    }

    [Theory]
    [InlineData(1000)]
    [InlineData(100)]
    public async Task TheSendQueue_IsBoundedInBytes_WhateverTheSizeOfThePackets(int payloadLength)
    {
        await using var pair = await ConnectedPair.CreateAsync(shrinkBuffers: true);

        // The first packet the queue refuses: a packet is refused only when the bytes queued with it would pass the bound, so the
        // packets taken before it hold at least the bound less one frame, whatever their size, however fast the writer drained.
        int frameBytes = IceTcpFraming.HeaderLength + 12 + payloadLength;
        int taken = -1;
        for (int i = 0; i < 100_000; i++)
        {
            if (!pair.Client.TrySend(Rtp((ushort)i, payloadLength)))
            {
                taken = i;
                break;
            }
        }

        Assert.True(taken >= 0, "No packet was refused.");
        Assert.True(pair.Client.DroppedFrames >= 1);
        Assert.True((long)taken * frameBytes >= IceTcpConnection.SendQueueBytes - frameBytes, $"Only {taken} packets of {frameBytes} bytes were taken.");
        if (payloadLength == 100)
        {
            // A bound of 128 frames, as the queue had before, would have refused these long before.
            Assert.True(taken > 128, $"Only {taken} small frames were taken.");
        }

        // STUN and DTLS still fit in the headroom beyond the bound.
        Assert.True(pair.Client.TrySend(StunFrame().AsSpan(2)));
        Assert.True(pair.Client.QueuedBytes <= IceTcpConnection.SendQueueBytes + IceTcpConnection.ControlHeadroomBytes);
    }

    [Fact]
    public async Task ClosingLocally_IsNotALoss_AndSendsAfterwardAreRefused()
    {
        var pair = await ConnectedPair.CreateAsync();
        await pair.Client.DisposeAsync();

        Assert.True(pair.Client.IsLost);
        Assert.True(pair.Client.ClosedLocally);
        Assert.False(pair.Client.TrySend(Rtp(1, 10)));
        byte[] probe = new byte[1];
        Assert.Equal(0, await pair.Server.ReceiveAsync(probe, SocketFlags.None).WaitAsync(Timeout));
        await pair.DisposeAsync();
    }

    [Fact]
    public async Task ARestartThatEndsBeforeTheOldConnectionWasRead_StillHandsOverEveryPacketThatArrived()
    {
        await using var old = await ConnectedPair.CreateAsync();
        await using var next = await ConnectedPair.CreateAsync();
        var previous = new IceSelectedPairPath(old.Client.CreatePath(), stream: null, old.Client, previous: null, serverDatagram: null);
        byte[][] packets = [Rtp(1, 40), Rtp(2, 50), Rtp(3, 60)];
        foreach (byte[] frame in (byte[][])[StunFrame(), .. packets.Select(Frame)])
        {
            await old.Server.SendAsync(frame, SocketFlags.None);
        }

        // Once the connection saw its end, every frame before it is queued.
        old.Server.Shutdown(SocketShutdown.Send);
        await old.Client.Lost.WaitAsync(Timeout);

        // A busy machine: the restart is over before the loop that reads the old connection gets its turn.
        previous.BeginHandOver();
        await IceConnectivityAgent.ReceivePreviousTcpAsync(previous, old.Client, new CancellationToken(canceled: true)).WaitAsync(Timeout);
        previous.Retire();

        await using var path = new IceSelectedPairPath(next.Client.CreatePath(), stream: null, next.Client, previous, serverDatagram: null);
        byte[] buffer = new byte[2048];
        Assert.Equal(DatagramProtocolHint.Stun, (await path.ReceiveAsync(buffer).AsTask().WaitAsync(Timeout)).Hint);
        foreach (byte[] packet in packets)
        {
            DatagramReceiveResult received = await path.ReceiveAsync(buffer).AsTask().WaitAsync(Timeout);
            Assert.Equal(packet, buffer.AsSpan(0, received.BytesWritten).ToArray());
        }
    }

    internal static byte[] Rtp(ushort sequence, int payloadLength)
    {
        byte[] packet = new byte[12 + payloadLength];
        packet[0] = 0x80;
        packet[1] = 111;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), 0x01020304);
        return packet;
    }

    private static byte[] Frame(byte[] payload)
    {
        byte[] frame = new byte[2 + payload.Length];
        Assert.True(IceTcpFraming.TryWriteFrame(payload, frame, out _));
        return frame;
    }

    private static byte[] StunFrame()
    {
        byte[] response = new byte[IceStunMessage.MaxMessageLength];
        Assert.True(IceStunMessage.TryWriteBindingSuccessResponse(
            response,
            StunTransactionId.CreateRandom(),
            new IPEndPoint(IPAddress.Loopback, 5000),
            IceStunMessage.CreateShortTermKey("framing-test-password"),
            out int length));
        return Frame(response[..length]);
    }

    private static StunMessageClass Parse(ReadOnlySpan<byte> packet)
    {
        Assert.True(IceStunMessage.TryParse(packet, out IceStunMessageView message));
        return message.Class;
    }

    private static async Task ReadExactlyAsync(Socket socket, Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        int read = 0;
        while (read < buffer.Length)
        {
            int count = await socket.ReceiveAsync(buffer[read..], SocketFlags.None, cancellationToken);
            Assert.NotEqual(0, count);
            read += count;
        }
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(Timeout);
        while (!condition())
        {
            await Task.Delay(20, deadline.Token);
        }
    }

    /// <summary>An <see cref="IceTcpConnection"/> to a raw loopback socket the test writes and reads byte by byte.</summary>
    private sealed class ConnectedPair : IAsyncDisposable
    {
        private readonly Meter meter = new("ice-tcp-framing-test");

        private ConnectedPair(IceTcpConnection client, Socket server, IceTcpContext context, EventIdLoggerFactory logs)
        {
            Client = client;
            Server = server;
            Context = context;
            Logs = logs;
        }

        public IceTcpConnection Client { get; }

        public Socket Server { get; }

        public IceTcpContext Context { get; }

        public EventIdLoggerFactory Logs { get; }

        private const int PeerReceiveBufferBytes = 128 * 1024;

        public static async Task<ConnectedPair> CreateAsync(bool shrinkBuffers = false)
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);

            // The peer's receive buffer is fixed before it accepts, so the connection negotiates its window with it from the first
            // segment. Linux advertises a window below one segment of the loopback MTU (about 64 KiB) in steps of a few KiB per
            // round of delayed ACKs, which drained this test at 24 KB/s; a window above the segment size drains at memory speed. The
            // buffer is still far smaller than what the test sends, so the queue backs up as the test needs.
            if (shrinkBuffers)
            {
                listener.Server.ReceiveBufferSize = PeerReceiveBufferBytes;
            }

            listener.Start();
            try
            {
                var logs = new EventIdLoggerFactory();
                using var meter = new Meter("ice-tcp-framing-context");
                var context = new IceTcpContext(logs.CreateLogger("test"), IPAddress.Loopback, meter.CreateCounter<long>("hpd.webrtc.ice_tcp.pairs"));
                Task<Socket> accepting = listener.AcceptSocketAsync();
                IceTcpConnection client = await IceTcpConnection.ConnectAsync((IPEndPoint)listener.LocalEndpoint, context, CancellationToken.None);
                Socket server = await accepting.WaitAsync(Timeout);
                return new ConnectedPair(client, server, context, logs);
            }
            finally
            {
                listener.Stop();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            Server.Dispose();
            meter.Dispose();
        }
    }
}
