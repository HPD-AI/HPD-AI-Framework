#nullable enable

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Srtp;
using HPD.Media.Transport;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// Two RTP audio sessions over loopback UDP keyed with SDES material (<see cref="RtpKeying.Sdes"/>)
/// for every SRTP profile an <c>a=crypto</c> line can carry, with an MKI on one direction only, as
/// SIP peers send.
/// </summary>
public sealed class SdesRtpAudioSessionTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    public static TheoryData<SrtpProtectionProfile> Profiles => new()
    {
        SrtpProtectionProfile.Aes128CmHmacSha1_80,
        SrtpProtectionProfile.Aes128CmHmacSha1_32,
        SrtpProtectionProfile.Aes192CmHmacSha1_80,
        SrtpProtectionProfile.Aes192CmHmacSha1_32,
        SrtpProtectionProfile.Aes256CmHmacSha1_80,
        SrtpProtectionProfile.Aes256CmHmacSha1_32,
        SrtpProtectionProfile.AeadAes128Gcm,
        SrtpProtectionProfile.AeadAes256Gcm
    };

    [Theory]
    [MemberData(nameof(Profiles))]
    public async Task SdesKeyedSessions_ExchangeAudioBothWays(SrtpProtectionProfile profile)
    {
        byte[] offererMki = [0x00, 0x00, 0x00, 0x01];
        await using SessionPair pair = await SessionPair.StartAsync(profile, offererMki);
        const int Frames = 25;

        Task<short[]> atAnswerer = ReceiveSamples(pair.Answerer.InboundAudio!, Frames * 160);
        Task<short[]> atOfferer = ReceiveSamples(pair.Offerer.InboundAudio!, Frames * 160);
        await Task.WhenAll(
            SendTone(pair.Offerer.OutboundAudio!, 440, Frames),
            SendTone(pair.Answerer.OutboundAudio!, 1000, Frames)).WaitAsync(TestTimeout);

        short[] forward = await atAnswerer.WaitAsync(TestTimeout);
        short[] backward = await atOfferer.WaitAsync(TestTimeout);
        Assert.True(Goertzel(forward, 8000, 440) > 100 * Goertzel(forward, 8000, 1000), "The answerer did not hear the 440 Hz tone.");
        Assert.True(Goertzel(backward, 8000, 1000) > 100 * Goertzel(backward, 8000, 440), "The offerer did not hear the 1000 Hz tone.");
        Assert.Equal(0, pair.Answerer.DroppedRtpPackets);
        Assert.Equal(0, pair.Offerer.DroppedRtpPackets);

        // The datagrams carry SRTP: a 160-byte PCMU payload plus the profile's tag, and the MKI only
        // in the direction that signaled one.
        int tag = profile switch
        {
            SrtpProtectionProfile.AeadAes128Gcm or SrtpProtectionProfile.AeadAes256Gcm => 16,
            SrtpProtectionProfile.Aes128CmHmacSha1_32 or SrtpProtectionProfile.Aes192CmHmacSha1_32 or SrtpProtectionProfile.Aes256CmHmacSha1_32 => 4,
            _ => 10
        };
        Assert.Equal(12 + 160 + tag + offererMki.Length, pair.OffererPath.LargestSentRtp);
        Assert.Equal(12 + 160 + tag, pair.AnswererPath.LargestSentRtp);
    }

    [Fact]
    public void Sdes_RejectsMaterialThatDoesNotMatchItsProfile()
    {
        SrtpProtectionMaterial material = Material(SrtpProtectionProfile.Aes256CmHmacSha1_80, outboundMki: [], inboundMki: [], swap: false) with
        {
            OutboundMasterKey = new byte[16]
        };

        Assert.Throws<ArgumentException>(() => RtpKeying.Sdes(material));
        Assert.Throws<ArgumentException>(() => RtpKeying.Sdes(
            Material(SrtpProtectionProfile.Aes128CmHmacSha1_80, [], [], swap: false),
            new SrtpPacketProtectionOptions { ReplayWindowSize = 0 }));
    }

    [Fact]
    public async Task Sdes_IgnoresTheKeyingPathAndAllowsMkis()
    {
        IRtpKeying keying = RtpKeying.Sdes(
            Material(SrtpProtectionProfile.Aes128CmHmacSha1_80, outboundMki: [7], inboundMki: [9, 9], swap: false),
            new SrtpPacketProtectionOptions { AllowMki = false });

        IPacketProtectorFactory factory = await keying.EstablishAsync(null!, CancellationToken.None);

        Assert.Equal(11, factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Outbound, 1).MaximumExpansionBytes);
        Assert.Equal(12, factory.Create(PacketProtectionPurpose.Rtp, PacketDirection.Inbound, 1).MaximumExpansionBytes);
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await keying.EstablishAsync(null!, cancelled.Token));
    }

    private static SrtpProtectionMaterial Material(SrtpProtectionProfile profile, byte[] outboundMki, byte[] inboundMki, bool swap)
    {
        Assert.True(SrtpPacketProtectorFactoryBuilder.TryGetMasterLengths(profile, out int keyLength, out int saltLength));
        return new SrtpProtectionMaterial
        {
            Profile = profile,
            OutboundMasterKey = RandomNumberGenerator.GetBytes(keyLength),
            OutboundMasterSalt = RandomNumberGenerator.GetBytes(saltLength),
            OutboundMki = swap ? inboundMki : outboundMki,
            InboundMasterKey = RandomNumberGenerator.GetBytes(keyLength),
            InboundMasterSalt = RandomNumberGenerator.GetBytes(saltLength),
            InboundMki = swap ? outboundMki : inboundMki
        };
    }

    private static async Task SendTone(IAudioSink sink, double frequency, int frames)
    {
        const int Samples = 160;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int frame = 0; frame < frames; frame++)
        {
            await timer.WaitForNextTickAsync();
            byte[] pcm = new byte[Samples * 2];
            for (int i = 0; i < Samples; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * frequency * ((frame * Samples) + i) / 8000) * 10000);
                BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(i * 2), value);
            }

            await sink.WriteAsync(new AudioFrame { Data = pcm, Format = sink.PreferredFormat!.Value, SamplesPerChannel = Samples });
        }
    }

    private static async Task<short[]> ReceiveSamples(IAudioSource source, int count)
    {
        var samples = new List<short>(count);
        using var timeout = new CancellationTokenSource(TestTimeout);
        while (samples.Count < count)
        {
            AudioReadResult result = await source.ReadAsync(timeout.Token);
            Assert.True(result.HasFrame);
            ReadOnlySpan<byte> data = result.Frame.Data.Span;
            for (int offset = 0; offset < data.Length; offset += 2)
            {
                samples.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
            }
        }

        return [.. samples];
    }

    private static double Goertzel(ReadOnlySpan<short> samples, int sampleRate, double frequency)
    {
        double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / sampleRate);
        double previous = 0;
        double beforePrevious = 0;
        foreach (short sample in samples)
        {
            double current = sample + (coefficient * previous) - beforePrevious;
            beforePrevious = previous;
            previous = current;
        }

        return (previous * previous) + (beforePrevious * beforePrevious) - (coefficient * previous * beforePrevious);
    }

    private sealed class SessionPair : IAsyncDisposable
    {
        private SessionPair(RtpAudioSession offerer, RtpAudioSession answerer, MeasuringPath offererPath, MeasuringPath answererPath)
        {
            Offerer = offerer;
            Answerer = answerer;
            OffererPath = offererPath;
            AnswererPath = answererPath;
        }

        public RtpAudioSession Offerer { get; }

        public RtpAudioSession Answerer { get; }

        public MeasuringPath OffererPath { get; }

        public MeasuringPath AnswererPath { get; }

        public static async Task<SessionPair> StartAsync(SrtpProtectionProfile profile, byte[] offererMki)
        {
            var left = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            var right = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            left.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            right.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var leftPath = new MeasuringPath(new UdpDatagramPath(left, (IPEndPoint)right.LocalEndPoint!));
            var rightPath = new MeasuringPath(new UdpDatagramPath(right, (IPEndPoint)left.LocalEndPoint!));

            // The offerer's key (with its MKI) is the answerer's inbound key, and the reverse.
            SrtpProtectionMaterial offererMaterial = Material(profile, outboundMki: offererMki, inboundMki: [], swap: false);
            SrtpProtectionMaterial answererMaterial = new()
            {
                Profile = profile,
                OutboundMasterKey = offererMaterial.InboundMasterKey,
                OutboundMasterSalt = offererMaterial.InboundMasterSalt,
                OutboundMki = offererMaterial.InboundMki,
                InboundMasterKey = offererMaterial.OutboundMasterKey,
                InboundMasterSalt = offererMaterial.OutboundMasterSalt,
                InboundMki = offererMaterial.OutboundMki
            };

            RtpAudioCodec codec = RtpAudioCodec.Pcmu();
            var audio = new SdpMediaOfferOptions { Kind = SdpMediaKind.Audio, Formats = new[] { new SdpMediaFormat { RtpMap = codec.RtpMap } } };
            SdpMediaSection offer = SdpMediaNegotiator.CreateOffer(audio, "RTP/SAVP");
            Assert.True(SdpMediaNegotiator.TryAnswer(offer, audio, "RTP/SAVP", SdpAnswerPolicy.Default, AudioSdpFormatRules.Default, out SdpMediaSection answer));
            Assert.Equal(
                RtpAudioMediaMapStatus.Success,
                RtpAudioMediaMap.TryCreate(answer, offer, RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, answer.Mid, mediaGeneration: 1, previous: null, out RtpAudioMediaMap? map));

            RtpAudioSessionOptions Options(IDatagramPath path, SrtpProtectionMaterial material) => new()
            {
                Path = path,
                Keying = RtpKeying.Sdes(material),
                MediaMap = map!,
                Codecs = RtpAudioCodec.Combine([codec]),
                RtcpInterval = TimeSpan.FromMilliseconds(200)
            };

            RtpAudioSession offerer = await RtpAudioSession.StartAsync(Options(leftPath, offererMaterial)).AsTask().WaitAsync(TestTimeout);
            RtpAudioSession answerer = await RtpAudioSession.StartAsync(Options(rightPath, answererMaterial)).AsTask().WaitAsync(TestTimeout);
            return new SessionPair(offerer, answerer, leftPath, rightPath);
        }

        public async ValueTask DisposeAsync()
        {
            await Offerer.DisposeAsync();
            await Answerer.DisposeAsync();
            await OffererPath.DisposeAsync();
            await AnswererPath.DisposeAsync();
        }
    }

    /// <summary>Records the size of every RTP datagram sent (RTCP excluded).</summary>
    private sealed class MeasuringPath(IDatagramPath inner) : IDatagramPath
    {
        private int largestSentRtp;

        public int LargestSentRtp => Volatile.Read(ref largestSentRtp);

        public IPEndPoint LocalEndPoint => inner.LocalEndPoint;

        public IPEndPoint RemoteEndPoint => inner.RemoteEndPoint;

        public PathState State => inner.State;

        public ValueTask<PathStateChange?> ReadStateChangeAsync(CancellationToken cancellationToken = default) =>
            inner.ReadStateChangeAsync(cancellationToken);

        public ValueTask<DatagramReceiveResult> ReceiveAsync(Memory<byte> destination, CancellationToken cancellationToken = default) =>
            inner.ReceiveAsync(destination, cancellationToken);

        public ValueTask SendAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
        {
            ReadOnlySpan<byte> datagram = payload.Span;
            bool rtcp = datagram.Length > 1 && (datagram[1] & 0x7F) is >= 64 and <= 95;
            if (!rtcp)
            {
                int size = datagram.Length;
                int current;
                while (size > (current = Volatile.Read(ref largestSentRtp)) &&
                    Interlocked.CompareExchange(ref largestSentRtp, size, current) != current)
                {
                }
            }

            return inner.SendAsync(payload, cancellationToken);
        }

        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
