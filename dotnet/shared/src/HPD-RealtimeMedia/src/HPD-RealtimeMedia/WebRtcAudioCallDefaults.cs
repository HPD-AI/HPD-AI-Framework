#nullable enable

using HPD.Audio.WebRTC;
using HPD.Media.Dtls.BouncyCastle;

namespace HPD.RealtimeMedia;

/// <summary>Ready-made settings for <see cref="WebRtcAudioCall"/> and <see cref="WebRtcAudioCallEndpoint"/>.</summary>
public static class WebRtcAudioCallDefaults
{
    /// <summary>
    /// Gets call options with BouncyCastle DTLS (lingering correctly as server) and PCMU. Adjust with
    /// <c>with { Codecs = [...], IceServers = [...] }</c>; a new instance is returned on each read.
    /// </summary>
    public static WebRtcAudioCallOptions Options => new()
    {
        Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls()
    };
}
