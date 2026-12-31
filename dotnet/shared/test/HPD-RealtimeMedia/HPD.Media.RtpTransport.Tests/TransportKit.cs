#nullable enable

using System.Net;
using HPD.Media.Srtp;
using HPD.Media.Transport;
using HPD.Media.Tests.Shared;

namespace HPD.Media.RtpTransport.Tests;

internal static class Keys
{
    private static readonly byte[] KeyA = Convert.FromHexString("E1F97A0D3E018BE0D64FA32C06DE4139");
    private static readonly byte[] KeyB = Convert.FromHexString("000102030405060708090A0B0C0D0E0F");
    private static readonly byte[] Salt = Convert.FromHexString("0EC675AD498AFEEBB6960B3AABE6");

    /// <summary>Keys for the two ends of a loopback: what one sends the other receives.</summary>
    public static (RtpKeying Left, RtpKeying Right) Pair(int replayWindow = 64, ulong? leftOutboundLifetime = null)
    {
        var options = new SrtpPacketProtectionOptions { ReplayWindowSize = replayWindow };
        return (
            RtpKeying.Sdes(
                new SrtpProtectionMaterial
                {
                    Profile = SrtpProtectionProfile.Aes128CmHmacSha1_80,
                    OutboundMasterKey = KeyA,
                    OutboundMasterSalt = Salt,
                    InboundMasterKey = KeyB,
                    InboundMasterSalt = Salt,
                    OutboundKeyLifetime = leftOutboundLifetime
                },
                options),
            RtpKeying.Sdes(
                new SrtpProtectionMaterial
                {
                    Profile = SrtpProtectionProfile.Aes128CmHmacSha1_80,
                    OutboundMasterKey = KeyB,
                    OutboundMasterSalt = Salt,
                    InboundMasterKey = KeyA,
                    InboundMasterSalt = Salt
                },
                options));
    }

    /// <summary>A second key generation, for rekeying tests.</summary>
    public static (RtpKeying Left, RtpKeying Right) SecondPair()
    {
        byte[] keyC = Convert.FromHexString("A0A1A2A3A4A5A6A7A8A9AAABACADAEAF");
        byte[] keyD = Convert.FromHexString("B0B1B2B3B4B5B6B7B8B9BABBBCBDBEBF");
        return (
            RtpKeying.Sdes(new SrtpProtectionMaterial
            {
                Profile = SrtpProtectionProfile.Aes128CmHmacSha1_80,
                OutboundMasterKey = keyC,
                OutboundMasterSalt = Salt,
                InboundMasterKey = keyD,
                InboundMasterSalt = Salt
            }),
            RtpKeying.Sdes(new SrtpProtectionMaterial
            {
                Profile = SrtpProtectionProfile.Aes128CmHmacSha1_80,
                OutboundMasterKey = keyD,
                OutboundMasterSalt = Salt,
                InboundMasterKey = keyC,
                InboundMasterSalt = Salt
            }));
    }
}

internal static class Codecs
{
    public static RtpCodecParameters Opus(bool nack = true) => new()
    {
        PayloadType = 111,
        MimeType = "audio/opus",
        ClockRate = 48000,
        Channels = 2,
        SdpFmtpLine = "minptime=10;useinbandfec=1",
        RtcpFeedback = nack ? [RtpRtcpFeedback.Nack] : []
    };

    public static RtpCodecParameters Pcmu() => new() { PayloadType = 0, MimeType = "audio/PCMU", ClockRate = 8000, Channels = 1 };

    public static RtpCodecParameters TelephoneEvent() => new() { PayloadType = 101, MimeType = "audio/telephone-event", ClockRate = 8000 };

    public static RtpCodecParameters ComfortNoise() => new() { PayloadType = 13, MimeType = "audio/CN", ClockRate = 8000 };

    public static RtpHeaderExtension[] Standard(int audioLevelId = 1, int midId = 4) =>
    [
        new RtpHeaderExtension { Id = audioLevelId, Uri = RtpHeaderExtension.AudioLevelUri },
        new RtpHeaderExtension { Id = midId, Uri = RtpHeaderExtension.MidUri }
    ];
}

/// <summary>One transport on fake time and a fake path, with one audio sender and one audio receiver, negotiated.</summary>
internal sealed class TransportKit : IAsyncDisposable
{
    public required ManualTimeProvider Time { get; init; }

    public required FakePath Path { get; init; }

    public required RtpTransport Transport { get; init; }

    public required RtpSender Sender { get; init; }

    public required RtpReceiver Receiver { get; init; }

    public CapturingLoggerFactory? Logs { get; init; }

    public static RtpTransportOptions Options(IDatagramPath path, TimeProvider time, RtpKeying? keying = null, Func<RtpTransportOptions, RtpTransportOptions>? configure = null)
    {
        RtpTransportOptions options = new()
        {
            Path = path,
            ReadPath = false,
            Keying = keying ?? RtpKeying.None,
            TimeProvider = time,
            CanonicalName = "hpd-test",
            Rtcp = new RtpRtcpOptions { Interval = TimeSpan.FromSeconds(5) },
            RandomSource = static () => 0.5
        };
        return configure is null ? options : configure(options);
    }

    public static TransportKit Create(
        RtpKeying? keying = null,
        Func<RtpTransportOptions, RtpTransportOptions>? configure = null,
        FakePath? path = null,
        bool negotiate = true,
        bool nack = true,
        string? mid = "0",
        bool extensions = true,
        uint? ssrc = Wire.LocalSsrc,
        bool logs = false)
    {
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
        path ??= new FakePath();
        CapturingLoggerFactory? capture = logs ? new CapturingLoggerFactory() : null;
        RtpTransport transport = RtpTransport.Create(Options(path, time, keying, o => configure is null ? o with { LoggerFactory = capture } : configure(o with { LoggerFactory = capture })));
        path.SenderIdle = () => transport.EgressIdle;
        RtpSender sender = transport.AddSender(new RtpSenderInit { Kind = RtpMediaKind.Audio, Ssrc = ssrc });
        RtpReceiver receiver = transport.AddReceiver(new RtpReceiverInit { Kind = RtpMediaKind.Audio });
        var kit = new TransportKit { Time = time, Path = path, Transport = transport, Sender = sender, Receiver = receiver, Logs = capture };
        if (negotiate)
        {
            transport.Apply(Parameters(sender, receiver, nack, mid, extensions));
        }

        return kit;
    }

    public static RtpTransportParameters Parameters(RtpSender sender, RtpReceiver receiver, bool nack = true, string? mid = "0", bool extensions = true, bool allowMixed = false, bool reducedSize = false, uint peerSsrc = Wire.PeerSsrc) => new()
    {
        HeaderExtensions = extensions ? Codecs.Standard() : [],
        AllowMixedHeaderExtensions = allowMixed,
        ReducedSizeRtcp = reducedSize,
        Senders =
        [
            new RtpSenderParameters { Sender = sender, Codec = Codecs.Opus(nack), AuxiliaryCodecs = [Codecs.TelephoneEvent()], Mid = mid }
        ],
        Receivers =
        [
            new RtpReceiverParameters { Receiver = receiver, Codecs = [Codecs.Opus(nack), Codecs.TelephoneEvent()], Mid = mid, RemoteSources = [new RtpRemoteSource(peerSsrc)] }
        ]
    };

    public async Task SendAsync(uint timestamp, int length = 20, bool marker = false, RtpAudioLevel? level = null, RtpPacketPriority priority = RtpPacketPriority.Audio, byte? payloadType = null)
    {
        byte[] payload = new byte[length];
        payload.AsSpan().Fill(0x5A);
        Sender.Send(0, new RtpOutgoingPayload
        {
            Payload = payload,
            Timestamp = timestamp,
            Marker = marker,
            Extensions = new RtpExtensionValues { AudioLevel = level ?? RtpAudioLevel.None },
            Priority = priority,
            PayloadType = payloadType
        });
    }

    public void Process(byte[] datagram, IPEndPoint? source = null)
    {
        byte[] copy = datagram.ToArray();
        Transport.ProcessDatagram(copy, copy.Length, source);
    }

    public async ValueTask DisposeAsync() => await Transport.DisposeAsync();
}

/// <summary>Two transports wired to each other with a real SRTP keying: what one sends, the other receives.</summary>
internal sealed class LoopbackPair : IAsyncDisposable
{
    private readonly CancellationTokenSource stop = new();
    private readonly Task pump;

    private LoopbackPair(TransportKit left, TransportKit right)
    {
        Left = left;
        Right = right;
        pump = PumpAsync();
    }

    public TransportKit Left { get; }

    public TransportKit Right { get; }

    public static LoopbackPair Create(RtpKeying? leftKeying = null, RtpKeying? rightKeying = null, bool nack = true)
    {
        (RtpKeying left, RtpKeying right) = Keys.Pair();
        TransportKit leftKit = TransportKit.Create(leftKeying ?? left, nack: nack, ssrc: Wire.LocalSsrc);
        TransportKit rightKit = TransportKit.Create(rightKeying ?? right, nack: nack, ssrc: Wire.PeerSsrc, negotiate: false);
        rightKit.Transport.Apply(TransportKit.Parameters(rightKit.Sender, rightKit.Receiver, nack, "0", true, peerSsrc: Wire.LocalSsrc));
        leftKit.Transport.Apply(TransportKit.Parameters(leftKit.Sender, leftKit.Receiver, nack, "0", true, peerSsrc: Wire.PeerSsrc));
        return new LoopbackPair(leftKit, rightKit);
    }

    private async Task PumpAsync()
    {
        int leftIndex = 0;
        int rightIndex = 0;
        try
        {
            while (!stop.IsCancellationRequested)
            {
                bool moved = false;
                IReadOnlyList<byte[]> leftSent = Left.Path.Sent;
                while (leftIndex < leftSent.Count)
                {
                    Right.Process(leftSent[leftIndex++]);
                    moved = true;
                }

                IReadOnlyList<byte[]> rightSent = Right.Path.Sent;
                while (rightIndex < rightSent.Count)
                {
                    Left.Process(rightSent[rightIndex++]);
                    moved = true;
                }

                if (!moved)
                {
                    await Task.Delay(2, stop.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        await pump;
        await Left.DisposeAsync();
        await Right.DisposeAsync();
        stop.Dispose();
    }
}
