#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Video.Primitives;

namespace HPD.Video.Codecs.OpenH264.Tests;

/// <summary>Runs when <c>HPD_OPENH264_PATH</c> names an OpenH264 library to test against.</summary>
public sealed class OpenH264FactAttribute : FactAttribute
{
    public OpenH264FactAttribute()
    {
        if (string.IsNullOrEmpty(TestData.LibraryPath))
        {
            Skip = "HPD_OPENH264_PATH is not set: build OpenH264 2.7.0 from source and point it at the library.";
        }
    }
}

public sealed class OpenH264TheoryAttribute : TheoryAttribute
{
    public OpenH264TheoryAttribute()
    {
        if (string.IsNullOrEmpty(TestData.LibraryPath))
        {
            Skip = "HPD_OPENH264_PATH is not set: build OpenH264 2.7.0 from source and point it at the library.";
        }
    }
}

internal static class TestData
{
    public static string? LibraryPath => Environment.GetEnvironmentVariable("HPD_OPENH264_PATH");

    public static EncodedVideoFormat Format(
        H264Profile profile = H264Profile.ConstrainedBaseline,
        H264PacketizationMode mode = H264PacketizationMode.NonInterleaved,
        H264Level level = H264Level.Level3_1,
        bool asymmetry = true) => new()
        {
            Encoding = VideoEncoding.H264,
            H264 = new H264Parameters { Profile = profile, Level = level, Mode = mode, LevelAsymmetryAllowed = asymmetry },
        };

    public static VideoEncoderConfiguration Configuration(
        int width = 640,
        int height = 360,
        double frameRate = 30,
        H264PacketizationMode mode = H264PacketizationMode.NonInterleaved,
        H264Level level = H264Level.Level3_1,
        bool asymmetry = true,
        H264Profile profile = H264Profile.ConstrainedBaseline) => new()
        {
            Format = Format(profile, mode, level, asymmetry),
            Width = width,
            Height = height,
            MaxFrameRate = frameRate,
        };

    /// <summary>A moving gradient with a little texture, so the encoder has work to do.</summary>
    public static VideoFrame Pattern(int width, int height, int index)
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = width, Height = height };
        VideoFrame frame = VideoFrame.CreateContiguous(format, new byte[format.ByteLength]);
        Span<byte> y = frame.Y.Data.Span;
        for (int row = 0; row < height; row++)
        {
            for (int column = 0; column < width; column++)
            {
                y[(row * frame.Y.Stride) + column] = (byte)(((column + (index * 3)) / 2) + (row / 3) + ((column / 16 + row / 16) % 2 * 24));
            }
        }

        frame.U.Data.Span.Fill((byte)(96 + (index % 32)));
        frame.V.Data.Span.Fill(160);
        return new VideoFrame
        {
            Format = format,
            Y = frame.Y,
            U = frame.U,
            V = frame.V,
            RtpTimestamp = (uint)(index * 3000),
            CaptureTime = TimeSpan.FromMilliseconds(index * 1000.0 / 30),
        };
    }

    public static double LumaPsnr(in VideoFrame a, in VideoFrame b)
    {
        double sum = 0;
        for (int row = 0; row < a.Format.Height; row++)
        {
            ReadOnlySpan<byte> first = a.Y.Data.Span.Slice(row * a.Y.Stride, a.Format.Width);
            ReadOnlySpan<byte> second = b.Y.Data.Span.Slice(row * b.Y.Stride, b.Format.Width);
            for (int column = 0; column < first.Length; column++)
            {
                int difference = first[column] - second[column];
                sum += difference * difference;
            }
        }

        double mse = sum / (a.Format.Width * a.Format.Height);
        return mse == 0 ? 100 : 10 * Math.Log10(255 * 255 / mse);
    }

    public static EncodedVideoFrame Encoded(ReadOnlyMemory<byte> data, bool key, EncodedVideoFormat? format = null) => new()
    {
        Format = format ?? Format(),
        Data = data,
        IsKeyFrame = key,
        Width = 0,
        Height = 0,
        RtpTimestamp = 90,
    };
}

/// <summary>Copies what the encoder writes. With <see cref="Accept"/> false it refuses.</summary>
internal sealed class CapturingSink : IEncodedVideoFrameSink
{
    public List<(EncodedVideoFrame Frame, byte[] Data)> Frames { get; } = [];

    public List<uint> Dropped { get; } = [];

    public bool Accept { get; set; } = true;

    public bool TryWrite(in EncodedVideoFrame frame)
    {
        if (!Accept)
        {
            return false;
        }

        Frames.Add((frame, frame.Data.ToArray()));
        return true;
    }

    public void FrameDropped(uint rtpTimestamp) => Dropped.Add(rtpTimestamp);
}

/// <summary>Counts without allocating.</summary>
internal sealed class CountingSink : IEncodedVideoFrameSink, IOwnedVideoFrameSink, IVideoFrameSink
{
    public int Encoded { get; private set; }

    public int Decoded { get; private set; }

    public bool TryWrite(in EncodedVideoFrame frame)
    {
        Encoded++;
        return true;
    }

    public void FrameDropped(uint rtpTimestamp)
    {
    }

    public bool TryWrite(in OwnedVideoFrame frame)
    {
        Decoded++;
        frame.Dispose();
        return true;
    }

    public bool TryWrite(in VideoFrame frame)
    {
        Decoded++;
        return true;
    }
}

internal sealed class KeepingFrameSink : IOwnedVideoFrameSink, IDisposable
{
    public List<OwnedVideoFrame> Frames { get; } = [];

    public bool Accept { get; set; } = true;

    public bool TryWrite(in OwnedVideoFrame frame)
    {
        if (!Accept)
        {
            return false;
        }

        Frames.Add(frame);
        return true;
    }

    public void Dispose()
    {
        foreach (OwnedVideoFrame frame in Frames)
        {
            frame.Dispose();
        }

        Frames.Clear();
    }
}

/// <summary>An encoder provider that passes prepared bytes through.</summary>
internal sealed class FakeEncoderProvider : IOpenH264EncoderProvider
{
    public static readonly byte[] Idr = [0, 0, 0, 1, 0x67, 0x42, 0, 0, 0, 1, 0x68, 0xCE, 0, 0, 0, 1, 0x65, 0x88];

    public static readonly byte[] Delta = [0, 0, 0, 1, 0x41, 0x9A];

    public int Encodes { get; private set; }

    public int Forced { get; private set; }

    public (int Bitrate, double FrameRate)? Rates { get; private set; }

    public bool Drop { get; set; }

    public bool Disposed { get; private set; }

    public VideoCodecStatus Status { get; set; } = VideoCodecStatus.Success;

    public List<long> Times { get; } = [];

    public bool RecordTimes { get; set; }

    private bool force = true;

    public VideoCodecStatus SetRates(int bitrate, double frameRate)
    {
        Rates = (bitrate, frameRate);
        return VideoCodecStatus.Success;
    }

    public VideoCodecStatus ForceKeyFrame()
    {
        Forced++;
        force = true;
        return VideoCodecStatus.Success;
    }

    public VideoCodecStatus Encode(in VideoFrame frame, long timestampMilliseconds, out ReadOnlyMemory<byte> accessUnit)
    {
        Encodes++;
        if (RecordTimes)
        {
            Times.Add(timestampMilliseconds);
        }

        accessUnit = default;
        if (Status != VideoCodecStatus.Success || Drop)
        {
            return Status;
        }

        accessUnit = force ? Idr : Delta;
        force = false;
        return VideoCodecStatus.Success;
    }

    public void Dispose() => Disposed = true;
}

internal sealed class FakeDecoderProvider : IOpenH264DecoderProvider
{
    private readonly byte[] luma = new byte[24 * 16];
    private readonly byte[] chroma = new byte[12 * 8];

    public OpenH264DecodingState State { get; set; }

    public bool Picture { get; set; } = true;

    public int Decodes { get; private set; }

    public bool Disposed { get; private set; }

    public OpenH264DecodingState Decode(ReadOnlySpan<byte> accessUnit, out OpenH264Picture picture)
    {
        Decodes++;
        luma.AsSpan().Fill(7);
        chroma.AsSpan().Fill(9);
        // Planes padded to strides wider than the rows, as the library's are.
        picture = Picture ? new OpenH264Picture(16, 16, luma, 24, chroma, chroma, 12) : default;
        return State;
    }

    public void Dispose() => Disposed = true;
}

internal sealed class FakeProviderFactory : IOpenH264ProviderFactory
{
    public List<OpenH264EncoderSettings> Settings { get; } = [];

    public List<FakeEncoderProvider> Encoders { get; } = [];

    public FakeDecoderProvider Decoder { get; } = new();

    public bool Refuse { get; set; }

    public string Implementation => "Fake";

    public bool TryCreateEncoderProvider(
        in OpenH264EncoderSettings settings,
        [NotNullWhen(true)] out IOpenH264EncoderProvider? provider,
        [NotNullWhen(false)] out string? reason)
    {
        if (Refuse)
        {
            provider = null;
            reason = "Refused by the fake.";
            return false;
        }

        Settings.Add(settings);
        var encoder = new FakeEncoderProvider();
        Encoders.Add(encoder);
        provider = encoder;
        reason = null;
        return true;
    }

    public bool TryCreateDecoderProvider(
        [NotNullWhen(true)] out IOpenH264DecoderProvider? provider,
        [NotNullWhen(false)] out string? reason)
    {
        provider = Decoder;
        reason = null;
        return true;
    }
}
