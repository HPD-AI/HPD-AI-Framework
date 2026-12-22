#nullable enable

using HPD.Buffers;

namespace HPD.Video.Codecs;

/// <summary>
/// Places an encoded frame in a layered stream.
/// </summary>
/// <param name="SpatialId">The spatial layer.</param>
/// <param name="TemporalId">The temporal layer.</param>
/// <param name="LayerSync">Whether the frame depends on the base temporal layer only, so a receiver may switch up at it.</param>
public readonly record struct VideoLayerIds(byte SpatialId, byte TemporalId, bool LayerSync);

/// <summary>
/// The VP8 facts of an encoded frame that its payload descriptor carries (RFC 7741 section 4.2).
/// </summary>
public readonly record struct Vp8Info
{
    /// <summary>Gets a value indicating whether no other frame depends on this one.</summary>
    public bool NonReference { get; init; }

    /// <summary>Gets the temporal level zero index, when the stream has temporal layers.</summary>
    public byte? Tl0PicIdx { get; init; }

    /// <summary>Gets the temporal layer, when the stream has temporal layers.</summary>
    public byte? TemporalId { get; init; }

    /// <summary>Gets a value indicating whether the frame depends on the base temporal layer only.</summary>
    public bool LayerSync { get; init; }

    /// <summary>Gets the key frame index, when the encoder sets one.</summary>
    public byte? KeyIndex { get; init; }
}

/// <summary>
/// The H.264 facts of an encoded access unit.
/// </summary>
public readonly record struct H264Info
{
    /// <summary>Gets the number of NAL units.</summary>
    public required int NalCount { get; init; }

    /// <summary>Gets a value indicating whether the access unit has an IDR slice.</summary>
    public bool HasIdr { get; init; }

    /// <summary>Gets a value indicating whether the access unit has a sequence parameter set.</summary>
    public bool HasSps { get; init; }

    /// <summary>Gets a value indicating whether the access unit has a picture parameter set.</summary>
    public bool HasPps { get; init; }
}

/// <summary>
/// The facts of an encoded frame that are particular to its codec. At most the one for its encoding is set.
/// </summary>
public readonly record struct VideoCodecInfo
{
    /// <summary>Gets the VP8 facts.</summary>
    public Vp8Info? Vp8 { get; init; }

    /// <summary>Gets the H.264 facts.</summary>
    public H264Info? H264 { get; init; }
}

/// <summary>
/// Represents one encoded video frame. For H.264 the data is one Annex B access unit.
/// </summary>
public readonly struct EncodedVideoFrame
{
    /// <summary>Gets the encoded video format.</summary>
    public required EncodedVideoFormat Format { get; init; }

    /// <summary>Gets the encoded bytes.</summary>
    public required ReadOnlyMemory<byte> Data { get; init; }

    /// <summary>Gets a value indicating whether the frame decodes without any earlier frame.</summary>
    public required bool IsKeyFrame { get; init; }

    /// <summary>Gets the width of the frame in pixels; zero when a received delta frame does not say.</summary>
    public required int Width { get; init; }

    /// <summary>Gets the height of the frame in pixels; zero when a received delta frame does not say.</summary>
    public required int Height { get; init; }

    /// <summary>Gets the RTP timestamp on the 90 kHz video clock, when the frame has one.</summary>
    public uint? RtpTimestamp { get; init; }

    /// <summary>Gets an optional capture timestamp relative to the producing stream.</summary>
    public TimeSpan? CaptureTime { get; init; }

    /// <summary>Gets the frame's layers.</summary>
    public VideoLayerIds Layers { get; init; }

    /// <summary>Gets the codec's own facts about the frame.</summary>
    public VideoCodecInfo CodecInfo { get; init; }
}

/// <summary>
/// Transfers ownership of an encoded video frame backed by leased memory.
/// </summary>
public readonly struct OwnedEncodedVideoFrame : IDisposable
{
    /// <summary>Gets the retained encoded frame.</summary>
    public required EncodedVideoFrame Frame { get; init; }

    /// <summary>Gets the lease that owns the memory referenced by the frame.</summary>
    public required IByteBufferLease Lease { get; init; }

    /// <summary>Releases the owned frame memory. Call it exactly once; the frame must not be used afterwards.</summary>
    public void Dispose() => Lease.Dispose();
}

/// <summary>
/// Represents a stack-only encoded video frame view for synchronous codec loops.
/// </summary>
public readonly ref struct EncodedVideoFrameView
{
    /// <summary>Initializes a new instance of the <see cref="EncodedVideoFrameView"/> struct.</summary>
    public EncodedVideoFrameView(
        EncodedVideoFormat format,
        ReadOnlySpan<byte> data,
        bool isKeyFrame,
        int width,
        int height,
        uint? rtpTimestamp = null,
        TimeSpan? captureTime = null,
        VideoLayerIds layers = default,
        VideoCodecInfo codecInfo = default)
    {
        Format = format;
        Data = data;
        IsKeyFrame = isKeyFrame;
        Width = width;
        Height = height;
        RtpTimestamp = rtpTimestamp;
        CaptureTime = captureTime;
        Layers = layers;
        CodecInfo = codecInfo;
    }

    /// <summary>Gets the encoded video format.</summary>
    public EncodedVideoFormat Format { get; }

    /// <summary>Gets the encoded bytes.</summary>
    public ReadOnlySpan<byte> Data { get; }

    /// <summary>Gets a value indicating whether the frame decodes without any earlier frame.</summary>
    public bool IsKeyFrame { get; }

    /// <summary>Gets the width of the frame in pixels; zero when a received delta frame does not say.</summary>
    public int Width { get; }

    /// <summary>Gets the height of the frame in pixels; zero when a received delta frame does not say.</summary>
    public int Height { get; }

    /// <summary>Gets the RTP timestamp on the 90 kHz video clock, when the frame has one.</summary>
    public uint? RtpTimestamp { get; }

    /// <summary>Gets an optional capture timestamp relative to the producing stream.</summary>
    public TimeSpan? CaptureTime { get; }

    /// <summary>Gets the frame's layers.</summary>
    public VideoLayerIds Layers { get; }

    /// <summary>Gets the codec's own facts about the frame.</summary>
    public VideoCodecInfo CodecInfo { get; }
}

/// <summary>
/// Receives the frames a video encoder produces.
/// </summary>
public interface IEncodedVideoFrameSink
{
    /// <summary>
    /// Attempts to accept an encoded frame. Its memory is valid only until the call returns, so a sink that keeps the frame
    /// copies it.
    /// </summary>
    /// <returns>False on backpressure.</returns>
    bool TryWrite(in EncodedVideoFrame frame);

    /// <summary>Records that the encoder dropped a frame to hold its rate, and produced nothing for it.</summary>
    /// <param name="rtpTimestamp">The dropped frame's RTP timestamp, or zero when it had none.</param>
    void FrameDropped(uint rtpTimestamp);
}
