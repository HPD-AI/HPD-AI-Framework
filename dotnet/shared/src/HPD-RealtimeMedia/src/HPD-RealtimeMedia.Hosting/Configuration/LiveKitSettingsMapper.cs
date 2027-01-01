#nullable enable

using HPD.Calls.LiveKit;
using HPD.Media.LiveKit;
using HPD.Media.WebRTC;
using static HPD.RealtimeMedia.Hosting.SettingsReader;

namespace HPD.RealtimeMedia.Hosting;

/// <summary>
/// Maps <see cref="LiveKitSettings"/> to <see cref="LiveKitOptions"/>. Every error names its configuration key; secrets never
/// appear in a message.
/// </summary>
internal static class LiveKitSettingsMapper
{
    /// <summary>Maps the settings bound from the section at <paramref name="path"/>.</summary>
    /// <param name="settings">The settings.</param>
    /// <param name="path">The section's path, such as <c>LiveKit</c>.</param>
    /// <param name="calls">The calls' options the settings adjust, normally <see cref="RealtimeMediaDefaults.LiveKit"/>.</param>
    /// <exception cref="ArgumentException">A value is missing, malformed, or contradictory; the message starts with its key.</exception>
    public static LiveKitOptions Map(LiveKitSettings settings, string path, LiveKitCallOptions calls)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(calls);
        string urlKey = Key(path, "Url");
        string url = Text(settings.Url) ?? throw Error(urlKey, "the LiveKit server URL is required, such as wss://livekit.example.com.");
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? server) || server.Scheme.ToLowerInvariant() is not ("wss" or "ws" or "https" or "http"))
        {
            throw Error(urlKey, $"'{url}' is not a wss, ws, https or http URL.");
        }

        string? apiKey = Text(settings.ApiKey);
        string? apiSecret = Text(settings.ApiSecret);
        if (apiKey is null != (apiSecret is null))
        {
            throw apiKey is null
                ? Error(Key(path, "ApiKey"), "the API secret is set but the API key is not; set both, or neither when every join supplies a token.")
                : Error(Key(path, "ApiSecret"), "the API key is set but the API secret is not; set it from the environment or a secret store (LiveKit__ApiSecret).");
        }

        var rooms = new List<string>(settings.Rooms.Count);
        for (int i = 0; i < settings.Rooms.Count; i++)
        {
            string key = Key(path, "Rooms", i);
            string room = Text(settings.Rooms[i]) ?? throw Error(key, "a room name must not be empty.");
            if (rooms.Contains(room, StringComparer.Ordinal))
            {
                throw Error(key, $"the room '{room}' is listed twice.");
            }

            rooms.Add(room);
        }

        if (rooms.Count > 0 && apiKey is null)
        {
            throw Error(Key(path, "ApiKey"), "rooms joined at start need the API key and secret to mint their tokens.");
        }

        string? identity = Text(settings.Identity);
        LiveKitParticipantKind kind = Enum<LiveKitParticipantKind>(settings.Kind, Key(path, "Kind")) ?? LiveKitParticipantKind.Agent;
        if (kind is not (LiveKitParticipantKind.Agent or LiveKitParticipantKind.Standard))
        {
            throw Error(Key(path, "Kind"), $"'{kind}' is not Agent or Standard.");
        }

        var selection = new LiveKitParticipantSelection();
        if (settings.Participants is { Kinds.Count: > 0 } participants)
        {
            var kinds = new List<LiveKitParticipantKind>(participants.Kinds.Count);
            for (int i = 0; i < participants.Kinds.Count; i++)
            {
                string key = Key(Key(path, "Participants"), "Kinds", i);
                LiveKitParticipantKind selected = Enum<LiveKitParticipantKind>(participants.Kinds[i], key) ?? throw Error(key, "a participant kind must not be empty.");
                if (selected == LiveKitParticipantKind.Unknown)
                {
                    throw Error(key, "Unknown is not a kind participants have.");
                }

                if (kinds.Contains(selected))
                {
                    throw Error(key, $"{selected} is listed twice.");
                }

                kinds.Add(selected);
            }

            selection = selection with { Kinds = kinds };
        }

        LiveKitCallOptions mappedCalls = MapAudio(calls, settings.Audio, Key(path, "Audio"));
        mappedCalls = MapNetwork(mappedCalls, settings.Network, Key(path, "Network"));
        (LiveKitSipOptions? sip, bool removeSipOnHangUp) = MapSip(settings.Sip, Key(path, "Sip"), hasCredentials: apiKey is not null);
        return new LiveKitOptions
        {
            Url = server,
            ApiKey = apiKey,
            ApiSecret = apiSecret,
            RouteName = Text(settings.RouteName) ?? LiveKitOptions.DefaultRouteName,
            Identity = identity,
            IdentityPrefix = Text(settings.IdentityPrefix) ?? LiveKitOptions.DefaultIdentityPrefix,
            Name = Text(settings.Name),
            Kind = kind,
            Rooms = rooms,
            Participants = selection,
            TrackVisibility = Enum<LiveKitTrackVisibility>(settings.TrackVisibility, Key(path, "TrackVisibility")) ?? LiveKitTrackVisibility.Private,
            Data = Bool(settings.Data, Key(path, "Data")) ?? true,
            LeaveWhenEmpty = Bool(settings.LeaveWhenEmpty, Key(path, "LeaveWhenEmpty")) ?? false,
            ReconnectTimeout = Duration(settings.ReconnectTimeout, Key(path, "ReconnectTimeout")) ?? TimeSpan.FromMinutes(1),
            TokenTimeToLive = Duration(settings.TokenTimeToLive, Key(path, "TokenTimeToLive")) ?? LiveKitTokenOptions.DefaultTimeToLive,
            RemoveSipOnHangUp = removeSipOnHangUp,
            Sip = sip,
            Calls = mappedCalls
        };
    }

    private static (LiveKitSipOptions? Sip, bool RemoveOnHangUp) MapSip(LiveKitSipSettings? settings, string path, bool hasCredentials)
    {
        if (settings is null)
        {
            return (null, true);
        }

        bool removeOnHangUp = Bool(settings.RemoveOnHangUp, Key(path, "RemoveOnHangUp")) ?? true;
        string? trunk = Text(settings.TrunkId);
        if (trunk is null)
        {
            // Without a trunk the route does not dial; dialing settings alone are a mistake worth naming.
            foreach ((string key, string? value) in new[] { ("From", settings.From), ("RingingTimeout", settings.RingingTimeout), ("DialRoomPrefix", settings.DialRoomPrefix) })
            {
                if (Text(value) is not null)
                {
                    throw Error(Key(path, key), "set without Sip:TrunkId; set the LiveKit SIP outbound trunk id to place calls through LiveKit SIP, or remove this key.");
                }
            }

            return (null, removeOnHangUp);
        }

        if (!hasCredentials)
        {
            throw Error(Key(path, "TrunkId"), "dialing through LiveKit SIP needs the API key and secret: the calls are placed through the server API.");
        }

        TimeSpan ringing = Duration(settings.RingingTimeout, Key(path, "RingingTimeout")) ?? TimeSpan.FromSeconds(60);
        if (ringing > TimeSpan.FromMinutes(10))
        {
            throw Error(Key(path, "RingingTimeout"), $"'{settings.RingingTimeout}' is longer than 00:10:00.");
        }

        return (new LiveKitSipOptions
        {
            TrunkId = trunk,
            From = Text(settings.From),
            RingingTimeout = ringing,
            DialRoomPrefix = Text(settings.DialRoomPrefix) ?? LiveKitSipOptions.DefaultDialRoomPrefix
        }, removeOnHangUp);
    }

    private static LiveKitCallOptions MapAudio(LiveKitCallOptions calls, LiveKitAudioSettings? settings, string path)
    {
        if (settings is null)
        {
            return calls;
        }

        if (Int(settings.Bitrate, Key(path, "Bitrate"), 6000, 510_000) is { } bitrate)
        {
            calls = calls with { Audio = calls.Audio with { Encoding = calls.Audio.Encoding with { Bitrate = bitrate } } };
        }

        return calls with { Dtx = Bool(settings.Dtx, Key(path, "Dtx")) ?? calls.Dtx };
    }

    private static LiveKitCallOptions MapNetwork(LiveKitCallOptions calls, LiveKitNetworkSettings? settings, string path)
    {
        if (settings is null)
        {
            return calls;
        }

        calls = calls with
        {
            IcePolicy = Bool(settings.ForceRelay, Key(path, "ForceRelay")) is true ? IceGatheringPolicy.RelayOnly : calls.IcePolicy,
            Ports = Ports(settings.Ports, Key(path, "Ports")) ?? calls.Ports,
            BindAddress = Address(settings.BindAddress, Key(path, "BindAddress")) ?? calls.BindAddress,
            AdvertisedAddress = Address(settings.AdvertisedAddress, Key(path, "AdvertisedAddress")) ?? calls.AdvertisedAddress,
            GatheringTimeout = Duration(settings.GatheringTimeout, Key(path, "GatheringTimeout")) ?? calls.GatheringTimeout,
            IceTcp = Enum<IceTcpPolicy>(settings.IceTcp, Key(path, "IceTcp")) ?? calls.IceTcp
        };

        if (settings.IceServers.Count > 0)
        {
            var servers = new IceServerOptions[settings.IceServers.Count];
            for (int i = 0; i < servers.Length; i++)
            {
                string serverPath = Key(path, "IceServers", i);
                LiveKitIceServerSettings server = settings.IceServers[i] ?? throw Error(serverPath, "the server is empty.");
                string url = Text(server.Url) ?? throw Error(Key(serverPath, "Url"), "every ICE server needs a URL.");
                if (!IceServerUri.TryParse(url, out _, out string? error) || !Uri.TryCreate(url, UriKind.Absolute, out Uri? uri))
                {
                    throw Error(Key(serverPath, "Url"), $"'{url}' {error ?? "is not a URI."}");
                }

                servers[i] = new IceServerOptions { Uri = uri, Username = Text(server.UserName), Credential = server.Credential };
            }

            calls = calls with { IceServers = servers };
        }

        return calls;
    }
}
