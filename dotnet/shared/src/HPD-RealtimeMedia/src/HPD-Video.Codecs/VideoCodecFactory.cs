#nullable enable

using System.Diagnostics.CodeAnalysis;

namespace HPD.Video.Codecs;

/// <summary>
/// One encoding, and for H.264 one profile, that a factory serves.
/// </summary>
public readonly record struct VideoCodecCapability
{
    /// <summary>Gets the encoding.</summary>
    public required VideoEncoding Encoding { get; init; }

    /// <summary>Gets the H.264 profile; null for other encodings.</summary>
    public H264Profile? H264Profile { get; init; }

    /// <summary>Gets a value indicating whether the factory encodes it.</summary>
    public bool CanEncode { get; init; }

    /// <summary>Gets a value indicating whether the factory decodes it.</summary>
    public bool CanDecode { get; init; }
}

/// <summary>
/// Creates video codecs through explicit typed construction rather than reflection-based activation.
/// </summary>
public interface IVideoCodecFactory
{
    /// <summary>Gets what the factory encodes and decodes.</summary>
    IReadOnlyList<VideoCodecCapability> Capabilities { get; }

    /// <summary>Attempts to create an encoder of a format, configured as asked.</summary>
    /// <param name="format">The format to encode to.</param>
    /// <param name="configuration">The encoder's configuration.</param>
    /// <param name="encoder">The configured encoder, which the caller disposes.</param>
    /// <param name="reason">Why no encoder was created.</param>
    bool TryCreateEncoder(
        in EncodedVideoFormat format,
        in VideoEncoderConfiguration configuration,
        [NotNullWhen(true)] out IVideoEncoder? encoder,
        [NotNullWhen(false)] out string? reason);

    /// <summary>Attempts to create a decoder of a format.</summary>
    /// <param name="format">The format to decode.</param>
    /// <param name="decoder">The decoder, which the caller disposes.</param>
    /// <param name="reason">Why no decoder was created.</param>
    bool TryCreateDecoder(
        in EncodedVideoFormat format,
        [NotNullWhen(true)] out IVideoDecoder? decoder,
        [NotNullWhen(false)] out string? reason);
}

/// <summary>
/// Several codec factories as one: the first factory, in the order given, that creates a codec for a format provides it.
/// </summary>
public sealed class VideoCodecSet : IVideoCodecFactory
{
    private const string Empty = "The codec set has no factory.";
    private readonly IVideoCodecFactory[] factories;

    /// <summary>Initializes a new instance of the <see cref="VideoCodecSet"/> class.</summary>
    /// <param name="factories">The factories, in order of preference.</param>
    public VideoCodecSet(params IReadOnlyList<IVideoCodecFactory> factories)
    {
        ArgumentNullException.ThrowIfNull(factories);
        this.factories = [.. factories];
        foreach (IVideoCodecFactory factory in this.factories)
        {
            ArgumentNullException.ThrowIfNull(factory, nameof(factories));
        }

        Capabilities = Merge(this.factories);
    }

    /// <summary>
    /// Gets what any of the factories encodes and decodes, one entry per encoding and profile, in the order they are first
    /// listed. The list is taken when the set is made.
    /// </summary>
    public IReadOnlyList<VideoCodecCapability> Capabilities { get; }

    /// <inheritdoc />
    public bool TryCreateEncoder(
        in EncodedVideoFormat format,
        in VideoEncoderConfiguration configuration,
        [NotNullWhen(true)] out IVideoEncoder? encoder,
        [NotNullWhen(false)] out string? reason)
    {
        List<string>? refusals = null;
        foreach (IVideoCodecFactory factory in factories)
        {
            if (factory.TryCreateEncoder(format, configuration, out encoder, out string? refusal))
            {
                reason = null;
                return true;
            }

            (refusals ??= []).Add(refusal);
        }

        encoder = null;
        reason = Join(refusals);
        return false;
    }

    /// <inheritdoc />
    public bool TryCreateDecoder(
        in EncodedVideoFormat format,
        [NotNullWhen(true)] out IVideoDecoder? decoder,
        [NotNullWhen(false)] out string? reason)
    {
        List<string>? refusals = null;
        foreach (IVideoCodecFactory factory in factories)
        {
            if (factory.TryCreateDecoder(format, out decoder, out string? refusal))
            {
                reason = null;
                return true;
            }

            (refusals ??= []).Add(refusal);
        }

        decoder = null;
        reason = Join(refusals);
        return false;
    }

    private static string Join(List<string>? refusals) => refusals is null ? Empty : string.Join(" ", refusals.Distinct(StringComparer.Ordinal));

    private static VideoCodecCapability[] Merge(IVideoCodecFactory[] factories)
    {
        var merged = new List<VideoCodecCapability>();
        foreach (IVideoCodecFactory factory in factories)
        {
            foreach (VideoCodecCapability capability in factory.Capabilities)
            {
                int index = merged.FindIndex(known => known.Encoding == capability.Encoding && known.H264Profile == capability.H264Profile);
                if (index < 0)
                {
                    merged.Add(capability);
                    continue;
                }

                merged[index] = merged[index] with
                {
                    CanEncode = merged[index].CanEncode || capability.CanEncode,
                    CanDecode = merged[index].CanDecode || capability.CanDecode,
                };
            }
        }

        return [.. merged];
    }
}
