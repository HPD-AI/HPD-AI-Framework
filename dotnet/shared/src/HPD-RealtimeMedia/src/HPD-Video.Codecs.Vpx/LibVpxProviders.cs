#nullable enable

using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using HPD.Video.Primitives;

namespace HPD.Video.Codecs.Vpx;

// The VP8 encoder settings of V-S3 design section 6.2, which follow libwebrtc's real-time values.
internal sealed unsafe class LibVpxEncoderProvider : IVp8EncoderProvider
{
    private readonly LibVpxNative native;
    private readonly int width;
    private readonly int height;
    private void* context;
    private byte* config;
    private byte* image;
    private byte[] chromaScratch = [];
    private double frameRate;

    private LibVpxEncoderProvider(LibVpxNative native, int width, int height)
    {
        this.native = native;
        this.width = width;
        this.height = height;
        context = NativeMemory.AllocZeroed(LibVpxAbi.ContextSize);
        config = (byte*)NativeMemory.AllocZeroed(LibVpxAbi.ConfigBufferSize);
        image = (byte*)NativeMemory.AllocZeroed(LibVpxAbi.ImageBufferSize);
    }

    public static bool TryCreate(
        LibVpxNative native,
        in Vp8EncoderSettings settings,
        [NotNullWhen(true)] out LibVpxEncoderProvider? provider,
        [NotNullWhen(false)] out string? reason)
    {
        var created = new LibVpxEncoderProvider(native, settings.Width, settings.Height);
        if (!created.TryInitialize(settings, out reason))
        {
            created.Dispose();
            provider = null;
            return false;
        }

        provider = created;
        return true;
    }

    public VideoCodecStatus SetRates(long bitrate, double newFrameRate)
    {
        if (context == null)
        {
            return VideoCodecStatus.Disposed;
        }

        uint previous = Read(LibVpxAbi.TargetBitrate);
        uint kilobits = Kilobits(bitrate);
        if (kilobits != previous)
        {
            Write(LibVpxAbi.TargetBitrate, kilobits);
            if (native.EncoderConfigSet(context, config) != LibVpxNative.Ok)
            {
                Write(LibVpxAbi.TargetBitrate, previous);
                return VideoCodecStatus.UnsupportedConfiguration;
            }
        }

        if (newFrameRate != frameRate)
        {
            if (native.Control(context, LibVpxAbi.SetMaxIntraBitratePercent, MaxIntraPercent(newFrameRate)) != LibVpxNative.Ok)
            {
                return VideoCodecStatus.UnsupportedConfiguration;
            }

            frameRate = newFrameRate;
        }

        return VideoCodecStatus.Success;
    }

    public VideoCodecStatus Encode(
        in VideoFrameView frame,
        long presentationTime,
        uint duration,
        bool forceKeyFrame,
        out Vp8EncodedPacket packet)
    {
        packet = default;
        if (context == null)
        {
            return VideoCodecStatus.Disposed;
        }

        VideoFrameFormat format = frame.Format;
        if (format.Width != width || format.Height != height)
        {
            return VideoCodecStatus.InvalidInput;
        }

        bool nv12 = format.PixelFormat == VideoPixelFormat.Nv12;
        ReadOnlySpan<byte> v = frame.V;
        if (!nv12 && frame.StrideV != frame.StrideU)
        {
            v = RepackV(frame);
        }

        int status;
        fixed (byte* yPointer = frame.Y)
        fixed (byte* uPointer = frame.U)
        fixed (byte* vPointer = v)
        {
            byte** planes = (byte**)(image + LibVpxAbi.ImagePlanes);
            int* strides = (int*)(image + LibVpxAbi.ImageStrides);
            *(int*)(image + LibVpxAbi.ImageFormat) = nv12 ? LibVpxAbi.FormatNv12 : LibVpxAbi.FormatI420;
            planes[0] = yPointer;
            planes[1] = uPointer;

            // libvpx reads NV12 as V samples one byte after the U samples.
            planes[2] = nv12 ? uPointer + 1 : vPointer;
            strides[0] = frame.StrideY;
            strides[1] = frame.StrideU;
            strides[2] = frame.StrideU;
            status = native.Encode(context, image, presentationTime, duration, forceKeyFrame ? LibVpxAbi.ForceKeyFrame : 0);
            planes[0] = planes[1] = planes[2] = null;
        }

        if (status != LibVpxNative.Ok)
        {
            return VideoCodecStatus.InvalidInput;
        }

        // Without output partitions a frame is one packet, and a dropped frame is none.
        void* iterator = null;
        byte* next;
        while ((next = native.GetData(context, &iterator)) != null)
        {
            if (*(int*)next == LibVpxAbi.CompressedFramePacket)
            {
                packet = LibVpxAbi.ReadPacket(next, LibVpxAbi.PlatformPacketLayout);
            }
        }

        return VideoCodecStatus.Success;
    }

    public void Dispose()
    {
        if (context != null)
        {
            native.Destroy(context);
            NativeMemory.Free(context);
            NativeMemory.Free(config);
            NativeMemory.Free(image);
            context = null;
            config = null;
            image = null;
        }
    }

    // libwebrtc's MaxIntraTarget: half the optimal buffer (600 ms) in frame intervals, as a percentage, at least 300.
    private static int MaxIntraPercent(double rate) => (int)Math.Max(300, LibVpxAbi.BufferOptimalMilliseconds * 0.5 * rate / 10);

    private static uint Kilobits(long bitrate) => (uint)Math.Clamp(bitrate / 1000, 1, int.MaxValue);

    private uint Read(int offset) => *(uint*)(config + offset);

    private void Write(int offset, uint value) => *(uint*)(config + offset) = value;

    private bool TryInitialize(in Vp8EncoderSettings settings, [NotNullWhen(false)] out string? reason)
    {
        int status = native.EncoderConfigDefault(config);
        if (status != LibVpxNative.Ok)
        {
            reason = $"libvpx gave no default configuration: {native.ErrorString(status)}.";
            return false;
        }

        bool screen = settings.ContentHint is VideoContentHint.Detail or VideoContentHint.Text;
        Write(LibVpxAbi.Threads, (uint)settings.Threads);
        Write(LibVpxAbi.Width, (uint)settings.Width);
        Write(LibVpxAbi.Height, (uint)settings.Height);
        Write(LibVpxAbi.TimebaseNumerator, 1);
        Write(LibVpxAbi.TimebaseDenominator, 90_000);
        Write(LibVpxAbi.ErrorResilient, 0);
        Write(LibVpxAbi.Pass, LibVpxAbi.OnePass);
        Write(LibVpxAbi.LagInFrames, 0);
        Write(LibVpxAbi.DropFrameThreshold, 30);
        Write(LibVpxAbi.ResizeAllowed, 0);
        Write(LibVpxAbi.EndUsage, LibVpxAbi.ConstantBitrate);
        Write(LibVpxAbi.TargetBitrate, Kilobits(settings.Bitrate));
        Write(LibVpxAbi.MinQuantizer, screen ? 12u : 2u);
        Write(LibVpxAbi.MaxQuantizer, 56);
        Write(LibVpxAbi.UndershootPercent, 100);
        Write(LibVpxAbi.OvershootPercent, 15);
        Write(LibVpxAbi.BufferSize, LibVpxAbi.BufferSizeMilliseconds);
        Write(LibVpxAbi.BufferInitialSize, LibVpxAbi.BufferInitialMilliseconds);
        Write(LibVpxAbi.BufferOptimalSize, LibVpxAbi.BufferOptimalMilliseconds);
        Write(LibVpxAbi.KeyFrameMode, settings.KeyFrameInterval is null ? LibVpxAbi.KeyFramesDisabled : LibVpxAbi.KeyFramesAutomatic);
        Write(LibVpxAbi.KeyFrameMinDistance, 0);
        Write(LibVpxAbi.KeyFrameMaxDistance, (uint)(settings.KeyFrameInterval ?? 0));

        status = native.EncoderInit(context, config, LibVpxAbi.EncoderAbiVersion);
        if (status != LibVpxNative.Ok)
        {
            reason = $"libvpx did not initialise the encoder: {native.ErrorString(status)}.";
            return false;
        }

        frameRate = settings.FrameRate;
        int cpuUsed = (long)settings.Width * settings.Height < 352 * 288 ? -4 : -6;

        // The denoiser stays off by choice (design B1): the consumer is machine vision, and it costs CPU.
        if (!TrySet(LibVpxAbi.SetNoiseSensitivity, 0, out reason) ||
            !TrySet(LibVpxAbi.SetCpuUsed, cpuUsed, out reason) ||
            !TrySet(LibVpxAbi.SetTokenPartitions, 0, out reason) ||
            !TrySet(LibVpxAbi.SetStaticThreshold, 1, out reason) ||
            !TrySet(LibVpxAbi.SetMaxIntraBitratePercent, MaxIntraPercent(frameRate), out reason) ||
            !TrySet(LibVpxAbi.SetScreenContentMode, settings.ContentHint == VideoContentHint.Text ? 2 : 0, out reason))
        {
            return false;
        }

        // The wrap fills the image's fixed fields; each frame supplies the planes, strides and format. The data pointer is only
        // used for plane arithmetic, which each frame overwrites.
        if (native.WrapImage(image, LibVpxAbi.FormatI420, (uint)settings.Width, (uint)settings.Height, 1, config) == null)
        {
            reason = "libvpx did not describe the input image.";
            return false;
        }

        reason = null;
        return true;
    }

    private bool TrySet(int control, int value, [NotNullWhen(false)] out string? reason)
    {
        int status = native.Control(context, control, value);
        reason = status == LibVpxNative.Ok ? null : $"libvpx refused encoder control {control} = {value}: {native.ErrorString(status)}.";
        return status == LibVpxNative.Ok;
    }

    // libvpx takes one chroma stride, so a V plane with its own is copied to the U plane's.
    private ReadOnlySpan<byte> RepackV(scoped in VideoFrameView frame)
    {
        int rows = frame.Format.ChromaHeight;
        int rowLength = frame.Format.ChromaRowLength;
        int length = checked((frame.StrideU * (rows - 1)) + rowLength);
        if (chromaScratch.Length < length)
        {
            chromaScratch = new byte[length];
        }

        for (int row = 0; row < rows; row++)
        {
            frame.V.Slice(row * frame.StrideV, rowLength).CopyTo(chromaScratch.AsSpan(row * frame.StrideU));
        }

        return chromaScratch.AsSpan(0, length);
    }
}

// One thread, no error concealment and no post-processing (V-S3 design section 6.3).
internal sealed unsafe class LibVpxDecoderProvider : IVp8DecoderProvider
{
    private readonly LibVpxNative native;
    private void* context;

    private LibVpxDecoderProvider(LibVpxNative native, void* context)
    {
        this.native = native;
        this.context = context;
    }

    public static bool TryCreate(
        LibVpxNative native,
        [NotNullWhen(true)] out LibVpxDecoderProvider? provider,
        [NotNullWhen(false)] out string? reason)
    {
        void* context = NativeMemory.AllocZeroed(LibVpxAbi.ContextSize);
        int status = native.DecoderInit(context, LibVpxAbi.DecoderAbiVersion);
        if (status != LibVpxNative.Ok)
        {
            NativeMemory.Free(context);
            provider = null;
            reason = $"libvpx did not initialise the decoder: {native.ErrorString(status)}.";
            return false;
        }

        provider = new LibVpxDecoderProvider(native, context);
        reason = null;
        return true;
    }

    public VideoCodecStatus Decode(ReadOnlySpan<byte> data, out VideoFrameView picture, out bool hasPicture)
    {
        picture = default;
        hasPicture = false;
        if (context == null)
        {
            return VideoCodecStatus.Disposed;
        }

        int status;
        fixed (byte* pointer = data)
        {
            status = native.Decode(context, pointer, (uint)data.Length);
        }

        int corrupted = 0;
        if (status != LibVpxNative.Ok ||
            native.ControlGet(context, LibVpxAbi.GetFrameCorrupted, &corrupted) != LibVpxNative.Ok ||
            corrupted != 0)
        {
            return VideoCodecStatus.NeedsKeyFrame;
        }

        void* iterator = null;
        byte* image = native.GetFrame(context, &iterator);
        if (image == null)
        {
            return VideoCodecStatus.Success;
        }

        var format = new VideoFrameFormat
        {
            PixelFormat = VideoPixelFormat.I420,
            Width = (int)*(uint*)(image + LibVpxAbi.ImageDisplayWidth),
            Height = (int)*(uint*)(image + LibVpxAbi.ImageDisplayHeight),
        };
        byte** planes = (byte**)(image + LibVpxAbi.ImagePlanes);
        int* strides = (int*)(image + LibVpxAbi.ImageStrides);
        if (!format.IsValid || planes[0] == null || planes[1] == null || planes[2] == null ||
            strides[0] < format.Width || strides[1] < format.ChromaWidth || strides[2] < format.ChromaWidth)
        {
            return VideoCodecStatus.NeedsKeyFrame;
        }

        picture = new VideoFrameView(
            format,
            Plane(planes[0], strides[0], format.Width, format.Height),
            strides[0],
            Plane(planes[1], strides[1], format.ChromaWidth, format.ChromaHeight),
            strides[1],
            Plane(planes[2], strides[2], format.ChromaWidth, format.ChromaHeight),
            strides[2]);
        hasPicture = true;
        return VideoCodecStatus.Success;
    }

    public void Dispose()
    {
        if (context != null)
        {
            native.Destroy(context);
            NativeMemory.Free(context);
            context = null;
        }
    }

    private static ReadOnlySpan<byte> Plane(byte* start, int stride, int rowLength, int rows) =>
        new(start, checked((stride * (rows - 1)) + rowLength));
}
