#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Threading.Channels;
using HPD.Audio.Primitives;
using HPD.Media.Rtp;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;

namespace HPD.Audio.Rtp.Tests.Pipeline;

/// <summary>
/// A remote stream that restarts its sequence and timestamp space on the same SSRC: the session's jitter buffer
/// resynchronizes, the session logs it once (event 5300), and a stray out-of-range packet counts as dropped.
/// </summary>
public sealed class AudioPipelineResyncTests
{
    private const uint RemoteSsrc = 0x0A0B0C0D;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task SenderRestart_ResynchronizesOnce_LogsOnce_AndAStrayPacketCountsAsDropped()
    {
        var logs = new CapturingLoggerFactory();
        await using var path = new InjectingPath();
        await using MediaSession session = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = path,
            Keying = RtpKeying.None,
            LocalSsrc = 0x01020304,
            MediaMap = PcmuMap(),
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()]),
            InboundAudioSink = new DiscardingSink(),

            // Wide tolerances: the test paces packets on a loaded machine, and only the deliberate restart may resync.
            JitterBuffer = new RtpJitterBufferOptions { MaxDelay = TimeSpan.FromSeconds(1), IdleTimeout = TimeSpan.FromSeconds(10) },
            LoggerFactory = logs
        }).AsTask().WaitAsync(Timeout);

        // Packet i is due i x 20 ms after the start, as a real sender paces them.
        var packets = new List<(ushort Sequence, uint Timestamp)>();
        for (int i = 0; i < 15; i++)
        {
            packets.Add(((ushort)(1_000 + i), (uint)(160_000 + (i * 160))));
        }

        // The sender restarts: a new sequence and timestamp space on the same SSRC.
        for (int i = 0; i < 10; i++)
        {
            packets.Add(((ushort)(20_000 + i), (uint)(7_000_000 + (i * 160))));
            if (i == 5)
            {
                // A stray far out of range, which no packet continues.
                packets.Add((50_000, 9_000_000));
            }
        }

        var clock = Stopwatch.StartNew();
        for (int i = 0; i < packets.Count; i++)
        {
            TimeSpan wait = TimeSpan.FromMilliseconds(i * 20) - clock.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                await Task.Delay(wait);
            }

            path.Deliver(PcmuPacket(packets[i].Sequence, packets[i].Timestamp));
        }

        await WaitUntilAsync(() => session.ReceivedRtpPackets == packets.Count);
        RtpJitterBufferStatistics statistics = session.JitterBufferStatistics!.Value;

        Assert.Equal(1, statistics.Resyncs);
        Assert.Equal(0, statistics.Restarts);
        Assert.Equal(1, statistics.StrayPackets);
        Assert.Equal(statistics.LatePackets + statistics.StrayPackets, session.DroppedRtpPackets);

        IReadOnlyList<CapturedLog> resyncs = logs.WithId(5300);
        CapturedLog logged = Assert.Single(resyncs);
        Assert.Equal(LogLevel.Debug, logged.Level);
        Assert.Equal("AudioPipelineStreamResynchronized", logged.EventId.Name);
        Assert.Equal(1L, logged["Resyncs"]);
    }

    [Fact]
    public async Task WithoutAJitterBuffer_TheStatisticsAreNull_AndBeforeAnyPacketTheyAreZero()
    {
        await using var path = new InjectingPath();
        await using MediaSession plain = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = path,
            Keying = RtpKeying.None,
            MediaMap = PcmuMap(),
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()]),
            InboundAudioSink = new DiscardingSink()
        }).AsTask().WaitAsync(Timeout);
        Assert.Null(plain.JitterBufferStatistics);

        await using var bufferedPath = new InjectingPath();
        var options = new RtpJitterBufferOptions();
        await using MediaSession buffered = await MediaSession.StartAsync(new MediaSessionOptions
        {
            Path = bufferedPath,
            Keying = RtpKeying.None,
            MediaMap = PcmuMap(),
            Codecs = RtpAudioCodec.Combine([RtpAudioCodec.Pcmu()]),
            InboundAudioSink = new DiscardingSink(),
            JitterBuffer = options
        }).AsTask().WaitAsync(Timeout);

        RtpJitterBufferStatistics initial = buffered.JitterBufferStatistics!.Value;
        Assert.Equal(options.InitialDelay, initial.TargetDelay);
        Assert.Equal(0, initial.Resyncs);
        Assert.Equal(0, initial.StrayPackets);
        Assert.Equal(0, initial.Restarts);
    }

    private static RtpAudioMediaMap PcmuMap()
    {
        RtpAudioCodec codec = RtpAudioCodec.Pcmu();
        var audio = new SdpMediaOfferOptions { Kind = SdpMediaKind.Audio, Formats = new[] { new SdpMediaFormat { RtpMap = codec.RtpMap } } };
        SdpMediaSection offer = SdpMediaNegotiator.CreateOffer(audio, "RTP/AVP");
        Assert.True(SdpMediaNegotiator.TryAnswer(offer, audio, "RTP/AVP", SdpAnswerPolicy.Default, AudioSdpFormatRules.Default, out SdpMediaSection answer));
        Assert.Equal(
            RtpAudioMediaMapStatus.Success,
            RtpAudioMediaMap.TryCreate(RtpAudioMediaMapSide.FromSdp(answer), RtpAudioMediaMapSide.FromSdp(offer), RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, answer.Mid, 1, null, out RtpAudioMediaMap? map));
        return map!;
    }

    private static byte[] PcmuPacket(ushort sequence, uint timestamp)
    {
        byte[] packet = new byte[12 + 160];
        Assert.Equal(RtpPacketStatus.Success, RtpPacketWriter.TryWrite(
            new RtpHeader { PayloadType = 0, SequenceNumber = sequence, Timestamp = timestamp, Ssrc = RemoteSsrc },
            ReadOnlySpan<uint>.Empty,
            new byte[160].AsSpan(),
            ReadOnlySpan<byte>.Empty,
            packet,
            out _));
        return packet;
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < Timeout, "The condition did not hold in time.");
            await Task.Delay(10);
        }
    }

    private sealed class DiscardingSink : IAudioFrameViewSink
    {
        public bool TryWrite(in AudioFrameView frame) => true;
    }

    /// <summary>A plain datagram path whose inbound packets the test delivers; what the session sends is discarded.</summary>
    private sealed class InjectingPath : IDatagramPath
    {
        private readonly Channel<byte[]> inbound = Channel.CreateUnbounded<byte[]>();

        public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10000);

        public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 10001);

        public PathState State => PathState.Ready;

        public void Deliver(byte[] packet) => inbound.Writer.TryWrite(packet);

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<PathStateChange?>(null);

        public async ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default)
        {
            if (!await inbound.Reader.WaitToReadAsync(cancellationToken) || !inbound.Reader.TryRead(out byte[]? packet))
            {
                return new DatagramReceiveResult { HasDatagram = false };
            }

            packet.CopyTo(destination);
            return new DatagramReceiveResult
            {
                HasDatagram = true,
                BytesWritten = packet.Length,
                LocalEndPoint = LocalEndPoint,
                RemoteEndPoint = RemoteEndPoint,
                ReceivedAt = DateTimeOffset.UtcNow,
                Hint = DatagramProtocolHint.SrtpOrSrtcp
            };
        }

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            inbound.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }

    private sealed record CapturedLog(LogLevel Level, EventId EventId, IReadOnlyList<KeyValuePair<string, object?>> State)
    {
        public object? this[string name] => State.FirstOrDefault(pair => pair.Key == name).Value;
    }

    private sealed class CapturingLoggerFactory : ILoggerFactory
    {
        private readonly ConcurrentQueue<CapturedLog> entries = new();

        public IReadOnlyList<CapturedLog> WithId(int eventId) => entries.Where(entry => entry.EventId.Id == eventId).ToArray();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(entries);

        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();

        public void Dispose()
        {
        }

        private sealed class CapturingLogger(ConcurrentQueue<CapturedLog> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state)
                where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                IReadOnlyList<KeyValuePair<string, object?>> values = state is IReadOnlyList<KeyValuePair<string, object?>> list ? [.. list] : [];
                entries.Enqueue(new CapturedLog(logLevel, eventId, values));
            }
        }
    }
}
