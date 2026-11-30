#nullable enable

using System.Text.Json;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Generated;

namespace HPD.Media.LiveKit.Tests;

/// <summary>
/// The golden vectors in contracts/livekit/vectors were written by protobuf-es (the codec of
/// @livekit/protocol). Each vector's bytes decode with the generated code to the same proto3 JSON
/// protobuf-es wrote, with no skipped fields, and encode back to exactly the same bytes: both
/// codecs write fields in field-number order.
/// </summary>
public sealed class GoldenVectorTests
{
    public static TheoryData<string, string> Vectors()
    {
        var data = new TheoryData<string, string>();
        foreach (VectorFile file in VectorFile.LoadAll())
        {
            foreach (Vector vector in file.Vectors)
            {
                data.Add(file.Type, vector.Name);
            }
        }

        return data;
    }

    [Fact]
    public void VectorFiles_CoverEveryRootMessageOfDesignSection61()
    {
        string[] withVectors = VectorFile.LoadAll().Select(static file => file.Type).ToArray();
        string[] required =
        [
            "livekit.JoinRequest", "livekit.WrappedJoinRequest", "livekit.JoinResponse", "livekit.ReconnectResponse",
            "livekit.SessionDescription", "livekit.TrickleRequest", "livekit.AddTrackRequest", "livekit.TrackPublishedResponse",
            "livekit.TrackUnpublishedResponse", "livekit.MuteTrackRequest", "livekit.UpdateSubscription", "livekit.UpdateTrackSettings",
            "livekit.SubscriptionPermission", "livekit.SubscriptionPermissionUpdate", "livekit.SubscriptionResponse",
            "livekit.ParticipantUpdate", "livekit.SpeakersChanged", "livekit.ConnectionQualityUpdate", "livekit.RoomUpdate",
            "livekit.LeaveRequest", "livekit.Ping", "livekit.Pong", "livekit.RequestResponse", "livekit.TrackSubscribed",
            "livekit.MediaSectionsRequirement", "livekit.SyncState", "livekit.UpdateParticipantMetadata", "livekit.RoomMovedResponse",
            "livekit.SignalRequest", "livekit.SignalResponse", "livekit.DataPacket", "livekit.UserPacket", "livekit.SipDTMF",
            "livekit.ChatMessage", "livekit.Transcription", "livekit.ClientInfo", "livekit.ParticipantInfo", "livekit.TrackInfo",
            "livekit.Room", "livekit.ICEServer", "livekit.CreateRoomRequest", "livekit.DeleteRoomRequest", "livekit.DeleteRoomResponse",
            "livekit.ListRoomsRequest", "livekit.ListRoomsResponse", "livekit.ListParticipantsRequest", "livekit.ListParticipantsResponse",
            "livekit.RoomParticipantIdentity", "livekit.RemoveParticipantResponse", "livekit.UpdateParticipantRequest",
            "livekit.MuteRoomTrackRequest", "livekit.MuteRoomTrackResponse", "livekit.UpdateSubscriptionsRequest",
            "livekit.UpdateSubscriptionsResponse", "livekit.SendDataRequest", "livekit.SendDataResponse",
            "livekit.UpdateRoomMetadataRequest", "livekit.CreateSIPParticipantRequest", "livekit.SIPParticipantInfo",
            "livekit.TransferSIPParticipantRequest", "livekit.TransferSIPParticipantResponse",
        ];

        Assert.Empty(required.Except(withVectors, StringComparer.Ordinal));
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void Vector_DecodesToTheProtobufEsJson_AndEncodesToTheSameBytes(string type, string name)
    {
        Vector vector = VectorFile.Find(type, name);
        byte[] bytes = Convert.FromHexString(vector.Hex);

        ProtoJsonResult result = ProtoJson.Decode(type, bytes);

        if (vector.OmittedJsonKeys.Count == 0)
        {
            Assert.Equal(0, result.SkippedFields);
            JsonAssert.Equivalent(vector.Json, result.Json);
            Assert.Equal(vector.Hex, Convert.ToHexStringLower(result.Encoded));
            return;
        }

        // A field of a skipped type (messages.txt) is read as unknown and dropped; the rest is intact.
        Assert.Equal(vector.OmittedJsonKeys.Count, result.SkippedFields);
        JsonAssert.Equivalent(JsonAssert.WithoutKeys(vector.Json, vector.OmittedJsonKeys), result.Json);
        ProtoJsonResult again = ProtoJson.Decode(type, result.Encoded);
        Assert.Equal(0, again.SkippedFields);
        Assert.Equal(result.Json, again.Json);
        Assert.True(result.Encoded.Length < bytes.Length);
    }

    [Fact]
    public void BuiltJoinRequest_EncodesToTheVectorBytes()
    {
        var request = new JoinRequest
        {
            ClientInfo = DotnetClientInfo(),
            ConnectionSettings = new ConnectionSettings
            {
                AutoSubscribe = false,
                AdaptiveStream = false,
                SubscriberAllowPause = false,
                DisableIceLite = true,
            },
            Metadata = "агент 🤖 エージェント",
            ParticipantAttributes = { ["role"] = "agent", ["lang"] = "日本語" },
            AddTrackRequests = { AgentAddTrack() },
        };

        Assert.Equal(VectorFile.Find("livekit.JoinRequest", "agent join").Hex, Convert.ToHexStringLower(request.ToByteArray()));
    }

    [Fact]
    public void BuiltSignalRequest_WithInt64Oneof_EncodesToTheVectorBytes()
    {
        var request = new SignalRequest { Ping = 1764500000123 };
        Assert.Equal(VectorFile.Find("livekit.SignalRequest", "legacy ping").Hex, Convert.ToHexStringLower(request.ToByteArray()));

        // A oneof case holding its default value is still present and written.
        var zero = new SignalRequest { Ping = 0 };
        Assert.Equal(VectorFile.Find("livekit.SignalRequest", "legacy ping zero").Hex, Convert.ToHexStringLower(zero.ToByteArray()));
    }

    [Fact]
    public void BuiltDataPacket_WithDtmfAndMaximumSequence_EncodesToTheVectorBytes()
    {
        var packet = new DataPacket
        {
            ParticipantIdentity = "sip_+15550100",
            SipDtmf = new SipDTMF { Code = 11, Digit = "#" },
            Sequence = uint.MaxValue,
        };

        Assert.Equal(VectorFile.Find("livekit.DataPacket", "sip dtmf").Hex, Convert.ToHexStringLower(packet.ToByteArray()));
    }

    [Fact]
    public void BuiltCreateSipParticipantRequest_WithDurations_EncodesToTheVectorBytes()
    {
        var request = new CreateSIPParticipantRequest
        {
            SipCallTo = "100",
            RingingTimeout = new Protocol.WellKnownTypes.Duration { Seconds = 0, Nanos = -500_000_000 },
            MaxCallDuration = new Protocol.WellKnownTypes.Duration { Seconds = 1, Nanos = 1000 },
        };

        Vector vector = VectorFile.Find("livekit.CreateSIPParticipantRequest", "durations");
        Assert.Equal(vector.Hex, Convert.ToHexStringLower(request.ToByteArray()));
        Assert.Equal("-0.500s", vector.Json.GetProperty("ringingTimeout").GetString());
        Assert.Equal("1.000001s", vector.Json.GetProperty("maxCallDuration").GetString());
    }

    [Fact]
    public void DecodedJoinResponse_CarriesTheExpectedValues()
    {
        JoinResponse response = JoinResponse.Parse(Convert.FromHexString(VectorFile.Find("livekit.JoinResponse", "room with a SIP participant").Hex));

        Assert.Equal("support-room", response.Room!.Name);
        Assert.Equal("Raum für Gespräche 💬", response.Room.Metadata);
        Assert.Equal(1764500000999, response.Room.CreationTimeMs);
        Assert.Equal(ParticipantInfo.Types.Kind.Agent, response.Participant!.Kind);
        Assert.Equal("français", response.Participant.Attributes["langue"]);
        Assert.Equal([AudioTrackFeature.TfNoDtx, AudioTrackFeature.TfStereo], response.Participant.Tracks[0].AudioFeatures);
        Assert.Equal(ParticipantInfo.Types.Kind.Sip, Assert.Single(response.OtherParticipants).Kind);
        Assert.Equal(2, response.IceServers.Count);
        Assert.Equal("1764521600:agent", response.IceServers[1].Username);
        Assert.Equal(ClientConfigSetting.Disabled, response.ClientConfiguration!.ForceRelay);
        Assert.Equal(15, response.PingTimeout);
        Assert.Equal(5, response.PingInterval);
        Assert.Equal(new byte[] { 0x00, 0xff, 0x10, 0x80 }, response.SifTrailer.ToArray());
    }

    [Fact]
    public void DecodedVectors_KeepUnknownEnumValuesAndNegativeNumbers()
    {
        JoinRequest unknown = JoinRequest.Parse(Convert.FromHexString(VectorFile.Find("livekit.JoinRequest", "unknown enum values").Hex));
        Assert.Equal(99, (int)unknown.ClientInfo!.Sdk);
        Assert.Equal(-1, unknown.ClientInfo.Protocol);
        Assert.Equal(-7, (int)unknown.ReconnectReason);

        JoinResponse negative = JoinResponse.Parse(Convert.FromHexString(VectorFile.Find("livekit.JoinResponse", "negative ping values").Hex));
        Assert.Equal(-1, negative.PingTimeout);
        Assert.Equal(int.MinValue, negative.PingInterval);

        Ping ping = Ping.Parse(Convert.FromHexString(VectorFile.Find("livekit.Ping", "negative and extreme").Hex));
        Assert.Equal(-1, ping.Timestamp);
        Assert.Equal(long.MaxValue, ping.Rtt);

        DataPacket packet = DataPacket.Parse(Convert.FromHexString(VectorFile.Find("livekit.DataPacket", "user empty payload and topic").Hex));
        Assert.Equal(DataPacket.ValueOneofCase.User, packet.ValueCase);
        Assert.True(packet.User!.Payload.IsEmpty);
        Assert.Equal("", packet.User.Topic);
        Assert.Equal(0ul, packet.User.StartTime);
        Assert.Equal(ulong.MaxValue, packet.User.EndTime);
        Assert.Null(packet.User.Id);
    }

    [Fact]
    public void SessionDescription_MapsMidsToTrackIds()
    {
        SessionDescription answer = SessionDescription.Parse(Convert.FromHexString(VectorFile.Find("livekit.SessionDescription", "answer with mids").Hex));

        Assert.Equal("answer", answer.Type);
        Assert.Equal(2u, answer.Id);
        Assert.Equal(3, answer.MidToTrackId.Count);
        Assert.Equal("", answer.MidToTrackId["0"]);
        Assert.Equal("TR_sip0001", answer.MidToTrackId["1"]);
        Assert.Equal("TR_x", answer.MidToTrackId["audio"]);
    }

    private static ClientInfo DotnetClientInfo() => new()
    {
        Sdk = ClientInfo.Types.SDK.Dotnet,
        Version = "0.9.2",
        Protocol = 18,
        Os = "macOS",
        OsVersion = "26.3",
        DeviceModel = "arm64",
        ClientProtocol = 0,
    };

    private static AddTrackRequest AgentAddTrack() => new()
    {
        Cid = "agent-mic",
        Name = "agent-audio",
        Type = TrackType.Audio,
        Source = TrackSource.Microphone,
        DisableRed = true,
        Encryption = Encryption.Types.Type.None,
        Stream = "agent",
        AudioFeatures = { AudioTrackFeature.TfNoDtx, AudioTrackFeature.TfStereo },
    };

    internal sealed record Vector(string Name, string Hex, JsonElement Json, IReadOnlyList<string> OmittedJsonKeys);

    internal sealed record VectorFile(string Type, string Generator, IReadOnlyList<Vector> Vectors)
    {
        private static readonly Lazy<IReadOnlyList<VectorFile>> All = new(Load);

        public static IReadOnlyList<VectorFile> LoadAll() => All.Value;

        public static Vector Find(string type, string name) =>
            LoadAll().Single(file => file.Type == type).Vectors.Single(vector => vector.Name == name);

        private static IReadOnlyList<VectorFile> Load()
        {
            var files = new List<VectorFile>();
            foreach (string path in Directory.EnumerateFiles(RepositoryPaths.Vectors, "*.json").Order(StringComparer.Ordinal))
            {
                if (Path.GetFileName(path).StartsWith("schema-", StringComparison.Ordinal))
                {
                    continue;
                }

                using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
                JsonElement root = document.RootElement;
                var vectors = new List<Vector>();
                foreach (JsonElement vector in root.GetProperty("vectors").EnumerateArray())
                {
                    string[] omitted = vector.TryGetProperty("omittedJsonKeys", out JsonElement keys)
                        ? keys.EnumerateArray().Select(static key => key.GetString()!).ToArray()
                        : [];
                    vectors.Add(new Vector(vector.GetProperty("name").GetString()!, vector.GetProperty("hex").GetString()!, vector.GetProperty("json").Clone(), omitted));
                }

                files.Add(new VectorFile(root.GetProperty("type").GetString()!, root.GetProperty("generator").GetString()!, vectors));
            }

            return files;
        }
    }
}
