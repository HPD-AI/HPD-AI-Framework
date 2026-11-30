#nullable enable

using System.Collections.Concurrent;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.Opus;
using HPD.Audio.LiveKit;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Audio.Sip;
using HPD.Audio.WebRTC;
using HPD.Media.Dtls.BouncyCastle;

namespace HPD.RealtimeMedia;

/// <summary>Ready-made settings for every call kind (WebRTC, LiveKit and SIP), with BouncyCastle DTLS, Opus (bundled libopus), and G.711 wired in.</summary>
public static class RealtimeMediaDefaults
{
    /// <summary>The Opus encoder bitrate of the defaults, in bits per second.</summary>
    public const int OpusBitrate = 32_000;

    private static readonly Lazy<LibOpusCodecProviderFactory?> Opus = new(() =>
        LibOpusCodecProviderFactory.TryCreate(null, out LibOpusCodecProviderFactory? factory, out _) ? factory : null);

    private static readonly ConcurrentDictionary<int, LazyOpus> OpusByBitrate = new();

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
    /// Gets options for the calls of LiveKit rooms (<see cref="LiveKitOptions.Calls"/>) with BouncyCastle DTLS and Opus
    /// (bundled libopus) at <see cref="OpusBitrate"/>: LiveKit forwards audio without transcoding, so Opus is the only codec.
    /// Adjust with <c>with { Codecs = [RealtimeMediaDefaults.OpusCodec(24_000)], IceServers = [...] }</c>; a new instance is
    /// returned on each read. Reading it loads no native library; libopus loads when a room first joins.
    /// </summary>
    public static LiveKitAudioCallOptions LiveKit => new()
    {
        Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
        Codecs = [OpusCodec(OpusBitrate)],
        TelephoneEvents = false
    };

    /// <summary>
    /// Gets Opus through the bundled libopus, encoding at <paramref name="bitrate"/> bits per second, loaded on first use: the
    /// codec is unavailable (<see cref="RtpAudioCodec.IsAvailable"/>) where libopus does not load.
    /// </summary>
    /// <param name="bitrate">The encoder bitrate, from 6000 to 510000 bits per second (Opus speech is good from about 24000).</param>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="bitrate"/> is outside the Opus range.</exception>
    public static RtpAudioCodec OpusCodec(int bitrate)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(bitrate, 6000);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(bitrate, 510_000);
        if (bitrate == OpusBitrate)
        {
            return RtpAudioCodec.Opus(LazyOpus.Instance) with { IsAvailable = static () => Opus.Value is not null };
        }

        LazyOpus codec = OpusByBitrate.GetOrAdd(bitrate, static rate => new LazyOpus(new Lazy<LibOpusCodecProviderFactory?>(() =>
            LibOpusCodecProviderFactory.TryCreate(new LibOpusOptions { Bitrate = rate }, out LibOpusCodecProviderFactory? factory, out _) ? factory : null)));
        return RtpAudioCodec.Opus(codec) with { IsAvailable = () => codec.IsLoaded };
    }

    /// <summary>
    /// Gets Opus, then PCMU. Opus loads libopus (bundled by HPD-Audio.Codecs.Opus.Native) when a call
    /// first writes its description; where libopus does not load, for example on a platform without a
    /// bundled build, calls offer and accept PCMU alone.
    /// </summary>
    public static IReadOnlyList<RtpAudioCodec> Codecs =>
        [OpusCodec(OpusBitrate), RtpAudioCodec.Pcmu()];

    /// <summary>Gets the loaded libopus version, such as <c>libopus 1.5.2</c>, or null when Opus is unavailable. Reading it loads libopus.</summary>
    public static string? OpusVersion => Opus.Value?.Version;

    /// <summary>Gets a value indicating whether loading libopus has been attempted, for tests that prove reading the defaults loads nothing.</summary>
    internal static bool OpusLoadAttempted => Opus.IsValueCreated;

    /// <summary>Opus through libopus, loaded on first use.</summary>
    private sealed class LazyOpus : IAudioCodecFactory
    {
        public static readonly LazyOpus Instance = new(Opus);

        private readonly Lazy<LibOpusCodecProviderFactory?> library;
        private readonly Lazy<OpusCodecFactory?> factory;

        public LazyOpus(Lazy<LibOpusCodecProviderFactory?> library)
        {
            this.library = library;
            factory = new(() => library.Value is { } loaded ? new OpusCodecFactory(loaded) : null);
        }

        public bool IsLoaded => library.Value is not null;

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
