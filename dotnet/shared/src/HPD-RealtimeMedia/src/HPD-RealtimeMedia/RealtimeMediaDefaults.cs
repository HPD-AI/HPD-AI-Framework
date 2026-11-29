#nullable enable

using HPD.Audio.Codecs;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Audio.Sip;
using HPD.Audio.WebRTC;
using HPD.Media.Dtls.BouncyCastle;

namespace HPD.RealtimeMedia;

/// <summary>Ready-made settings for every call kind (WebRTC and SIP), with BouncyCastle DTLS, Opus (bundled libopus), and G.711 wired in.</summary>
public static class RealtimeMediaDefaults
{
    private static readonly Lazy<LibOpusCodecProviderFactory?> Opus = new(() =>
        LibOpusCodecProviderFactory.TryCreate(null, out LibOpusCodecProviderFactory? factory, out _) ? factory : null);

    /// <summary>
    /// Gets options for <see cref="WebRtcAudioCall"/> and <see cref="WebRtcAudioCallEndpoint"/> with
    /// BouncyCastle DTLS (lingering correctly as server) and the codecs <see cref="Codecs"/> lists.
    /// Adjust with <c>with { Codecs = [...], IceServers = [...] }</c>; a new instance is returned on
    /// each read. Reading it loads no native library.
    /// </summary>
    public static WebRtcAudioCallOptions WebRtc => new()
    {
        Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
        Codecs = Codecs
    };

    /// <summary>
    /// Gets options for <see cref="SipAudioCall"/> and SIP trunks with the codecs trunks and PBXs carry: G.711 µ-law
    /// (PCMU) then A-law (PCMA). Opus is not in the default, since SIP providers do not carry it end to end; a trunk that
    /// does sets it in its own media options. Adjust with <c>with { Codecs = [...], Encryption = ... }</c>; a new
    /// instance is returned on each read. Reading it loads no native library.
    /// </summary>
    public static SipAudioCallOptions Sip => new()
    {
        Codecs = [RtpAudioCodec.Pcmu(), RtpAudioCodec.Pcma()]
    };

    /// <summary>
    /// Gets Opus, then PCMU. Opus loads libopus (bundled by HPD-Audio.Codecs.Opus.Native) when a call
    /// first writes its description; where libopus does not load, for example on a platform without a
    /// bundled build, calls offer and accept PCMU alone.
    /// </summary>
    public static IReadOnlyList<RtpAudioCodec> Codecs =>
        [RtpAudioCodec.Opus(LazyOpus.Instance) with { IsAvailable = static () => Opus.Value is not null }, RtpAudioCodec.Pcmu()];

    /// <summary>Gets the loaded libopus version, such as <c>libopus 1.5.2</c>, or null when Opus is unavailable. Reading it loads libopus.</summary>
    public static string? OpusVersion => Opus.Value?.Version;

    /// <summary>Gets a value indicating whether loading libopus has been attempted, for tests that prove reading the defaults loads nothing.</summary>
    internal static bool OpusLoadAttempted => Opus.IsValueCreated;

    /// <summary>Opus through libopus, loaded on first use.</summary>
    private sealed class LazyOpus : IAudioCodecFactory
    {
        public static readonly LazyOpus Instance = new();

        private readonly Lazy<OpusCodecFactory?> factory = new(() => Opus.Value is { } loaded ? new OpusCodecFactory(loaded) : null);

        public bool TryCreateDecoder(in EncodedAudioFormat format, out IAudioDecoder decoder)
        {
            if (factory.Value is { } opus)
            {
                return opus.TryCreateDecoder(format, out decoder);
            }

            decoder = null!;
            return false;
        }

        public bool TryCreateEncoder(in AudioFormat inputFormat, in EncodedAudioFormat outputFormat, out IAudioEncoder encoder)
        {
            if (factory.Value is { } opus)
            {
                return opus.TryCreateEncoder(inputFormat, outputFormat, out encoder);
            }

            encoder = null!;
            return false;
        }
    }
}
