#nullable enable

using HPD.Audio.Primitives;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Media.Dtls.BouncyCastle.Tests;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;

namespace HPD.Calls.LiveKit.Tests;

// Several sizes of a published picture, and publishing it again (design V-S6 sections 3.3, 4.1 and 4.5).
public sealed partial class LiveKitVideoTests
{
    [Theory]
    [InlineData(1280, 720, false, 3, "320x180 640x360 1280x720")]
    [InlineData(720, 1280, false, 3, "180x320 360x640 720x1280")]
    [InlineData(640, 360, false, 3, "320x180 640x360")]
    [InlineData(320, 180, false, 3, "320x180")]
    [InlineData(1280, 720, true, 3, "640x360 1280x720")]
    [InlineData(1280, 720, false, 2, "640x360 1280x720")]
    [InlineData(1280, 720, false, 1, "1280x720")]
    public async Task APicture_IsPublishedInTheSizesOfItsFirstFrame(int width, int height, bool screen, int most, string expected)
    {
        await using CallsHarness harness = CallsHarness.Create(o => o with
        {
            Calls = o.Calls with
            {
                Video = new RtpVideoOptions
                {
                    Codecs = new FakeVideoCodecs(),
                    Send = new VideoSendOptions { MaxEncodings = most },
                    ScreenSend = new VideoSendOptions { MaxEncodings = most }
                }
            }
        });
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);

        Assert.True((screen ? bob.Screen : bob.Video).Outbound.TryWrite(Picture(5, width, height)));
        AddTrackRequest add = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!;

        Assert.Equal(expected, Layers(add));
        LiveKitLocalTrack track = await PublishedAsync(sfu, add.Cid);
        Assert.Equal(add.Layers.Count, track.Sender.EncodingCount);
    }

    [Fact]
    public async Task APictureNobodyWatches_SaysSo_AndIsSentAgainWhenSomebodyDoes()
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(5, 640, 360)));
        LiveKitLocalTrack track = await PublishedAsync(sfu, (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid);

        await sfu.SendAsync(Qualities(track.Sid, 0));
        await CallsHarness.EventuallyAsync(() => bob.Video.State.SendPause == VideoPause.NotWatched, "Nobody watching was not said.");
        Assert.True(track.Sender.IsSuspended(new(0)) && track.Sender.IsSuspended(new(1)));
        Assert.True(bob.Video.State.CanSend);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(6, 640, 360)));

        await sfu.SendAsync(Qualities(track.Sid, 0b111));
        await CallsHarness.EventuallyAsync(() => bob.Video.State.SendPause == VideoPause.None, "The picture stayed paused.");
        Assert.False(track.Sender.IsSuspended(new(0)) || track.Sender.IsSuspended(new(1)));
    }

    // A lone size is not marked for a keyframe by coming back, as one of several is.
    [Fact]
    public async Task ALonePictureThatIsWatchedAgain_StartsWithAKeyFrame()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(5, 320, 180)));
        LiveKitLocalTrack track = await PublishedAsync(sfu, (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid);
        long KeyFrames() => bob.Video.Statistics.Outbound.Encodings.Sum(encoding => encoding.KeyFrames);
        await CallsHarness.EventuallyAsync(() => KeyFrames() == 1, "No first keyframe.");

        await sfu.SendAsync(Qualities(track.Sid, 0));
        await CallsHarness.EventuallyAsync(() => bob.Video.State.SendPause == VideoPause.NotWatched, "Nobody watching was not said.");
        await sfu.SendAsync(Qualities(track.Sid, 0b111));
        await CallsHarness.EventuallyAsync(() => bob.Video.State.SendPause == VideoPause.None, "The picture stayed paused.");
        Assert.True(bob.Video.Outbound.TryWrite(Picture(6, 320, 180)));

        await CallsHarness.EventuallyAsync(() => KeyFrames() == 2, "The picture did not start again with a keyframe.");
    }

    [Theory]
    [InlineData(320, 180, 1280, 720, "320x180 640x360 1280x720")]
    [InlineData(1280, 720, 320, 180, "320x180")]
    public async Task AnOutgrownPicture_IsPublishedAgainOnce_AsANewTrack_WithThePictureThatIsHeld(
        int firstWidth, int firstHeight, int width, int height, string expected)
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(5, firstWidth, firstHeight)));
        string cid = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid;
        LiveKitLocalTrack before = await PublishedAsync(sfu, cid);
        string sid = before.Sid;

        // Written once: the publication made 2 s later has to take it from the one before.
        Assert.True(bob.Video.Outbound.TryWrite(Picture(8, width, height)));
        AddTrackRequest again = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video } add && add.Cid != cid)).AddTrack!;
        Assert.Equal(expected, Layers(again));

        // The viewers see one track end and another start: a new id, and only that one left.
        LiveKitLocalTrack after = await PublishedAsync(sfu, again.Cid);
        Assert.NotEqual(sid, after.Sid);
        await CallsHarness.EventuallyAsync(() => Pictures(sfu).Count == 1 && before.IsUnpublished, "The track published before stayed.");
        await using (SfuPicture receiving = await SfuPicture.ReceiveAsync(sfu, again.Cid, codecs))
        {
            await CallsHarness.EventuallyAsync(() => receiving.Received.Marks.Contains((byte)8), "The held picture did not go on.");
        }

        Assert.False(await sfu.ArrivesAsync(r => r.AddTrack is { Type: TrackType.Video } add && add.Cid != cid && add.Cid != again.Cid, TimeSpan.FromMilliseconds(200)));
        Assert.Equal(2, sfu.AddedTracks.Count(add => add.Type == TrackType.Video));
        await CallsHarness.EventuallyAsync(
            () => sfu.LastPermission?.TrackPermissions.Single().TrackSids.Contains(after.Sid) == true, "The new track was not permitted.");
        await bob.HangUpAsync();
        await CallsHarness.EventuallyAsync(() => sfu.Room.Membership.PublishedTracks.Count == 0, "Tracks stayed published.");
    }

    [Fact]
    public async Task ASourceThatIsBackWithinTwoSeconds_IsNotPublishedAgain()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(5, 1280, 720)));
        string cid = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid;
        await PublishedAsync(sfu, cid);

        Assert.True(bob.Video.Outbound.TryWrite(Picture(6, 320, 180)));
        Assert.True(bob.Video.Outbound.TryWrite(Picture(7, 1280, 720)));

        Assert.False(await sfu.ArrivesAsync(r => r.AddTrack is { Type: TrackType.Video } add && add.Cid != cid, TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task APictureOutgrownAroundARejoin_LeavesOneTrack()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(5, 320, 180)));
        await PublishedAsync(sfu, (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid);

        // The source outgrows it while the room is being joined again, which takes longer than the 2 s.
        await sfu.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Reconnect, Reason = DisconnectReason.StateMismatch, CanReconnect = true } });
        FakeSignalSession rejoin = await harness.Server.AcceptAsync(CallsHarness.Timeout);
        await using var replacement = new ScriptedSfu(rejoin) { Room = sfu.Room };
        replacement.Start();
        Assert.True(bob.Video.Outbound.TryWrite(Picture(8, 1280, 720)));
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        JoinResponse join = FakeRoom.Join(0, 0, Bob(1, Voice()));
        join.Participant = FakeRoom.Participant("PA_local2", FakeRoom.LocalIdentity);
        await rejoin.SendAsync(new SignalResponse { Join = join });

        await replacement.NextAsync(r => r.AddTrack is { Type: TrackType.Video } add && add.Layers.Count == 3);
        await CallsHarness.EventuallyAsync(
            () => Pictures(sfu) is [{ Info: not null } one] && one.Sender.EncodingCount == 3 && one.Sid == replacement.PublishedSids.GetValueOrDefault(one.Cid),
            "Not one track of the new size.");
    }

    [Fact]
    public async Task AHangUpWhileAPictureIsPublishedAgain_LeavesNoTrack()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(5, 320, 180)));
        string cid = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid;
        await PublishedAsync(sfu, cid);
        sfu.HoldPublishes = true;
        Assert.True(bob.Video.Outbound.TryWrite(Picture(8, 1280, 720)));
        await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video } add && add.Cid != cid);

        await bob.HangUpAsync().AsTask().WaitAsync(CallsHarness.Timeout);

        await CallsHarness.EventuallyAsync(() => sfu.Room.Membership.PublishedTracks.Count == 0, "A track stayed published.");
    }

    [Fact]
    public async Task ARejoin_AddsThePictureWithTheSameSizes_AndAssumesNothingTurnedOff()
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(5, 1280, 720)));
        AddTrackRequest first = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!;
        LiveKitLocalTrack track = await PublishedAsync(sfu, first.Cid);
        await sfu.SendAsync(Qualities(track.Sid, 0));
        await CallsHarness.EventuallyAsync(() => bob.Video.State.SendPause == VideoPause.NotWatched, "Nobody watching was not said.");

        await using ScriptedSfu replacement = await RejoinAsync(harness, sfu);

        AddTrackRequest again = (await replacement.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!;
        Assert.Equal((first.Cid, Layers(first)), (again.Cid, Layers(again)));
        await CallsHarness.EventuallyAsync(() => bob.Video.State.SendPause == VideoPause.None, "The pause was assumed to last.");
        await CallsHarness.EventuallyAsync(() => track.Sid == replacement.PublishedSids.GetValueOrDefault(first.Cid), "Not published again.");
        Assert.All(Enumerable.Range(0, 3), i => Assert.False(track.Sender.IsSuspended(new(i))));
    }

    // Writing a picture into a publication of three sizes, with the room's own code in the way: the pipeline and the sender are
    // measured in their own projects.
    [Fact]
    public async Task APictureWrittenIntoThreeSizes_AllocatesNothingOnItsWriter()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        await ConnectedAsync(harness);
        await using LiveKitRoomBroadcast everyone = await sfu.Room.OpenBroadcastAsync().WaitAsync(CallsHarness.Timeout);
        VideoFrame picture = Picture(5, 1280, 720);
        Assert.True(everyone.Video.Outbound.TryWrite(picture));
        LiveKitLocalTrack track = await PublishedAsync(sfu, (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid);
        Assert.Equal(3, track.Sender.EncodingCount);
        await CallsHarness.EventuallyAsync(() => everyone.Video.Statistics.Outbound.Encodings.Count == 3, "Not every size is sent.");

        // Rounds until one allocates nothing: the pools grow to what the writer and the encoder hold at once.
        long allocated = long.MaxValue;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int round = 0; round < 20 && allocated != 0; round++)
        {
            allocated = 0;
            for (int i = 0; i < 20; i++)
            {
                await timer.WaitForNextTickAsync();
                long before = GC.GetAllocatedBytesForCurrentThread();
                everyone.Video.Outbound.TryWrite(picture);
                allocated += GC.GetAllocatedBytesForCurrentThread() - before;
            }
        }

        Assert.Equal(0, allocated);
    }

    private static string Layers(AddTrackRequest add) => string.Join(' ', add.Layers.Select(layer => $"{layer.Width}x{layer.Height}"));

    private static List<LiveKitLocalTrack> Pictures(ScriptedSfu sfu) =>
        [.. sfu.Room.Membership.PublishedTracks.Where(track => track.Kind == LiveKitTrackType.Video)];

    private static async Task<LiveKitLocalTrack> PublishedAsync(ScriptedSfu sfu, string cid)
    {
        LiveKitLocalTrack? found = null;
        await CallsHarness.EventuallyAsync(
            () => (found = sfu.Room.Membership.PublishedTracks.FirstOrDefault(
                t => t.Cid == cid && t.Sid == sfu.PublishedSids.GetValueOrDefault(cid) && t.Transceiver.Negotiation is not null)) is not null,
            "The track was not published.");
        return found!;
    }

    private static SignalResponse Qualities(string sid, int mask)
    {
        var codec = new SubscribedCodec { Codec = "vp8" };
        for (int quality = 0; quality < 3; quality++)
        {
            codec.Qualities.Add(new SubscribedQuality { Quality = (VideoQuality)quality, Enabled = (mask & (1 << quality)) != 0 });
        }

        var update = new SubscribedQualityUpdate { TrackSid = sid };
        update.SubscribedCodecs.Add(codec);
        return new SignalResponse { SubscribedQualityUpdate = update };
    }
}
