#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Video.Primitives;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace HPD.Video.Codecs.OpenH264;

/// <summary>
/// Creates H.264 codecs over OpenH264. It encodes Baseline, Constrained Baseline and Main (the stream is Constrained
/// Baseline, which all three decode) and decodes those and High and Constrained High.
/// </summary>
public sealed class OpenH264CodecFactory : IVideoCodecFactory, IDisposable
{
    private static readonly IReadOnlyList<VideoCodecCapability> Supported = Array.AsReadOnly(
    [
        Capability(H264Profile.ConstrainedBaseline, encode: true),
        Capability(H264Profile.Baseline, encode: true),
        Capability(H264Profile.Main, encode: true),
        Capability(H264Profile.ConstrainedHigh, encode: false),
        Capability(H264Profile.High, encode: false),
    ]);

    private readonly IOpenH264ProviderFactory providers;
    private readonly OpenH264Options options;
    private readonly IVideoFramePool pool;
    private readonly ILogger logger;
    private IDisposable? owned;

    /// <summary>Initializes a new instance of the <see cref="OpenH264CodecFactory"/> class.</summary>
    /// <param name="providers">Opens the native codecs. The caller keeps ownership of it.</param>
    /// <param name="options">The slice size limit, decode limits and frame pool.</param>
    /// <param name="logger">Where lifecycle and errors are logged.</param>
    public OpenH264CodecFactory(IOpenH264ProviderFactory providers, OpenH264Options? options = null, ILogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(providers);
        this.providers = providers;
        this.options = options ?? new OpenH264Options();
        pool = this.options.FramePool ?? new RecyclingVideoFramePool();
        this.logger = logger ?? NullLogger.Instance;
    }

    /// <inheritdoc />
    public IReadOnlyList<VideoCodecCapability> Capabilities => Supported;

    /// <summary>Attempts to load OpenH264 and make a factory over it.</summary>
    /// <param name="options">Where the library is, the slice size limit and the frame pool.</param>
    /// <param name="factory">The factory, which the caller disposes after its codecs.</param>
    /// <param name="error">Why the library was not loaded.</param>
    /// <param name="logger">Where lifecycle and errors are logged.</param>
    public static bool TryCreate(
        OpenH264Options? options,
        [NotNullWhen(true)] out OpenH264CodecFactory? factory,
        [NotNullWhen(false)] out string? error,
        ILogger? logger = null)
    {
        factory = null;
        if (!LibOpenH264ProviderFactory.TryCreate(options, out LibOpenH264ProviderFactory? library, out error, logger))
        {
            return false;
        }

        factory = new OpenH264CodecFactory(library, options, logger) { owned = library };
        return true;
    }

    /// <inheritdoc />
    public bool TryCreateEncoder(
        in EncodedVideoFormat format,
        in VideoEncoderConfiguration configuration,
        [NotNullWhen(true)] out IVideoEncoder? encoder,
        [NotNullWhen(false)] out string? reason)
    {
        encoder = null;
        if (format != configuration.Format)
        {
            reason = "The configuration's format is not the format asked for.";
            return false;
        }

        var created = new OpenH264Encoder(providers, options, logger);
        if (created.TryConfigure(configuration, out reason) != VideoCodecStatus.Success)
        {
            reason ??= "OpenH264 refused the configuration.";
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
        if (format.Encoding != VideoEncoding.H264 || format.H264 is { Profile: H264Profile.PredictiveHigh444 })
        {
            reason = "OpenH264 decodes 8-bit 4:2:0 H.264 only.";
            return false;
        }

        if (!providers.TryCreateDecoderProvider(out IOpenH264DecoderProvider? provider, out reason))
        {
            return false;
        }

        decoder = new OpenH264Decoder(provider, providers.Implementation, options, pool, logger);
        return true;
    }

    /// <summary>Releases the library when this factory loaded it. Codecs created earlier must be disposed first.</summary>
    public void Dispose()
    {
        owned?.Dispose();
        owned = null;
    }

    private static VideoCodecCapability Capability(H264Profile profile, bool encode) =>
        new() { Encoding = VideoEncoding.H264, H264Profile = profile, CanEncode = encode, CanDecode = true };
}
