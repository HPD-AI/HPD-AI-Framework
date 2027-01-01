#nullable enable

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Threading.Channels;
using HPD.Media.Rtcp;
using HPD.Media.Rtcp.Feedback;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;

namespace HPD.Media.RtpTransport.Tests;

/// <summary>An in-memory datagram path: what the transport sends is recorded; what a test injects is received.</summary>
internal class FakePath : IDatagramPath
{
    private readonly Channel<Datagram> inbound = Channel.CreateUnbounded<Datagram>();
    private readonly ConcurrentQueue<byte[]> sent = new();
    private readonly SemaphoreSlim sentSignal = new(0);
    private int sentCount;

    public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10000);

    public IPEndPoint RemoteEndPoint { get; set; } = new(IPAddress.Loopback, 20000);

    public PathState State => PathState.Ready;

    /// <summary>Gets or sets an exception the next sends throw.</summary>
    public Exception? SendFailure { get; set; }

    /// <summary>Gets or sets a gate every send waits on, to hold sends back.</summary>
    public Task? SendGate { get; set; }

    private int held;

    /// <summary>Gets a value indicating whether a send waits on <see cref="SendGate"/>.</summary>
    public bool IsHolding => Volatile.Read(ref held) != 0;

    public bool Disposed { get; private set; }

    public int SentCount => Volatile.Read(ref sentCount);

    /// <summary>Says whether the egress loop that sends on this path is parked with nothing to do; the kit that made the transport sets it.</summary>
    public Func<bool>? SenderIdle { get; set; }

    /// <summary>
    /// Waits until the egress loop has sent what was queued, so that a test that expects a packet does not look before the loop ran. With the path
    /// held (<c>SendGate</c>) the loop cannot finish and there is nothing to wait for.
    /// </summary>
    public async Task WaitForSenderIdleAsync()
    {
        long started = Environment.TickCount64;
        while (SenderIdle is { } idle && !idle() && SendGate is not { IsCompleted: false })
        {
            if (Environment.TickCount64 - started > 10000)
            {
                throw new TimeoutException("The egress loop did not go idle.");
            }

            await Task.Delay(1);
        }
    }

    public IReadOnlyList<byte[]> Sent => [.. sent];

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<PathStateChange?>(null);

    public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
    {
        try
        {
            Datagram datagram = await inbound.Reader.ReadAsync(cancellationToken).ConfigureAwait(false);
            datagram.Payload.CopyTo(destination);
            return new DatagramReceiveResult
            {
                HasDatagram = true,
                BytesWritten = datagram.Payload.Length,
                LocalEndPoint = datagram.LocalEndPoint,
                RemoteEndPoint = datagram.RemoteEndPoint,
                ReceivedAt = datagram.ReceivedAt,
                Hint = datagram.Hint
            };
        }
        catch (ChannelClosedException)
        {
            return new DatagramReceiveResult { HasDatagram = false };
        }
    }

    public async ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (SendGate is { } gate)
        {
            Interlocked.Increment(ref held);
            try
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref held);
            }
        }

        if (SendFailure is { } failure)
        {
            throw failure;
        }

        sent.Enqueue(payload.ToArray());
        Interlocked.Increment(ref sentCount);
        sentSignal.Release();
    }

    public void Inject(byte[] datagram, IPEndPoint? source = null, DatagramProtocolHint? hint = null)
    {
        inbound.Writer.TryWrite(new Datagram
        {
            Payload = datagram,
            LocalEndPoint = LocalEndPoint,
            RemoteEndPoint = source ?? RemoteEndPoint,
            ReceivedAt = DateTimeOffset.UtcNow,
            Hint = hint ?? DatagramProtocolClassifier.Classify(datagram)
        });
    }

    /// <summary>Waits until at least <paramref name="count"/> datagrams were sent in total, or fails.</summary>
    public async Task<IReadOnlyList<byte[]>> WaitForSentAsync(int count, int timeoutMilliseconds = 10000)
    {
        using var timeout = new CancellationTokenSource(timeoutMilliseconds);
        try
        {
            while (SentCount < count)
            {
                await sentSignal.WaitAsync(timeout.Token);
            }
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"Waited for {count} sent datagrams; {SentCount} were sent.");
        }

        return Sent;
    }

    /// <summary>
    /// Waits until at least <paramref name="count"/> media packets were sent. A test that waits for media waits with this one: a report that
    /// falls due meanwhile is a datagram too, and so is a probe's padding, and <see cref="WaitForSentAsync"/> would take either for the packet.
    /// </summary>
    public Task WaitForMediaAsync(int count) => SendPathTests.WaitUntilAsync(() => Sent.Count(IsMedia) >= count);

    /// <summary>Gets whether a sent datagram is an RTP packet that is not padding (RFC 3550 section 5.1, the P bit).</summary>
    public static bool IsMedia(byte[] datagram) => !Wire.IsRtcp(datagram) && (datagram[0] & 0x20) == 0;

    /// <summary>Lets the egress loop catch up: waits briefly so a later assertion that nothing more was sent is meaningful.</summary>
    public static Task SettleAsync() => Task.Delay(150);

    public virtual ValueTask DisposeAsync()
    {
        Disposed = true;
        inbound.Writer.TryComplete();
        return ValueTask.CompletedTask;
    }
}

/// <summary>A path that can latch: it records the remote the transport sets.</summary>
internal sealed class LatchingFakePath : FakePath, ILatchingDatagramPath
{
    private IPEndPoint? current = new(IPAddress.Loopback, 20000);

    public List<IPEndPoint?> Remotes { get; } = [];

    public IPEndPoint? CurrentRemoteEndPoint => current;

    public void SetRemoteEndPoint(IPEndPoint? remote)
    {
        current = remote;
        Remotes.Add(remote);
    }
}

/// <summary>A path that only counts: no recording, no allocation, for allocation measurements.</summary>
internal sealed class CountingPath : IDatagramPath
{
    private long count;
    private volatile TaskCompletionSource? held;

    public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10001);

    public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 20001);

    public PathState State => PathState.Ready;

    public long Count => Interlocked.Read(ref count);

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<PathStateChange?>(null);

    public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref count);
        return held is { } hold ? new ValueTask(hold.Task) : ValueTask.CompletedTask;
    }

    /// <summary>Makes the next send wait until <see cref="Release"/>, so that what is sent meanwhile queues.</summary>
    public void Hold() => held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Release()
    {
        TaskCompletionSource? hold = held;
        held = null;
        hold?.SetResult();
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed record CapturedLog(EventId Id, LogLevel Level, string Message);

/// <summary>Collects what the transport logs.</summary>
internal sealed class CapturingLoggerFactory : ILoggerFactory
{
    public ConcurrentQueue<CapturedLog> Logs { get; } = new();

    public void AddProvider(ILoggerProvider provider)
    {
    }

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(Logs);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(ConcurrentQueue<CapturedLog> logs) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            logs.Enqueue(new CapturedLog(eventId, logLevel, formatter(state, exception)));
    }
}

/// <summary>Builds RTP, RTCP, and extension bytes for the tests.</summary>
internal static class Wire
{
    public const uint LocalSsrc = 0x11111111;
    public const uint PeerSsrc = 0x22222222;

    public static byte[] Rtp(uint ssrc, ushort sequence, uint timestamp, byte payloadType = 111, int payloadLength = 20, bool marker = false, byte fill = 0x42, byte[]? extension = null, ushort extensionProfile = 0xBEDE)
    {
        int extLength = extension is null ? 0 : 4 + extension.Length;
        byte[] packet = new byte[12 + extLength + payloadLength];
        packet[0] = (byte)(0x80 | (extension is null ? 0 : 0x10));
        packet[1] = (byte)(payloadType | (marker ? 0x80 : 0));
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), sequence);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), timestamp);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(8), ssrc);
        int cursor = 12;
        if (extension is not null)
        {
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(cursor), extensionProfile);
            BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(cursor + 2), (ushort)(extension.Length / 4));
            extension.CopyTo(packet.AsSpan(cursor + 4));
            cursor += 4 + extension.Length;
        }

        packet.AsSpan(cursor).Fill(fill);
        return packet;
    }

    public static byte[] OneByteExtension(params (int Id, byte[] Data)[] elements)
    {
        var bytes = new List<byte>();
        foreach ((int id, byte[] data) in elements)
        {
            bytes.Add((byte)((id << 4) | (data.Length - 1)));
            bytes.AddRange(data);
        }

        while (bytes.Count % 4 != 0)
        {
            bytes.Add(0);
        }

        return [.. bytes];
    }

    public static byte[] Ascii(string text) => System.Text.Encoding.ASCII.GetBytes(text);

    public static byte[] ReceiverReport(uint reporter, params RtcpReceptionReportBlock[] blocks)
    {
        byte[] buffer = new byte[8 + (blocks.Length * 24)];
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketWriter.TryWriteReceiverReport(
            new RtcpReceiverReport { ReporterSsrc = reporter, Reports = blocks }, buffer, out int written));
        return buffer[..written];
    }

    public static byte[] SenderReport(uint sender, uint rtp = 1000, uint packets = 10, uint octets = 800, params RtcpReceptionReportBlock[] blocks)
    {
        byte[] buffer = new byte[28 + (blocks.Length * 24)];
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketWriter.TryWriteSenderReport(
            new RtcpSenderReport
            {
                SenderSsrc = sender,
                NtpTimestamp = RtpRtcpScheduler.ToNtp(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero)),
                RtpTimestamp = rtp,
                SenderPacketCount = packets,
                SenderOctetCount = octets,
                Reports = blocks
            }, buffer, out int written));
        return buffer[..written];
    }

    public static RtcpReceptionReportBlock Block(uint ssrc, uint lastSr = 0, uint delay = 0, uint highest = 100) => new()
    {
        Ssrc = ssrc,
        FractionLost = 0,
        CumulativePacketsLost = 0,
        ExtendedHighestSequenceNumberReceived = highest,
        InterarrivalJitter = 0,
        LastSenderReport = lastSr,
        DelaySinceLastSenderReport = delay
    };

    public static byte[] Sdes(uint ssrc, string cname, string? mid = null)
    {
        var items = new List<RtcpSdesItem> { new() { Type = 1, Utf8Value = System.Text.Encoding.UTF8.GetBytes(cname) } };
        if (mid is not null)
        {
            items.Add(new RtcpSdesItem { Type = 15, Utf8Value = System.Text.Encoding.UTF8.GetBytes(mid) });
        }

        byte[] buffer = new byte[64 + cname.Length + (mid?.Length ?? 0)];
        Assert.Equal(RtcpPacketStatus.Success, RtcpPacketWriter.TryWriteSourceDescription(
            new RtcpSourceDescription { Chunks = new[] { new RtcpSdesChunk { Ssrc = ssrc, Items = items.ToArray() } } }, buffer, out int written));
        return buffer[..written];
    }

    public static byte[] Bye(params uint[] ssrcs)
    {
        byte[] packet = new byte[4 + (ssrcs.Length * 4)];
        packet[0] = (byte)(0x80 | ssrcs.Length);
        packet[1] = 203;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)ssrcs.Length);
        for (int i = 0; i < ssrcs.Length; i++)
        {
            BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4 + (i * 4)), ssrcs[i]);
        }

        return packet;
    }

    public static byte[] Nack(uint sender, uint media, params ushort[] lost)
    {
        // One entry per lost sequence number: simple and valid (RFC 4585 section 6.2.1).
        var entries = lost.Select(seq => new RtcpNackEntry { PacketId = seq }).ToArray();
        byte[] buffer = new byte[12 + (entries.Length * 4)];
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketWriter.TryWriteGenericNack(
            new RtcpNackPacket { SenderSsrc = sender, MediaSsrc = media, Entries = entries }, buffer, out int written));
        return buffer[..written];
    }

    public static byte[] Pli(uint sender, uint media)
    {
        byte[] buffer = new byte[12];
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketWriter.TryWritePictureLossIndication(
            new RtcpPictureLossIndication { SenderSsrc = sender, MediaSsrc = media }, buffer, out int written));
        return buffer[..written];
    }

    public static byte[] Fir(uint sender, uint target)
    {
        byte[] buffer = new byte[32];
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketWriter.TryWriteFullIntraRequest(
            new RtcpFullIntraRequest
            {
                SenderSsrc = sender,
                MediaSsrc = 0,
                Entries = new[] { new RtcpFullIntraRequestEntry { Ssrc = target, SequenceNumber = 1 } }
            }, buffer, out int written));
        return buffer[..written];
    }

    public static byte[] Remb(uint sender, uint target, ulong bitrate)
    {
        byte[] buffer = new byte[24];
        Assert.Equal(RtcpPacketStatus.Success, RtcpFeedbackPacketWriter.TryWriteReceiverEstimatedMaximumBitrate(
            new RtcpReceiverEstimatedMaximumBitrate
            {
                SenderSsrc = sender,
                MediaSsrc = 0,
                BitrateBitsPerSecond = bitrate,
                Ssrcs = new[] { target }
            }, buffer, out int written));
        return buffer[..written];
    }

    /// <summary>Makes an RTCP packet of an unknown type (RFC 3550 section 12 leaves the range open).</summary>
    public static byte[] Unknown(byte packetType = 210)
    {
        byte[] packet = new byte[8];
        packet[0] = 0x80;
        packet[1] = packetType;
        BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), 1);
        BinaryPrimitives.WriteUInt32BigEndian(packet.AsSpan(4), PeerSsrc);
        return packet;
    }

    public static byte[] Join(params byte[][] packets) => [.. packets.SelectMany(static packet => packet)];

    public static uint Ssrc(byte[] rtp) => BinaryPrimitives.ReadUInt32BigEndian(rtp.AsSpan(8, 4));

    public static ushort Sequence(byte[] rtp) => BinaryPrimitives.ReadUInt16BigEndian(rtp.AsSpan(2, 2));

    public static uint Timestamp(byte[] rtp) => BinaryPrimitives.ReadUInt32BigEndian(rtp.AsSpan(4, 4));

    public static bool IsRtcp(byte[] datagram) => (datagram[1] & 0x7F) is >= 64 and <= 95;
}
