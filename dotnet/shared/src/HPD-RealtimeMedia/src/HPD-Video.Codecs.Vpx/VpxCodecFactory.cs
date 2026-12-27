#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Buffers;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Video.Codecs.Vpx;

/// <summary>
/// Configures the VP8 adapters.
/// </summary>
public sealed class VpxCodecOptions
{
    /// <summary>
    /// Gets the pool an encoder copies its output into before a sink sees it; a recycling <see cref="ArrayPoolByteBufferPool"/>
    /// of the encoder's own by default.
    /// </summary>
    public IByteBufferPool? BufferPool { get; init; }

    /// <summary>
    /// Gets the pool a decoder's frames come from. By default each decoder has its own
    /// <see cref="RecyclingVideoFramePool"/>, which it disposes with itself; a pool given here is left to its owner.
    /// </summary>
    public IVideoFramePool? FramePool { get; init; }

    /// <summary>
    /// Gets the bitrate, in bit/s, an encoder starts at when <see cref="IVideoEncoder.SetRates"/> has not been called before it
    /// is configured.
    /// </summary>
    public long StartBitrate { get; init; } = 300_000;

    /// <summary>
    /// Gets the widest keyframe a decoder accepts, in pixels: 3840 by default. A keyframe declaring more than this,
    /// <see cref="MaxDecodeHeight"/> or <see cref="MaxDecodePixels"/> is <see cref="VideoCodecStatus.UnsupportedFormat"/>
    /// and never reaches the codec, so that a stream from the network cannot choose how much memory is allocated.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public int MaxDecodeWidth
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            field = value;
        }
    } = 3840;

    /// <summary>Gets the tallest keyframe a decoder accepts, in pixels: 3840 by default, so portrait 4K (2160 × 3840) is accepted; <see cref="MaxDecodePixels"/> bounds the area.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public int MaxDecodeHeight
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            field = value;
        }
    } = 3840;

    /// <summary>Gets the most pixels of a keyframe a decoder accepts: 3840 × 2160 by default.</summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is not positive.</exception>
    public long MaxDecodePixels
    {
        get;
        init
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(value);
            field = value;
        }
    } = 3840 * 2160;

    /// <summary>Gets where the adapters log; nowhere by default.</summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    internal static ILogger CreateLogger(ILoggerFactory? factory) =>
        factory?.CreateLogger("HPD.Video.Codecs.Vpx") ?? NullLogger.Instance;
}

/// <summary>
/// Creates VP8 encoders and decoders over an explicitly supplied provider factory.
/// </summary>
public sealed class VpxCodecFactory : IVideoCodecFactory
{
    private readonly IVp8ProviderFactory providers;
    private readonly VpxCodecOptions options;

    /// <summary>Initializes a new instance of the <see cref="VpxCodecFactory"/> class.</summary>
    /// <param name="providers">The VP8 implementation, such as a <see cref="LibVpxProviderFactory"/>.</param>
    /// <param name="options">The adapters' settings.</param>
    public VpxCodecFactory(IVp8ProviderFactory providers, VpxCodecOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        this.providers = providers;
        this.options = options ?? new VpxCodecOptions();
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.options.StartBitrate);
    }

    /// <inheritdoc />
    public IReadOnlyList<VideoCodecCapability> Capabilities { get; } =
    [
        new VideoCodecCapability { Encoding = VideoEncoding.Vp8, CanEncode = true, CanDecode = true },
    ];

    /// <inheritdoc />
    public bool TryCreateEncoder(
        in EncodedVideoFormat format,
        in VideoEncoderConfiguration configuration,
        [NotNullWhen(true)] out IVideoEncoder? encoder,
        [NotNullWhen(false)] out string? reason)
    {
        encoder = null;
        if (format.Encoding != VideoEncoding.Vp8)
        {
            reason = $"libvpx serves VP8, not {format.Encoding}.";
            return false;
        }

        if (configuration.Format != format)
        {
            reason = "The configuration's format is not the format asked for.";
            return false;
        }

        var created = new Vp8Encoder(providers, options);
        if (created.Configure(configuration, out string? refusal) != VideoCodecStatus.Success)
        {
            reason = refusal!;
            created.Dispose();
            return false;
        }

        encoder = created;
        reason = null;
        return true;
    }

    /// <inheritdoc />
    public bool TryCreateDecoder(
        in EncodedVideoFormat format,
        [NotNullWhen(true)] out IVideoDecoder? decoder,
        [NotNullWhen(false)] out string? reason)
    {
        decoder = null;
        if (format.Encoding != VideoEncoding.Vp8)
        {
            reason = $"libvpx serves VP8, not {format.Encoding}.";
            return false;
        }

        if (format.H264 is not null)
        {
            reason = "A VP8 format carries no H.264 parameters.";
            return false;
        }

        if (!providers.TryCreateDecoderProvider(out IVp8DecoderProvider? provider, out reason))
        {
            return false;
        }

        decoder = new Vp8Decoder(provider, providers.Implementation, options);
        return true;
    }
}
