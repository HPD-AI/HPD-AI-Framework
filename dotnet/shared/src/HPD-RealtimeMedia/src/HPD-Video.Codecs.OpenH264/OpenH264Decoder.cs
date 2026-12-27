#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Video.Codecs.OpenH264;

/// <summary>
/// An H.264 decoder over OpenH264, with error concealment off: a picture is either right or not delivered. It writes I420
/// frames from a pool.
/// </summary>
/// <remarks>
/// <para>
/// A sequence parameter set is read before the access unit reaches the library. One that cannot be read, is not 8-bit
/// 4:2:0 or is larger than the options' decode limits, and any subset sequence parameter set (SVC), is
/// <see cref="VideoCodecStatus.UnsupportedFormat"/>, and the library does not see that access unit.
/// </para>
/// <para>
/// A decoder starts needing a keyframe. After a failure it returns <see cref="VideoCodecStatus.NeedsKeyFrame"/> for every
/// delta frame until a keyframe decodes.
/// </para>
/// <para>A decoder belongs to one thread at a time.</para>
/// </remarks>
public sealed class OpenH264Decoder : IVideoDecoder
{
    private const OpenH264DecodingState NeedsKeyFrameStates =
        OpenH264DecodingState.NoParamSets | OpenH264DecodingState.RefLost | OpenH264DecodingState.DepLayerLost |
        OpenH264DecodingState.RefListNullPtrs | OpenH264DecodingState.BitstreamError | OpenH264DecodingState.DataErrorConcealed;

    private const H264NalUnitType SubsetSps = (H264NalUnitType)15;

    private static ReadOnlySpan<byte> Escape => [0, 0, 3];

    private readonly IVideoFramePool pool;
    private readonly ILogger logger;
    private readonly OpenH264Options options;
    private IOpenH264DecoderProvider? provider;
    private bool needsKeyFrame = true;
    private bool refusing;

    /// <summary>Initializes a new instance of the <see cref="OpenH264Decoder"/> class.</summary>
    /// <param name="provider">The native decoder, which this object disposes.</param>
    /// <param name="implementation">The name of the library behind it.</param>
    /// <param name="options">The decode limits and the frame pool.</param>
    /// <param name="logger">Where lifecycle and errors are logged.</param>
    public OpenH264Decoder(IOpenH264DecoderProvider provider, string implementation, OpenH264Options? options = null, ILogger? logger = null)
        : this(provider, implementation, options ?? new OpenH264Options(), options?.FramePool ?? new RecyclingVideoFramePool(), logger)
    {
    }

    internal OpenH264Decoder(IOpenH264DecoderProvider provider, string implementation, OpenH264Options options, IVideoFramePool pool, ILogger? logger)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrEmpty(implementation);
        this.provider = provider;
        this.options = options;
        this.pool = pool;
        this.logger = logger ?? NullLogger.Instance;
        Info = new VideoDecoderInfo { Encoding = VideoEncoding.H264, Implementation = implementation };
        OpenH264Log.DecoderOpened(this.logger);
    }

    /// <inheritdoc />
    public VideoDecoderInfo Info { get; }

    /// <inheritdoc />
    public VideoCodecStatus Decode(in EncodedVideoFrame frame, IOwnedVideoFrameSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        VideoCodecStatus status = DecodeToFrame(frame, out OwnedVideoFrame decoded);
        if (status != VideoCodecStatus.Success || decoded.Lease is null)
        {
            return status;
        }

        if (sink.TryWrite(decoded))
        {
            return VideoCodecStatus.Success;
        }

        decoded.Dispose();
        return VideoCodecStatus.SinkBackpressure;
    }

    /// <inheritdoc />
    public VideoCodecStatus Decode(in EncodedVideoFrame frame, IVideoFrameSink sink)
    {
        ArgumentNullException.ThrowIfNull(sink);
        VideoCodecStatus status = DecodeToFrame(frame, out OwnedVideoFrame decoded);
        if (status != VideoCodecStatus.Success || decoded.Lease is null)
        {
            return status;
        }

        using (decoded)
        {
            return sink.TryWrite(decoded.Frame) ? VideoCodecStatus.Success : VideoCodecStatus.SinkBackpressure;
        }
    }

    /// <summary>Releases the native decoder.</summary>
    public ValueTask DisposeAsync()
    {
        if (provider is not null)
        {
            provider.Dispose();
            provider = null;
            OpenH264Log.CodecClosed(logger, "decoder");
        }

        return ValueTask.CompletedTask;
    }

    // Success with a default frame means the library has no picture yet.
    private VideoCodecStatus DecodeToFrame(in EncodedVideoFrame frame, out OwnedVideoFrame decoded)
    {
        decoded = default;
        if (provider is null)
        {
            return VideoCodecStatus.Disposed;
        }

        if (frame.Format.Encoding != VideoEncoding.H264)
        {
            return VideoCodecStatus.UnsupportedFormat;
        }

        if (frame.Data.IsEmpty)
        {
            return VideoCodecStatus.InvalidInput;
        }

        if (needsKeyFrame && !frame.IsKeyFrame)
        {
            return VideoCodecStatus.NeedsKeyFrame;
        }

        if (!IsAccepted(frame.Data.Span, out string? refusal))
        {
            needsKeyFrame = true;
            if (!refusing)
            {
                refusing = true;
                OpenH264Log.StreamRefused(logger, refusal);
            }

            return VideoCodecStatus.UnsupportedFormat;
        }

        OpenH264DecodingState state = provider.Decode(frame.Data.Span, out OpenH264Picture picture);
        OpenH264DecodingState errors = state & ~OpenH264DecodingState.FramePending;
        if (errors != OpenH264DecodingState.ErrorFree)
        {
            if (!needsKeyFrame)
            {
                needsKeyFrame = true;
                OpenH264Log.DecodeFailed(logger, state);
            }

            return (errors & ~NeedsKeyFrameStates) == 0 ? VideoCodecStatus.NeedsKeyFrame : VideoCodecStatus.InvalidInput;
        }

        needsKeyFrame = false;
        refusing = false;
        if (!picture.HasPicture)
        {
            return VideoCodecStatus.Success;
        }

        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = picture.Width, Height = picture.Height };
        OwnedVideoFrame rented = pool.Rent(format);
        VideoFrame target = rented.Frame;
        CopyPlane(picture.Y, picture.StrideY, target.Y, format.Width, format.Height);
        CopyPlane(picture.U, picture.StrideUV, target.U, format.ChromaWidth, format.ChromaHeight);
        CopyPlane(picture.V, picture.StrideUV, target.V, format.ChromaWidth, format.ChromaHeight);
        decoded = new OwnedVideoFrame
        {
            Frame = new VideoFrame
            {
                Format = format,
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

    // The library sizes its buffers from the sequence parameter sets, so each is vetted before the library sees it.
    private bool IsAccepted(ReadOnlySpan<byte> accessUnit, [NotNullWhen(false)] out string? refusal)
    {
        foreach (ReadOnlySpan<byte> nal in H264Nal.EnumerateAnnexB(accessUnit))
        {
            H264NalUnitType type = H264NalHeader.Parse(nal[0]).Type;
            if (type == SubsetSps)
            {
                refusal = "it has a subset sequence parameter set (SVC)";
                return false;
            }

            if (type != H264NalUnitType.Sps)
            {
                continue;
            }

            if (HasReservedEscape(nal) || !H264Sps.TryParse(nal, out H264Sps sps))
            {
                refusal = "a sequence parameter set cannot be read";
                return false;
            }

            if (!sps.IsSupportedFormat)
            {
                refusal = "it is not 8-bit 4:2:0";
                return false;
            }

            // The library allocates for the coded picture, whatever the cropping leaves of it.
            if (sps.CodedWidth > options.MaxDecodeWidth || sps.CodedHeight > options.MaxDecodeHeight ||
                (long)sps.CodedWidth * sps.CodedHeight > options.MaxDecodePixels)
            {
                refusal = "its pictures are larger than the decode limits";
                return false;
            }
        }

        refusal = null;
        return true;
    }

    // 00 00 03 before a byte above 03 is forbidden (ITU-T H.264 section 7.4.1). OpenH264 drops all three bytes of it and
    // H264Sps only the 03, so the two would read different sizes from the same set.
    private static bool HasReservedEscape(ReadOnlySpan<byte> nal)
    {
        for (int i = nal.IndexOf(Escape); i >= 0; i = nal.IndexOf(Escape))
        {
            nal = nal[(i + Escape.Length)..];
            if (!nal.IsEmpty && nal[0] > 3)
            {
                return true;
            }
        }

        return false;
    }

    private static void CopyPlane(ReadOnlySpan<byte> source, int sourceStride, VideoPlane destination, int rowLength, int rows)
    {
        Span<byte> target = destination.Data.Span;
        for (int row = 0; row < rows; row++)
        {
            source.Slice(row * sourceStride, rowLength).CopyTo(target.Slice(row * destination.Stride, rowLength));
        }
    }
}
