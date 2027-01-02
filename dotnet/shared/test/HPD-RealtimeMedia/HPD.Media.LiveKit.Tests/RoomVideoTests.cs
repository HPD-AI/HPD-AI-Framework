#nullable enable

using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;

namespace HPD.Media.LiveKit.Tests;

/// <summary>
/// Video in the room (design V-S6 section 4.1): what is declared when publishing, the sections and subscriptions of remote
/// cameras and screen shares, and every setting of <c>UpdateTrackSettings</c>.
/// </summary>
public sealed class RoomVideoTests
{
    [Fact]
    public async Task VideoTrackInfo_CarriesTheRoomsSizeLayersAndCodecs_AndAudioOnlySubscriptionsLeaveItAlone()
    {
        var camera = new TrackInfo
        {
            Sid = "TR_cam",
            Type = TrackType.Video,
            Source = TrackSource.Camera,
            Name = "camera",
            Width = 1280,
            Height = 720,
            MimeType = "video/vp8",
            Mid = "7",
            Stream = "bob|TR_cam"
        };
        camera.Layers.Add(new VideoLayer { Quality = VideoQuality.Low, Width = 320, Height = 180, Bitrate = 150_000 });
        camera.Layers.Add(new VideoLayer { Quality = VideoQuality.High, Width = 1280, Height = 720, Bitrate = 2_500_000 });
        camera.Codecs.Add(new SimulcastCodecInfo { MimeType = "video/vp8", Cid = "cid-vp8" });
        camera.Codecs.Add(new SimulcastCodecInfo { MimeType = "video/h264", Cid = "cid-h264" });
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: [FakeRoom.AudioTrack("TR_mic"), camera]));

        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = Everything with { Video = null } }, join, video: true);
        Assert.Equal(["TR_mic"], (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription)).Subscription!.TrackSids);

        LiveKitParticipantInfo bob = Assert.Single(harness.Room.Participants);
        LiveKitTrackInfo video = Assert.Single(bob.Tracks, t => t.Sid == "TR_cam");
        Assert.Equal(LiveKitTrackType.Video, video.Type);
        Assert.Equal(1280, video.Width);
        Assert.Equal(720, video.Height);
        Assert.Equal(
            [
                new LiveKitVideoLayer(LiveKitVideoQuality.Low, 320, 180, 150_000),
                new LiveKitVideoLayer(LiveKitVideoQuality.High, 1280, 720, 2_500_000)
            ],
            video.Layers);
        Assert.Equal([new LiveKitTrackCodec("video/vp8", "cid-vp8"), new LiveKitTrackCodec("video/h264", "cid-h264")], video.Codecs);

        // The audio track has no video data.
        LiveKitTrackInfo audio = Assert.Single(bob.Tracks, t => t.Sid == "TR_mic");
        Assert.Equal(0, audio.Width);
        Assert.Equal(0, audio.Height);
        Assert.Empty(audio.Layers);
        Assert.Empty(audio.Codecs);
        Assert.DoesNotContain(harness.Room.RemoteTracks, t => t.TrackSid == "TR_cam");
    }

    [Fact]
    public void TrackInfoMapping_KeepsTheLayerValues_AndClampsWhatDoesNotFitAnInt()
    {
        var info = new TrackInfo { Sid = "TR_x", Type = TrackType.Video, Width = uint.MaxValue, Height = 1 };
        info.Layers.Add(new VideoLayer { Quality = VideoQuality.Off, Width = 2, Height = 3, Bitrate = uint.MaxValue });

        LiveKitTrackInfo mapped = LiveKitModelMapping.ToTrackInfo(info);

        Assert.Equal(int.MaxValue, mapped.Width);
        Assert.Equal(1, mapped.Height);
        Assert.Equal(new LiveKitVideoLayer(LiveKitVideoQuality.Off, 2, 3, int.MaxValue), Assert.Single(mapped.Layers));
        Assert.Empty(mapped.Codecs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Join_AsksTheServerToPausePicturesOnASmallLink_OnlyWithVideo(bool video)
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(video: video);

        ConnectionSettings settings = harness.Session.Join.ConnectionSettings!;
        Assert.False(settings.AutoSubscribe);
        Assert.Equal(video ? true : null, settings.SubscriberAllowPause);
    }

    [Fact]
    public async Task Join_WithVideoSubscriptionsAndNoVideoCodecs_IsRefused()
    {
        ArgumentException refused = await Assert.ThrowsAsync<ArgumentException>(() => LiveKitRoomConnection.ConnectAsync(new LiveKitRoomOptions
        {
            Url = new Uri("ws://127.0.0.1:1"),
            Token = "test.token.value",
            PeerConnection = RoomHarness.PeerOptions(),
            Subscriptions = Everything
        }));
        Assert.Contains("video codecs", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MediaSectionsRequirement_AddsVideoReceiveSections()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(video: true);
        await harness.AnswerAsync(await harness.NextOfferAsync());

        await harness.Session.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement { NumAudios = 1, NumVideos = 2 } });
        SessionDescription offer = await harness.NextOfferAsync();

        Assert.Equal((2, 0), RoomHarness.Sections(offer.Sdp, "audio"));
        Assert.Equal((2, 0), RoomHarness.Sections(offer.Sdp, "video"));
        Assert.All(RoomHarness.Directions(offer.Sdp).Where(pair => pair.Key != "0"), pair => Assert.Equal(SdpMediaDirection.RecvOnly, pair.Value));
    }

    [Fact]
    public async Task CameraAndScreen_AreSubscribed_StartDisabled_AndAreFoundByMidToTrackId()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: [Camera("TR_cam"), Screen("TR_screen")]));
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = Everything }, join, video: true);

        UpdateSubscription subscription = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription)).Subscription!;
        Assert.True(subscription.Subscribe);
        Assert.Equal(["TR_cam", "TR_screen"], subscription.TrackSids.Order());
        foreach (string expected in new[] { "TR_cam", "TR_screen" })
        {
            UpdateTrackSettings settings = await NextSettingsAsync(harness);
            Assert.Equal(expected, Assert.Single(settings.TrackSids));
            Assert.True(settings.Disabled);
        }

        await AnswerWithVideoAsync(harness, new() { ["1"] = "TR_cam", ["2"] = "TR_screen" });
        var found = new Dictionary<string, LiveKitRemoteTrack>();
        for (int i = 0; i < 2; i++)
        {
            LiveKitRemoteTrack track = (await harness.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>()).Track;
            found[track.TrackSid] = track;
        }

        Assert.Equal(("1", LiveKitTrackType.Video), (found["TR_cam"].Mid, found["TR_cam"].Kind));
        Assert.Equal(("2", LiveKitTrackSource.ScreenShare), (found["TR_screen"].Mid, found["TR_screen"].Info.Source));
    }

    [Fact]
    public async Task TwoCameraTracksOfOneParticipant_AreBothTaken_AndASectionReusedForAnotherTrackReplacesTheFirst()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: [Camera("TR_one"), Camera("TR_two")]));
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = Everything }, join, video: true);
        Assert.Equal(["TR_one", "TR_two"], (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription)).Subscription!.TrackSids.Order());
        await AnswerWithVideoAsync(harness, new() { ["1"] = "TR_one", ["2"] = "TR_two" });
        await harness.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>();
        await harness.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>();
        Assert.Equal(2, harness.Room.RemoteTracks.Count);

        // The second is unpublished and a third takes its section: the msid still names the old one, mid_to_track_id does not.
        await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_b", "bob", version: 2, tracks: [Camera("TR_one"), Camera("TR_three")])));
        Assert.Equal("TR_two", (await harness.NextEventAsync<LiveKitRemoteTrackUnsubscribedEvent>()).Track.TrackSid);
        await harness.Session.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement() });
        await harness.AnswerAsync(await harness.NextOfferAsync(), new Dictionary<string, string> { ["1"] = "TR_one", ["2"] = "TR_three" });

        LiveKitRemoteTrack third = (await harness.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>()).Track;
        Assert.Equal(("TR_three", "2"), (third.TrackSid, third.Mid));
        Assert.Equal(["TR_one", "TR_three"], harness.Room.RemoteTracks.Select(t => t.TrackSid).Order());
    }

    [Fact]
    public async Task FirstPerSource_TakesOneCameraAndOneScreen()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: [Camera("TR_one"), Camera("TR_two"), Screen("TR_screen")]));
        var first = new LiveKitTrackSubscription { Participants = _ => true, Selection = LiveKitTrackSelection.FirstPerSource };
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = new() { Video = first } }, join, video: true);

        Assert.Equal(["TR_one", "TR_screen"], (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription)).Subscription!.TrackSids.Order());
    }

    [Fact]
    public async Task EncryptedVideo_IsRefused_AndNotSubscribed()
    {
        TrackInfo secret = Camera("TR_secret");
        secret.Encryption = Encryption.Types.Type.Gcm;
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: [secret]));
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = Everything }, join, video: true);

        LiveKitTrackRefusedEvent refused = await harness.NextEventAsync<LiveKitTrackRefusedEvent>();
        Assert.Equal(("TR_secret", LiveKitTrackRefusal.Encrypted), (refused.Track.Sid, refused.Refusal));
        Assert.False(await harness.Session.ArrivesAsync(SignalRequest.MessageOneofCase.Subscription, Quiet));
    }

    [Fact]
    public async Task MuteAndUnmute_OfASubscribedVideo_AreReported_AndTheTrackStays()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: [Camera("TR_cam")]));
        await using RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = Everything }, join, video: true);
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription);
        await AnswerWithVideoAsync(harness, new() { ["1"] = "TR_cam" });
        await harness.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>();

        foreach ((uint version, bool muted) in new[] { (2u, true), (3u, false) })
        {
            TrackInfo camera = Camera("TR_cam");
            camera.Muted = muted;
            await harness.Session.SendAsync(FakeRoom.Update(FakeRoom.Participant("PA_b", "bob", version: version, tracks: [camera])));

            LiveKitRemoteTrack track = (await harness.NextEventAsync<LiveKitRemoteTrackMutedEvent>()).Track;
            Assert.Equal(muted, track.Info.Muted);
            Assert.Equal(muted, Assert.Single(harness.Room.RemoteTracks).Info.Muted);
        }
    }

    [Fact]
    public async Task StreamStateUpdate_IsReported()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(join: FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: [Camera("TR_cam")])), video: true);
        var update = new StreamStateUpdate();
        update.StreamStates.Add(new StreamStateInfo { ParticipantSid = "PA_b", TrackSid = "TR_cam", State = StreamState.Paused });
        update.StreamStates.Add(new StreamStateInfo { ParticipantSid = "PA_b", TrackSid = "TR_other", State = StreamState.Active });

        await harness.Session.SendAsync(new SignalResponse { StreamStateUpdate = update });

        Assert.Equal(new LiveKitTrackStreamStateChangedEvent("bob", "TR_cam", true), await harness.NextEventAsync<LiveKitTrackStreamStateChangedEvent>());
        Assert.Equal(new LiveKitTrackStreamStateChangedEvent("bob", "TR_other", false), await harness.NextEventAsync<LiveKitTrackStreamStateChangedEvent>());
    }

    // ---- UpdateTrackSettings (design section 4.1: every field, in every state) ----

    // The server reads an unset quality as LOW, which is the message's default.
    private const int Unset = 0;
    private const int High = 2;

    public static TheoryData<string, LiveKitTrackSettings, bool, int, uint, uint, uint> Settings() => new()
    {
        // name, what is asked: disabled, quality, width, height, frame rate (the track is 1280 x 640)
        { "no limit", new(), false, High, 0, 0, 0 },
        { "width only", new() { MaxWidth = 640 }, false, Unset, 640, 320, 0 },
        { "height only", new() { MaxHeight = 180 }, false, Unset, 360, 180, 0 },
        { "both", new() { MaxWidth = 300, MaxHeight = 200 }, false, Unset, 300, 200, 0 },
        { "frame rate", new() { MaxFrameRate = 14.5 }, false, High, 0, 0, 15 },
        { "paused with limits", new() { Disabled = true, MaxWidth = 640 }, true, Unset, 640, 320, 0 }
    };

    [Theory]
    [MemberData(nameof(Settings))]
    public async Task TrackSettings_AreSentWhole(string name, LiveKitTrackSettings asked, bool disabled, int quality, uint width, uint height, uint frameRate)
    {
        (RoomHarness harness, SteppedTimeProvider time) = await SubscribedAsync();
        await using RoomHarness owned = harness;
        time.Advance(TimeSpan.FromSeconds(1));

        // A first wish that differs from every row, so that the row's own is a change.
        await harness.Room.SetTrackSettingsAsync("TR_cam", new LiveKitTrackSettings { MaxWidth = 100, MaxHeight = 100 });
        await NextSettingsAsync(harness);
        time.Advance(TimeSpan.FromSeconds(1));
        await harness.Room.SetTrackSettingsAsync("TR_cam", asked);

        UpdateTrackSettings sent = await NextSettingsAsync(harness);
        Assert.Equal("TR_cam", Assert.Single(sent.TrackSids));
        Assert.True(
            (sent.Disabled, (int)sent.Quality, sent.Width, sent.Height, sent.Fps, sent.Priority) == (disabled, quality, width, height, frameRate, 0u),
            $"{name}: disabled {sent.Disabled}, quality {sent.Quality}, {sent.Width}x{sent.Height}, {sent.Fps} fps");
    }

    [Fact]
    public async Task TrackSettings_AreSentAtMostEvery100Ms_AndTheNewestWins()
    {
        (RoomHarness harness, SteppedTimeProvider time) = await SubscribedAsync();
        await using RoomHarness owned = harness;
        time.Advance(TimeSpan.FromSeconds(1));
        await harness.Room.SetTrackSettingsAsync("TR_cam", new LiveKitTrackSettings { MaxWidth = 100 });
        Assert.Equal(100u, (await NextSettingsAsync(harness)).Width);

        time.Advance(TimeSpan.FromMilliseconds(40));
        await harness.Room.SetTrackSettingsAsync("TR_cam", new LiveKitTrackSettings { MaxWidth = 200 });
        await harness.Room.SetTrackSettingsAsync("TR_cam", new LiveKitTrackSettings { MaxWidth = 300 });
        time.Advance(TimeSpan.FromMilliseconds(59));
        Assert.False(await harness.Session.ArrivesAsync(SignalRequest.MessageOneofCase.TrackSetting, Quiet), "Sent within 100 ms.");

        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(300u, (await NextSettingsAsync(harness)).Width);

        // The same wish again says nothing.
        time.Advance(TimeSpan.FromSeconds(1));
        await harness.Room.SetTrackSettingsAsync("TR_cam", new LiveKitTrackSettings { MaxWidth = 300 });
        Assert.False(await harness.Session.ArrivesAsync(SignalRequest.MessageOneofCase.TrackSetting, Quiet), "Sent unchanged settings.");
    }

    [Fact]
    public async Task TrackSettings_AreSentAgain_AfterAResume()
    {
        (RoomHarness harness, SteppedTimeProvider time) = await SubscribedAsync();
        await using RoomHarness owned = harness;
        time.Advance(TimeSpan.FromSeconds(1));
        await harness.Room.SetTrackSettingsAsync("TR_cam", new LiveKitTrackSettings { MaxWidth = 640 });
        await NextSettingsAsync(harness);

        harness.Session.Abort();
        FakeSignalSession resumed = await harness.NextSessionAsync();
        await resumed.SendAsync(new SignalResponse { Reconnect = new ReconnectResponse() });
        SyncState sync = (await resumed.NextAsync(SignalRequest.MessageOneofCase.SyncState)).SyncState!;
        Assert.Contains("TR_cam", sync.Subscription!.TrackSids);
        await harness.AnswerAsync(await harness.NextOfferAsync(), new Dictionary<string, string> { ["1"] = "TR_cam" });

        UpdateTrackSettings again = (await resumed.NextAsync(SignalRequest.MessageOneofCase.TrackSetting)).TrackSetting!;
        Assert.Equal((false, 640u, 320u), (again.Disabled, again.Width, again.Height));
    }

    [Fact]
    public async Task ASubscriptionThatFailedAndIsAskedAgain_StartsDisabled()
    {
        (RoomHarness harness, SteppedTimeProvider time) = await SubscribedAsync();
        await using RoomHarness owned = harness;
        time.Advance(TimeSpan.FromSeconds(1));
        await harness.Room.SetTrackSettingsAsync("TR_cam", new LiveKitTrackSettings { MaxWidth = 640 });
        Assert.False((await NextSettingsAsync(harness)).Disabled);

        await harness.Session.SendAsync(new SignalResponse { SubscriptionResponse = new SubscriptionResponse { TrackSid = "TR_cam", Err = SubscriptionError.SeCodecUnsupported } });
        await harness.NextEventAsync<LiveKitSubscriptionFailedEvent>();
        await harness.Room.RefreshSubscriptionsAsync();

        UpdateTrackSettings again = await NextSettingsAsync(harness);
        Assert.Equal((true, 0u), (again.Disabled, again.Width));
    }

    [Fact]
    public async Task TrackSettings_OfAudio_AreRefused_AndAnUnknownTrackIsIgnored()
    {
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: [FakeRoom.AudioTrack("TR_mic")]));
        await using RoomHarness harness = await RoomHarness.StartAsync(join: join, video: true);

        await Assert.ThrowsAsync<ArgumentException>(() => harness.Room.SetTrackSettingsAsync("TR_mic", new LiveKitTrackSettings()));
        await Assert.ThrowsAsync<ArgumentException>(() => harness.Room.SetTrackSettingsAsync("TR_mic", new LiveKitTrackSettings { MaxWidth = 0 }));
        await harness.Room.SetTrackSettingsAsync("TR_gone", new LiveKitTrackSettings());
        Assert.False(await harness.Session.ArrivesAsync(SignalRequest.MessageOneofCase.TrackSetting, Quiet));
    }

    // ---- publishing ----

    [Theory]
    [InlineData(LiveKitTrackSource.Camera)]
    [InlineData(LiveKitTrackSource.ScreenShare)]
    public async Task PublishingVideo_DeclaresOneSizeAndOneCodec_AndOffersThatCodecOnly(LiveKitTrackSource source)
    {
        TrackSource declared = source == LiveKitTrackSource.Camera ? TrackSource.Camera : TrackSource.ScreenShare;
        await using RoomHarness harness = await RoomHarness.StartAsync(video: true);
        await harness.AnswerAsync(await harness.NextOfferAsync());

        Task<LiveKitLocalTrack> publishing = harness.Room.PublishTrackAsync(new LiveKitVideoTrackOptions
        {
            Cid = "pic", Name = "hpd:bob", Source = source, StreamId = "voice",
            Sizes = [new LiveKitVideoSize { Width = 640, Height = 360, Bitrate = 500_000 }]
        });

        AddTrackRequest add = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack)).AddTrack!;
        Assert.Equal(("pic", TrackType.Video, declared, "voice"), (add.Cid, add.Type, add.Source, add.Stream));
        Assert.Equal((640u, 360u), (add.Width, add.Height));
        VideoLayer layer = Assert.Single(add.Layers);
        Assert.Equal((VideoQuality.High, 640u, 360u, 500_000u), (layer.Quality, layer.Width, layer.Height, layer.Bitrate));
        SimulcastCodec codec = Assert.Single(add.SimulcastCodecs);
        Assert.Equal(("vp8", "pic"), (codec.Codec, codec.Cid));
        Assert.Empty(add.AudioFeatures);
        Assert.False(add.DisableRed);

        SessionDescription offer = await harness.NextOfferAsync();
        Assert.Contains("a=msid:voice pic", offer.Sdp, StringComparison.Ordinal);
        Assert.Contains("VP8/90000", offer.Sdp, StringComparison.Ordinal);
        Assert.DoesNotContain("H264", offer.Sdp, StringComparison.Ordinal);
        await harness.AnswerAsync(offer);
        await harness.Session.SendAsync(new SignalResponse { TrackPublished = new TrackPublishedResponse { Cid = "pic", Track = new TrackInfo { Sid = "TR_pic", Type = TrackType.Video, Source = declared } } });

        Assert.Equal(LiveKitTrackType.Video, (await publishing.WaitAsync(RoomHarness.Timeout)).Kind);
    }

    // The first codec in the track's order that the room takes, and that the server can take in one stream for each size.
    [Theory]
    [InlineData("1.14.1", "", "av1", true)]
    [InlineData("1.14.1", "video/VP8,video/vp9", "vp9", true)]
    [InlineData("1.14.1", "video/VP8", "vp8", false)]
    [InlineData("1.14.1", "video/H265", "av1", true)]
    [InlineData("1.13.6", "", "vp8", false)]
    [InlineData("", "", "vp8", false)]
    public async Task PublishingVideo_TakesTheFirstCodecOfTheTrack_ThatTheRoomTakes(string version, string enabled, string expected, bool apart)
    {
        RtpCodecCapability vp8 = RoomHarness.Vp8AndH264[0];
        RtpCodecCapability vp9 = vp8 with { MimeType = "video/VP9", SdpFmtpLine = "profile-id=0" };
        RtpCodecCapability av1 = vp8 with { MimeType = "video/AV1" };
        JoinResponse join = FakeRoom.Join();
        join.ServerVersion = version;
        join.ServerInfo!.Version = version;
        join.EnabledPublishCodecs.AddRange(enabled.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(static mime => new Codec { Mime = mime }));
        await using RoomHarness harness = await RoomHarness.StartAsync(
            o => o with { PeerConnection = o.PeerConnection with { Codecs = o.PeerConnection.Codecs with { Video = [vp8, vp9, av1] } } }, join, video: true);

        _ = harness.Room.PublishTrackAsync(new LiveKitVideoTrackOptions
        {
            Cid = "pic", Name = "screen", Source = LiveKitTrackSource.ScreenShare, Codecs = [av1, vp9, vp8],
            Sizes = [new LiveKitVideoSize { Width = 640, Height = 360 }]
        });

        SimulcastCodec codec = Assert.Single((await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack)).AddTrack!.SimulcastCodecs);
        Assert.Equal((expected, apart ? VideoLayer.Types.Mode.OneSpatialLayerPerStream : VideoLayer.Types.Mode.Unused), (codec.Codec, codec.VideoLayerMode));
    }

    [Theory]
    [InlineData("1.13.7", true)]
    [InlineData("1.14.0-rc1", true)]
    [InlineData("2.0.0+build", true)]
    [InlineData("1.13.6", false)]
    [InlineData("1.9.12", false)]
    [InlineData("latest", false)]
    [InlineData(null, false)]
    public void OnlyANewServer_TakesSizesApart(string? version, bool expected) => Assert.Equal(expected, LiveKitRoomEngine.TakesSizesApart(version));

    [Fact]
    public async Task APublishedPicture_IsInThePermissionsWhenThePublishCompletes_AndInTheSyncStateOfAResume()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(video: true);
        await harness.AnswerAsync(await harness.NextOfferAsync());

        // The grant names the track before there is one: it is sent whole, without it.
        await harness.Room.SetSubscriptionPermissionsAsync(new LiveKitSubscriptionPermissions(false, [new LiveKitTrackPermission("bob", false, ["pic"])]));
        SubscriptionPermission before = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.SubscriptionPermission)).SubscriptionPermission!;
        Assert.Empty(Assert.Single(before.TrackPermissions).TrackSids);

        Task<LiveKitLocalTrack> publishing = harness.Room.PublishTrackAsync(new LiveKitVideoTrackOptions { Cid = "pic", Sizes = [new LiveKitVideoSize { Width = 640, Height = 360 }] });
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack);
        await harness.AnswerAsync(await harness.NextOfferAsync());
        Assert.False(publishing.IsCompleted);
        await harness.Session.SendAsync(new SignalResponse { TrackPublished = new TrackPublishedResponse { Cid = "pic", Track = new TrackInfo { Sid = "TR_pic", Type = TrackType.Video } } });
        await publishing.WaitAsync(RoomHarness.Timeout);

        SubscriptionPermission after = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.SubscriptionPermission)).SubscriptionPermission!;
        Assert.Equal(["TR_pic"], Assert.Single(after.TrackPermissions).TrackSids);

        harness.Session.Abort();
        FakeSignalSession resumed = await harness.NextSessionAsync();
        await resumed.SendAsync(new SignalResponse { Reconnect = new ReconnectResponse() });
        SyncState sync = (await resumed.NextAsync(SignalRequest.MessageOneofCase.SyncState)).SyncState!;
        TrackPublishedResponse listed = Assert.Single(sync.PublishTracks);
        Assert.Equal(("pic", "TR_pic", TrackType.Video), (listed.Cid, listed.Track!.Sid, listed.Track.Type));
    }

    [Fact]
    public async Task PublishingAudioWithAStream_DeclaresTheStream()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync();
        await harness.AnswerAsync(await harness.NextOfferAsync());

        _ = harness.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "mic", StreamId = "voice" });

        Assert.Equal("voice", (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack)).AddTrack!.Stream);
    }

    [Fact]
    public async Task VideoTrackOptions_AreChecked()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(video: true);
        var size = new LiveKitVideoSize { Width = 640, Height = 360 };
        var picture = new LiveKitVideoTrackOptions { Sizes = [size] };

        foreach (LiveKitTrackOptions wrong in new LiveKitTrackOptions[]
        {
            picture with { Sizes = [size with { Width = 0 }] }, picture with { Sizes = [size with { Height = 9000 }] },
            picture with { Sizes = [size with { Bitrate = 0 }] }, picture with { Sizes = [size with { ScaleResolutionDownBy = 0.5 }] },
            picture with { Sizes = [] }, picture with { Sizes = [size, size] },
            picture with { Sizes = [size, size with { Width = 320 }] },
            picture with { Sizes = [size with { Width = 160 }, size with { Width = 320 }, size, size with { Width = 1280 }] },
            picture with { Stereo = true },
            picture with { Dtx = false }, picture with { Source = LiveKitTrackSource.Microphone },
            new LiveKitTrackOptions { Source = LiveKitTrackSource.Camera }
        })
        {
            await Assert.ThrowsAnyAsync<ArgumentException>(() => harness.Room.PublishTrackAsync(wrong));
        }
    }

    private static readonly TimeSpan Quiet = TimeSpan.FromMilliseconds(300);

    private static LiveKitSubscriptions Everything { get; } = new()
    {
        Audio = new() { Participants = _ => true },
        Video = new() { Participants = _ => true }
    };

    private static TrackInfo Camera(string sid) => new()
    {
        Sid = sid, Type = TrackType.Video, Source = TrackSource.Camera, Name = "camera", MimeType = "video/vp8", Width = 1280, Height = 640
    };

    private static TrackInfo Screen(string sid)
    {
        TrackInfo track = Camera(sid);
        track.Source = TrackSource.ScreenShare;
        return track;
    }

    private static async Task<UpdateTrackSettings> NextSettingsAsync(RoomHarness harness) =>
        (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.TrackSetting)).TrackSetting!;

    // Answers the first offer, then adds the server's two video sections and answers with their tracks.
    private static async Task AnswerWithVideoAsync(RoomHarness harness, Dictionary<string, string> midToTrack)
    {
        await harness.AnswerAsync(await harness.NextOfferAsync());
        await harness.Session.SendAsync(new SignalResponse { MediaSectionsRequirement = new MediaSectionsRequirement { NumVideos = 2 } });
        await harness.AnswerAsync(await harness.NextOfferAsync(), midToTrack);
    }

    /// <summary>Joins with bob's camera subscribed on m-line 1, on a stepped clock.</summary>
    private static async Task<(RoomHarness Harness, SteppedTimeProvider Time)> SubscribedAsync()
    {
        var time = new SteppedTimeProvider();
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: [Camera("TR_cam")]));
        RoomHarness harness = await RoomHarness.StartAsync(o => o with { Subscriptions = Everything, TimeProvider = time }, join, video: true);
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.Subscription);
        Assert.True((await NextSettingsAsync(harness)).Disabled);
        await AnswerWithVideoAsync(harness, new() { ["1"] = "TR_cam" });
        await harness.NextEventAsync<LiveKitRemoteTrackSubscribedEvent>();
        return (harness, time);
    }
}
