#nullable enable

using System.Collections.Concurrent;
using HPD.Calls;
using HPD.Media.Dtls.BouncyCastle.Tests;
using HPD.Calls.Rtp;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.LiveKit;
using HPD.Media.LiveKit.Protocol;
using HPD.Media.LiveKit.Tests.Fakes;

namespace HPD.Calls.LiveKit.Tests;

/// <summary>
/// Calls across a lost session (design T-S9 sections 6.4 and 7.7) against the scripted SFU: a resume keeps every call (it
/// is disconnected meanwhile and connected again, on the same track); a full rejoin keeps every call by identity, publishes
/// its track again with the same cid and moves sending to the new m-line, and the outbound audio written while media was
/// down is dropped, counted, and reported by the playback as not played.
/// </summary>
public sealed class LiveKitReconnectionTests
{
    [Fact]
    public async Task Resume_KeepsTheCall_DisconnectedMeanwhile_ThenConnectedOnTheSameTrack()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_bob"))));
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        LiveKitLocalTrack track = bob.PublishedTrack!;
        string mid = track.Mid;

        sfu.Session.Abort();
        await CallsHarness.EventuallyAsync(() => bob.State == CallState.Disconnected, "The call did not become disconnected.");
        Assert.Equal(LiveKitRoomState.Reconnecting, sfu.Room.State);
        FakeSignalSession resumed = await harness.Server.AcceptAsync(CallsHarness.Timeout);
        Assert.True(resumed.Join.Reconnect);
        sfu.Resume(resumed);
        await resumed.SendAsync(new SignalResponse { Reconnect = new ReconnectResponse() });

        await CallsHarness.EventuallyAsync(() => bob.State == CallState.Connected, "The call did not connect again.");
        Assert.Equal(LiveKitRoomState.Joined, sfu.Room.State);
        Assert.Null(bob.End);
        Assert.Same(track, bob.PublishedTrack);
        Assert.Equal(mid, bob.PublishedTrack!.Mid);
        Assert.Single(sfu.AddedTracks);
        Assert.Single(harness.Logs.WithEvent(5504));
        Assert.Single(harness.Logs.WithEvent(5505));
        Assert.Empty(harness.Logs.WithEvent(5528));

        // The call's audio still reaches the SFU on the same m-line.
        var heard = new Media.Capture();
        await using AudioPipeline receiving = Media.Start(sfu.TransceiverOf(mid), heard);
        await Media.StreamToneAsync(bob.Audio.Outbound, 440, 25);
        await CallsHarness.EventuallyAsync(() => heard.Peak > 1000, "The SFU heard nothing after the resume.");
    }

    [Fact]
    public async Task Rejoin_KeepsTheCallByIdentity_RepublishesItsTrack_AndReportsTheGapAudioAsNotPlayed()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_bob"))));
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        LiveKitLocalTrack track = bob.PublishedTrack!;
        var cleared = new ConcurrentQueue<AudioPlaybackClear>();
        using var stopReading = new CancellationTokenSource();
        Task reading = Task.Run(async () =>
        {
            try
            {
                await foreach (AudioPlaybackEvent next in bob.Audio.Playback.ReadEventsAsync(stopReading.Token))
                {
                    if (next.Kind == AudioPlaybackEventKind.Cleared)
                    {
                        cleared.Enqueue(next.Clear);
                    }
                }
            }
            catch (OperationCanceledException)
            {
            }
        });

        // The server asks for a full reconnect; the new participant gets a new SFU peer, which holds the republished track.
        await sfu.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Reconnect, Reason = DisconnectReason.StateMismatch, CanReconnect = true } });
        FakeSignalSession rejoin = await harness.Server.AcceptAsync(CallsHarness.Timeout);
        Assert.False(rejoin.Join.Reconnect);
        await using var replacement = new ScriptedSfu(rejoin) { HoldPublishes = true, Room = sfu.Room };
        replacement.Start();
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_bob")));
        join.Participant = FakeRoom.Participant("PA_local2", FakeRoom.LocalIdentity);
        await rejoin.SendAsync(new SignalResponse { Join = join });
        await CallsHarness.EventuallyAsync(() => bob.State == CallState.Disconnected, "The call did not become disconnected.");

        // Audio written while media is down goes nowhere and is counted.
        AudioFormat format = bob.Audio.Outbound.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        using (var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20)))
        {
            using var limit = new CancellationTokenSource(CallsHarness.Timeout);
            while (bob.OutboundAudioDropped < TimeSpan.FromMilliseconds(200))
            {
                await timer.WaitForNextTickAsync(limit.Token);
                bob.Audio.Outbound.TryWrite(new AudioFrame { Data = new byte[samples * format.ChannelCount * 2], Format = format, SamplesPerChannel = samples });
            }
        }

        AudioPlaybackMark mark = bob.Audio.Playback.Mark("during the gap");
        replacement.ReleasePublish(bob.Cid);
        await CallsHarness.EventuallyAsync(() => bob.State == CallState.Connected, "The call did not connect again.");

        Assert.Null(bob.End);
        Assert.Same(bob, await harness.CallAsync("bob"));
        Assert.Same(track, bob.PublishedTrack);
        Assert.Equal(bob.Cid, Assert.Single(replacement.AddedTracks).Cid);
        Assert.Equal(replacement.PublishedSids[bob.Cid], track.Sid);
        Assert.Equal(AudioPlaybackMarkOutcome.Cleared, await mark.Reached.WaitAsync(CallsHarness.Timeout));
        await CallsHarness.EventuallyAsync(() => cleared.Any(c => c.Discarded >= TimeSpan.FromMilliseconds(200)), "The gap's audio was not reported as cleared.");
        Assert.True(bob.OutboundAudioDropped >= TimeSpan.FromMilliseconds(200));
        Assert.Single(harness.Logs.WithEvent(5528));
        Assert.Single(harness.Logs.WithEvent(5529));
        Assert.Equal("PA_local2", sfu.Room.LocalParticipant.Sid);

        // The call sends on the republished track's new m-line, which the new SFU peer receives.
        var heard = new Media.Capture();
        await using AudioPipeline receiving = Media.Start(replacement.TransceiverOf(track.Mid), heard);
        await Media.StreamToneAsync(bob.Audio.Outbound, 440, 25);
        await CallsHarness.EventuallyAsync(() => heard.Peak > 1000, "The new SFU peer heard nothing after the rejoin.");

        // bob's microphone is subscribed again on the new peer connection.
        Assert.Equal("TR_bob", (await replacement.NextAsync(r => r.Subscription is { Subscribe: true })).Subscription!.TrackSids.Single());
        await stopReading.CancelAsync();
        await reading;
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Rejoin_PausesARunningPlayback_NothingCountsAsPlayedMeanwhile_AndItFinishesWholeOnTheNewTrack(bool video)
    {
        await using CallsHarness harness = CallsHarness.Create(
            o => video ? o with { Calls = o.Calls with { Video = new RtpVideoOptions { Codecs = new FakeVideoCodecs() } } } : o);
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_bob"))));
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        AudioFormat format = bob.Audio.Outbound.PreferredFormat!.Value;
        TimeSpan before = bob.Audio.Playback.Played;
        TimeSpan length = TimeSpan.FromSeconds(2);

        // A full reconnect: the room's media is down until the track is published again.
        await sfu.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Reconnect, Reason = DisconnectReason.StateMismatch, CanReconnect = true } });
        FakeSignalSession rejoin = await harness.Server.AcceptAsync(CallsHarness.Timeout);
        await using var replacement = new ScriptedSfu(rejoin) { HoldPublishes = true, Room = sfu.Room };
        replacement.Start();
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_bob")));
        join.Participant = FakeRoom.Participant("PA_local2", FakeRoom.LocalIdentity);

        // The old peer connection carries media until the join arrives. The playback starts only now, with the new SFU
        // peer already built, so that the slow part of the reconnect does not eat into the audio.
        Task<AudioPlaybackResult> playing = bob.Audio.PlayAsync(AudioSources.Tone(700, format, length));
        await CallsHarness.EventuallyAsync(() => bob.Audio.Playback.Played > before, "Nothing played before the reconnect.");
        Task<TimeSpan> paused = PausePointAsync(bob.Audio.Playback);
        await rejoin.SendAsync(new SignalResponse { Join = join });

        // Paused, not dropped: the timeline stands still, the playback stays open, and nothing reaches the gap.
        TimeSpan pausedAt = await paused.WaitAsync(CallsHarness.Timeout);
        Assert.True(bob.Audio.Playback.IsPaused);
        Assert.InRange(pausedAt - before, TimeSpan.FromMilliseconds(1), length - TimeSpan.FromMilliseconds(20));
        await Task.Delay(length + TimeSpan.FromMilliseconds(200));
        Assert.Equal(pausedAt, bob.Audio.Playback.Played);
        Assert.False(playing.IsCompleted);
        Assert.Equal(TimeSpan.Zero, bob.OutboundAudioDropped);

        replacement.ReleasePublish(bob.Cid);
        await CallsHarness.EventuallyAsync(() => bob.State == CallState.Connected, "The call did not connect again.");
        var heard = new Media.Capture();
        await using AudioPipeline receiving = Media.Start(replacement.TransceiverOf(bob.PublishedTrack!.Mid), heard);
        AudioPlaybackResult result = await playing.WaitAsync(CallsHarness.Timeout);

        Assert.Equal(new AudioPlaybackResult(length, AudioPlaybackOutcome.Completed), result);
        Assert.Equal(before + length, bob.Audio.Playback.Played);
        Assert.False(bob.Audio.Playback.IsPaused);
        Assert.Equal(TimeSpan.Zero, bob.OutboundAudioDropped);
    }

    [Fact]
    public async Task HangUpWhileTheMediaIsDown_EndsAPlayback_WithOnlyWhatWasSentAsPlayed()
    {
        await using CallsHarness harness = CallsHarness.Create();
        ScriptedSfu sfu = await harness.JoinAsync(FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_bob"))));
        LiveKitCall bob = await harness.CallAsync("bob");
        await bob.WaitForConnectedAsync().WaitAsync(CallsHarness.Timeout);
        AudioFormat format = bob.Audio.Outbound.PreferredFormat!.Value;
        await sfu.SendAsync(new SignalResponse { Leave = new LeaveRequest { Action = LeaveRequest.Types.Action.Reconnect, Reason = DisconnectReason.StateMismatch, CanReconnect = true } });
        FakeSignalSession rejoin = await harness.Server.AcceptAsync(CallsHarness.Timeout);
        await using var replacement = new ScriptedSfu(rejoin) { HoldPublishes = true, Room = sfu.Room };
        replacement.Start();
        JoinResponse join = FakeRoom.Join(0, 0, FakeRoom.Participant("PA_b", "bob", tracks: FakeRoom.AudioTrack("TR_bob")));
        join.Participant = FakeRoom.Participant("PA_local2", FakeRoom.LocalIdentity);
        // Started once the new SFU peer is built, as in the rejoin test above, so that building it does not count.
        Task<AudioPlaybackResult> playing = bob.Audio.PlayAsync(AudioSources.Tone(700, format, TimeSpan.FromSeconds(2)));
        await CallsHarness.EventuallyAsync(() => bob.Audio.Playback.Played > TimeSpan.Zero, "Nothing played before the reconnect.");
        Task<TimeSpan> paused = PausePointAsync(bob.Audio.Playback);
        await rejoin.SendAsync(new SignalResponse { Join = join });
        TimeSpan pausedAt = await paused.WaitAsync(CallsHarness.Timeout);
        await Task.Delay(500);
        await bob.HangUpAsync();
        AudioPlaybackResult result = await playing.WaitAsync(CallsHarness.Timeout);

        Assert.Equal(AudioPlaybackOutcome.CallEnded, result.Outcome);
        Assert.True(result.Played < TimeSpan.FromSeconds(1), $"{result.Played} counted as played across a gap.");
        Assert.Equal(pausedAt, bob.Audio.Playback.Played);
    }

    /// <summary>
    /// Waits for the next pause and returns where it fell. <see cref="AudioPlayback.IsPaused"/> turns true when a pause is
    /// asked for, while what was queued is still being taken back and the position can move by a packet; the
    /// <see cref="AudioPlaybackEventKind.Paused"/> event carries the position once it is final. Call it before whatever
    /// causes the pause: the events are read from the call on.
    /// </summary>
    private static async Task<TimeSpan> PausePointAsync(AudioPlayback playback)
    {
        await foreach (AudioPlaybackEvent next in playback.ReadEventsAsync())
        {
            if (next.Kind == AudioPlaybackEventKind.Paused)
            {
                return next.Position;
            }
        }

        throw new InvalidOperationException("The playback ended without pausing.");
    }
}
