#nullable enable

using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using HPD.Media.Rtp;
using HPD.Media.RtpTransport;
using HPD.Media.Transport;

// The type and its namespace share a name; inside HPD.Audio.* the namespace HPD.Media.RtpTransport is reached by this alias.
using RtpTransport = HPD.Media.RtpTransport.RtpTransport;

namespace HPD.Audio.Rtp.Tests.Pipeline;

/// <summary>Passes every packet through unchanged: the protection of plain RTP.</summary>
internal sealed class PassthroughProtector : IPacketProtector
{
    public static PassthroughProtector Create(PacketDirection direction) => new();

    public int MaximumExpansionBytes => 0;

    public PacketProtectionStatus Protect(Span<byte> packet, int inputLength, out int outputLength)
    {
        outputLength = inputLength;
        return PacketProtectionStatus.Success;
    }

    public PacketProtectionStatus Unprotect(Span<byte> packet, int inputLength, out int outputLength)
    {
        outputLength = inputLength;
        return PacketProtectionStatus.Success;
    }
}

/// <summary>A path that records every datagram sent on it.</summary>
internal sealed class CapturingPath : IDatagramPath
{
    private readonly ConcurrentQueue<byte[]> sent = new();

    public IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 10000);

    public IPEndPoint RemoteEndPoint { get; } = new(IPAddress.Loopback, 20000);

    public PathState State => PathState.Ready;

    public IReadOnlyList<byte[]> Sent => [.. sent];

    /// <summary>Gets the RTP packets sent (RTCP is left out), parsed.</summary>
    public IReadOnlyList<(RtpHeader Header, byte[] Payload)> Rtp
    {
        get
        {
            var packets = new List<(RtpHeader, byte[])>();
            foreach (byte[] datagram in sent)
            {
                if ((datagram[1] & 0x7F) is >= 64 and <= 95)
                {
                    continue;
                }

                Assert.Equal(RtpPacketStatus.Success, RtpPacketReader.TryParse(datagram, out RtpPacketView view));
                packets.Add((view.Header, view.Payload.ToArray()));
            }

            return packets;
        }
    }

    public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<PathStateChange?>(null);

    public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(default(DatagramReceiveResult));

    public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        sent.Enqueue(payload.ToArray());
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// A transport over a capturing path with one audio sender that has a codec negotiated, for the tests that drive the
/// outbound pump and read what reaches the wire.
/// </summary>
internal sealed class SenderKit : IAsyncDisposable
{
    private SenderKit(RtpTransport transport, RtpSender sender, CapturingPath path)
    {
        Transport = transport;
        Sender = sender;
        Path = path;
    }

    public RtpTransport Transport { get; }

    public RtpSender Sender { get; }

    public CapturingPath Path { get; }

    public static SenderKit Create(RtpCodecParameters codec, uint ssrc = 0x0A0B0C0D, int maxPacketSize = RtpTransportOptions.DefaultMaxPacketSize, bool audioLevel = false, params RtpCodecParameters[] auxiliary)
    {
        var path = new CapturingPath();
        RtpTransport transport = RtpTransport.Create(new RtpTransportOptions
        {
            Path = path,
            ReadPath = false,
            Keying = RtpKeying.None,
            MaxPacketSize = maxPacketSize,
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromMinutes(5) }
        });
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = ssrc });
        transport.Apply(new RtpTransportParameters
        {
            HeaderExtensions = audioLevel ? [new RtpHeaderExtension { Id = 1, Uri = RtpHeaderExtension.AudioLevelUri }] : [],
            Senders = [new RtpSenderParameters { Sender = sender, Codec = codec, AuxiliaryCodecs = auxiliary }]
        });
        return new SenderKit(transport, sender, path);
    }

    public static RtpCodecParameters Pcmu(byte payloadType = 0) => new() { PayloadType = payloadType, MimeType = "audio/PCMU", ClockRate = 8000 };

    public static RtpCodecParameters Opus(byte payloadType = 111) => new() { PayloadType = payloadType, MimeType = "audio/opus", ClockRate = 48000, Channels = 2 };

    public static RtpCodecParameters TelephoneEvent(byte payloadType = 101) => new() { PayloadType = payloadType, MimeType = "audio/telephone-event", ClockRate = 8000 };

    /// <summary>Waits until the egress loop has sent <paramref name="count"/> RTP packets, then returns them.</summary>
    public async Task<IReadOnlyList<(RtpHeader Header, byte[] Payload)>> WaitForRtpAsync(int count)
    {
        var clock = Stopwatch.StartNew();
        while (Path.Rtp.Count < count)
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"{Path.Rtp.Count} of {count} RTP packets were sent.");
            await Task.Delay(5);
        }

        return Path.Rtp;
    }

    public async ValueTask DisposeAsync() => await Transport.DisposeAsync();
}
