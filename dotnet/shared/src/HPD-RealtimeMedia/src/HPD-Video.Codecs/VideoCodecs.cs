#nullable enable

using HPD.Video.Primitives;

namespace HPD.Video.Codecs;

/// <summary>
/// Classifies synchronous video codec operation results without using exceptions for normal flow.
/// </summary>
public enum VideoCodecStatus
{
    /// <summary>The operation succeeded.</summary>
    Success = 0,

    /// <summary>
    /// The decoder cannot go on until a keyframe arrives. After a decoder returns it for a failed or corrupted frame, every
    /// delta frame returns it until a keyframe decodes.
    /// </summary>
    NeedsKeyFrame = 1,

    /// <summary>The format is not one the codec handles.</summary>
    UnsupportedFormat = 2,

    /// <summary>The configuration asks for something the codec cannot do, or the peer cannot receive.</summary>
    UnsupportedConfiguration = 3,

    /// <summary>The input is malformed.</summary>
    InvalidInput = 4,

    /// <summary>The destination is too small.</summary>
    DestinationTooSmall = 5,

    /// <summary>The sink did not accept the output.</summary>
    SinkBackpressure = 6,

    /// <summary>The encoder has not been configured.</summary>
    NotConfigured = 7,

    /// <summary>The codec was disposed.</summary>
    Disposed = 8
}

/// <summary>
/// The scalability modes of an encoded stream, by their W3C WebRTC-SVC names: one spatial layer and one to three temporal
/// layers.
/// </summary>
public enum VideoScalabilityMode
{
    /// <summary>One spatial layer and one temporal layer.</summary>
    L1T1 = 0,

    /// <summary>One spatial layer and two temporal layers.</summary>
    L1T2 = 1,

    /// <summary>One spatial layer and three temporal layers.</summary>
    L1T3 = 2
}

/// <summary>
/// What the video shows, which selects the encoder's tuning.
/// </summary>
public enum VideoContentHint
{
    /// <summary>Camera or other moving content.</summary>
    Motion = 0,

    /// <summary>Content whose detail matters more than its motion, such as a screen share.</summary>
    Detail = 1,

    /// <summary>Text, such as a shared document.</summary>
    Text = 2
}

/// <summary>
/// Configures a video encoder.
/// </summary>
public readonly record struct VideoEncoderConfiguration
{
    /// <summary>Gets the format to encode to.</summary>
    public required EncodedVideoFormat Format { get; init; }

    /// <summary>Gets the width of the frames in pixels.</summary>
    public required int Width { get; init; }

    /// <summary>Gets the height of the frames in pixels.</summary>
    public required int Height { get; init; }

    /// <summary>Gets the highest frame rate the encoder is given, in frames per second.</summary>
    public required double MaxFrameRate { get; init; }

    /// <summary>Gets the scalability mode.</summary>
    public VideoScalabilityMode ScalabilityMode { get; init; }

    /// <summary>Gets what the video shows.</summary>
    public VideoContentHint ContentHint { get; init; }

    /// <summary>Gets the most threads the encoder may use; zero chooses by size and processor count.</summary>
    public int Threads { get; init; }

    /// <summary>Gets the frames from one periodic keyframe to the next, or null to make keyframes on demand only.</summary>
    public int? KeyFrameInterval { get; init; }

    /// <summary>
    /// Gets the largest independently packetisable unit the encoder may produce, in bytes. For H.264 packetization mode 0 it
    /// is the largest NAL unit, which the encoder enforces with size-limited slices. The pipeline sets it to the
    /// packetiser's single-packet payload limit. Null means the encoder's own default: 1188 for OpenH264 in mode 0. VP8 and
    /// H.264 mode 1 do not use it.
    /// </summary>
    public int? MaxEncodedUnitSize { get; init; }

    /// <summary>Gets the limits the receiving peer declared; the default limits nothing.</summary>
    public VideoEncoderLimits PeerLimits { get; init; }
}

/// <summary>
/// The rate targets of a video encoder.
/// </summary>
public readonly record struct VideoEncoderRates
{
    /// <summary>Initializes a new instance of the <see cref="VideoEncoderRates"/> struct.</summary>
    /// <param name="layerBitrates">
    /// The target of each layer in bit/s, lowest layer first. An encoder copies them while it takes the rates, so the caller
    /// may reuse the memory afterwards.
    /// </param>
    /// <param name="frameRate">The frame rate to plan for, in frames per second.</param>
    public VideoEncoderRates(ReadOnlyMemory<long> layerBitrates, double frameRate)
    {
        LayerBitrates = layerBitrates;
        FrameRate = frameRate;
    }

    /// <summary>Gets the target of each layer in bit/s, lowest layer first.</summary>
    public ReadOnlyMemory<long> LayerBitrates { get; }

    /// <summary>Gets the frame rate to plan for, in frames per second.</summary>
    public double FrameRate { get; }

    /// <summary>Gets the sum of the layers' targets in bit/s.</summary>
    public long TotalBitrate
    {
        get
        {
            long total = 0;
            foreach (long bitrate in LayerBitrates.Span)
            {
                total += bitrate;
            }

            return total;
        }
    }

    /// <summary>Makes the rates of a stream with one layer. It allocates the one-element list.</summary>
    /// <param name="bitrate">The target in bit/s.</param>
    /// <param name="frameRate">The frame rate in frames per second.</param>
    public static VideoEncoderRates SingleLayer(long bitrate, double frameRate) => new(new[] { bitrate }, frameRate);
}

/// <summary>
/// Describes what a video encoder is and what it accepts.
/// </summary>
public sealed record VideoEncoderInfo
{
    /// <summary>Gets the encoding it produces.</summary>
    public required VideoEncoding Encoding { get; init; }

    /// <summary>Gets the name of the implementation, such as the library and its version.</summary>
    public required string Implementation { get; init; }

    /// <summary>Gets the scalability modes it accepts.</summary>
    public required IReadOnlyList<VideoScalabilityMode> ScalabilityModes { get; init; }

    /// <summary>Gets the smallest width it accepts.</summary>
    public required int MinWidth { get; init; }

    /// <summary>Gets the smallest height it accepts.</summary>
    public required int MinHeight { get; init; }

    /// <summary>Gets the largest width it accepts.</summary>
    public required int MaxWidth { get; init; }

    /// <summary>Gets the largest height it accepts.</summary>
    public required int MaxHeight { get; init; }

    /// <summary>Gets the lowest bitrate it produces useful video at, in bit/s.</summary>
    public required long MinBitrate { get; init; }

    /// <summary>Gets the highest bitrate it is configured for, in bit/s.</summary>
    public required long MaxBitrate { get; init; }
}

/// <summary>
/// Describes what a video decoder is.
/// </summary>
public sealed record VideoDecoderInfo
{
    /// <summary>Gets the encoding it reads.</summary>
    public required VideoEncoding Encoding { get; init; }

    /// <summary>Gets the name of the implementation, such as the library and its version.</summary>
    public required string Implementation { get; init; }
}

/// <summary>
/// Encodes decoded video frames.
/// </summary>
/// <remarks>
/// <see cref="Configure"/> and <see cref="Encode"/> belong to the thread that encodes. <see cref="SetRates"/> and
/// <see cref="RequestKeyFrame"/> may be called from any thread.
/// </remarks>
public interface IVideoEncoder : IAsyncDisposable
{
    /// <summary>Gets what the encoder is and what it accepts.</summary>
    VideoEncoderInfo Info { get; }

    /// <summary>
    /// Configures the encoder, or configures it again, for example at a new resolution; the next frame it emits is then a
    /// keyframe. A configuration beyond the peer's limits, or a scalability mode the encoder does not do, is
    /// <see cref="VideoCodecStatus.UnsupportedConfiguration"/>.
    /// </summary>
    VideoCodecStatus Configure(in VideoEncoderConfiguration configuration);

    /// <summary>
    /// Sets the rate targets. The call only records them: the encoder applies them before its next encode, with each bitrate
    /// clamped to <see cref="VideoEncoderInfo.MinBitrate"/> and <see cref="VideoEncoderInfo.MaxBitrate"/>.
    /// </summary>
    void SetRates(in VideoEncoderRates rates);

    /// <summary>Asks for the next emitted frame to be a keyframe. Requests made before it are one request.</summary>
    void RequestKeyFrame();

    /// <summary>
    /// Encodes one frame and writes what it produces to <paramref name="sink"/>. A frame the encoder drops to hold its rate is
    /// <see cref="VideoCodecStatus.Success"/>: nothing is written, and the sink's
    /// <see cref="IEncodedVideoFrameSink.FrameDropped"/> is called.
    /// </summary>
    VideoCodecStatus Encode(in VideoFrame frame, IEncodedVideoFrameSink sink);
}

/// <summary>
/// Decodes encoded video frames.
/// </summary>
public interface IVideoDecoder : IAsyncDisposable
{
    /// <summary>Gets what the decoder is.</summary>
    VideoDecoderInfo Info { get; }

    /// <summary>Decodes one frame into a frame whose ownership <paramref name="sink"/> takes, without a copy.</summary>
    VideoCodecStatus Decode(in EncodedVideoFrame frame, IOwnedVideoFrameSink sink);

    /// <summary>Decodes one frame and lends each decoded frame to <paramref name="sink"/> for the call.</summary>
    VideoCodecStatus Decode(in EncodedVideoFrame frame, IVideoFrameSink sink);
}
