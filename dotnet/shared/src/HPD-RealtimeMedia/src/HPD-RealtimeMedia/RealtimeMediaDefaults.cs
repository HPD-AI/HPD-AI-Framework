#nullable enable

using HPD.Audio.Codecs.Opus;
using HPD.Audio.Rtp;
using HPD.Audio.WebRTC;
using HPD.Media.Dtls.BouncyCastle;

namespace HPD.RealtimeMedia;

/// <summary>Ready-made settings for every call kind, with BouncyCastle DTLS, Opus (bundled libopus), and G.711 wired in.</summary>
public static class RealtimeMediaDefaults
{
    private static readonly Lazy<LibOpusCodecProviderFactory?> Opus = new(() =>
        LibOpusCodecProviderFactory.TryCreate(null, out LibOpusCodecProviderFactory? factory, out _) ? factory : null);

    /// <summary>
    /// Gets options for <see cref="WebRtcAudioCall"/> and <see cref="WebRtcAudioCallEndpoint"/> with
    /// BouncyCastle DTLS (lingering correctly as server) and the codecs <see cref="Codecs"/> lists.
    /// Adjust with <c>with { Codecs = [...], IceServers = [...] }</c>; a new instance is returned on each read.
    /// </summary>
    public static WebRtcAudioCallOptions WebRtc => new()
    {
        Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
        Codecs = Codecs
    };

    /// <summary>
    /// Gets Opus then PCMU when libopus loads (bundled by HPD-Audio.Codecs.Opus.Native), and PCMU
    /// alone when it does not, for example on a platform without a bundled build.
    /// </summary>
    public static IReadOnlyList<RtpAudioCodec> Codecs => Opus.Value is { } opus
        ? [RtpAudioCodec.Opus(new OpusCodecFactory(opus)), RtpAudioCodec.Pcmu()]
        : [RtpAudioCodec.Pcmu()];

    /// <summary>Gets the loaded libopus version, such as <c>libopus 1.5.2</c>, or null when Opus is unavailable.</summary>
    public static string? OpusVersion => Opus.Value?.Version;
}
