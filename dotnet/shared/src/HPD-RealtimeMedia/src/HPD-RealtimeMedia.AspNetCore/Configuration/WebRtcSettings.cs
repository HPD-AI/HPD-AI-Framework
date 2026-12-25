#nullable enable

using HPD.Calls.WebRTC;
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
    /// <summary>Gets or sets the route pattern, such as <c>/offer</c>; default the <c>webRtcPattern</c> of <c>MapCalls</c>.</summary>
    public string? Pattern { get; set; }

    /// <summary>Gets or sets whether the signaling operations are published in the OpenAPI document. Default false.</summary>
    public string? OpenApi { get; set; }

    /// <summary>Gets or sets how long candidate gathering may take before an answer is sent. Default 00:00:05.</summary>
    public string? GatheringTimeout { get; set; }

    /// <summary>
    /// Gets or sets which local candidates are gathered and paired: <c>All</c>, <c>HostOnly</c>, or <c>RelayOnly</c>
    /// (only relay candidates, so the host is never revealed).
    /// </summary>
    public string? IcePolicy { get; set; }

    /// <summary>
    /// Gets or sets whether ICE also runs over TCP to peers that listen for it (RFC 6544): <c>Enabled</c> or <c>Disabled</c>.
    /// Default <c>Disabled</c>; browsers offer nothing to connect to.
    /// </summary>
    public string? IceTcp { get; set; }

    /// <summary>Gets or sets the STUN and TURN servers.</summary>
    public List<IceServerSettings> IceServers { get; set; } = [];

    /// <summary>Gets or sets the video of the route's calls (<c>Video</c>); off without it.</summary>
    public WebRtcVideoSettings? Video { get; set; }
}

/// <summary>The video of a WebRTC route's calls, a camera and a screen share both ways.</summary>
public sealed class WebRtcVideoSettings
{
    /// <summary>Gets or sets whether calls send and receive video (VP8, bundled libvpx). Default false.</summary>
    public string? Enabled { get; set; }

    /// <summary>Gets or sets the most frames a second the camera and the screen are each encoded at. Default 30.</summary>
    public string? MaxFrameRate { get; set; }

    /// <summary>
    /// Gets or sets the most the camera and the screen are encoded at together, in bit/s. By default, what each picture's
    /// size asks.
    /// </summary>
    public string? MaxBitrate { get; set; }
}

/// <summary>A STUN or TURN server.</summary>
public sealed class IceServerSettings
{
    /// <summary>
    /// Gets or sets the server's URL: <c>stun:host[:port]</c>, <c>turn:host[:port][?transport=udp|tcp]</c>, or
    /// <c>turns:host[:port][?transport=tcp]</c> (RFC 7064, RFC 7065), with an IPv6 address in brackets; the default port
    /// is 3478, or 5349 for <c>turns:</c>.
    /// </summary>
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

        WebRtcCallOptions calls = ApplyRtp(options.Calls, settings, path, Codec);
        calls = calls with
        {
            GatheringTimeout = Duration(settings.GatheringTimeout, Key(path, "GatheringTimeout")) ?? calls.GatheringTimeout,
            IcePolicy = Enum<IceGatheringPolicy>(settings.IcePolicy, Key(path, "IcePolicy")) ?? calls.IcePolicy,
            IceTcp = Enum<IceTcpPolicy>(settings.IceTcp, Key(path, "IceTcp")) ?? calls.IceTcp
        };

        if (settings.Video is { } video)
        {
            calls = calls with { Video = Video(calls.Video, video, Key(path, "Video")) };
        }

        if (settings.IceServers.Count > 0)
        {
            var servers = new IceServerOptions[settings.IceServers.Count];
            for (int i = 0; i < servers.Length; i++)
            {
                string serverPath = Key(path, "IceServers", i);
                IceServerSettings server = settings.IceServers[i] ?? throw Error(serverPath, "the server is empty.");
                string url = Text(server.Url) ?? throw Error(Key(serverPath, "Url"), "every ICE server needs a URL.");
                if (!IceServerUri.TryParse(url, out _, out string? error) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
                {
                    throw Error(Key(serverPath, "Url"), $"'{url}' {error ?? "is not a URI."}");
                }

                servers[i] = new IceServerOptions { Uri = uri, Username = Text(server.UserName), Credential = server.Credential };
            }

            calls = calls with { IceServers = servers };
        }

        return options with { Calls = calls };
    }

    // Enabled turns video on or off; the other keys adjust whichever video the calls have.
    private static HPD.Calls.Rtp.RtpVideoOptions? Video(HPD.Calls.Rtp.RtpVideoOptions? current, WebRtcVideoSettings settings, string path)
    {
        bool enabled = Bool(settings.Enabled, Key(path, "Enabled")) ?? current is not null;
        int? frameRate = Int(settings.MaxFrameRate, Key(path, "MaxFrameRate"), 1, 120);
        int? bitrate = Int(settings.MaxBitrate, Key(path, "MaxBitrate"), 30_000, int.MaxValue);
        if (!enabled)
        {
            return null;
        }

        HPD.Calls.Rtp.RtpVideoOptions video = current ?? RealtimeMediaDefaults.Video;
        if (frameRate is { } rate)
        {
            video = video with
            {
                Send = video.Send with { MaxFrameRate = rate },
                ScreenSend = video.ScreenSend with { MaxFrameRate = rate }
            };
        }

        return bitrate is { } most ? video with { MaxBitrate = most } : video;
    }

    private static HPD.Calls.Rtp.RtpAudioCodec Codec(string name, string key) =>
        name.Trim().ToUpperInvariant() switch
        {
            "PCMU" => HPD.Calls.Rtp.RtpAudioCodec.Pcmu(),
            "PCMA" => HPD.Calls.Rtp.RtpAudioCodec.Pcma(),
            "L16" => HPD.Calls.Rtp.RtpAudioCodec.L16(),
            "OPUS" => RealtimeMediaDefaults.Codecs.First(codec => codec.RtpMap.EncodingName.Equals("opus", StringComparison.OrdinalIgnoreCase)),
            _ => throw Error(key, $"'{name}' is not a codec; use Opus, PCMU, PCMA, or L16.")
        };
}
