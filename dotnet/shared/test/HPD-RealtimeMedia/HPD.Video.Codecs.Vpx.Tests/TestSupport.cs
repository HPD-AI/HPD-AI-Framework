#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Video.Primitives;

namespace HPD.Video.Codecs.Vpx.Tests;

/// <summary>
/// Runs when <c>HPD_LIBVPX_PATH</c> names a libvpx 1.17 shared library. Only the tests read the variable: they pass it as
/// <see cref="LibVpxOptions.LibraryPath"/>.
/// </summary>
public sealed class LibVpxFactAttribute : FactAttribute
{
    public LibVpxFactAttribute()
    {
        if (LibraryPath is null)
        {
            Skip = "HPD_LIBVPX_PATH is not set: it names a libvpx 1.17 shared library.";
        }
    }

    public static string? LibraryPath =>
        Environment.GetEnvironmentVariable("HPD_LIBVPX_PATH") is { Length: > 0 } path ? path : null;
}

/// <summary>A theory that needs the real libvpx; see <see cref="LibVpxFactAttribute"/>.</summary>
public sealed class LibVpxTheoryAttribute : TheoryAttribute
{
    public LibVpxTheoryAttribute()
    {
        if (LibVpxFactAttribute.LibraryPath is null)
        {
            Skip = "HPD_LIBVPX_PATH is not set: it names a libvpx 1.17 shared library.";
        }
    }
}

internal static class Video
{
    public static readonly EncodedVideoFormat Vp8 = new() { Encoding = VideoEncoding.Vp8 };

    public static VideoEncoderConfiguration Configuration(int width = 640, int height = 360, double frameRate = 30) => new()
    {
        Format = Vp8,
        Width = width,
        Height = height,
        MaxFrameRate = frameRate,
    };

    public static VideoFrame Frame(int width, int height, VideoPixelFormat pixels = VideoPixelFormat.I420, uint? timestamp = null)
    {
        var format = new VideoFrameFormat { PixelFormat = pixels, Width = width, Height = height };
        VideoFrame frame = VideoFrame.CreateContiguous(format, new byte[format.ByteLength]);
        return new VideoFrame { Format = format, Y = frame.Y, U = frame.U, V = frame.V, RtpTimestamp = timestamp };
    }

    /// <summary>A moving gradient with a moving box, and optionally noise that no encoder can predict.</summary>
    public static void Draw(in VideoFrame frame, int index, int noise = 0)
    {
        int width = frame.Format.Width;
        int height = frame.Format.Height;
        var random = new Random(index);
        Span<byte> y = frame.Y.Data.Span;
        for (int row = 0; row < height; row++)
        {
            for (int column = 0; column < width; column++)
            {
                bool box = (uint)(column - (index * 4 % width)) < 64 && (uint)(row - (height / 3)) < 64;
                int value = box ? 230 : 40 + ((column + row + (index * 2)) / 4 % 160);
                if (noise > 0)
                {
                    value = Math.Clamp(value + random.Next(-noise, noise + 1), 0, 255);
                }

                y[(row * frame.Y.Stride) + column] = (byte)value;
            }
        }

        for (int row = 0; row < frame.Format.ChromaHeight; row++)
        {
            for (int column = 0; column < frame.Format.ChromaWidth; column++)
            {
                byte u = (byte)(96 + (column / 8 % 64));
                byte v = (byte)(160 - (row / 8 % 64));
                if (frame.Format.PixelFormat == VideoPixelFormat.Nv12)
                {
                    frame.UV.Data.Span[(row * frame.UV.Stride) + (2 * column)] = u;
                    frame.UV.Data.Span[(row * frame.UV.Stride) + (2 * column) + 1] = v;
                }
                else
                {
                    frame.U.Data.Span[(row * frame.U.Stride) + column] = u;
                    frame.V.Data.Span[(row * frame.V.Stride) + column] = v;
                }
            }
        }
    }

    public static double Psnr(ReadOnlySpan<byte> expected, int expectedStride, ReadOnlySpan<byte> actual, int actualStride, int width, int height)
    {
        double sum = 0;
        for (int row = 0; row < height; row++)
        {
            for (int column = 0; column < width; column++)
            {
                int difference = expected[(row * expectedStride) + column] - actual[(row * actualStride) + column];
                sum += difference * difference;
            }
        }

        return sum == 0 ? 100 : 10 * Math.Log10(255.0 * 255.0 * width * height / sum);
    }
}

/// <summary>Keeps a copy of the last encoded frame in its own buffer, so that writing allocates nothing.</summary>
internal sealed class EncodedSink : IEncodedVideoFrameSink
{
    private readonly byte[] buffer = new byte[1 << 20];
    private EncodedVideoFrame last;

    public bool Refuse { get; set; }

    public int Count { get; private set; }

    public long Bytes { get; private set; }

    public int Drops { get; private set; }

    public uint LastDropped { get; private set; }

    public EncodedVideoFrame Last => last;

    public bool TryWrite(in EncodedVideoFrame frame)
    {
        if (Refuse)
        {
            return false;
        }

        frame.Data.Span.CopyTo(buffer);
        last = new EncodedVideoFrame
        {
            Format = frame.Format,
            Data = buffer.AsMemory(0, frame.Data.Length),
            IsKeyFrame = frame.IsKeyFrame,
            Width = frame.Width,
            Height = frame.Height,
            RtpTimestamp = frame.RtpTimestamp,
            CaptureTime = frame.CaptureTime,
            Layers = frame.Layers,
            Dependencies = frame.Dependencies,
            CodecInfo = frame.CodecInfo,
        };
        Count++;
        Bytes += frame.Data.Length;
        return true;
    }

    public void FrameDropped(uint rtpTimestamp)
    {
        Drops++;
        LastDropped = rtpTimestamp;
    }
}

/// <summary>Takes ownership of decoded frames, keeping the last one until the next arrives.</summary>
internal sealed class OwnedSink : IOwnedVideoFrameSink, IDisposable
{
    private OwnedVideoFrame held;

    public bool Refuse { get; set; }

    public int Count { get; private set; }

    public VideoFrame Last => held.Frame;

    public bool TryWrite(in OwnedVideoFrame frame)
    {
        if (Refuse)
        {
            return false;
        }

        held.Lease?.Dispose();
        held = frame;
        Count++;
        return true;
    }

    public void Dispose()
    {
        held.Lease?.Dispose();
        held = default;
    }
}

internal sealed class BorrowingSink : IVideoFrameSink
{
    public bool Refuse { get; set; }

    public int Count { get; private set; }

    public VideoFrameFormat Format { get; private set; }

    public byte FirstLuma { get; private set; }

    public uint? RtpTimestamp { get; private set; }

    public bool TryWrite(in VideoFrame frame)
    {
        Count++;
        Format = frame.Format;
        FirstLuma = frame.Y.Data.Span[0];
        RtpTimestamp = frame.RtpTimestamp;
        return !Refuse;
    }
}

/// <summary>Providers that stand in for libvpx: they record what they are asked and allocate nothing per frame.</summary>
internal sealed class FakeProviders : IVp8ProviderFactory
{
    public string Implementation => "fake";

    public List<FakeEncoderProvider> Encoders { get; } = [];

    public FakeDecoderProvider Decoder { get; } = new();

    public bool Refuse { get; set; }

    public bool TryCreateEncoderProvider(
        in Vp8EncoderSettings settings,
        [NotNullWhen(true)] out IVp8EncoderProvider? provider,
        [NotNullWhen(false)] out string? reason)
    {
        if (Refuse)
        {
            provider = null;
            reason = "refused by the fake";
            return false;
        }

        var encoder = new FakeEncoderProvider(settings);
        Encoders.Add(encoder);
        provider = encoder;
        reason = null;
        return true;
    }

    public bool TryCreateDecoderProvider(
        [NotNullWhen(true)] out IVp8DecoderProvider? provider,
        [NotNullWhen(false)] out string? reason)
    {
        provider = Decoder;
        reason = null;
        return true;
    }
}

internal sealed class FakeEncoderProvider(Vp8EncoderSettings settings) : IVp8EncoderProvider
{
    private readonly byte[] output = [0, 1, 2, 3, 4, 5, 6, 7];

    public Vp8EncoderSettings Settings { get; } = settings;

    public bool Drop { get; set; }

    public VideoCodecStatus Status { get; set; }

    public bool Disposed { get; private set; }

    public int Frames { get; private set; }

    public long LastPresentationTime { get; private set; }

    public uint LastDuration { get; private set; }

    public bool LastForced { get; private set; }

    public int RateChanges { get; private set; }

    public VideoEncoderRates Rates { get; private set; } = settings.Rates;

    public long Bitrate => Rates.TotalBitrate;

    public double FrameRate => Rates.FrameRate;

    public VideoTemporalStep LastStep { get; private set; }

    public VideoCodecStatus SetRates(in VideoEncoderRates rates)
    {
        RateChanges++;
        Rates = rates;
        return VideoCodecStatus.Success;
    }

    public VideoCodecStatus Encode(
        in VideoFrameView frame,
        long presentationTime,
        uint duration,
        bool forceKeyFrame,
        in VideoTemporalStep step,
        out Vp8EncodedPacket packet)
    {
        Frames++;
        LastStep = step;
        LastPresentationTime = presentationTime;
        LastDuration = duration;
        LastForced = forceKeyFrame;
        packet = Drop || Status != VideoCodecStatus.Success ? default : new Vp8EncodedPacket(output, forceKeyFrame, !forceKeyFrame);
        return Status;
    }

    public void Dispose() => Disposed = true;
}

internal sealed class FakeDecoderProvider : IVp8DecoderProvider
{
    private readonly byte[] luma = new byte[5 * 8];
    private readonly byte[] chroma = new byte[3 * 8];

    public VideoCodecStatus Status { get; set; }

    public bool Hidden { get; set; }

    public int Calls { get; private set; }

    public bool Disposed { get; private set; }

    public VideoCodecStatus Decode(ReadOnlySpan<byte> data, out VideoFrameView picture, out bool hasPicture)
    {
        Calls++;
        luma[0] = 77;
        picture = new VideoFrameView(
            new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 5, Height = 5 },
            luma, 8, chroma, 8, chroma, 8);
        hasPicture = !Hidden && Status == VideoCodecStatus.Success;
        return Status;
    }

    public void Dispose() => Disposed = true;
}

/// <summary>Measures managed allocation of a steady-state step on the current thread.</summary>
internal static class SteadyState
{
    /// <summary>
    /// Runs <paramref name="step"/> past the tiered-compilation thresholds, then measures windows of
    /// <paramref name="iterations"/> calls, each after a settle pause, and returns the smallest. Background tier-up
    /// can touch the calling thread once (a few KB on .NET 11); a step that allocates per call never measures 0.
    /// </summary>
    public static long AllocatedBytes(Action step, int iterations = 100, int windows = 5)
    {
        for (int i = 0; i < 200; i++)
        {
            step();
        }

        long smallest = long.MaxValue;
        for (int w = 0; w < windows && smallest != 0; w++)
        {
            Thread.Sleep(250);
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < iterations; i++)
            {
                step();
            }

            smallest = Math.Min(smallest, GC.GetAllocatedBytesForCurrentThread() - before);
        }

        return smallest;
    }
}
