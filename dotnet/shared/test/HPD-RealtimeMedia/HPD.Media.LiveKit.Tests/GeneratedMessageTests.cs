#nullable enable

using System.Buffers;
using HPD.Media.LiveKit.Protocol;

namespace HPD.Media.LiveKit.Tests;

/// <summary>Proto3 semantics of the generated classes: presence, oneofs, repeated fields, maps and merging.</summary>
public sealed class GeneratedMessageTests
{
    [Fact]
    public void NewMessage_HasNonNullDefaults()
    {
        var request = new JoinRequest();

        Assert.Null(request.ClientInfo);
        Assert.Equal("", request.Metadata);
        Assert.Empty(request.ParticipantAttributes);
        Assert.Empty(request.AddTrackRequests);
        Assert.False(request.Reconnect);
        Assert.Equal(ReconnectReason.RrUnknown, request.ReconnectReason);
        Assert.True(new UserPacket().Payload.IsEmpty);
        Assert.Null(new UserPacket().Topic);
    }

    [Fact]
    public void ImplicitDefaults_AreNotWritten()
    {
        var packet = new UserPacket { Payload = ReadOnlyMemory<byte>.Empty, Nonce = Array.Empty<byte>() };
        Assert.Empty(packet.ToByteArray());

        var info = new ClientInfo { Sdk = ClientInfo.Types.SDK.Unknown, Version = "", Protocol = 0 };
        Assert.Empty(info.ToByteArray());
    }

    [Fact]
    public void EmptyBytesAndStrings_WithPresence_AreWrittenAndReadAsPresent()
    {
        // UserPacket.topic is 'optional string': "" is present, null is absent.
        var present = new UserPacket { Topic = "" };
        Assert.Equal("2200", Convert.ToHexStringLower(present.ToByteArray()));
        Assert.Equal("", UserPacket.Parse(present.ToByteArray()).Topic);
        Assert.Null(UserPacket.Parse([]).Topic);

        // A oneof case holding empty bytes is present; implicit empty bytes are absent.
        var dataPacket = new DataPacket { User = new UserPacket() };
        Assert.Equal("1200", Convert.ToHexStringLower(dataPacket.ToByteArray()));
        DataPacket parsed = DataPacket.Parse(dataPacket.ToByteArray());
        Assert.Equal(DataPacket.ValueOneofCase.User, parsed.ValueCase);
        Assert.True(parsed.User!.Payload.IsEmpty);

        var optionalZero = new ConnectionSettings { SubscriberAllowPause = false };
        Assert.Equal("1800", Convert.ToHexStringLower(optionalZero.ToByteArray()));
        Assert.False(ConnectionSettings.Parse(optionalZero.ToByteArray()).SubscriberAllowPause);
        Assert.Null(ConnectionSettings.Parse([]).SubscriberAllowPause);
    }

    [Fact]
    public void EmptySubMessage_IsPresent()
    {
        var request = new JoinRequest { ClientInfo = new ClientInfo() };
        Assert.Equal("0a00", Convert.ToHexStringLower(request.ToByteArray()));
        Assert.NotNull(JoinRequest.Parse(request.ToByteArray()).ClientInfo);
    }

    [Fact]
    public void Oneof_SettingACaseReplacesTheOther_AndNullClearsOnlyItsOwnCase()
    {
        var request = new SignalRequest { Offer = new SessionDescription { Type = "offer" } };
        Assert.Equal(SignalRequest.MessageOneofCase.Offer, request.MessageCase);

        request.Ping = 5;
        Assert.Equal(SignalRequest.MessageOneofCase.Ping, request.MessageCase);
        Assert.Null(request.Offer);
        Assert.Equal(5, request.Ping);

        request.Offer = null;
        Assert.Equal(SignalRequest.MessageOneofCase.Ping, request.MessageCase);

        request.Ping = null;
        Assert.Equal(SignalRequest.MessageOneofCase.None, request.MessageCase);
        Assert.Empty(request.ToByteArray());

        request.Leave = new LeaveRequest();
        request.ClearMessage();
        Assert.Equal(SignalRequest.MessageOneofCase.None, request.MessageCase);
        Assert.Null(request.Leave);
    }

    [Fact]
    public void Oneof_OnRead_TheLastCaseWins_AndTheSameMessageCaseMerges()
    {
        string offer = Convert.ToHexStringLower(new SignalRequest { Offer = new SessionDescription { Type = "offer" } }.ToByteArray());
        string offerSdp = Convert.ToHexStringLower(new SignalRequest { Offer = new SessionDescription { Sdp = "v=0" } }.ToByteArray());
        string ping = Convert.ToHexStringLower(new SignalRequest { Ping = 7 }.ToByteArray());

        SignalRequest merged = SignalRequest.Parse(Convert.FromHexString(offer + offerSdp));
        Assert.Equal("offer", merged.Offer!.Type);
        Assert.Equal("v=0", merged.Offer.Sdp);

        SignalRequest replaced = SignalRequest.Parse(Convert.FromHexString(offer + ping));
        Assert.Equal(SignalRequest.MessageOneofCase.Ping, replaced.MessageCase);
        Assert.Equal(7, replaced.Ping);

        SignalRequest back = SignalRequest.Parse(Convert.FromHexString(ping + offer));
        Assert.Equal(SignalRequest.MessageOneofCase.Offer, back.MessageCase);
        Assert.Null(back.Ping);
    }

    [Fact]
    public void SingularMessageField_RepeatedOnTheWire_Merges_AndScalarsTakeTheLastValue()
    {
        string first = Convert.ToHexStringLower(new JoinRequest { ClientInfo = new ClientInfo { Sdk = ClientInfo.Types.SDK.Dotnet, Os = "linux" }, Metadata = "a" }.ToByteArray());
        string second = Convert.ToHexStringLower(new JoinRequest { ClientInfo = new ClientInfo { Version = "1.0", Os = "macOS" }, Metadata = "b" }.ToByteArray());

        JoinRequest merged = JoinRequest.Parse(Convert.FromHexString(first + second));

        Assert.Equal(ClientInfo.Types.SDK.Dotnet, merged.ClientInfo!.Sdk);
        Assert.Equal("1.0", merged.ClientInfo.Version);
        Assert.Equal("macOS", merged.ClientInfo.Os);
        Assert.Equal("b", merged.Metadata);
    }

    [Fact]
    public void RepeatedScalars_AreWrittenPacked_AndReadPackedOrUnpacked()
    {
        var request = new AddTrackRequest { AudioFeatures = { AudioTrackFeature.TfNoDtx, AudioTrackFeature.TfStereo } };
        Assert.Equal("8a01020100", Convert.ToHexStringLower(request.ToByteArray()));

        // Field 17 as two unpacked varints, then a packed run: all three append.
        AddTrackRequest mixed = AddTrackRequest.Parse(Convert.FromHexString("8801 01 8801 00 8a01 01 02".Replace(" ", "")));
        Assert.Equal([AudioTrackFeature.TfNoDtx, AudioTrackFeature.TfStereo, AudioTrackFeature.TfAutoGainControl], mixed.AudioFeatures);
        Assert.Equal(0, mixed.UnknownFieldCount);

        // An empty packed run is valid and adds nothing.
        Assert.Empty(AddTrackRequest.Parse(Convert.FromHexString("8a0100")).AudioFeatures);
    }

    [Fact]
    public void RepeatedNegativeEnums_AreTenBytesEachInThePackedRun()
    {
        var request = new AddTrackRequest { AudioFeatures = { (AudioTrackFeature)(-1) } };
        byte[] bytes = request.ToByteArray();
        Assert.Equal("8a010a" + "ffffffffffffffffff01", Convert.ToHexStringLower(bytes));
        Assert.Equal(-1, (int)AddTrackRequest.Parse(bytes).AudioFeatures[0]);
    }

    [Fact]
    public void RepeatedStringsAndMessages_KeepOrderAndEmptyElements()
    {
        var request = new UpdateSubscription { TrackSids = { "a", "", "c" }, ParticipantTracks = { new ParticipantTracks(), new ParticipantTracks { ParticipantSid = "p" } } };
        UpdateSubscription parsed = UpdateSubscription.Parse(request.ToByteArray());

        Assert.Equal(["a", "", "c"], parsed.TrackSids);
        Assert.Equal(2, parsed.ParticipantTracks.Count);
        Assert.Equal("", parsed.ParticipantTracks[0].ParticipantSid);
        Assert.Equal("p", parsed.ParticipantTracks[1].ParticipantSid);
    }

    [Fact]
    public void Map_EntriesWriteKeyAndValueEvenWhenDefault()
    {
        var description = new SessionDescription { MidToTrackId = { [""] = "" } };
        Assert.Equal("2204 0a00 1200".Replace(" ", ""), Convert.ToHexStringLower(description.ToByteArray()));
    }

    [Fact]
    public void Map_OnRead_DuplicateKeysTakeTheLastValue_AndMissingPartsAreDefaults()
    {
        // entry {key "a", value "1"}, entry {key "a", value "2"}, entry {value "x"} (no key), entry {key "k"} (no value),
        // entry {key "u", 3: 9 (unknown), value "v"}.
        string hex = "2206 0a0161 120131" + "2206 0a0161 120132" + "2203 120178" + "2203 0a016b" + "2208 0a0175 1809 120176";
        var reader = new ProtoReader(Convert.FromHexString(hex.Replace(" ", "")));
        SessionDescription parsed = SessionDescription.ReadFrom(ref reader);

        Assert.Equal("2", parsed.MidToTrackId["a"]);
        Assert.Equal("x", parsed.MidToTrackId[""]);
        Assert.Equal("", parsed.MidToTrackId["k"]);
        Assert.Equal("v", parsed.MidToTrackId["u"]);
        Assert.Equal(4, parsed.MidToTrackId.Count);
        Assert.Equal(1, parsed.UnknownFieldCount);
        Assert.Equal(1, reader.SkippedFieldCount);
    }

    [Fact]
    public void Map_WithMessageValues_DefaultsAMissingValueToAnEmptyMessage()
    {
        // DataTrackSubscriberHandles.sub_handles is map<uint32, PublishedDataTrack>: entry {key 7} without a value.
        DataTrackSubscriberHandles handles = DataTrackSubscriberHandles.Parse(Convert.FromHexString("0a020807"));
        Assert.NotNull(handles.SubHandles[7]);

        var built = new DataTrackSubscriberHandles { SubHandles = { [1] = new DataTrackSubscriberHandles.Types.PublishedDataTrack() } };
        Assert.Equal("0a0408011200", Convert.ToHexStringLower(built.ToByteArray()));
    }

    [Fact]
    public void Collections_RejectNull()
    {
        var request = new JoinRequest();
        Assert.Throws<ArgumentNullException>(() => request.AddTrackRequests = null!);
        Assert.Throws<ArgumentNullException>(() => request.ParticipantAttributes = null!);
        Assert.Throws<ArgumentNullException>(() => request.Metadata = null!);

        request.AddTrackRequests = [new AddTrackRequest { Cid = "x" }];
        Assert.Single(JoinRequest.Parse(request.ToByteArray()).AddTrackRequests);
    }

    [Fact]
    public void FloatNegativeZero_IsWritten_AndPositiveZeroIsNot()
    {
        Assert.Empty(new SpeakerInfo { Level = 0f }.ToByteArray());
        Assert.Equal("1500000080", Convert.ToHexStringLower(new SpeakerInfo { Level = -0f }.ToByteArray()));
    }

    [Fact]
    public void WriteTo_BufferWriter_MatchesToByteArray()
    {
        JoinResponse response = SampleMessages.LargeJoinResponse();
        var output = new ArrayBufferWriter<byte>();
        response.WriteTo(output);
        Assert.Equal(response.ToByteArray(), output.WrittenSpan.ToArray());
        Assert.Equal(response.ToByteArray(), JoinResponse.Parse(output.WrittenSpan).ToByteArray());
    }

    [Fact]
    public void EnumNames_FollowTheCSharpConventions()
    {
        Assert.Equal(1, (int)SIPTransport.Udp);
        Assert.Equal(0, (int)SIPTransport.Auto);
        Assert.Equal(2, (int)LeaveRequest.Types.Action.Reconnect);
        Assert.Equal(15, (int)ClientInfo.Types.SDK.Dotnet);
        Assert.Equal(1, (int)WrappedJoinRequest.Types.Compression.Gzip);
    }
}
