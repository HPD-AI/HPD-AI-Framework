#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Video.Primitives;

namespace HPD.Video.Codecs.OpenH264;

/// <summary>
/// What an OpenH264 encoder is opened with, after the adapter has checked it against the peer's limits and level.
/// </summary>
public readonly record struct OpenH264EncoderSettings
{
    /// <summary>Gets the frame width in pixels, which is even.</summary>
    public required int Width { get; init; }

    /// <summary>Gets the frame height in pixels, which is even.</summary>
    public required int Height { get; init; }

    /// <summary>Gets the frame rate to plan for, in frames per second.</summary>
    public required double FrameRate { get; init; }

    /// <summary>Gets the target bitrate in bit/s.</summary>
    public required int Bitrate { get; init; }

    /// <summary>Gets the RTP packetization mode, which selects how pictures are cut into slices.</summary>
    public required H264PacketizationMode Mode { get; init; }

    /// <summary>Gets the slice size limit in bytes for mode 0.</summary>
    public required int MaxSliceSize { get; init; }

    /// <summary>Gets the level to signal, or null to let the library choose it from the size and rates.</summary>
    public H264Level? Level { get; init; }

    /// <summary>Gets a value indicating whether the screen-content tuning is used in place of the camera tuning.</summary>
    public bool ScreenContent { get; init; }

    /// <summary>Gets the encoder threads, at least 1.</summary>
    public int Threads { get; init; }

    /// <summary>Gets the frames from one periodic keyframe to the next, or zero for keyframes on demand only.</summary>
    public int KeyFrameInterval { get; init; }
}

/// <summary>
/// The OpenH264 decoding status bits (<c>DECODING_STATE</c>).
/// </summary>
[Flags]
public enum OpenH264DecodingState
{
    /// <summary>No error.</summary>
    ErrorFree = 0,

    /// <summary>More input is needed before a picture comes out.</summary>
    FramePending = 0x01,

    /// <summary>A reference picture is lost.</summary>
    RefLost = 0x02,

    /// <summary>The bitstream is damaged.</summary>
    BitstreamError = 0x04,

    /// <summary>A layer that was depended on is lost.</summary>
    DepLayerLost = 0x08,

    /// <summary>A parameter set is missing.</summary>
    NoParamSets = 0x10,

    /// <summary>A data error was concealed.</summary>
    DataErrorConcealed = 0x20,

    /// <summary>The reference list has null entries.</summary>
    RefListNullPtrs = 0x40,

    /// <summary>An argument was invalid.</summary>
    InvalidArgument = 0x1000,

    /// <summary>The decoder was not initialised.</summary>
    InitialOptExpected = 0x2000,

    /// <summary>Memory ran out.</summary>
    OutOfMemory = 0x4000,

    /// <summary>The destination buffer is too small for the picture.</summary>
    DstBufNeedExpan = 0x8000
}

/// <summary>
/// A decoded I420 picture in the decoder's memory, valid until the next decode. The default value holds no picture.
/// </summary>
public readonly ref struct OpenH264Picture
{
    /// <summary>Initializes a new instance of the <see cref="OpenH264Picture"/> struct.</summary>
    /// <param name="width">The width in pixels.</param>
    /// <param name="height">The height in pixels.</param>
    /// <param name="y">The luma plane.</param>
    /// <param name="strideY">The bytes from one luma row to the next.</param>
    /// <param name="u">The U plane.</param>
    /// <param name="v">The V plane.</param>
    /// <param name="strideUv">The bytes from one chroma row to the next, in both chroma planes.</param>
    public OpenH264Picture(int width, int height, ReadOnlySpan<byte> y, int strideY, ReadOnlySpan<byte> u, ReadOnlySpan<byte> v, int strideUv)
    {
        Width = width;
        Height = height;
        Y = y;
        StrideY = strideY;
        U = u;
        V = v;
        StrideUV = strideUv;
    }

    /// <summary>Gets the width in pixels; zero when there is no picture.</summary>
    public int Width { get; }

    /// <summary>Gets the height in pixels; zero when there is no picture.</summary>
    public int Height { get; }

    /// <summary>Gets the luma plane.</summary>
    public ReadOnlySpan<byte> Y { get; }

    /// <summary>Gets the bytes from one luma row to the next.</summary>
    public int StrideY { get; }

    /// <summary>Gets the U plane.</summary>
    public ReadOnlySpan<byte> U { get; }

    /// <summary>Gets the V plane.</summary>
    public ReadOnlySpan<byte> V { get; }

    /// <summary>Gets the bytes from one chroma row to the next.</summary>
    public int StrideUV { get; }

    /// <summary>Gets a value indicating whether there is a picture.</summary>
    public bool HasPicture => Width > 0;
}

/// <summary>
/// One OpenH264 encoder instance. It belongs to the thread that encodes.
/// </summary>
public interface IOpenH264EncoderProvider : IDisposable
{
    /// <summary>Changes the rate targets of the next encodes.</summary>
    /// <param name="bitrate">The target in bit/s.</param>
    /// <param name="frameRate">The frame rate in frames per second.</param>
    VideoCodecStatus SetRates(int bitrate, double frameRate);

    /// <summary>Makes the next encoded picture an IDR.</summary>
    VideoCodecStatus ForceKeyFrame();

    /// <summary>Encodes one I420 frame of the configured size.</summary>
    /// <param name="frame">The frame.</param>
    /// <param name="timestampMilliseconds">A time that does not go back, in milliseconds.</param>
    /// <param name="accessUnit">
    /// One Annex B access unit in the provider's memory, valid until the next call; empty when the encoder dropped the frame.
    /// </param>
    VideoCodecStatus Encode(in VideoFrame frame, long timestampMilliseconds, out ReadOnlyMemory<byte> accessUnit);
}

/// <summary>
/// One OpenH264 decoder instance, with error concealment off.
/// </summary>
public interface IOpenH264DecoderProvider : IDisposable
{
    /// <summary>Decodes one Annex B access unit.</summary>
    /// <param name="accessUnit">The access unit, not empty.</param>
    /// <param name="picture">The picture that is ready, if any, valid until the next call.</param>
    /// <returns>The library's status bits.</returns>
    OpenH264DecodingState Decode(ReadOnlySpan<byte> accessUnit, out OpenH264Picture picture);
}

/// <summary>
/// Creates OpenH264 encoder and decoder instances through explicit typed construction.
/// </summary>
public interface IOpenH264ProviderFactory
{
    /// <summary>Gets the name of the library behind the providers, such as <c>OpenH264 2.7.0</c>.</summary>
    string Implementation { get; }

    /// <summary>Attempts to open an encoder.</summary>
    /// <param name="settings">The encoder's settings.</param>
    /// <param name="provider">The encoder, which the caller disposes.</param>
    /// <param name="reason">Why none was opened.</param>
    bool TryCreateEncoderProvider(
        in OpenH264EncoderSettings settings,
        [NotNullWhen(true)] out IOpenH264EncoderProvider? provider,
        [NotNullWhen(false)] out string? reason);

    /// <summary>Attempts to open a decoder.</summary>
    /// <param name="provider">The decoder, which the caller disposes.</param>
    /// <param name="reason">Why none was opened.</param>
    bool TryCreateDecoderProvider(
        [NotNullWhen(true)] out IOpenH264DecoderProvider? provider,
        [NotNullWhen(false)] out string? reason);
}
