#nullable enable

using HPD.Media.LiveKit.Protocol;

namespace HPD.Media.LiveKit.Tests;

internal static class SampleMessages
{
    /// <summary>A join response with many participants, tracks, maps and nested messages.</summary>
    public static JoinResponse LargeJoinResponse()
    {
        var response = new JoinResponse
        {
            Room = new Room { Sid = "RM_1", Name = "room", Metadata = new string('m', 300), CreationTimeMs = 1764500000999 },
            Participant = Participant(0),
            ServerVersion = "1.13.11",
            PingTimeout = 15,
            PingInterval = 5,
            SifTrailer = new byte[] { 1, 2, 3 },
        };

        for (int i = 1; i <= 20; i++)
        {
            response.OtherParticipants.Add(Participant(i));
        }

        response.IceServers.Add(new ICEServer { Urls = { "turn:turn.example.test:3478", "turns:turn.example.test:443?transport=tcp" }, Username = "u", Credential = "c" });
        return response;
    }

    public static ParticipantInfo Participant(int index) => new()
    {
        Sid = "PA_" + index,
        Identity = "participant-" + index + "-ü",
        State = ParticipantInfo.Types.State.Active,
        Kind = index % 2 == 0 ? ParticipantInfo.Types.Kind.Standard : ParticipantInfo.Types.Kind.Sip,
        Version = (uint)index,
        JoinedAtMs = 1764500000000 + index,
        Attributes = { ["index"] = index.ToString(System.Globalization.CultureInfo.InvariantCulture), ["emoji"] = "🙂" },
        Tracks =
        {
            new TrackInfo
            {
                Sid = "TR_" + index,
                Type = TrackType.Audio,
                Source = TrackSource.Microphone,
                MimeType = "audio/opus",
                AudioFeatures = { AudioTrackFeature.TfNoDtx, AudioTrackFeature.TfStereo },
            },
        },
    };
}
