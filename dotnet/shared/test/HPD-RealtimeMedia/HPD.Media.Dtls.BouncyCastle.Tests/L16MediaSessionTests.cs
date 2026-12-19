#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using HPD.Audio.Codecs;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// Plain-RTP session pairs carrying L16 over loopback UDP: the codec, the static and dynamic payload
/// types, and the frame splitting that keeps every datagram within 1500 bytes.
/// </summary>
public sealed class L16MediaSessionTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task L16At16kHz_OnDynamicPayloadType96_CarriesATone()
    {
        RtpAudioCodec codec = RtpAudioCodec.L16(16000);
        Assert.Equal(96, codec.RtpMap.PayloadType);

        await using var pair = await SessionPair.StartAsync(codec);
        const int Frames = 25;
        Task<short[]> received = ReceiveSamples(pair.Answerer.InboundAudio!, Frames * 320, channels: 1);
        await SendTone(pair.Offerer.OutboundAudio!, 16000, channels: 1, frequency: 1000, Frames);

        short[] samples = await received.WaitAsync(TestTimeout);
        Assert.True(Goertzel(samples, 16000, 1000) > 1000 * Goertzel(samples, 16000, 3000));
        Assert.Equal(0, pair.Answerer.DroppedRtpPackets);
    }

    [Fact]
    public async Task L16At48kHzStereo_SplitsEveryFrameSoNoDatagramExceeds1500Bytes()
    {
        RtpAudioCodec codec = RtpAudioCodec.L16(48000, 2);
        await using var pair = await SessionPair.StartAsync(codec);
        const int Frames = 20;
        Task<short[]> received = ReceiveSamples(pair.Answerer.InboundAudio!, Frames * 960 * 2, channels: 2);
        await SendTone(pair.Offerer.OutboundAudio!, 48000, channels: 2, frequency: 440, Frames);

        short[] samples = await received.WaitAsync(TestTimeout);
        Assert.Equal(Frames * 960 * 2, samples.Length);
        Assert.True(pair.OffererPath.LargestSentRtp > 0);
        Assert.True(pair.OffererPath.LargestSentRtp <= 1500, $"Largest datagram {pair.OffererPath.LargestSentRtp} B.");

        // 3840 B per 20 ms frame goes out as four 960 B payloads.
        Assert.Equal(12 + 960, pair.OffererPath.LargestSentRtp);
        Assert.True(pair.OffererPath.SentRtp >= Frames * 4);
        short[] left = new short[samples.Length / 2];
        for (int i = 0; i < left.Length; i++)
        {
            left[i] = samples[2 * i];
            Assert.Equal(samples[2 * i], samples[(2 * i) + 1]);
        }

        Assert.True(Goertzel(left, 48000, 440) > 1000 * Goertzel(left, 48000, 1500));
    }

    [Fact]
    public void L16Codec_PicksStaticPayloadTypesAt44100AndValidatesExplicitOnes()
    {
        Assert.Equal(10, RtpAudioCodec.L16(44100, 2).RtpMap.PayloadType);
        Assert.Equal(2, RtpAudioCodec.L16(44100, 2).RtpMap.ChannelCount);
        Assert.Equal(11, RtpAudioCodec.L16(44100).RtpMap.PayloadType);
        Assert.Null(RtpAudioCodec.L16(44100).RtpMap.ChannelCount);
        Assert.Equal(96, RtpAudioCodec.L16(48000).RtpMap.PayloadType);
        Assert.Equal(120, RtpAudioCodec.L16(8000, payloadType: 120).RtpMap.PayloadType);
        Assert.Equal(11, RtpAudioCodec.L16(44100, payloadType: 11).RtpMap.PayloadType);
        Assert.Equal("L16", RtpAudioCodec.L16().RtpMap.EncodingName);
        Assert.Equal(16000, RtpAudioCodec.L16().RtpMap.ClockRate);
        Assert.IsType<L16CodecFactory>(RtpAudioCodec.L16().Factory);
        Assert.Throws<ArgumentOutOfRangeException>(() => RtpAudioCodec.L16(16000, payloadType: 11));
        Assert.Throws<ArgumentOutOfRangeException>(() => RtpAudioCodec.L16(44100, 2, payloadType: 11));
        Assert.Throws<ArgumentOutOfRangeException>(() => RtpAudioCodec.L16(16000, payloadType: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => RtpAudioCodec.L16(16000, 3));
    }

    private static async Task SendTone(IAudioSink sink, int rate, int channels, double frequency, int frames)
    {
        int samples = rate / 50;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int frame = 0; frame < frames; frame++)
        {
            await timer.WaitForNextTickAsync();
            byte[] pcm = new byte[samples * channels * 2];
            for (int i = 0; i < samples; i++)
            {
                short value = (short)(Math.Sin(2 * Math.PI * frequency * ((frame * samples) + i) / rate) * 10000);
                for (int channel = 0; channel < channels; channel++)
                {
                    BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(((i * channels) + channel) * 2), value);
                }
            }

            await sink.WriteAsync(new AudioFrame { Data = pcm, Format = sink.PreferredFormat!.Value, SamplesPerChannel = samples });
        }
    }

    private static async Task<short[]> ReceiveSamples(IAudioSource source, int count, int channels)
    {
        var samples = new List<short>(count);
        using var timeout = new CancellationTokenSource(TestTimeout);
        while (samples.Count < count)
        {
            AudioReadResult result = await source.ReadAsync(timeout.Token);
            Assert.True(result.HasFrame);
            Assert.Equal(channels, result.Frame.Format.ChannelCount);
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
        private SessionPair(MediaSession offerer, MediaSession answerer, MeasuringPath offererPath, MeasuringPath answererPath)
        {
            Offerer = offerer;
            Answerer = answerer;
            OffererPath = offererPath;
            AnswererPath = answererPath;
        }

        public MediaSession Offerer { get; }

        public MediaSession Answerer { get; }

        public MeasuringPath OffererPath { get; }

        public MeasuringPath AnswererPath { get; }

        public static async Task<SessionPair> StartAsync(RtpAudioCodec codec)
        {
            var left = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            var right = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            left.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            right.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var leftPath = new MeasuringPath(new UdpDatagramPath(left, (IPEndPoint)right.LocalEndPoint!));
            var rightPath = new MeasuringPath(new UdpDatagramPath(right, (IPEndPoint)left.LocalEndPoint!));

            SdpMediaSection offer = SdpMediaNegotiator.CreateOffer(
                new SdpMediaOfferOptions { Kind = SdpMediaKind.Audio, Formats = new[] { new SdpMediaFormat { RtpMap = codec.RtpMap } } },
                "RTP/AVP");
            Assert.True(SdpMediaNegotiator.TryAnswer(offer, new SdpMediaOfferOptions { Kind = SdpMediaKind.Audio, Formats = new[] { new SdpMediaFormat { RtpMap = codec.RtpMap } } }, "RTP/AVP", SdpAnswerPolicy.Default, AudioSdpFormatRules.Default, out SdpMediaSection answer));
            Assert.Equal(
                RtpAudioMediaMapStatus.Success,
                RtpAudioMediaMap.TryCreate(RtpAudioMediaMapSide.FromSdp(answer), RtpAudioMediaMapSide.FromSdp(offer), RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, answer.Mid, mediaGeneration: 1, previous: null, out RtpAudioMediaMap? map));

            MediaSessionOptions Options(IDatagramPath path) => new()
            {
                Path = path,
                Keying = RtpKeying.None,
                MediaMap = map!,
                Codecs = RtpAudioCodec.Combine([codec]),
                RtcpInterval = TimeSpan.FromMilliseconds(200)
            };

            MediaSession offerer = await MediaSession.StartAsync(Options(leftPath)).AsTask().WaitAsync(TestTimeout);
            MediaSession answerer = await MediaSession.StartAsync(Options(rightPath)).AsTask().WaitAsync(TestTimeout);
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
        private int sentRtp;

        public int LargestSentRtp => Volatile.Read(ref largestSentRtp);

        public int SentRtp => Volatile.Read(ref sentRtp);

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
                Interlocked.Increment(ref sentRtp);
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
