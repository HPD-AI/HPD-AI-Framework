using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.RtpTransport;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;
using Xunit;

namespace HPD.Media.LiveKit.Tests;

/// <summary>A video track of several sizes: what the server is told, and what it says is watched.</summary>
public sealed class RoomVideoSizesTests
{
    private static readonly LiveKitVideoSize Quarter = new() { Width = 320, Height = 180, ScaleResolutionDownBy = 4, Bitrate = 150_000 };
    private static readonly LiveKitVideoSize Half = new() { Width = 640, Height = 360, ScaleResolutionDownBy = 2, Bitrate = 500_000 };
    private static readonly LiveKitVideoSize Full = new() { Width = 1280, Height = 720, Bitrate = 2_500_000 };

    private static LiveKitVideoSize[] Sizes(int count) => count switch
    {
        1 => [Full],
        2 => [Half with { ScaleResolutionDownBy = 2 }, Full],
        _ => [Quarter, Half, Full]
    };

    [Theory]
    [InlineData(1, "", "High:1280x720")]
    [InlineData(2, "q;h", "Low:640x360 Medium:1280x720")]
    [InlineData(3, "q;h;f", "Low:320x180 Medium:640x360 High:1280x720")]
    public async Task TheSizes_AreTheLayersTheServerIsTold_AndTheEncodingsOfTheOffer_InTheSameOrder(int count, string rids, string layers)
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(video: true);
        await harness.AnswerAsync(await harness.NextOfferAsync());

        Task<LiveKitLocalTrack> publishing = harness.Room.PublishTrackAsync(new LiveKitVideoTrackOptions { Cid = "pic", Sizes = Sizes(count) });
        AddTrackRequest add = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack)).AddTrack!;
        SessionDescription offer = await harness.NextOfferAsync();
        await harness.AnswerAsync(offer);
        await PublishedAsync(harness.Session, "pic", "TR_pic");
        LiveKitLocalTrack track = await publishing.WaitAsync(RoomHarness.Timeout);

        Assert.Equal((1280u, 720u), (add.Width, add.Height));
        Assert.Equal(layers, string.Join(' ', add.Layers.Select(layer => $"{layer.Quality}:{layer.Width}x{layer.Height}")));
        Assert.Single(add.SimulcastCodecs);
        Assert.Equal(count, track.Sender.EncodingCount);
        Assert.Equal(
            count == 3 ? [4.0, 2, 1] : count == 2 ? [2.0, 1] : [1.0],
            Enumerable.Range(0, count).Select(i => track.Sender.CurrentEncoding(i).ScaleResolutionDownBy ?? 1));
        Assert.All(Enumerable.Range(0, count), i => Assert.Null(track.Sender.CurrentEncoding(i).MaxBitrate));
        if (count == 1)
        {
            Assert.DoesNotContain("a=simulcast", offer.Sdp, StringComparison.Ordinal);
            Assert.DoesNotContain("a=rid", offer.Sdp, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("a=simulcast:send " + rids + "\r\n", offer.Sdp, StringComparison.Ordinal);
            Assert.Equal(rids.Split(';'), Enumerable.Range(0, count).Select(i => track.Sender.CurrentEncoding(i).Rid!));
        }
    }

    // For each number of sizes and each set of enabled qualities (bit 0 low, 1 medium, 2 high), the sizes that are sent. The server
    // takes LOW and MEDIUM of two sizes to be the first and the second, and HIGH to be the second too; of one size, everything.
    [Theory]
    [InlineData(1, "000:0 001:1 010:1 011:1 100:1 101:1 110:1 111:1")]
    [InlineData(2, "000:00 001:10 010:01 011:11 100:01 101:11 110:01 111:11")]
    [InlineData(3, "000:000 001:100 010:010 011:110 100:001 101:101 110:011 111:111")]
    public async Task EveryCombinationOfQualities_TurnsOnExactlyTheSizesTheServerMeans(int count, string table)
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(video: true);
        LiveKitLocalTrack track = await PublishAsync(harness, count);

        foreach (string row in table.Split(' '))
        {
            // Written high, medium, low.
            int mask = Convert.ToInt32(row[..3], 2);
            await SendAsync(harness, Update("TR_pic", Codec("vp8", mask)));

            Assert.Equal(row[4..], On(track));
            Assert.Equal(mask != 0, track.IsWatched);
        }
    }

    [Fact]
    public async Task EveryCodecEntryCounts_TheOldFieldOnlyWithoutOne_AndTheSameAgainChangesNothing()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(video: true);
        LiveKitLocalTrack track = await PublishAsync(harness, 3);

        await SendAsync(harness, Update("TR_pic", Codec("vp8", 0b001), Codec("h264", 0b100)));
        Assert.Equal("101", On(track));

        // The deprecated field says the first entry again: it is not read beside the entries.
        SubscribedQualityUpdate both = Update("TR_pic", Codec("vp8", 0b010));
        both.SubscribedQualities.AddRange(Codec("vp8", 0b111).Qualities);
        await SendAsync(harness, both);
        Assert.Equal("010", On(track));

        var old = new SubscribedQualityUpdate { TrackSid = "TR_pic" };
        old.SubscribedQualities.AddRange(Codec("vp8", 0b001).Qualities);
        await SendAsync(harness, old);
        await SendAsync(harness, old);
        Assert.Equal("100", On(track));
    }

    [Fact]
    public async Task AllOffAndOnAgain_IsSaidOnceEach_AndStaysThroughAnotherNegotiation()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(video: true);
        LiveKitLocalTrack track = await PublishAsync(harness, 3);

        await harness.Session.SendAsync(new SignalResponse { SubscribedQualityUpdate = Update("TR_pic", Codec("vp8", 0)) });
        LiveKitLocalTrackWatchedChangedEvent off = await harness.NextEventAsync<LiveKitLocalTrackWatchedChangedEvent>();
        Assert.Equal((false, "000"), (off.IsWatched, On(track)));
        await SendAsync(harness, Update("TR_pic", Codec("vp8", 0)));

        // Another track: a new offer and answer, after which nothing turned off is on.
        Task<LiveKitLocalTrack> second = harness.Room.PublishTrackAsync(new LiveKitTrackOptions { Cid = "voice" });
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack);
        await harness.AnswerAsync(await harness.NextOfferAsync());
        await harness.Session.SendAsync(new SignalResponse { TrackPublished = new TrackPublishedResponse { Cid = "voice", Track = new TrackInfo { Sid = "TR_voice", Type = TrackType.Audio } } });
        await second.WaitAsync(RoomHarness.Timeout);
        Assert.Equal("000", On(track));

        await harness.Session.SendAsync(new SignalResponse { SubscribedQualityUpdate = Update("TR_pic", Codec("vp8", 0b111)) });
        LiveKitLocalTrackWatchedChangedEvent on = await harness.NextEventAsync<LiveKitLocalTrackWatchedChangedEvent>();
        Assert.Equal((true, "111"), (on.IsWatched, On(track)));
    }

    // VP9 names VP8 as its backup. Asked for it, the connection publishes the same track once more, in the same sizes, and each
    // codec sends what is asked of it alone.
    [Fact]
    public async Task ABackup_IsPublishedOnlyWhenTheServerAsksForIt_AndEachCodecSendsWhatIsAskedOfIt()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(video: true, codecs: Vp9AndVp8);
        await harness.AnswerAsync(await harness.NextOfferAsync());
        Task<LiveKitLocalTrack> publishing = harness.Room.PublishTrackAsync(new LiveKitVideoTrackOptions { Cid = "pic", Sizes = Sizes(3), HasBackup = true });
        AddTrackRequest first = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack)).AddTrack!;
        Assert.Equal([("vp9", "pic"), ("vp8", "")], first.SimulcastCodecs.Select(static codec => (codec.Codec, codec.Cid)));
        await harness.AnswerAsync(await harness.NextOfferAsync());
        await PublishedAsync(harness.Session, "pic", "TR_pic");
        LiveKitLocalTrack track = await publishing.WaitAsync(RoomHarness.Timeout);
        await SendAsync(harness, Update("TR_pic", Codec("video/VP9", 0b011)));
        Assert.Null(track.Backup);
        Assert.Equal(("110", 1), (On(track), track.LargestWatchedEncoding));

        await harness.Session.SendAsync(new SignalResponse { SubscribedQualityUpdate = Update("TR_pic", Codec("video/VP9", 0b001), Codec("video/VP8", 0b111)) });
        AddTrackRequest second = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack)).AddTrack!;
        Assert.Equal(("pic-backup", "TR_pic", TrackType.Video, 1280u), (second.Cid, second.Sid, second.Type, second.Width));
        Assert.Equal([("vp8", "pic-backup")], second.SimulcastCodecs.Select(static codec => (codec.Codec, codec.Cid)));
        Assert.Equal(first.Layers.Select(static layer => layer.Width), second.Layers.Select(static layer => layer.Width));
        SessionDescription offer = await harness.NextOfferAsync();
        string section = offer.Sdp[offer.Sdp.LastIndexOf("m=video", StringComparison.Ordinal)..];
        Assert.Contains(" pic-backup\r\n", section, StringComparison.Ordinal);
        Assert.Contains("VP8/90000", section, StringComparison.Ordinal);
        Assert.DoesNotContain("VP9", section, StringComparison.Ordinal);
        Assert.Contains("a=simulcast:send q;h;f\r\n", section, StringComparison.Ordinal);
        Assert.Null(track.Backup);
        await harness.AnswerAsync(offer);
        Assert.Same(track, (await harness.NextEventAsync<LiveKitLocalTrackBackupStartedEvent>()).Track);
        Assert.Equal(("100", "111", 2), (On(track), On(track.Backup!.Sender), track.LargestWatchedEncoding));

        // The server moved every viewer: the first codec is off, and the track is watched still.
        await SendAsync(harness, Update("TR_pic", Codec("video/VP9", 0), Codec("video/VP8", 0b001)));
        Assert.Equal(("000", "100", true, 0), (On(track), On(track.Backup.Sender), track.IsWatched, track.LargestWatchedEncoding));
        await SendAsync(harness, Update("TR_pic", Codec("video/VP9", 0), Codec("video/VP8", 0)));
        Assert.Equal(("000", "000", false), (On(track), On(track.Backup.Sender), track.IsWatched));

        // Both sections end with the track.
        await harness.Room.UnpublishTrackAsync(track);
        Assert.Equal(2, (await harness.NextOfferAsync()).Sdp.Split("m=video 0 ").Length - 1);
    }

    [Theory]
    [InlineData(false, "", "vp9")]
    [InlineData(true, "video/VP9", "vp9")]
    [InlineData(true, "video/VP8", "vp8")]
    public async Task WithoutTheOption_OrWhereTheRoomTakesOneOfThem_NoBackupIsNamed(bool asked, string enabled, string only)
    {
        JoinResponse join = FakeRoom.Join();
        join.EnabledPublishCodecs.AddRange(enabled.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(static mime => new Codec { Mime = mime }));
        await using RoomHarness harness = await RoomHarness.StartAsync(join: join, video: true, codecs: Vp9AndVp8);
        _ = harness.Room.PublishTrackAsync(new LiveKitVideoTrackOptions { Cid = "pic", Sizes = Sizes(1), HasBackup = asked });

        AddTrackRequest add = (await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack)).AddTrack!;
        Assert.Equal(only, Assert.Single(add.SimulcastCodecs).Codec);
    }

    private static RtpCodecCapability[] Vp9AndVp8 { get; } =
        [RoomHarness.Vp8AndH264[0] with { MimeType = "video/VP9", SdpFmtpLine = "profile-id=0" }, RoomHarness.Vp8AndH264[0]];

    [Fact]
    public async Task AnAnswerThatTakesNoSimulcast_SendsItsOneSize_WhileAnythingIsAskedFor()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(video: true);
        await harness.AnswerAsync(await harness.NextOfferAsync());
        Task<LiveKitLocalTrack> publishing = harness.Room.PublishTrackAsync(new LiveKitVideoTrackOptions { Cid = "pic", Sizes = Sizes(3) });
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack);
        SessionDescription offer = await harness.NextOfferAsync();
        await harness.AnswerPlainAsync(offer);
        await PublishedAsync(harness.Session, "pic", "TR_pic");
        LiveKitLocalTrack track = await publishing.WaitAsync(RoomHarness.Timeout);

        // Only the lowest is asked for, and the one size there is stays on.
        await SendAsync(harness, Update("TR_pic", Codec("vp8", 0b001)));
        Assert.False(track.Sender.IsSuspended(new(2)));

        await SendAsync(harness, Update("TR_pic", Codec("vp8", 0)));
        Assert.True(track.Sender.IsSuspended(new(2)));
    }

    [Fact]
    public async Task QualitiesThatComeBeforeTheAnswer_AreAppliedAgainOnceItSaysWhatIsSent()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(video: true);
        await harness.AnswerAsync(await harness.NextOfferAsync());
        Task<LiveKitLocalTrack> publishing = harness.Room.PublishTrackAsync(new LiveKitVideoTrackOptions { Cid = "pic", Sizes = Sizes(3) });
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack);
        SessionDescription offer = await harness.NextOfferAsync();
        await PublishedAsync(harness.Session, "pic", "TR_pic");

        // Before the answer only the lowest is asked for; then the answer takes the largest alone.
        await SendAsync(harness, Update("TR_pic", Codec("vp8", 0b001)));
        await harness.AnswerPlainAsync(offer);
        LiveKitLocalTrack track = await publishing.WaitAsync(RoomHarness.Timeout);

        Assert.False(track.Sender.IsSuspended(new(2)));
    }

    [Fact]
    public async Task QualitiesOfATrackThatIsNotThere_AreIgnored()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(video: true);
        LiveKitLocalTrack track = await PublishAsync(harness, 3);

        await SendAsync(harness, Update("TR_gone", Codec("vp8", 0)));
        Assert.Equal(("111", true), (On(track), track.IsWatched));

        await harness.Room.UnpublishTrackAsync(track).WaitAsync(RoomHarness.Timeout);
        await SendAsync(harness, Update("TR_pic", Codec("vp8", 0)));
        Assert.True(track.IsWatched);
    }

    [Fact]
    public async Task ARejoin_AddsTheSameSizes_AndAssumesNothingTheServerTurnedOff()
    {
        await using RoomHarness harness = await RoomHarness.StartAsync(video: true);
        LiveKitLocalTrack track = await PublishAsync(harness, 3);
        await harness.Session.SendAsync(new SignalResponse { SubscribedQualityUpdate = Update("TR_pic", Codec("vp8", 0)) });
        await harness.NextEventAsync<LiveKitLocalTrackWatchedChangedEvent>(e => !e.IsWatched);

        await harness.Session.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Reconnect, Reason = DisconnectReason.StateMismatch, CanReconnect = true } });
        FakeSignalSession rejoin = await harness.NextSessionAsync();
        await harness.ReplaceSfuAsync();
        await rejoin.SendAsync(new SignalResponse { Join = FakeRoom.Join() });
        AddTrackRequest add = (await rejoin.NextAsync(SignalRequest.MessageOneofCase.AddTrack)).AddTrack!;
        SessionDescription offer = await harness.NextOfferAsync();
        await harness.AnswerAsync(offer);
        await PublishedAsync(rejoin, "pic", "TR_pic2");
        await harness.NextEventAsync<LiveKitLocalTrackRepublishedEvent>();

        Assert.Equal(3, add.Layers.Count);
        Assert.Contains("a=simulcast:send q;h;f\r\n", offer.Sdp, StringComparison.Ordinal);
        Assert.Equal(("111", true), (On(track), track.IsWatched));
    }

    private static Task PublishedAsync(FakeSignalSession session, string cid, string sid) =>
        session.SendAsync(new SignalResponse { TrackPublished = new TrackPublishedResponse { Cid = cid, Track = new TrackInfo { Sid = sid, Type = TrackType.Video } } });

    private static async Task<LiveKitLocalTrack> PublishAsync(RoomHarness harness, int count)
    {
        await harness.AnswerAsync(await harness.NextOfferAsync());
        Task<LiveKitLocalTrack> publishing = harness.Room.PublishTrackAsync(new LiveKitVideoTrackOptions { Cid = "pic", Sizes = Sizes(count) });
        await harness.Session.NextAsync(SignalRequest.MessageOneofCase.AddTrack);
        await harness.AnswerAsync(await harness.NextOfferAsync());
        await PublishedAsync(harness.Session, "pic", "TR_pic");
        return await publishing.WaitAsync(RoomHarness.Timeout);
    }

    // The signal is read in order: once a message sent after it is reported, it was applied.
    private static int marks;

    private static async Task SendAsync(RoomHarness harness, SubscribedQualityUpdate update)
    {
        string mark = "mark-" + Interlocked.Increment(ref marks).ToString(System.Globalization.CultureInfo.InvariantCulture);
        await harness.Session.SendAsync(new SignalResponse { SubscribedQualityUpdate = update });
        await harness.Session.SendAsync(new SignalResponse { RoomUpdate = new RoomUpdate { Room = new Room { Name = "room", Metadata = mark } } });
        await harness.NextEventAsync<LiveKitRoomUpdatedEvent>(e => e.Room.Metadata == mark);
    }

    private static string On(LiveKitLocalTrack track) => On(track.Sender);

    private static string On(RtpSender sender) =>
        string.Concat(Enumerable.Range(0, sender.EncodingCount).Select(i => sender.IsSuspended(new(i)) ? '0' : '1'));

    private static SubscribedCodec Codec(string name, int mask)
    {
        var codec = new SubscribedCodec { Codec = name };
        for (int quality = 0; quality < 3; quality++)
        {
            codec.Qualities.Add(new SubscribedQuality { Quality = (VideoQuality)quality, Enabled = (mask & (1 << quality)) != 0 });
        }

        return codec;
    }

    private static SubscribedQualityUpdate Update(string sid, params SubscribedCodec[] codecs)
    {
        var update = new SubscribedQualityUpdate { TrackSid = sid };
        update.SubscribedCodecs.AddRange(codecs);
        return update;
    }
}
