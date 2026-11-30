#nullable enable

using HPD.Audio.WebRTC;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia.Hosting;
using Microsoft.Extensions.DependencyInjection;
using static HPD.RealtimeMedia.Hosting.SettingsReader;

namespace HPD.RealtimeMedia.AspNetCore;

/// <summary>
/// The configuration of a WebRTC signaling route (<c>AddWebRtc(configuration.GetSection("WebRtc"))</c>): the route, and the media
/// keys every RTP call kind shares (<see cref="RtpMediaSettings"/>). Durations are written <c>hh:mm:ss</c>.
/// </summary>
public sealed class WebRtcSettings : RtpMediaSettings
{
    /// <summary>Gets or sets the route pattern, such as <c>/offer</c>; default the <c>webRtcPattern</c> of <c>MapAudioCalls</c>.</summary>
    public string? Pattern { get; set; }

    /// <summary>Gets or sets whether the signaling operations are published in the OpenAPI document. Default false.</summary>
    public string? OpenApi { get; set; }

    /// <summary>Gets or sets how long candidate gathering may take before an answer is sent. Default 00:00:05.</summary>
    public string? GatheringTimeout { get; set; }

    /// <summary>Gets or sets which local candidates are gathered: <c>All</c>, <c>HostOnly</c>, or <c>RelayOnly</c>.</summary>
    public string? IcePolicy { get; set; }

    /// <summary>Gets or sets the STUN and TURN servers.</summary>
    public List<IceServerSettings> IceServers { get; set; } = [];
}

/// <summary>A STUN or TURN server.</summary>
public sealed class IceServerSettings
{
    /// <summary>Gets or sets the server's URI, such as <c>stun:stun.example.com:3478</c> or <c>turn:turn.example.com:3478?transport=udp</c>.</summary>
    public string? Url { get; set; }

    /// <summary>Gets or sets the TURN user name.</summary>
    public string? UserName { get; set; }

    /// <summary>Gets or sets the TURN credential. A secret.</summary>
    public string? Credential { get; set; }
}

/// <summary>Maps <see cref="WebRtcSettings"/> to <see cref="WebRtcRouteOptions"/>; every error names its configuration key.</summary>
internal static class WebRtcSettingsMapper
{
    public static WebRtcRouteOptions Map(WebRtcSettings settings, string path)
    {
        var options = new WebRtcRouteOptions
        {
            Pattern = Text(settings.Pattern),
            OpenApi = Bool(settings.OpenApi, Key(path, "OpenApi")) ?? false
        };
        if (options.Pattern is { } pattern && !pattern.StartsWith('/'))
        {
            throw Error(Key(path, "Pattern"), $"'{pattern}' must start with '/'.");
        }

        WebRtcAudioCallOptions calls = ApplyRtp(options.Calls, settings, path, Codec);
        calls = calls with
        {
            GatheringTimeout = Duration(settings.GatheringTimeout, Key(path, "GatheringTimeout")) ?? calls.GatheringTimeout,
            IcePolicy = Enum<IceGatheringPolicy>(settings.IcePolicy, Key(path, "IcePolicy")) ?? calls.IcePolicy
        };

        if (settings.IceServers.Count > 0)
        {
            var servers = new IceServerOptions[settings.IceServers.Count];
            for (int i = 0; i < servers.Length; i++)
            {
                string serverPath = Key(path, "IceServers", i);
                IceServerSettings server = settings.IceServers[i] ?? throw Error(serverPath, "the server is empty.");
                string url = Text(server.Url) ?? throw Error(Key(serverPath, "Url"), "every ICE server needs a URL.");
                if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("stun" or "stuns" or "turn" or "turns"))
                {
                    throw Error(Key(serverPath, "Url"), $"'{url}' is not a stun:, stuns:, turn:, or turns: URI.");
                }

                servers[i] = new IceServerOptions { Uri = uri, Username = Text(server.UserName), Credential = server.Credential };
            }

            calls = calls with { IceServers = servers };
        }

        return options with { Calls = calls };
    }

    private static HPD.Audio.Rtp.RtpAudioCodec Codec(string name, string key) =>
        name.Trim().ToUpperInvariant() switch
        {
            "PCMU" => HPD.Audio.Rtp.RtpAudioCodec.Pcmu(),
            "PCMA" => HPD.Audio.Rtp.RtpAudioCodec.Pcma(),
            "L16" => HPD.Audio.Rtp.RtpAudioCodec.L16(),
            "OPUS" => RealtimeMediaDefaults.Codecs.First(codec => codec.RtpMap.EncodingName.Equals("opus", StringComparison.OrdinalIgnoreCase)),
            _ => throw Error(key, $"'{name}' is not a codec; use Opus, PCMU, PCMA, or L16.")
        };
}
