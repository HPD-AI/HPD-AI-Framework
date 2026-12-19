#nullable enable

using HPD.Media.LiveKit.Protocol;

namespace HPD.Media.LiveKit.Tests.Fakes;

/// <summary>Builders for the server's messages.</summary>
internal static class FakeRoom
{
    public const string RoomName = "room-a";
    public const string RoomSid = "RM_a";
    public const string LocalIdentity = "hpd-agent-0001";
    public const string LocalSid = "PA_local";

    public static JoinResponse Join(int pingInterval = 0, int pingTimeout = 0, params ParticipantInfo[] others)
    {
        var join = new JoinResponse
        {
            Room = new Room { Sid = RoomSid, Name = RoomName, NumParticipants = (uint)others.Length + 1, CreationTimeMs = 1764500000000 },
            Participant = Participant(LocalSid, LocalIdentity, version: 1),
            ServerVersion = "1.14.1",
            // The protocol version this client speaks (18). livekit-server v1.14.1 itself reports types.CurrentProtocol = 20
            // and accepts 18; the fake keeps 18 so the tests describe the negotiated client protocol.
            ServerInfo = new ServerInfo { Version = "1.14.1", Protocol = 18 },
            PingInterval = pingInterval,
            PingTimeout = pingTimeout
        };
        join.OtherParticipants.AddRange(others);
        return join;
    }

    public static SignalResponse JoinMessage(int pingInterval = 0, int pingTimeout = 0, params ParticipantInfo[] others) =>
        new() { Join = Join(pingInterval, pingTimeout, others) };

    public static ParticipantInfo Participant(
        string sid,
        string identity,
        uint version = 1,
        ParticipantInfo.Types.Kind kind = ParticipantInfo.Types.Kind.Standard,
        ParticipantInfo.Types.State state = ParticipantInfo.Types.State.Active,
        string name = "",
        params TrackInfo[] tracks)
    {
        var info = new ParticipantInfo
        {
            Sid = sid,
            Identity = identity,
            Version = version,
            Kind = kind,
            State = state,
            Name = name,
            JoinedAtMs = 1764500000000
        };
        info.Tracks.AddRange(tracks);
        return info;
    }

    public static TrackInfo AudioTrack(string sid, TrackSource source = TrackSource.Microphone, Encryption.Types.Type encryption = Encryption.Types.Type.None) => new()
    {
        Sid = sid,
        Type = TrackType.Audio,
        Source = source,
        Name = "mic",
        MimeType = "audio/opus",
        Encryption = encryption
    };

    public static SignalResponse Update(params ParticipantInfo[] participants)
    {
        var update = new ParticipantUpdate();
        update.Participants.AddRange(participants);
        return new SignalResponse { Update = update };
    }
}
