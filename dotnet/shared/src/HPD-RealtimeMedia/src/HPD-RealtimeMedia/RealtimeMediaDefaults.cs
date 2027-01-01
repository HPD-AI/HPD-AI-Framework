#nullable enable

using System.Diagnostics.CodeAnalysis;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.Opus;
using HPD.Calls.LiveKit;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Calls.Sip;
using HPD.Calls.WebRTC;
using HPD.Media.Dtls.BouncyCastle;
using HPD.Video.Codecs;
using HPD.Video.Codecs.Vpx;
using HPD.Video.Primitives;

namespace HPD.RealtimeMedia;

/// <summary>Ready-made settings for every call kind (WebRTC, LiveKit and SIP), with BouncyCastle DTLS, Opus (bundled libopus), and G.711 wired in; VP8 (bundled libvpx) for calls that ask for video (<see cref="Video"/>).</summary>
public static class RealtimeMediaDefaults
{
    private static readonly Lazy<LibOpusCodecProviderFactory?> Opus = new(() =>
        LibOpusCodecProviderFactory.TryCreate(null, out LibOpusCodecProviderFactory? factory, out _) ? factory : null);

    private static readonly Lazy<VpxCodecFactory?> Vpx = new(() =>
        LibVpxProviderFactory.TryCreate(null, out LibVpxProviderFactory? providers, out _) ? new VpxCodecFactory(providers) : null);

    /// <summary>
    /// Gets VP8 video through the bundled libvpx, for a call that sends and receives video:
    /// <c>RealtimeMediaDefaults.WebRtc with { Video = RealtimeMediaDefaults.Video }</c>. Video is off without it. libvpx loads
    /// when the first such call is made; where it does not load, for example on a platform without a bundled build, the
    /// factory reports no codec and calls reject video. A new instance is returned on each read. Reading it loads no native library.
    /// </summary>
    public static RtpVideoOptions Video => new() { Codecs = LazyVpx.Instance };

    /// <summary>Gets a value indicating whether loading libvpx has been attempted, for tests that prove reading the defaults loads nothing.</summary>
    internal static bool VpxLoadAttempted => Vpx.IsValueCreated;

    /// <summary>
    /// Gets options for <see cref="WebRtcCall"/> and <see cref="WebRtcCallEndpoint"/> with
    /// BouncyCastle DTLS (lingering correctly as server) and the codecs <see cref="Codecs"/> lists.
    /// Adjust with <c>with { Codecs = [...], IceServers = [...] }</c>; a new instance is returned on
    /// each read. Reading it loads no native library.
    /// </summary>
    public static WebRtcCallOptions WebRtc => new()
    {
        Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
        Codecs = Codecs
    };

    /// <summary>
    /// Gets options for <see cref="SipCall"/> and SIP trunks with the codecs trunks and PBXs carry: G.711 µ-law
    /// (PCMU) then A-law (PCMA). Opus is not in the default, since SIP providers do not carry it end to end; a trunk that
    /// does sets it in its own media options. Adjust with <c>with { Codecs = [...], Encryption = ... }</c>; a new
    /// instance is returned on each read. Reading it loads no native library.
    /// </summary>
    public static SipCallOptions Sip => new()
    {
        Codecs = [RtpAudioCodec.Pcmu(), RtpAudioCodec.Pcma()]
    };

    /// <summary>
    /// Gets options for the calls of LiveKit rooms (<see cref="LiveKitOptions.Calls"/>) with BouncyCastle DTLS and Opus
    /// (bundled libopus): LiveKit forwards audio without transcoding, so Opus is the only codec. How each audio is encoded
    /// is said on it (<see cref="HPD.Calls.CallAudioOptions.Encoding"/>): adjust with
    /// <c>with { Audio = new() { Encoding = new() { Bitrate = 24_000 } }, IceServers = [...] }</c>. A new instance is
    /// returned on each read. Reading it loads no native library; libopus loads when a room first joins.
    /// </summary>
    public static LiveKitCallOptions LiveKit => new()
    {
        Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(),
        Codecs = [OpusCodec],
        TelephoneEvents = false
    };

    /// <summary>
    /// Gets Opus through the bundled libopus, loaded on first use: the codec is unavailable
    /// (<see cref="RtpAudioCodec.IsAvailable"/>) where libopus does not load.
    /// </summary>
    public static RtpAudioCodec OpusCodec =>
        RtpAudioCodec.Opus(LazyOpus.Instance) with { IsAvailable = static () => Opus.Value is not null };

    /// <summary>
    /// Gets Opus, then PCMU. Opus loads libopus (bundled by HPD-Audio.Codecs.Opus.Native) when a call
    /// first writes its description; where libopus does not load, for example on a platform without a
    /// bundled build, calls offer and accept PCMU alone.
    /// </summary>
    public static IReadOnlyList<RtpAudioCodec> Codecs =>
        [OpusCodec, RtpAudioCodec.Pcmu()];

    /// <summary>Gets the loaded libopus version, such as <c>libopus 1.5.2</c>, or null when Opus is unavailable. Reading it loads libopus.</summary>
    public static string? OpusVersion => Opus.Value?.Version;

    /// <summary>Gets a value indicating whether loading libopus has been attempted, for tests that prove reading the defaults loads nothing.</summary>
    internal static bool OpusLoadAttempted => Opus.IsValueCreated;

    /// <summary>VP8 through libvpx, loaded on first use.</summary>
    private sealed class LazyVpx : IVideoCodecFactory
    {
        public static readonly LazyVpx Instance = new();

        public IReadOnlyList<VideoCodecCapability> Capabilities => Vpx.Value?.Capabilities ?? [];

        public bool TryCreateEncoder(
            in EncodedVideoFormat format,
            in VideoEncoderConfiguration configuration,
            [NotNullWhen(true)] out IVideoEncoder? encoder,
            [NotNullWhen(false)] out string? reason)
        {
            if (Vpx.Value is { } vpx)
            {
                return vpx.TryCreateEncoder(format, configuration, out encoder, out reason);
            }

            encoder = null;
            reason = "libvpx did not load.";
            return false;
        }

        public bool TryCreateDecoder(
            in EncodedVideoFormat format,
            [NotNullWhen(true)] out IVideoDecoder? decoder,
            [NotNullWhen(false)] out string? reason)
        {
            if (Vpx.Value is { } vpx)
            {
                return vpx.TryCreateDecoder(format, out decoder, out reason);
            }

            decoder = null;
            reason = "libvpx did not load.";
            return false;
        }
    }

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

        public bool TryCreateEncoder(in AudioFormat inputFormat, in EncodedAudioFormat outputFormat, AudioEncodingOptions encoding, out IAudioEncoder encoder)
        {
            if (factory.Value is { } opus)
            {
                return opus.TryCreateEncoder(inputFormat, outputFormat, encoding, out encoder);
            }

            encoder = null!;
            return false;
        }
    }
}
