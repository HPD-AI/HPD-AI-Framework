#nullable enable

using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Media.Dtls.BouncyCastle.Tests;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;

namespace HPD.Calls.LiveKit.Tests;

// An ended picture, what the room asks of a published one, and its size while a bridge asks for less
// (design V-S8 sections 4.2 and 4.3).
public sealed partial class LiveKitVideoTests
{
    [Fact]
    public async Task AnEndedPicture_MutesItsTrack_AndTheNextWriteUnmutesIt()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(5, 640, 360)));
        LiveKitLocalTrack track = await PublishedAsync(sfu, (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid);

        bob.Video.EndPicture();
        MuteTrackRequest muted = (await sfu.NextAsync(r => r.Mute is { Muted: true })).Mute!;
        Assert.Equal(track.Sid, muted.Sid);
        Assert.True(track.Muted);

        // The server asking for nothing of a muted track is not said, or nothing would be written again.
        await sfu.SendAsync(Qualities(track.Sid, 0));
        await CallsHarness.EventuallyAsync(() => !track.IsWatched, "The sizes were not taken.");
        Assert.Equal(VideoPause.None, bob.Video.State.SendPause);

        Assert.True(bob.Video.Outbound.TryWrite(Picture(6, 640, 360)));
        MuteTrackRequest unmuted = (await sfu.NextAsync(r => r.Mute is { Muted: false })).Mute!;
        Assert.Equal(track.Sid, unmuted.Sid);
        await CallsHarness.EventuallyAsync(() => bob.Video.State.SendPause == VideoPause.NotWatched, "Nobody watching was not said.");
        Assert.False(track.Muted);
    }

    [Fact]
    public async Task APictureEndedWhileItIsPublished_IsMutedOnceItIs()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        sfu.HoldPublishes = true;
        Assert.True(bob.Video.Outbound.TryWrite(Picture(5, 640, 360)));
        string cid = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid;

        bob.Video.EndPicture();
        sfu.HoldPublishes = false;
        sfu.ReleasePublish(cid);

        LiveKitLocalTrack track = await PublishedAsync(sfu, cid);
        await sfu.NextAsync(r => r.Mute is { Muted: true });
        await CallsHarness.EventuallyAsync(() => track.Muted, "The track was not muted.");
    }

    [Fact]
    public async Task ARejoin_AddsAnEndedPictureMuted()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(5, 640, 360)));
        await PublishedAsync(sfu, (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid);
        bob.Video.EndPicture();
        await sfu.NextAsync(r => r.Mute is { Muted: true });

        await using ScriptedSfu replacement = await RejoinAsync(harness, sfu);

        AddTrackRequest again = (await replacement.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!;
        Assert.True(again.Muted);
    }

    [Fact]
    public async Task ThePeersRequest_IsTheLargestSizeWatched_AndNoLimitWhileThatIsTheLargestThereIs()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(5, 1280, 720)));
        LiveKitLocalTrack track = await PublishedAsync(sfu, (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid);
        Assert.Same(VideoReceiveRequest.Full, bob.Video.State.PeerRequest);

        foreach ((int mask, int width, int height) in new[] { (0b001, 320, 180), (0b011, 640, 360), (0b010, 640, 360) })
        {
            await sfu.SendAsync(Qualities(track.Sid, mask));
            var expected = new VideoReceiveRequest { MaxWidth = width, MaxHeight = height };
            await CallsHarness.EventuallyAsync(() => bob.Video.State.PeerRequest == expected, $"Not {width}x{height} for {mask}.");
            Assert.Equal(VideoPause.None, bob.Video.State.SendPause);
        }

        await sfu.SendAsync(Qualities(track.Sid, 0b100));
        await CallsHarness.EventuallyAsync(() => bob.Video.State.PeerRequest == VideoReceiveRequest.Full, "The largest is no limit.");

        await sfu.SendAsync(Qualities(track.Sid, 0b001));
        await CallsHarness.EventuallyAsync(() => bob.Video.State.PeerRequest != VideoReceiveRequest.Full, "No limit again.");
        await sfu.SendAsync(Qualities(track.Sid, 0));
        await CallsHarness.EventuallyAsync(
            () => bob.Video.State is { SendPause: VideoPause.NotWatched } state && state.PeerRequest == VideoReceiveRequest.Full,
            "Nobody watching, with no limit, was not said.");
    }

    [Fact]
    public async Task ASourceABridgeAsksForLess_IsNotPublishedAgain_AndItsSizesStayWhatTheyWereDeclared()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(5, 1280, 720)));
        string cid = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid;
        LiveKitLocalTrack track = await PublishedAsync(sfu, cid);
        await CallsHarness.EventuallyAsync(() => bob.Video.Statistics.Outbound.Encodings.Count == 3, "Not every size is sent.");

        using CallBridgeLeg leg = CallBridgeLeg.TryClaim(bob)!;
        leg.SetReducesSource(bob.Video, true);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(6, 320, 180)));

        // The smallest size is still 320 wide, now of a source that is no larger.
        await CallsHarness.EventuallyAsync(
            () => track.Sender.CurrentEncoding(0).ScaleResolutionDownBy is null or <= 1.01, "The sizes were not kept.");

        // Longer than the two seconds after which an outgrown picture is published again.
        Assert.False(await sfu.ArrivesAsync(
            r => r.AddTrack is { Type: TrackType.Video } add && add.Cid != cid, TimeSpan.FromSeconds(3)));

        // Full again: the declared sizes, of the full source.
        leg.SetReducesSource(bob.Video, false);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(7, 1280, 720)));
        await CallsHarness.EventuallyAsync(
            () => track.Sender.CurrentEncoding(0).ScaleResolutionDownBy is > 3.9 and < 4.1, "The sizes did not come back.");
        Assert.False(await sfu.ArrivesAsync(
            r => r.AddTrack is { Type: TrackType.Video } add && add.Cid != cid, TimeSpan.FromSeconds(3)));
    }
}
