#nullable enable

using System.Buffers.Binary;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;

namespace HPD.Video.Codecs.Vpx;

/// <summary>
/// The VP8 decoder over a provider. It writes I420 frames.
/// </summary>
/// <remarks>
/// <see cref="VideoCodecStatus.NeedsKeyFrame"/> is sticky: it is returned for a delta frame before the first keyframe, for a
/// frame that fails to decode or decodes corrupted, and then for every delta frame until a keyframe decodes. Whether a frame
/// is a keyframe is read from its frame tag (RFC 6386 section 9.1).
/// <para>
/// A keyframe's size is read from its header before the provider sees it. One beyond the limits of
/// <see cref="VpxCodecOptions"/> is <see cref="VideoCodecStatus.UnsupportedFormat"/>, and the decoder then waits for a keyframe.
/// One too short to have a header, or without the start code, is <see cref="VideoCodecStatus.NeedsKeyFrame"/>. Neither reaches
/// the provider.
/// </para>
/// </remarks>
public sealed class Vp8Decoder : IVideoDecoder
{
    private readonly IVp8DecoderProvider provider;
    private readonly IVideoFramePool frames;
    private readonly RecyclingVideoFramePool? ownFrames;
    private readonly ILogger logger;
    private readonly int maxWidth;
    private readonly int maxHeight;
    private readonly long maxPixels;
    private bool needsKeyFrame = true;
    private bool refusingSize;
    private bool disposed;

    /// <summary>Initializes a new instance of the <see cref="Vp8Decoder"/> class.</summary>
    /// <param name="provider">The provider, which the decoder disposes.</param>
    /// <param name="implementation">The name of the implementation.</param>
    /// <param name="options">The adapter's settings.</param>
    public Vp8Decoder(IVp8DecoderProvider provider, string implementation, VpxCodecOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrEmpty(implementation);
        this.provider = provider;
        frames = options?.FramePool ?? (ownFrames = new RecyclingVideoFramePool());
        logger = VpxCodecOptions.CreateLogger(options?.LoggerFactory);
        VpxCodecOptions limits = options ?? new VpxCodecOptions();
        maxWidth = limits.MaxDecodeWidth;
        maxHeight = limits.MaxDecodeHeight;
        maxPixels = limits.MaxDecodePixels;
        Info = new VideoDecoderInfo { Encoding = VideoEncoding.Vp8, Implementation = implementation };
    }

    /// <inheritdoc />
    public VideoDecoderInfo Info { get; }

    /// <inheritdoc />
    public VideoCodecStatus Decode(in EncodedVideoFrame frame, IOwnedVideoFrameSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        VideoCodecStatus status = DecodeFrame(frame, out OwnedVideoFrame decoded);
        if (status != VideoCodecStatus.Success || decoded.Lease is null)
        {
            return status;
        }

        if (!sink.TryWrite(decoded))
        {
            decoded.Dispose();
            return VideoCodecStatus.SinkBackpressure;
        }

        return VideoCodecStatus.Success;
    }

    /// <inheritdoc />
    public VideoCodecStatus Decode(in EncodedVideoFrame frame, IVideoFrameSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        VideoCodecStatus status = DecodeFrame(frame, out OwnedVideoFrame decoded);
        if (status != VideoCodecStatus.Success || decoded.Lease is null)
        {
            return status;
        }

        try
        {
            return sink.TryWrite(decoded.Frame) ? VideoCodecStatus.Success : VideoCodecStatus.SinkBackpressure;
        }
        finally
        {
            decoded.Dispose();
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        if (!disposed)
        {
            disposed = true;
            provider.Dispose();
            ownFrames?.Dispose();
            VpxLog.CodecClosed(logger, "decoder");
        }

        return ValueTask.CompletedTask;
    }

    // A success with no lease is a frame that is not shown.
    private VideoCodecStatus DecodeFrame(in EncodedVideoFrame frame, out OwnedVideoFrame decoded)
    {
        decoded = default;
        if (disposed)
        {
            return VideoCodecStatus.Disposed;
        }

        if (frame.Format.Encoding != VideoEncoding.Vp8)
        {
            return VideoCodecStatus.UnsupportedFormat;
        }

        ReadOnlySpan<byte> data = frame.Data.Span;
        bool isKeyFrame = !data.IsEmpty && (data[0] & 1) == 0;
        if (needsKeyFrame && !isKeyFrame)
        {
            return VideoCodecStatus.NeedsKeyFrame;
        }

        VideoCodecStatus status = VideoCodecStatus.NeedsKeyFrame;
        VideoFrameView picture = default;
        bool hasPicture = false;
        int width = 0;
        int height = 0;

        // Only a keyframe sets the size, so checking each one bounds what the codec allocates.
        if (!data.IsEmpty && (!isKeyFrame || TryReadKeyFrameSize(data, out width, out height)))
        {
            if (width > maxWidth || height > maxHeight || (long)width * height > maxPixels)
            {
                // Logged once, not for every keyframe of a stream that stays too large.
                if (!refusingSize)
                {
                    refusingSize = true;
                    VpxLog.DecodeSizeRefused(logger, width, height);
                }

                needsKeyFrame = true;
                return VideoCodecStatus.UnsupportedFormat;
            }

            refusingSize = false;
            status = provider.Decode(data, out picture, out hasPicture);
        }

        if (status != VideoCodecStatus.Success)
        {
            if (!needsKeyFrame || isKeyFrame)
            {
                VpxLog.DecodeFailed(logger, status);
            }

            needsKeyFrame = true;
            return VideoCodecStatus.NeedsKeyFrame;
        }

        needsKeyFrame = false;
        if (!hasPicture)
        {
            return VideoCodecStatus.Success;
        }

        OwnedVideoFrame rented = frames.Rent(picture.Format);
        VideoFrame target = rented.Frame;
        int rows = picture.Format.ChromaHeight;
        int rowLength = picture.Format.ChromaRowLength;
        CopyPlane(picture.Y, picture.StrideY, target.Y, picture.Format.Width, picture.Format.Height);
        CopyPlane(picture.U, picture.StrideU, target.U, rowLength, rows);
        CopyPlane(picture.V, picture.StrideV, target.V, rowLength, rows);
        decoded = new OwnedVideoFrame
        {
            Frame = new VideoFrame
            {
                Format = target.Format,
                Y = target.Y,
                U = target.U,
                V = target.V,
                RtpTimestamp = frame.RtpTimestamp,
                CaptureTime = frame.CaptureTime,
            },
            Lease = rented.Lease,
        };
        return VideoCodecStatus.Success;
    }

    // RFC 6386 section 9.1: the 3-byte frame tag, the start code, then 14 bits each of width and height (the top two bits of
    // each are the upscaling mode).
    private static bool TryReadKeyFrameSize(ReadOnlySpan<byte> data, out int width, out int height)
    {
        if (data.Length < 10 || data[3] != 0x9d || data[4] != 0x01 || data[5] != 0x2a)
        {
            width = height = 0;
            return false;
        }

        width = BinaryPrimitives.ReadUInt16LittleEndian(data[6..]) & 0x3fff;
        height = BinaryPrimitives.ReadUInt16LittleEndian(data[8..]) & 0x3fff;
        return true;
    }

    private static void CopyPlane(ReadOnlySpan<byte> source, int sourceStride, VideoPlane destination, int rowLength, int rows)
    {
        Span<byte> target = destination.Data.Span;
        for (int row = 0; row < rows; row++)
        {
            source.Slice(row * sourceStride, rowLength).CopyTo(target[(row * destination.Stride)..]);
        }
    }
}
