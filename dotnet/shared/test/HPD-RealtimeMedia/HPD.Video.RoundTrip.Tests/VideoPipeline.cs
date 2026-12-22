#nullable enable

using HPD.Media.Rtp.Video;
using HPD.Video.Codecs;
using HPD.Video.Codecs.OpenH264;
using HPD.Video.Codecs.Vpx;
using HPD.Video.Primitives;

namespace HPD.Video.RoundTrip.Tests;

/// <summary>What became of one source frame.</summary>
internal readonly record struct Step(
    bool Emitted,
    bool Assembled,
    bool KeyFrame,
    int Bytes,
    int Packets,
    int LongestPayload,
    int Width,
    VideoCodecStatus? Decoded,
    double? Psnr);

/// <summary>
/// Encoder, packetiser, the wire, depacketiser, assembler and decoder, run synchronously on the calling thread with media time
/// taken from the frame index. After warmup a step allocates nothing.
/// </summary>
internal sealed class VideoPipeline : IAsyncDisposable, IEncodedVideoFrameSink, IVideoFrameSink
{
    /// <summary>A 1,200-byte packet less the 12-byte RTP header, with no header extensions.</summary>
    public const int PayloadCapacity = 1200 - 12;

    private static readonly RtpVideoPayloadLimits Limits = new() { MaxPayloadLength = PayloadCapacity };

    private readonly IDisposable library;
    private readonly IRtpVideoPacketizer packetizer;
    private readonly byte[] encoded = new byte[1 << 20];
    private readonly byte[] packet = new byte[PayloadCapacity];
    private EncodedVideoFrame pending;
    private bool hasPending;
    private VideoFrame source;
    private VideoFrame original;
    private ushort sequenceNumber = 65_500; // Wraps early in every run.
    private double? psnr;

    private VideoPipeline(
        IDisposable library,
        EncodedVideoFormat format,
        IVideoEncoder encoder,
        IVideoDecoder decoder,
        RecyclingVideoFramePool pool,
        int width,
        int height)
    {
        this.library = library;
        Format = format;
        Encoder = encoder;
        Decoder = decoder;
        Pool = pool;
        (packetizer, IRtpVideoDepacketizer depacketizer) = RtpVideoPayloadFormats.Create(format);
        Assembler = new TestAssembler(depacketizer, format, sequenceNumber);
        source = TestPattern.Create(width, height);
    }

    public EncodedVideoFormat Format { get; }

    public IVideoEncoder Encoder { get; }

    public IVideoDecoder Decoder { get; }

    public RecyclingVideoFramePool Pool { get; }

    public TestAssembler Assembler { get; }

    public static EncodedVideoFormat Vp8Format { get; } = new() { Encoding = VideoEncoding.Vp8 };

    public static EncodedVideoFormat H264Format(H264PacketizationMode mode) => new()
    {
        Encoding = VideoEncoding.H264,
        H264 = new H264Parameters
        {
            Profile = H264Profile.ConstrainedBaseline,
            Level = H264Level.Level3_1,
            Mode = mode,
            LevelAsymmetryAllowed = true,
        },
    };

    public static VideoEncoderConfiguration Configuration(EncodedVideoFormat format, int width = 640, int height = 360) => new()
    {
        Format = format,
        Width = width,
        Height = height,
        MaxFrameRate = 30,
        MaxEncodedUnitSize = format.H264 is { Mode: H264PacketizationMode.SingleNal } ? PayloadCapacity : null,
    };

    public static IVideoCodecFactory LoadFactory(EncodedVideoFormat format, IVideoFramePool pool, out IDisposable library)
    {
        if (format.Encoding == VideoEncoding.Vp8)
        {
            Assert.True(
                LibVpxProviderFactory.TryCreate(new LibVpxOptions { LibraryPath = Natives.Vpx }, out LibVpxProviderFactory? providers, out string? error),
                error);
            library = providers;
            return new VpxCodecFactory(providers, new VpxCodecOptions { FramePool = pool });
        }

        Assert.True(
            OpenH264CodecFactory.TryCreate(
                new OpenH264Options { LibraryPath = Natives.OpenH264, FramePool = pool }, out OpenH264CodecFactory? factory, out string? failure),
            failure);
        library = factory;
        return factory;
    }

    public static VideoPipeline Create(EncodedVideoFormat format, long bitrate = 500_000, int width = 640, int height = 360)
    {
        var pool = new RecyclingVideoFramePool();
        pool.Reserve(new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = width, Height = height }, 4);
        IVideoCodecFactory factory = LoadFactory(format, pool, out IDisposable library);
        Assert.True(factory.TryCreateEncoder(format, Configuration(format, width, height), out IVideoEncoder? encoder, out string? reason), reason);
        Assert.True(factory.TryCreateDecoder(format, out IVideoDecoder? decoder, out reason), reason);
        encoder.SetRates(VideoEncoderRates.SingleLayer(bitrate, 30));
        return new VideoPipeline(library, format, encoder, decoder, pool, width, height);
    }

    public void Resize(int width, int height)
    {
        Assert.Equal(VideoCodecStatus.Success, Encoder.Configure(Configuration(Format, width, height)));
        source = TestPattern.Create(width, height);
    }

    /// <summary>Sends source frame <paramref name="index"/> through.</summary>
    /// <param name="index">The frame's number, which sets its picture and times.</param>
    /// <param name="losePacket">The packet of the frame that the wire loses, or -1 for none.</param>
    /// <param name="deliver">False loses the whole frame.</param>
    public Step Send(int index, int losePacket = -1, bool deliver = true)
    {
        original = TestPattern.Draw(source, index);
        hasPending = false;
        Require(Encoder.Encode(original, this) == VideoCodecStatus.Success, "The encoder failed.");
        if (!hasPending)
        {
            return default;
        }

        Require(packetizer.Begin(pending, Limits) == VideoCodecStatus.Success, "The packetiser refused the frame.");
        int packets = 0;
        int longest = 0;
        while (packetizer.TryNext(packet, out int length, out bool marker))
        {
            if (deliver && packets != losePacket)
            {
                Assembler.Push(sequenceNumber, pending.RtpTimestamp!.Value, marker, packet.AsSpan(0, length));
            }

            sequenceNumber++;
            packets++;
            longest = Math.Max(longest, length);
        }

        var step = new Step(true, false, pending.IsKeyFrame, pending.Data.Length, packets, longest, pending.Width, null, null);
        if (!Assembler.TryTake(out EncodedVideoFrame received))
        {
            return step;
        }

        Require(received.IsKeyFrame == pending.IsKeyFrame && received.RtpTimestamp == pending.RtpTimestamp, "Another frame was assembled.");
        psnr = null;
        VideoCodecStatus status = Decoder.Decode(received, this);
        return step with { Assembled = true, Decoded = status, Psnr = psnr };
    }

    // xUnit's equality assertions allocate, which the allocation gate would count.
    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    bool IEncodedVideoFrameSink.TryWrite(in EncodedVideoFrame frame)
    {
        frame.Data.Span.CopyTo(encoded);
        pending = new EncodedVideoFrame
        {
            Format = frame.Format,
            Data = encoded.AsMemory(0, frame.Data.Length),
            IsKeyFrame = frame.IsKeyFrame,
            Width = frame.Width,
            Height = frame.Height,
            RtpTimestamp = frame.RtpTimestamp,
            CaptureTime = frame.CaptureTime,
            CodecInfo = frame.CodecInfo,
        };
        hasPending = true;
        return true;
    }

    void IEncodedVideoFrameSink.FrameDropped(uint rtpTimestamp)
    {
    }

    bool IVideoFrameSink.TryWrite(in VideoFrame frame)
    {
        psnr = TestPattern.LumaPsnr(original, frame);
        return true;
    }

    public async ValueTask DisposeAsync()
    {
        await Encoder.DisposeAsync();
        await Decoder.DisposeAsync();
        Pool.Dispose();
        library.Dispose();
    }
}
