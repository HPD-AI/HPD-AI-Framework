#nullable enable

using System.Text.Json;
using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls.Rtp;
using HPD.Media.Dtls.BouncyCastle.Tests;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;
using HPD.Media.WebRTC;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;

namespace HPD.Calls.LiveKit.Tests;

/// <summary>
/// Camera and screen on LiveKit calls (design V-S6 section 4.2), against the scripted SFU: real peer connections and video
/// pipelines on both sides, with a fake codec.
/// </summary>
public sealed partial class LiveKitVideoTests
{
    [Fact]
    public async Task WithoutVideoOptions_NothingOfVideoIsSubscribed_PublishedOrGranted()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice(), Camera("TR_vcam"))));
        LiveKitCall bob = await ConnectedAsync(harness);

        Assert.Equal(CallMediaKinds.Audio, bob.Media);
        Assert.False(bob.Video.Outbound.TryWrite(Picture(1)));
        Assert.False(bob.Video.State.CanReceive);
        Assert.Equal(["TR_bob"], sfu.Subscriptions.SelectMany(s => s.TrackSids));
        Assert.Equal(["microphone"], PublishSources(sfu));
        Assert.Equal([bob.Cid], bob.Cids);
        Assert.Equal("", Assert.Single(sfu.AddedTracks).Stream);
    }

    [Fact]
    public async Task CameraAndScreen_OfTheParticipant_ArriveOnTheCall_OnceRead()
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice(), Camera("TR_vcam"), Screen("TR_vscreen"))));
        LiveKitCall bob = await ConnectedAsync(harness);

        Assert.Equal(CallMediaKinds.Audio | CallMediaKinds.Video, bob.Media);
        Assert.Equal(["microphone", "camera", "screen_share", "screen_share_audio"], PublishSources(sfu));
        await CallsHarness.EventuallyAsync(() => bob.Video.State.CanReceive && bob.Screen.State.CanReceive, "The call cannot receive.");
        await using SfuPicture camera = await SfuPicture.SendAsync(sfu, "TR_vcam", codecs, mark: 3);
        await using SfuPicture screen = await SfuPicture.SendAsync(sfu, "TR_vscreen", codecs, mark: 7);

        // Unread video is asked for disabled: the SFU would send nothing.
        Assert.All(Settings(sfu), settings => Assert.True(settings.Disabled));

        await using var seenCamera = new Reader(bob.Video);
        await using var seenScreen = new Reader(bob.Screen);
        await CallsHarness.EventuallyAsync(() => seenCamera.Count >= 3 && seenScreen.Count >= 3, "The pictures did not arrive.");

        Assert.Equal((byte)3, seenCamera.Mark);
        Assert.Equal((byte)7, seenScreen.Mark);
        foreach (string sid in new[] { "TR_vcam", "TR_vscreen" })
        {
            UpdateTrackSettings last = Settings(sfu, sid).Last();
            Assert.Equal((false, 2), (last.Disabled, (int)last.Quality));
        }

        // Voice and picture have capture times on one line.
        await CallsHarness.EventuallyAsync(() => seenCamera.CaptureTime is not null, "The camera has no capture time.");
    }

    [Fact]
    public async Task ReceiveRequest_AndPause_GoToTheServerAsTrackSettings()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice(), Camera("TR_vcam"))));
        LiveKitCall bob = await ConnectedAsync(harness);
        await using var reader = new Reader(bob.Video);
        await sfu.NextAsync(r => r.TrackSetting is { Disabled: false });

        bob.Video.ReceiveRequest = new VideoReceiveRequest { MaxWidth = 640 };
        UpdateTrackSettings narrow = (await sfu.NextAsync(r => r.TrackSetting is { Width: 640 })).TrackSetting!;
        Assert.Equal((360u, false), (narrow.Height, narrow.Disabled));

        bob.Video.ReceiveRequest = new VideoReceiveRequest { IsPaused = true };
        await CallsHarness.EventuallyAsync(() => Settings(sfu).Last() is { Disabled: true, Width: 0 }, "The pause was not sent.");

        bob.Video.ReceiveRequest = new VideoReceiveRequest { MaxFrameRate = 10 };
        await CallsHarness.EventuallyAsync(() => Settings(sfu).Last() is { Disabled: false, Fps: 10 }, "The frame rate was not sent.");
    }

    [Fact]
    public async Task APictureNoLongerRead_IsAskedForDisabled()
    {
        await using CallsHarness harness = CallsHarness.Create(o => o with
        {
            Calls = o.Calls with { Video = new RtpVideoOptions { Codecs = new FakeVideoCodecs(), UnreadTimeout = TimeSpan.FromMilliseconds(200) } }
        });
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice(), Camera("TR_vcam"))));
        LiveKitCall bob = await ConnectedAsync(harness);
        await using (new Reader(bob.Video))
        {
            await sfu.NextAsync(r => r.TrackSetting is { Disabled: false });
        }

        UpdateTrackSettings unread = (await sfu.NextAsync(r => r.TrackSetting is { Disabled: true })).TrackSetting!;
        Assert.Equal(["TR_vcam"], unread.TrackSids);
    }

    [Fact]
    public async Task APicture_IsPublishedWithItsFirstFrame_AndNotBefore_WithTheVoicesStream()
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        Assert.True(bob.Video.State.CanSend);
        Assert.True(bob.Screen.State.CanSend);
        Assert.Single(sfu.AddedTracks);

        Assert.True(bob.Video.Outbound.TryWrite(Picture(5, 640, 360)));
        AddTrackRequest camera = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!;
        Assert.Equal(TrackSource.Camera, camera.Source);
        Assert.Equal((640u, 360u), (camera.Width, camera.Height));
        Assert.Equal("hpd:bob", camera.Name);
        Assert.Equal(bob.Cid, camera.Stream);
        Assert.Equal(bob.Cid, sfu.AddedTracks.First().Stream);

        await using SfuPicture heard = await SfuPicture.ReceiveAsync(sfu, camera.Cid, codecs);
        await WriteUntilAsync(bob.Video, 5, () => heard.Received.Marks.Contains((byte)5));

        // In three rates, which the server can leave out for a viewer on a weak path.
        LiveKitLocalTrack published = sfu.Room.Membership.PublishedTracks.Single(track => track.Cid == camera.Cid);
        Assert.All(published.Transceiver.Sender.GetParameters().Encodings, static encoding => Assert.Equal("L1T3", encoding.ScalabilityMode));

        // The participant may subscribe the picture: the permissions list it beside the voice.
        await CallsHarness.EventuallyAsync(
            () => sfu.LastPermission?.TrackPermissions.Single().TrackSids.Contains(sfu.PublishedSids[camera.Cid]) == true,
            "The camera was not permitted.");
        Assert.Contains(sfu.PublishedSids[bob.Cid], sfu.LastPermission!.TrackPermissions.Single().TrackSids);
        Assert.False(sfu.LastPermission.AllParticipants);

        // The screen is its own track and its own stream.
        Assert.True(bob.Screen.Outbound.TryWrite(Picture(6)));
        AddTrackRequest screen = (await sfu.NextAsync(r => r.AddTrack is { Source: TrackSource.ScreenShare })).AddTrack!;
        Assert.NotEqual(bob.Cid, screen.Stream);
        Assert.Equal(3, sfu.AddedTracks.Count());

        await bob.HangUpAsync();
        await CallsHarness.EventuallyAsync(() => sfu.Room.Membership.PublishedTracks.Count == 0, "Tracks stayed published.");
    }

    [Fact]
    public async Task APictureTheServerTakesBack_StopsBeingSent_AndTheCallGoesOn()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        Assert.True(bob.Video.Outbound.TryWrite(Picture(5)));
        string cid = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid;
        await CallsHarness.EventuallyAsync(
            () => sfu.Room.Membership.PublishedTracks.Any(t => t.Cid == cid && t.Sid == sfu.PublishedSids.GetValueOrDefault(cid)), "Not published.");

        await sfu.SendAsync(new SignalResponse { TrackUnpublished = new TrackUnpublishedResponse { TrackSid = sfu.PublishedSids[cid] } });

        await CallsHarness.EventuallyAsync(() => !bob.Video.State.CanSend, "The camera can still be sent.");
        Assert.False(bob.Video.Outbound.TryWrite(Picture(6)));
        Assert.True(bob.Screen.State.CanSend);
        Assert.Equal(CallState.Connected, bob.State);
        Assert.Null(bob.End);
    }

    [Fact]
    public void WhatEachPictureAndEachLookGoThrough_AllocatesNothing()
    {
        var time = new SteppedTimeProvider();
        var hold = default(LiveKitReceiveHold);
        var sink = new RtpVideoChannel.LargeEnough(new TakingSink(), 16);
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 32, Height = 32 };
        var picture = new OwnedVideoFrame
        {
            Frame = VideoFrame.CreateContiguous(format, new byte[format.ByteLength]),
            Lease = new NoLease()
        };
        Run(1);
        long before = GC.GetAllocatedBytesForCurrentThread();
        Run(1000);
        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);

        void Run(int times)
        {
            for (int i = 0; i < times; i++)
            {
                sink.TryWrite(picture);
                hold.Observe(true, false, true, i, time.GetTimestamp(), time);
            }
        }
    }

    [Fact]
    public async Task Mute_StopsReceiving_UntilUnmuted()
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice(), Camera("TR_vcam"))));
        LiveKitCall bob = await ConnectedAsync(harness);
        await using var reader = new Reader(bob.Video);
        await using SfuPicture camera = await SfuPicture.SendAsync(sfu, "TR_vcam", codecs, mark: 3);
        await CallsHarness.EventuallyAsync(() => reader.Count >= 1, "No picture.");

        TrackInfo muted = Camera("TR_vcam");
        muted.Muted = true;
        await sfu.UpdateAsync(Bob(2, Voice(), muted));
        await CallsHarness.EventuallyAsync(() => !bob.Video.State.CanReceive, "A muted camera can be received.");

        await sfu.UpdateAsync(Bob(3, Voice(), Camera("TR_vcam")));
        await CallsHarness.EventuallyAsync(() => bob.Video.State.CanReceive, "The unmuted camera cannot be received.");
        int before = reader.Count;
        camera.RequestKeyFrame();
        await CallsHarness.EventuallyAsync(() => reader.Count >= before + 2, "No picture after the unmute.");
    }

    [Fact]
    public async Task TheFirstCameraTrackCounts_AndTheNextTakesOverWhenItIsUnpublished_OnTheSameSection()
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice(), Camera("TR_vone"), Camera("TR_vtwo"))));
        LiveKitCall bob = await ConnectedAsync(harness);
        await using var reader = new Reader(bob.Video);
        SfuPicture first = await SfuPicture.SendAsync(sfu, "TR_vone", codecs, mark: 1);
        await CallsHarness.EventuallyAsync(() => reader.Count >= 1, "No picture.");
        Assert.DoesNotContain(sfu.Subscriptions, s => s.TrackSids.Contains("TR_vtwo"));
        await first.DisposeAsync();

        await sfu.UpdateAsync(Bob(2, Voice(), Camera("TR_vtwo")));
        await sfu.NextAsync(r => r.Subscription is { Subscribe: true } subscription && subscription.TrackSids.Contains("TR_vtwo"));
        await using SfuPicture second = await SfuPicture.SendAsync(sfu, "TR_vtwo", codecs, mark: 2);
        await CallsHarness.EventuallyAsync(() => reader.Mark == 2, "The second camera did not arrive.");
    }

    [Theory]
    [InlineData(8, false)]
    [InlineData(15, false)]
    [InlineData(16, true)]
    public async Task PicturesUnder16By16_AreDropped(int side, bool delivered)
    {
        var codecs = new FakeVideoCodecs();
        var theirs = new FakeVideoCodecs { ShownSide = side };
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice(), Camera("TR_vcam"))));
        LiveKitCall bob = await ConnectedAsync(harness);
        await using var reader = new Reader(bob.Video);
        await using SfuPicture camera = await SfuPicture.SendAsync(sfu, "TR_vcam", theirs, mark: 9);

        await CallsHarness.EventuallyAsync(() => codecs.FramesRented >= 5, "Nothing was decoded.");
        if (delivered)
        {
            await CallsHarness.EventuallyAsync(() => reader.Count >= 3, "The picture did not arrive.");
        }
        else
        {
            Assert.Equal(0, reader.Count);
            await CallsHarness.EventuallyAsync(() => codecs.FramesReturned >= 5, "The dropped pictures were not given back.");
        }
    }

    [Fact]
    public async Task APictureThatStops_WhileTheEstimateIsLimited_IsPausedForBandwidth()
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        harness.Rooms.Connect = async (options, ct) =>
            new LiveKitBandwidthTests.ScriptedBandwidthMembership(await LiveKitConnectionMembership.ConnectAsync(options, ct)) { ReceiveLimited = true };
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice(), Camera("TR_vcam"))));
        LiveKitCall bob = await ConnectedAsync(harness);
        await using var reader = new Reader(bob.Video);
        SfuPicture camera = await SfuPicture.SendAsync(sfu, "TR_vcam", codecs, mark: 3);
        await CallsHarness.EventuallyAsync(() => reader.Count >= 1, "No picture.");
        Assert.Equal(VideoPause.None, bob.Video.State.ReceivePause);

        // The server forwards nothing more. (HPD's own sender, which the SFU uses, would repeat a still picture each second.)
        await camera.DisposeAsync();
        await CallsHarness.EventuallyAsync(() => bob.Video.State.ReceivePause == VideoPause.Bandwidth, "The stop was not seen.");

        await using SfuPicture again = await SfuPicture.SendAsync(sfu, "TR_vcam", codecs, mark: 4);
        await CallsHarness.EventuallyAsync(() => bob.Video.State.ReceivePause == VideoPause.None, "The pause stayed.");
    }

    [Fact]
    public async Task AStreamStateFromTheServer_PausesForBandwidth()
    {
        await using CallsHarness harness = WithVideo(new FakeVideoCodecs());
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice(), Camera("TR_vcam"))));
        LiveKitCall bob = await ConnectedAsync(harness);
        await using var reader = new Reader(bob.Video);
        await CallsHarness.EventuallyAsync(() => bob.Video.State.CanReceive, "The call cannot receive.");

        await sfu.SendAsync(StreamState("TR_vcam", HPD.Media.LiveKit.Protocol.StreamState.Paused));
        await CallsHarness.EventuallyAsync(() => bob.Video.State.ReceivePause == VideoPause.Bandwidth, "Not paused.");
        await sfu.SendAsync(StreamState("TR_vcam", HPD.Media.LiveKit.Protocol.StreamState.Active));
        await CallsHarness.EventuallyAsync(() => bob.Video.State.ReceivePause == VideoPause.None, "Still paused.");
    }

    [Fact]
    public async Task Rejoin_PublishesThePicturesAgain_AndSubscribesTheirs_WithTheSettingsKept()
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice(), Camera("TR_vcam"))));
        LiveKitCall bob = await ConnectedAsync(harness);
        await using var reader = new Reader(bob.Video);
        bob.Video.ReceiveRequest = new VideoReceiveRequest { MaxWidth = 640 };
        await sfu.NextAsync(r => r.TrackSetting is { Width: 640, Disabled: false });
        Assert.True(bob.Video.Outbound.TryWrite(Picture(5)));
        string cid = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid;
        await using (SfuPicture before = await SfuPicture.ReceiveAsync(sfu, cid, codecs))
        {
            await WriteUntilAsync(bob.Video, 5, () => before.Received.Marks.Length >= 1);
        }

        await sfu.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Reconnect, Reason = DisconnectReason.StateMismatch, CanReconnect = true } });
        FakeSignalSession rejoin = await harness.Server.AcceptAsync(CallsHarness.Timeout);
        await using var replacement = new ScriptedSfu(rejoin) { Room = sfu.Room };
        replacement.Start();
        JoinResponse join = FakeRoom.Join(0, 0, Bob(1, Voice(), Camera("TR_vcam")));
        join.Participant = FakeRoom.Participant("PA_local2", FakeRoom.LocalIdentity);
        await rejoin.SendAsync(new SignalResponse { Join = join });

        AddTrackRequest again = (await replacement.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!;
        Assert.Equal(cid, again.Cid);
        UpdateTrackSettings kept = (await replacement.NextAsync(r => r.TrackSetting is not null)).TrackSetting!;
        Assert.Equal((false, 640u), (kept.Disabled, kept.Width));

        await using SfuPicture after = await SfuPicture.ReceiveAsync(replacement, cid, codecs);
        await WriteUntilAsync(bob.Video, 8, () => after.Received.Marks.Contains((byte)8));
        await using SfuPicture camera = await SfuPicture.SendAsync(replacement, "TR_vcam", codecs, mark: 4);
        await CallsHarness.EventuallyAsync(() => reader.Mark == 4, "bob's camera did not come back.");
        Assert.Null(bob.End);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task APictureWrittenOnce_ArrivesAgainAfterARejoin_WithoutAnotherWrite(bool camera)
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        CallVideo video = camera ? bob.Video : bob.Screen;
        var slide = new CountedPicture(5);
        Assert.True(video.Outbound.TryWrite(slide.Frame));
        string cid = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid;
        await using (SfuPicture before = await SfuPicture.ReceiveAsync(sfu, cid, codecs))
        {
            await CallsHarness.EventuallyAsync(() => before.Received.Marks.Contains((byte)5), "The slide did not arrive.");
        }

        await using ScriptedSfu replacement = await RejoinAsync(harness, sfu);
        await using SfuPicture after = await SfuPicture.ReceiveAsync(replacement, cid, codecs);
        await CallsHarness.EventuallyAsync(() => after.Received.Marks.Contains((byte)5), "The slide did not come back.");

        VideoSourceStatistics written = video.Statistics.Outbound.Source;
        Assert.Equal((1L, 0L), (written.Frames, written.SkippedFrames));
        await bob.HangUpAsync();
        await CallsHarness.EventuallyAsync(() => slide.Returned == 1, "The slide's buffer did not come back.");
    }

    [Fact]
    public async Task APictureWrittenDuringARejoin_IsTheOnlyOneSentAfterIt()
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        var old = new CountedPicture(5);
        var newer = new CountedPicture(8);
        Assert.True(bob.Screen.Outbound.TryWrite(old.Frame));
        string cid = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid;
        await using (SfuPicture before = await SfuPicture.ReceiveAsync(sfu, cid, codecs))
        {
            await CallsHarness.EventuallyAsync(() => before.Received.Marks.Contains((byte)5), "The slide did not arrive.");
        }

        await using ScriptedSfu replacement = await RejoinAsync(harness, sfu, meanwhile: () => Assert.True(bob.Screen.Outbound.TryWrite(newer.Frame)));
        await using SfuPicture after = await SfuPicture.ReceiveAsync(replacement, cid, codecs);
        await CallsHarness.EventuallyAsync(() => after.Received.Marks.Contains((byte)8), "The newer slide did not arrive.");

        Assert.All(after.Received.Marks, mark => Assert.Equal((byte)8, mark));
        await bob.HangUpAsync();
        await CallsHarness.EventuallyAsync(() => old.Returned == 1 && newer.Returned == 1, "A slide's buffer did not come back.");
    }

    [Fact]
    public async Task ARejoinDuringAPlayback_LetsVoiceAndPictureGoOn()
    {
        var codecs = new FakeVideoCodecs();
        await using CallsHarness harness = WithVideo(codecs);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, Bob(1, Voice())));
        LiveKitCall bob = await ConnectedAsync(harness);
        var length = TimeSpan.FromSeconds(4);
        await using var film = new Film((int)(length / Film.Interval));
        Task<AudioPlaybackResult> playing = bob.PlayAsync(AudioSources.Tone(700, bob.Audio.Outbound.PreferredFormat!.Value, length), film);
        string cid = (await sfu.NextAsync(r => r.AddTrack is { Type: TrackType.Video })).AddTrack!.Cid;
        byte seen;
        await using (SfuPicture before = await SfuPicture.ReceiveAsync(sfu, cid, codecs))
        {
            await CallsHarness.EventuallyAsync(() => before.Received.Marks.Length >= 3, "The playback's picture did not arrive.");
            seen = before.Received.Marks.Max();
        }

        await sfu.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Reconnect, Reason = DisconnectReason.StateMismatch, CanReconnect = true } });
        FakeSignalSession rejoin = await harness.Server.AcceptAsync(CallsHarness.Timeout);
        await using var replacement = new ScriptedSfu(rejoin) { Room = sfu.Room };
        replacement.Start();
        JoinResponse join = FakeRoom.Join(0, 0, Bob(1, Voice()));
        join.Participant = FakeRoom.Participant("PA_local2", FakeRoom.LocalIdentity);
        await rejoin.SendAsync(new SignalResponse { Join = join });
        await replacement.NextAsync(r => r.AddTrack is { Type: TrackType.Video });

        await using SfuPicture after = await SfuPicture.ReceiveAsync(replacement, cid, codecs);
        await CallsHarness.EventuallyAsync(() => after.Received.Marks.Any(mark => mark > seen), "The picture did not go on.");
        Assert.Equal(new AudioPlaybackResult(length, AudioPlaybackOutcome.Completed), await playing.WaitAsync(CallsHarness.Timeout));
        Assert.Null(bob.End);
    }

    // ---- the rule that finds a held picture, on a stepped clock ----

    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, false)]   // muted
    [InlineData(false, false, true, false)] // unread or paused
    [InlineData(true, false, false, false)] // the estimate is not limited
    public void ReceiveHold_NeedsAWantedUnmutedPicture_ALimitedEstimate_AndSilence(bool wanted, bool muted, bool limited, bool held)
    {
        var time = new SteppedTimeProvider();
        var hold = default(LiveKitReceiveHold);
        Assert.False(hold.Observe(wanted, muted, limited, 10, time.GetTimestamp(), time));
        time.Advance(TimeSpan.FromMilliseconds(1499));
        Assert.False(hold.Observe(wanted, muted, limited, 10, time.GetTimestamp(), time));
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(held, hold.Observe(wanted, muted, limited, 10, time.GetTimestamp(), time));

        // The next picture ends it.
        Assert.False(hold.Observe(wanted, muted, limited, 11, time.GetTimestamp(), time));
    }

    [Fact]
    public void ReceiveHold_LeavesAStillScreenAlone_OnAnEstimateThatIsNotLimited()
    {
        var time = new SteppedTimeProvider();
        var hold = default(LiveKitReceiveHold);
        for (int picture = 1; picture <= 5; picture++)
        {
            for (int step = 0; step < 20; step++)
            {
                Assert.False(hold.Observe(true, false, limited: false, picture, time.GetTimestamp(), time));
                time.Advance(TimeSpan.FromMilliseconds(100));
            }
        }
    }

    // ---- helpers ----

    // Takes the server's order to join again and answers the join; returns the server of the new session, once the call has
    // asked it to publish the picture again.
    private static async Task<ScriptedSfu> RejoinAsync(CallsHarness harness, ScriptedSfu sfu, Action? meanwhile = null)
    {
        await sfu.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Reconnect, Reason = DisconnectReason.StateMismatch, CanReconnect = true } });
        FakeSignalSession rejoin = await harness.Server.AcceptAsync(CallsHarness.Timeout);
        var replacement = new ScriptedSfu(rejoin) { Room = sfu.Room };
        replacement.Start();
        meanwhile?.Invoke();
        JoinResponse join = FakeRoom.Join(0, 0, Bob(1, Voice()));
        join.Participant = FakeRoom.Participant("PA_local2", FakeRoom.LocalIdentity);
        await rejoin.SendAsync(new SignalResponse { Join = join });
        await replacement.NextAsync(r => r.AddTrack is { Type: TrackType.Video });
        return replacement;
    }

    // One owned frame whose buffer's return is counted.
    private sealed class CountedPicture : HPD.Buffers.IByteBufferLease
    {
        private int returned;

        public CountedPicture(byte mark) => Frame = new OwnedVideoFrame { Frame = Picture(mark), Lease = this };

        public OwnedVideoFrame Frame { get; }

        public int Returned => Volatile.Read(ref returned);

        public Memory<byte> Memory => Memory<byte>.Empty;

        public void Dispose() => Assert.Equal(1, Interlocked.Increment(ref returned));
    }

    private static CallsHarness WithVideo(FakeVideoCodecs codecs) => CallsHarness.Create(
        o => o with { Calls = o.Calls with { Video = new RtpVideoOptions { Codecs = codecs } } });

    private static ParticipantInfo Bob(uint version, params TrackInfo[] tracks) => FakeRoom.Participant("PA_b", "bob", version: version, tracks: tracks);

    private static TrackInfo Voice() => FakeRoom.AudioTrack("TR_bob");

    private static TrackInfo Camera(string sid) => new()
    {
        Sid = sid, Type = TrackType.Video, Source = TrackSource.Camera, Name = "camera", MimeType = "video/vp8", Width = 1280, Height = 720
    };

    private static TrackInfo Screen(string sid)
    {
        TrackInfo track = Camera(sid);
        track.Source = TrackSource.ScreenShare;
        return track;
    }

    private static SignalResponse StreamState(string sid, StreamState state)
    {
        var update = new StreamStateUpdate();
        update.StreamStates.Add(new StreamStateInfo { ParticipantSid = "PA_b", TrackSid = sid, State = state });
        return new SignalResponse { StreamStateUpdate = update };
    }

    private static async Task<LiveKitCall> ConnectedAsync(CallsHarness harness)
    {
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        return bob;
    }

    private static string[] PublishSources(ScriptedSfu sfu)
    {
        string token = sfu.Session.Request.Header("authorization")!["Bearer ".Length..];
        using JsonDocument claims = JsonDocument.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(token.Split('.')[1]));
        return [.. claims.RootElement.GetProperty("video").GetProperty("canPublishSources").EnumerateArray().Select(e => e.GetString()!)];
    }

    private static List<UpdateTrackSettings> Settings(ScriptedSfu sfu, string? sid = null) =>
        [.. sfu.Requests.Where(r => r.TrackSetting is not null).Select(r => r.TrackSetting!).Where(s => sid is null || s.TrackSids.Contains(sid))];

    private static VideoFrame Picture(byte mark, int width = 320, int height = 240)
    {
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = width, Height = height };
        byte[] data = new byte[format.ByteLength];
        data.AsSpan().Fill(mark);
        return VideoFrame.CreateContiguous(format, data);
    }

    private static async Task WriteUntilAsync(CallVideo video, byte mark, Func<bool> done)
    {
        VideoFrame picture = Picture(mark);
        using var limit = new CancellationTokenSource(CallsHarness.Timeout);
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        while (!done())
        {
            video.Outbound.TryWrite(picture);
            await timer.WaitForNextTickAsync(limit.Token);
        }
    }

    // Reads one video of a call until disposed.
    private sealed class Reader : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private readonly Task reading;
        private int count;
        private volatile byte mark;

        public Reader(CallVideo video) => reading = Task.Run(async () =>
        {
            await foreach (OwnedVideoFrame frame in video.ReadAsync(stop.Token))
            {
                using (frame)
                {
                    mark = frame.Frame.Y.Data.Span[0];
                    CaptureTime = frame.Frame.CaptureTime;
                    Interlocked.Increment(ref count);
                }
            }
        });

        public int Count => Volatile.Read(ref count);

        public byte Mark => mark;

        public TimeSpan? CaptureTime { get; private set; }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await reading.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    // A playback's picture: one frame every 40 ms, marked with its number.
    private sealed class Film(int frames) : IVideoSource
    {
        public static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(40);

        private int read;

        public ValueTask<OwnedVideoFrame?> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (read >= frames)
            {
                return new ValueTask<OwnedVideoFrame?>((OwnedVideoFrame?)null);
            }

            int index = read++;
            return new ValueTask<OwnedVideoFrame?>(new OwnedVideoFrame
            {
                Frame = Picture((byte)(index + 1)) with { CaptureTime = Interval * index },
                Lease = new NoLease()
            });
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // What the SFU decoded of a published picture.
    private sealed class MarkSink : IOwnedVideoFrameSink
    {
        private readonly List<byte> marks = [];

        public byte[] Marks
        {
            get
            {
                lock (marks)
                {
                    return [.. marks];
                }
            }
        }

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            using (frame)
            {
                lock (marks)
                {
                    marks.Add(frame.Frame.Y.Data.Span[0]);
                }
            }

            return true;
        }
    }

    private sealed class TakingSink : IOwnedVideoFrameSink
    {
        public bool TryWrite(in OwnedVideoFrame frame) => true;
    }

    private sealed class NoLease : HPD.Buffers.IByteBufferLease
    {
        public Memory<byte> Memory => Memory<byte>.Empty;

        public void Dispose()
        {
        }
    }

    // A video pipeline on the SFU's side of one section.
    private sealed class SfuPicture : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private VideoPipeline pipeline = null!;
        private Task writing = Task.CompletedTask;

        public MarkSink Received { get; } = new();


        public void RequestKeyFrame() => pipeline.ForceKeyFrame();

        public static async Task<SfuPicture> SendAsync(ScriptedSfu sfu, string sid, FakeVideoCodecs codecs, byte mark)
        {
            string mid = await sfu.MidOfAsync(sid);
            WebRtcTransceiver transceiver = await NegotiatedAsync(sfu, mid);
            var sending = new SfuPicture();
            sending.pipeline = VideoPipeline.Start(new VideoPipelineOptions
            {
                Sender = transceiver.Sender,
                MediaMap = Map(transceiver),
                Codecs = codecs
            });
            sending.writing = Task.Run(async () =>
            {
                VideoFrame picture = Picture(mark);
                using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
                for (int i = 0; await timer.WaitForNextTickAsync(sending.stop.Token); i++)
                {
                    // Key frames now and then: the receiving side may start after the first.
                    if (i % 10 == 0)
                    {
                        sending.RequestKeyFrame();
                    }

                    sending.pipeline.OutboundVideo!.TryWrite(picture);
                }
            });
            return sending;
        }

        public static async Task<SfuPicture> ReceiveAsync(ScriptedSfu sfu, string cid, FakeVideoCodecs codecs)
        {
            string mid = null!;
            await CallsHarness.EventuallyAsync(
                () => (mid = sfu.Room.Membership.PublishedTracks.FirstOrDefault(t => t.Cid == cid && t.Sid == sfu.PublishedSids.GetValueOrDefault(cid))?.Mid!) is not null,
                "The track was not published.");
            WebRtcTransceiver transceiver = await NegotiatedAsync(sfu, mid);
            var receiving = new SfuPicture();
            receiving.pipeline = VideoPipeline.Start(new VideoPipelineOptions
            {
                Receiver = transceiver.Receiver,
                MediaMap = Map(transceiver),
                Codecs = codecs,
                InboundSink = receiving.Received
            });
            return receiving;
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await writing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            await pipeline.DisposeAsync();
        }

        private static async Task<WebRtcTransceiver> NegotiatedAsync(ScriptedSfu sfu, string mid)
        {
            await CallsHarness.EventuallyAsync(
                () => sfu.Sfu.Transceivers.Any(t => t.Mid == mid && t.Negotiation is not null), $"m-line {mid} is not negotiated.");
            return sfu.TransceiverOf(mid);
        }

        private static HPD.Video.Pipeline.RtpVideoMediaMap Map(WebRtcTransceiver transceiver)
        {
            WebRtcTransceiverNegotiation negotiated = transceiver.Negotiation!;
            return RtpVideoChannel.CreateMediaMap(
                negotiated.LocalSection, negotiated.RemoteSection, negotiated.LocalRole == WebRtcNegotiationRole.Answerer,
                negotiated.Direction, transceiver.Mid, negotiated.Generation)!;
        }
    }
}
