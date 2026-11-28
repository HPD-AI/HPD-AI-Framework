#nullable enable

using HPD.Audio.Codecs.Opus;
using HPD.Audio.WebRTC;
using HPD.Media.Dtls.BouncyCastle;

namespace HPD.RealtimeMedia;

/// <summary>Ready-made settings for <see cref="WebRtcAudioCall"/> and <see cref="WebRtcAudioCallEndpoint"/>.</summary>
public static class WebRtcAudioCallDefaults
{
    private static readonly Lazy<LibOpusCodecProviderFactory?> Opus = new(() =>
        LibOpusCodecProviderFactory.TryCreate(null, out LibOpusCodecProviderFactory? factory, out _) ? factory : null);

    /// <summary>
    /// Gets call options with BouncyCastle DTLS (lingering correctly as server) and the codecs
    /// <see cref="Codecs"/> lists. Adjust with <c>with { Codecs = [...], IceServers = [...] }</c>;
    /// a new instance is returned on each read.
    /// </summary>
    public static WebRtcAudioCallOptions Options => new()
    {
        Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
        Codecs = Codecs
    };

    /// <summary>
    /// Gets Opus then PCMU when libopus loads (bundled by HPD-Audio.Codecs.Opus.Native), and PCMU
    /// alone when it does not, for example on a platform without a bundled build.
    /// </summary>
    public static IReadOnlyList<WebRtcAudioCodec> Codecs => Opus.Value is { } opus
        ? [WebRtcAudioCodec.Opus(new OpusCodecFactory(opus)), WebRtcAudioCodec.Pcmu()]
        : [WebRtcAudioCodec.Pcmu()];

    /// <summary>Gets the loaded libopus version, such as <c>libopus 1.5.2</c>, or null when Opus is unavailable.</summary>
    public static string? OpusVersion => Opus.Value?.Version;
}
