#nullable enable

using HPD.Video.Primitives;

namespace HPD.Video.Codecs.OpenH264;

/// <summary>
/// Configures the OpenH264 codecs. HPD ships no OpenH264 binary: the application supplies the library (see the package
/// README for the licence and patent conditions).
/// </summary>
public sealed class OpenH264Options
{
    private readonly int maxDecodeWidth = 3840;
    private readonly int maxDecodeHeight = 3840;
    private readonly long maxDecodePixels = 3840L * 2160;

    /// <summary>
    /// Gets the widest coded picture a decoder accepts, in pixels before cropping; 3840 by default. A sequence parameter set
    /// that declares more is refused before it reaches OpenH264, so that the network cannot choose what the decoder
    /// allocates. The coded size is a whole number of macroblocks: 1920 × 1080 video is coded as 1920 × 1088.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public int MaxDecodeWidth
    {
        get => maxDecodeWidth;
        init => maxDecodeWidth = Positive(value, nameof(MaxDecodeWidth));
    }

    /// <summary>
    /// Gets the tallest coded picture a decoder accepts, in pixels before cropping; 3840 by default, so portrait 4K
    /// (2160 × 3840) is accepted; <see cref="MaxDecodePixels"/> bounds the area.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public int MaxDecodeHeight
    {
        get => maxDecodeHeight;
        init => maxDecodeHeight = Positive(value, nameof(MaxDecodeHeight));
    }

    /// <summary>Gets the most luma pixels of a coded picture a decoder accepts, before cropping; 3840 × 2160 by default.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public long MaxDecodePixels
    {
        get => maxDecodePixels;
        init => maxDecodePixels = Positive(value, nameof(MaxDecodePixels));
    }

    /// <summary>
    /// Gets the path of the OpenH264 shared library. When null, the platform library search is used with the usual names
    /// (<c>libopenh264.so.8</c>, <c>libopenh264.so</c>, <c>libopenh264.8.dylib</c>, <c>libopenh264.dylib</c>,
    /// <c>openh264.dll</c>, <c>openh264-2.7.0-win64.dll</c>).
    /// </summary>
    public string? LibraryPath { get; init; }

    /// <summary>
    /// Gets where decoded frames come from. When null, each <see cref="OpenH264CodecFactory"/> or directly built
    /// <see cref="OpenH264Decoder"/> makes its own <see cref="RecyclingVideoFramePool"/>.
    /// </summary>
    public IVideoFramePool? FramePool { get; init; }

    private static T Positive<T>(T value, string name)
        where T : System.Numerics.INumber<T>
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value, name);
        return value;
    }
}
