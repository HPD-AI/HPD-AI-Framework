#nullable enable

using HPD.Buffers;

namespace HPD.Video.Primitives;

/// <summary>
/// Identifies the in-memory representation of decoded video samples. Both formats are 8-bit 4:2:0, which libvpx, OpenH264
/// and browsers exchange.
/// </summary>
public enum VideoPixelFormat
{
    /// <summary>Three planes: luma, then U and V, each chroma plane half the size of the luma plane in both directions.</summary>
    I420 = 1,

    /// <summary>Two planes: luma, then one chroma plane of interleaved U and V samples.</summary>
    Nv12 = 2
}

/// <summary>
/// Declares the layout and size of decoded video samples.
/// </summary>
/// <remarks>
/// Odd dimensions are valid: each chroma dimension is the luma dimension divided by two and rounded up. A codec that cannot
/// carry an odd size refuses it when it is configured.
/// </remarks>
public readonly record struct VideoFrameFormat
{
    /// <summary>The largest width or height of a frame, in pixels.</summary>
    public const int MaxDimension = 16384;

    /// <summary>Gets the sample representation.</summary>
    public required VideoPixelFormat PixelFormat { get; init; }

    /// <summary>Gets the width of the luma plane in pixels.</summary>
    public required int Width { get; init; }

    /// <summary>Gets the height of the luma plane in pixels.</summary>
    public required int Height { get; init; }

    /// <summary>Gets the width of a chroma plane in chroma samples (U and V pairs for NV12).</summary>
    public int ChromaWidth => (Width / 2) + (Width % 2);

    /// <summary>Gets the number of rows of a chroma plane.</summary>
    public int ChromaHeight => (Height / 2) + (Height % 2);

    /// <summary>Gets the number of bytes in one row of the chroma plane or planes.</summary>
    public int ChromaRowLength => PixelFormat == VideoPixelFormat.Nv12 ? ChromaWidth * 2 : ChromaWidth;

    /// <summary>Gets a value indicating whether the pixel format is known and both dimensions are from 1 to <see cref="MaxDimension"/>.</summary>
    public bool IsValid =>
        PixelFormat is VideoPixelFormat.I420 or VideoPixelFormat.Nv12 &&
        Width is > 0 and <= MaxDimension &&
        Height is > 0 and <= MaxDimension;

    /// <summary>Gets the length of a frame whose planes are contiguous and tightly packed, in bytes.</summary>
    /// <exception cref="InvalidOperationException">The format is not valid.</exception>
    public int ByteLength
    {
        get
        {
            if (!IsValid)
            {
                throw new InvalidOperationException($"The video frame format {PixelFormat} {Width}x{Height} is not valid.");
            }

            // I420 has two chroma planes of ChromaWidth bytes a row; NV12 has one of twice that.
            return (Width * Height) + (2 * ChromaWidth * ChromaHeight);
        }
    }
}

/// <summary>
/// Declares how a frame is to be rotated clockwise for display. It travels with the frame: carrying it does not change the
/// samples, and <see cref="VideoFrameTransform.Rotate"/> turns them.
/// </summary>
public enum VideoRotation
{
    /// <summary>No rotation.</summary>
    None = 0,

    /// <summary>A quarter turn clockwise.</summary>
    Clockwise90 = 90,

    /// <summary>A half turn.</summary>
    Clockwise180 = 180,

    /// <summary>Three quarter turns clockwise.</summary>
    Clockwise270 = 270
}

/// <summary>
/// Describes typed frame properties that are cheap to inspect on the hot path.
/// </summary>
[Flags]
public enum VideoFrameFlags
{
    /// <summary>No flags are set.</summary>
    None = 0,

    /// <summary>The frame is the first frame after a discontinuity.</summary>
    Discontinuity = 1 << 0
}

/// <summary>
/// One plane of a decoded video frame: rows of samples, each row starting <see cref="Stride"/> bytes after the one before.
/// </summary>
public readonly struct VideoPlane
{
    /// <summary>Gets the plane's bytes, from the first sample of the first row. The last row need not be padded to the stride.</summary>
    public required Memory<byte> Data { get; init; }

    /// <summary>Gets the distance from one row to the next in bytes, at least the length of a row.</summary>
    public required int Stride { get; init; }
}

/// <summary>
/// Represents one decoded video frame.
/// </summary>
public readonly struct VideoFrame
{
    /// <summary>Gets the layout and size of the planes.</summary>
    public required VideoFrameFormat Format { get; init; }

    /// <summary>Gets the luma plane.</summary>
    public required VideoPlane Y { get; init; }

    /// <summary>Gets the U plane of an I420 frame, or the interleaved chroma plane of an NV12 frame (also <see cref="UV"/>).</summary>
    public required VideoPlane U { get; init; }

    /// <summary>Gets the V plane of an I420 frame. An NV12 frame has none, and the plane is empty.</summary>
    public VideoPlane V { get; init; }

    /// <summary>Gets the interleaved chroma plane of an NV12 frame: the same plane as <see cref="U"/>.</summary>
    public VideoPlane UV => U;

    /// <summary>Gets the rotation to apply for display.</summary>
    public VideoRotation Rotation { get; init; }

    /// <summary>Gets an optional capture timestamp relative to the producing stream.</summary>
    public TimeSpan? CaptureTime { get; init; }

    /// <summary>Gets the RTP timestamp of the frame on the 90 kHz video clock, when it has one.</summary>
    public uint? RtpTimestamp { get; init; }

    /// <summary>Gets an optional receive or production timestamp.</summary>
    public DateTimeOffset? ObservedAt { get; init; }

    /// <summary>Gets typed hot-path flags.</summary>
    public VideoFrameFlags Flags { get; init; }

    /// <summary>
    /// Lays a frame out over one buffer: the planes are contiguous, in the order Y, U, V (or Y, UV), and each stride is the
    /// length of a row. Nothing is copied or cleared.
    /// </summary>
    /// <param name="format">The frame's format.</param>
    /// <param name="buffer">At least <see cref="VideoFrameFormat.ByteLength"/> bytes.</param>
    /// <returns>The frame over <paramref name="buffer"/>.</returns>
    /// <exception cref="ArgumentException">The buffer is too short.</exception>
    /// <exception cref="InvalidOperationException">The format is not valid.</exception>
    public static VideoFrame CreateContiguous(VideoFrameFormat format, Memory<byte> buffer)
    {
        int length = format.ByteLength;
        if (buffer.Length < length)
        {
            throw new ArgumentException($"A {format.PixelFormat} {format.Width}x{format.Height} frame needs {length} bytes.", nameof(buffer));
        }

        int lumaLength = format.Width * format.Height;
        int rowLength = format.ChromaRowLength;
        int chromaLength = rowLength * format.ChromaHeight;
        var y = new VideoPlane { Data = buffer[..lumaLength], Stride = format.Width };
        var u = new VideoPlane { Data = buffer.Slice(lumaLength, chromaLength), Stride = rowLength };
        VideoPlane v = format.PixelFormat == VideoPixelFormat.I420
            ? new VideoPlane { Data = buffer.Slice(lumaLength + chromaLength, chromaLength), Stride = rowLength }
            : default;
        return new VideoFrame { Format = format, Y = y, U = u, V = v };
    }

    /// <summary>
    /// Checks that the format is valid and that each plane it has holds all its rows, with a stride of at least one row.
    /// </summary>
    /// <param name="reason">What is wrong, when the frame is not valid.</param>
    /// <returns>True when the frame can be read as its format says.</returns>
    public bool TryValidate([System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? reason) =>
        new VideoFrameView(this).TryValidate(out reason);
}

/// <summary>
/// Represents a stack-only decoded video frame view for synchronous media loops.
/// </summary>
public readonly ref struct VideoFrameView
{
    /// <summary>Initializes a new instance of the <see cref="VideoFrameView"/> struct.</summary>
    public VideoFrameView(
        VideoFrameFormat format,
        ReadOnlySpan<byte> y,
        int strideY,
        ReadOnlySpan<byte> u,
        int strideU,
        ReadOnlySpan<byte> v = default,
        int strideV = 0,
        VideoRotation rotation = VideoRotation.None,
        TimeSpan? captureTime = null,
        uint? rtpTimestamp = null,
        DateTimeOffset? observedAt = null,
        VideoFrameFlags flags = VideoFrameFlags.None)
    {
        Format = format;
        Y = y;
        StrideY = strideY;
        U = u;
        StrideU = strideU;
        V = v;
        StrideV = strideV;
        Rotation = rotation;
        CaptureTime = captureTime;
        RtpTimestamp = rtpTimestamp;
        ObservedAt = observedAt;
        Flags = flags;
    }

    /// <summary>Initializes a new instance of the <see cref="VideoFrameView"/> struct over a frame's planes.</summary>
    public VideoFrameView(in VideoFrame frame)
        : this(
            frame.Format,
            frame.Y.Data.Span,
            frame.Y.Stride,
            frame.U.Data.Span,
            frame.U.Stride,
            frame.V.Data.Span,
            frame.V.Stride,
            frame.Rotation,
            frame.CaptureTime,
            frame.RtpTimestamp,
            frame.ObservedAt,
            frame.Flags)
    {
    }

    /// <summary>Gets the layout and size of the planes.</summary>
    public VideoFrameFormat Format { get; }

    /// <summary>Gets the luma plane.</summary>
    public ReadOnlySpan<byte> Y { get; }

    /// <summary>Gets the distance between luma rows in bytes.</summary>
    public int StrideY { get; }

    /// <summary>Gets the U plane of an I420 frame, or the interleaved chroma plane of an NV12 frame.</summary>
    public ReadOnlySpan<byte> U { get; }

    /// <summary>Gets the distance between rows of <see cref="U"/> in bytes.</summary>
    public int StrideU { get; }

    /// <summary>Gets the V plane of an I420 frame; empty for NV12.</summary>
    public ReadOnlySpan<byte> V { get; }

    /// <summary>Gets the distance between rows of <see cref="V"/> in bytes; zero for NV12.</summary>
    public int StrideV { get; }

    /// <summary>Gets the rotation to apply for display.</summary>
    public VideoRotation Rotation { get; }

    /// <summary>Gets an optional capture timestamp relative to the producing stream.</summary>
    public TimeSpan? CaptureTime { get; }

    /// <summary>Gets the RTP timestamp of the frame on the 90 kHz video clock, when it has one.</summary>
    public uint? RtpTimestamp { get; }

    /// <summary>Gets an optional receive or production timestamp.</summary>
    public DateTimeOffset? ObservedAt { get; }

    /// <summary>Gets typed hot-path flags.</summary>
    public VideoFrameFlags Flags { get; }

    /// <summary>
    /// Checks that the format is valid and that each plane it has holds all its rows, with a stride of at least one row.
    /// </summary>
    /// <param name="reason">What is wrong, when the frame is not valid.</param>
    /// <returns>True when the frame can be read as its format says.</returns>
    public bool TryValidate([System.Diagnostics.CodeAnalysis.NotNullWhen(false)] out string? reason)
    {
        if (!Format.IsValid)
        {
            reason = $"The video frame format {Format.PixelFormat} {Format.Width}x{Format.Height} is not valid.";
            return false;
        }

        if (!Holds(Y.Length, StrideY, Format.Width, Format.Height))
        {
            reason = "The Y plane is shorter than its rows, or its stride is shorter than a row.";
            return false;
        }

        if (!Holds(U.Length, StrideU, Format.ChromaRowLength, Format.ChromaHeight))
        {
            reason = "The U or UV plane is shorter than its rows, or its stride is shorter than a row.";
            return false;
        }

        if (Format.PixelFormat == VideoPixelFormat.I420
            ? !Holds(V.Length, StrideV, Format.ChromaRowLength, Format.ChromaHeight)
            : !V.IsEmpty)
        {
            reason = Format.PixelFormat == VideoPixelFormat.I420
                ? "The V plane is shorter than its rows, or its stride is shorter than a row."
                : "An NV12 frame has no V plane.";
            return false;
        }

        reason = null;
        return true;
    }

    private static bool Holds(int length, int stride, int rowLength, int rows) =>
        stride >= rowLength && length >= ((long)stride * (rows - 1)) + rowLength;
}

/// <summary>
/// Transfers ownership of a retained video frame backed by leased memory: one lease holds all its planes contiguously.
/// </summary>
public readonly struct OwnedVideoFrame : IDisposable
{
    /// <summary>Gets the retained video frame.</summary>
    public required VideoFrame Frame { get; init; }

    /// <summary>Gets the lease that owns the memory referenced by the frame.</summary>
    public required IByteBufferLease Lease { get; init; }

    /// <summary>Releases the owned frame memory. Call it exactly once; the frame must not be used afterwards.</summary>
    public void Dispose() => Lease.Dispose();
}

/// <summary>
/// Rents frames for retained decode, capture and queueing boundaries.
/// </summary>
public interface IVideoFramePool
{
    /// <summary>
    /// Rents a frame of a format, laid out contiguously. Its samples are whatever the buffer last held, and it carries no
    /// timestamps, rotation or flags.
    /// </summary>
    OwnedVideoFrame Rent(VideoFrameFormat format);
}

/// <summary>
/// Receives decoded video frames that are borrowed for the call.
/// </summary>
public interface IVideoFrameSink
{
    /// <summary>
    /// Attempts to accept a frame. The frame's memory is valid only until the call returns, so a sink that keeps the frame
    /// copies it.
    /// </summary>
    /// <returns>False on backpressure.</returns>
    bool TryWrite(in VideoFrame frame);
}

/// <summary>
/// Receives decoded video frames together with their memory, so that a consumer can keep a frame without copying it.
/// </summary>
public interface IOwnedVideoFrameSink
{
    /// <summary>Attempts to accept a frame and its lease.</summary>
    /// <returns>
    /// True when the sink took the lease, which it then disposes; false on backpressure, when the lease stays with the caller.
    /// </returns>
    bool TryWrite(in OwnedVideoFrame frame);
}

/// <summary>
/// Produces decoded video frames for one reader: what a pipeline receives, or what an application sends.
/// </summary>
public interface IVideoSource : IAsyncDisposable
{
    /// <summary>Waits for the next frame.</summary>
    /// <returns>The frame, which the caller owns and disposes exactly once; null at the end of the stream.</returns>
    /// <exception cref="OperationCanceledException">The token was cancelled. No frame was taken.</exception>
    ValueTask<OwnedVideoFrame?> ReadAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Consumes decoded video frames, borrowed ones (copied if kept) and owned ones (kept without a copy). A write never waits:
/// live video drops, it does not queue.
/// </summary>
public interface IVideoSink : IVideoFrameSink, IOwnedVideoFrameSink, IAsyncDisposable;
