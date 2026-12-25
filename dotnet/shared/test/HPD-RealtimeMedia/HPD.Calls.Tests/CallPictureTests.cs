#nullable enable

using System.Buffers.Binary;
using HPD.Audio.Primitives;
using HPD.Buffers;
using HPD.Calls;
using HPD.Video.Primitives;

namespace HPD.Calls.Tests;

/// <summary><see cref="Call.PlayAsync"/>: a voice and its picture in step (V-S5 design section 5.2).</summary>
public sealed class CallPictureTests
{
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(5);
    private static readonly VideoFrameFormat Small = new() { PixelFormat = VideoPixelFormat.I420, Width = 4, Height = 4 };

    [Fact]
    public async Task Lips_EveryFrameLeavesWithItsSample_ThroughAPauseAnUnderrunAndAClear()
    {
        await using var stage = new Stage();
        var audio = new GatedAudio(frames: 40) { HoldAt = 24 };
        var video = new Pictures(Every(33, 40 * 20 / 33));
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(audio, video);
        await stage.FollowAsync(video, from: TimeSpan.Zero, packets: 8);

        // Paused: the queued audio is taken back, and the picture holds with it.
        await stage.Call.Audio.PauseAsync();
        int held = stage.Picture.Count;
        for (int i = 0; i < 10; i++)
        {
            stage.Clock.Advance(Frame);
        }

        Assert.Equal(held, stage.Picture.Count);
        Assert.True(stage.Call.Audio.Resume());
        await stage.FollowAsync(video, from: TimeSpan.Zero, packets: 16);

        // The voice's source runs dry: what was queued has left, and both stand still.
        Assert.Equal(Frame * 24, stage.Sink.Sent);
        for (int i = 0; i < 25; i++)
        {
            stage.Clock.Advance(Frame);
        }

        audio.Release();
        await stage.FollowAsync(video, from: TimeSpan.Zero, packets: 4);

        // Cut off, and a reply follows at once: it starts at zero and loses no frame.
        await stage.Call.Audio.ClearAsync();
        TimeSpan cut = stage.Sink.Sent;
        var reply = new Pictures(Every(33, 12), firstMark: 101);
        Task<AudioPlaybackResult> replying = stage.Call.PlayAsync(new GatedAudio(frames: 20), reply);
        Assert.Equal(AudioPlaybackOutcome.Cleared, (await playing.WaitAsync(Wait.Timeout)).Outcome);
        await stage.FollowAsync(reply, from: cut, packets: 20);
        await stage.FinishAsync(replying);

        Assert.Equal(new AudioPlaybackResult(Frame * 20, AudioPlaybackOutcome.Completed), await replying);
        Assert.Equal(Enumerable.Range(101, 12).Select(mark => (byte)mark), stage.Picture.Marks.Where(mark => mark > 100));
        byte[] first = [.. stage.Picture.Marks.Where(mark => mark < 100)];
        Assert.Equal(Enumerable.Range(1, first.Length).Select(mark => (byte)mark), first);
        Assert.Equal(17, first.Length); // 28 packets of 20 ms left: the frames at 0, 33, ... 528 ms.
        video.AssertDisposed();
        reply.AssertDisposed();
        Assert.False(video.Disposed);
    }

    [Fact]
    public async Task Lips_APathReplacedMidway_GoesOn()
    {
        await using var stage = new Stage();
        var video = new Pictures(Every(33, 20));
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 40), video);
        await stage.FollowAsync(video, from: TimeSpan.Zero, packets: 6);

        // A new section: the old path's queue is lost, and the run's audio goes on in the new one.
        TimeSpan before = stage.Sink.Sent + stage.Sink.QueuedDuration;
        var next = new PacedSink();
        stage.Call.AttachOutboundTarget(next);
        stage.Sink = next;
        for (int i = 0; i < 12; i++)
        {
            await stage.SendAsync();

            // The newest frame whose sample has left: the ones before it that were lost with the old path are skipped.
            TimeSpan left = before + next.Sent;
            int newest = video.Times.Count(at => at < left);
            await Wait.UntilAsync(() => stage.Picture.Marks[^1] >= newest);
            Assert.Equal(newest, stage.Picture.Marks[^1]);
        }

        await stage.Call.Audio.ClearAsync();
        await playing.WaitAsync(Wait.Timeout);
        video.AssertDisposed();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CannotSendVideo_TheAudioPlays_AndTheFramesAreReadInStepAndDisposed(bool unsupported)
    {
        await using var stage = new Stage(video: !unsupported);
        stage.Route?.SetState(default);
        var video = new Pictures(Every(20, 10));
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 12), video);

        for (int packet = 1; packet <= 12; packet++)
        {
            await stage.SendAsync();
            // Frames at 0 ... (packet - 1) * 20 have left with their audio; one more is held, waiting.
            await Wait.UntilAsync(() => video.Read >= Math.Min(packet + 1, 10));
            Assert.True(video.Read <= packet + 1, $"{video.Read} frames read after {packet} packets.");
        }

        await stage.FinishAsync(playing);
        Assert.Equal(new AudioPlaybackResult(Frame * 12, AudioPlaybackOutcome.Completed), await playing);
        Assert.Equal(0, stage.Picture.Count);
        video.AssertDisposed();
    }

    [Fact]
    public async Task CannotSendAudio_ThePicturePlaysByTheClock_AndNothingWasSent()
    {
        await using var stage = new Stage();
        stage.Call.SetDirections(canReceive: true, canSend: false);
        var video = new Pictures(Every(40, 5));
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 10), video);

        for (int i = 0; i < 5; i++)
        {
            // 20 ms past the frame's time, and no further until it came: not before, and within one audio frame.
            TimeSpan capture = TimeSpan.FromMilliseconds(40 * i);
            stage.AdvanceTo(capture + Frame);
            await Wait.UntilAsync(() => stage.Picture.Count > i);
            Assert.Equal(i + 1, stage.Picture.Count);
            Assert.InRange(stage.Picture.At(i).Captured, capture + TimeSpan.FromTicks(1), capture + Frame);
        }

        await stage.FinishAsync(playing);
        Assert.Equal(new AudioPlaybackResult(TimeSpan.Zero, AudioPlaybackOutcome.Completed), await playing);

        // The run ends no earlier than the voice would have been heard.
        Assert.True(stage.Clock.Elapsed >= Frame * 10, $"Ended after {stage.Clock.Elapsed}.");
        Assert.Equal(0, stage.Sink.Frames);
        video.AssertDisposed();
    }

    [Fact]
    public async Task CannotSendAudio_APauseHoldsThePicture()
    {
        await using var stage = new Stage();
        stage.Call.SetDirections(canReceive: true, canSend: false);
        var video = new Pictures(Every(40, 5));
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 100), video);
        stage.AdvanceTo(Frame);
        await Wait.UntilAsync(() => stage.Picture.Count == 1);

        await stage.Call.Audio.PauseAsync();
        for (int i = 0; i < 20; i++)
        {
            stage.Clock.Advance(Frame);
        }

        Assert.Equal(1, stage.Picture.Count);
        TimeSpan resumed = stage.Clock.Elapsed;
        stage.Call.Audio.Resume();

        // 20 ms had played: the frame at 40 ms comes after 20 ms more, and within one audio frame of them.
        stage.Clock.Advance(Frame * 2);
        await Wait.UntilAsync(() => stage.Picture.Count == 2);
        Assert.InRange(stage.Picture.At(1).Captured, resumed + Frame + TimeSpan.FromTicks(1), resumed + (Frame * 2));
        await stage.Call.Audio.ClearAsync();
        await playing.WaitAsync(Wait.Timeout);
        video.AssertDisposed();
    }

    [Fact]
    public async Task CanSendNeither_Throws_AndReadsNothing()
    {
        await using var stage = new Stage();
        stage.Call.SetDirections(canReceive: true, canSend: false);
        stage.Route!.SetState(default);
        var video = new Pictures(Every(20, 3));

        CallException refused = Assert.Throws<CallException>(() => { _ = stage.Call.PlayAsync(new GatedAudio(frames: 3), video); });
        Assert.Equal(CallFailure.InvalidState, refused.Reason);
        Assert.Equal(0, video.Read);
    }

    [Fact]
    public async Task VideoEndsFirst_TheAudioPlaysOut()
    {
        await using var stage = new Stage();
        var video = new Pictures(Every(20, 2));
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 10), video);
        await stage.FollowAsync(video, from: TimeSpan.Zero, packets: 10);
        await stage.FinishAsync(playing);

        Assert.Equal(new AudioPlaybackResult(Frame * 10, AudioPlaybackOutcome.Completed), await playing);
        Assert.Equal(2, stage.Picture.Count);
        video.AssertDisposed();
    }

    [Fact]
    public async Task AudioEndsFirst_LaterFramesAreDisposed()
    {
        await using var stage = new Stage();
        var video = new Pictures(Every(20, 10));
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 4), video);
        await stage.FollowAsync(video, from: TimeSpan.Zero, packets: 4);
        await stage.FinishAsync(playing);

        Assert.Equal(AudioPlaybackOutcome.Completed, (await playing).Outcome);
        Assert.Equal(4, stage.Picture.Count);
        Assert.Equal(5, video.Read);
        video.AssertDisposed();
    }

    [Fact]
    public async Task ASlowVideo_SkipsLateFrames_ButSendsTheNewest()
    {
        await using var stage = new Stage();
        var video = new Pictures(Ms(0, 5, 10, 500));
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 3), video);
        await stage.SendAsync();
        await Wait.UntilAsync(() => stage.Picture.Count == 1);
        Assert.Equal([3], stage.Picture.Marks);
        await stage.FollowAsync(null, from: TimeSpan.Zero, packets: 2);
        await stage.FinishAsync(playing);
        video.AssertDisposed();
    }

    [Theory]
    [InlineData(AudioPlaybackOutcome.Cleared)]
    [InlineData(AudioPlaybackOutcome.Canceled)]
    [InlineData(AudioPlaybackOutcome.CallEnded)]
    public async Task ClearCancellationAndTheCallsEnd_StopBoth_AndDisposeTheWaitingFrame(AudioPlaybackOutcome outcome)
    {
        await using var stage = new Stage();
        using var cancel = new CancellationTokenSource();
        var video = new Pictures(Every(40, 10));
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 100), video, cancel.Token);
        await stage.FollowAsync(video, from: TimeSpan.Zero, packets: 3);
        await Wait.UntilAsync(() => video.Read == 3);

        switch (outcome)
        {
            case AudioPlaybackOutcome.Cleared:
                await stage.Call.Audio.ClearAsync();
                break;
            case AudioPlaybackOutcome.Canceled:
                await cancel.CancelAsync();
                break;
            default:
                await stage.Call.HangUpAsync();
                break;
        }

        Assert.Equal(outcome, (await playing.WaitAsync(Wait.Timeout)).Outcome);
        for (int i = 0; i < 20; i++)
        {
            stage.Clock.Advance(Frame);
        }

        Assert.Equal(2, stage.Picture.Count);
        video.AssertDisposed();
        Assert.False(video.Disposed);
    }

    [Fact]
    public async Task AFirstFrameWithoutACaptureTime_IsRefusedBeforeAnyAudio()
    {
        await using var stage = new Stage();
        var video = new Pictures([null, TimeSpan.Zero]);
        var audio = new GatedAudio(frames: 3);

        Assert.Throws<ArgumentException>(() => { _ = stage.Call.PlayAsync(audio, video); });
        Assert.Equal(0, audio.Read);
        Assert.Equal(0, stage.Sink.Frames);
        Assert.Equal(1, video.Read);
        video.AssertDisposed();
        Assert.True(stage.Call.Video.Outbound.TryWrite(stage.Leases.Frame(9, null)));
        Assert.Equal(1, stage.Picture.Count);
    }

    [Fact]
    public async Task AFirstFrameWithoutACaptureTime_ThatComesLater_IsThrownOnceTheVoiceHasPlayed()
    {
        await using var stage = new Stage();
        var video = new Deaf();
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 3), video);
        video.Yield(stage.Leases.Frame(1, null));
        await stage.FollowAsync(null, from: TimeSpan.Zero, packets: 3);
        await stage.FinishAsync(playing);

        await Assert.ThrowsAsync<ArgumentException>(() => playing);
        Assert.Equal(3, stage.Sink.Frames);
        Assert.Equal(0, stage.Picture.Count);
        stage.Leases.AssertAllReturned();
    }

    [Fact]
    public async Task ALaterFrameWithoutACaptureTime_IsSkipped()
    {
        await using var stage = new Stage();
        var video = new Pictures([TimeSpan.Zero, null, Frame]);
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 3), video);
        await stage.SendAsync();
        await Wait.UntilAsync(() => stage.Picture.Count == 1);
        await stage.SendAsync();
        await Wait.UntilAsync(() => stage.Picture.Count == 2);
        await stage.FollowAsync(null, from: TimeSpan.Zero, packets: 1);
        await stage.FinishAsync(playing);

        Assert.Equal([1, 3], stage.Picture.Marks);
        video.AssertDisposed();
    }

    [Fact]
    public async Task AVideoThatNeverYields_DoesNotHoldTheAudio_AndItsReadIsCancelled()
    {
        await using var stage = new Stage();
        await using var video = new BoundedVideoFramePipe(2);
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 5), video);
        await stage.FollowAsync(null, from: TimeSpan.Zero, packets: 5);
        await stage.FinishAsync(playing);
        Assert.Equal(new AudioPlaybackResult(Frame * 5, AudioPlaybackOutcome.Completed), await playing);

        // The pipe's one read is free again.
        using var stop = new CancellationTokenSource();
        ValueTask<OwnedVideoFrame?> read = video.ReadAsync(stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await read);
    }

    [Fact]
    public async Task ASourceThatIgnoresTheToken_DoesNotHangTheResult_AndItsLateFrameIsDisposed()
    {
        await using var stage = new Stage();
        var video = new Deaf();
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 2), video);
        await stage.FollowAsync(null, from: TimeSpan.Zero, packets: 2);
        await stage.FinishAsync(playing);
        Assert.Equal(AudioPlaybackOutcome.Completed, (await playing).Outcome);

        video.Yield(stage.Leases.Frame(1, TimeSpan.Zero));
        await Wait.UntilAsync(() => stage.Leases.Returned == 1);
        Assert.Equal(0, stage.Picture.Count);
    }

    [Fact]
    public async Task AFailingVideoSource_IsThrownOnceTheVoiceHasPlayed()
    {
        await using var stage = new Stage();
        var video = new Deaf();
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 3), video);
        video.Fail(new InvalidDataException("renderer"));
        await stage.FollowAsync(null, from: TimeSpan.Zero, packets: 3);

        await Wait.UntilAsync(() =>
        {
            stage.Clock.Advance(Frame);
            return playing.IsCompleted;
        });
        await Assert.ThrowsAsync<InvalidDataException>(() => playing);
        Assert.Equal(3, stage.Sink.Frames);
        Assert.True(stage.Call.Video.Outbound.TryWrite(stage.Leases.Frame(9, null)));
        Assert.Equal(1, stage.Picture.Count);
    }

    [Fact]
    public async Task OutboundWrites_AreTakenAndDroppedWhileAPictureplays_AndWorkAfter()
    {
        await using var stage = new Stage();
        var video = new Pictures(Every(20, 3));
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 3), video);
        await stage.FollowAsync(video, from: TimeSpan.Zero, packets: 1);

        OwnedVideoFrame idle = stage.Leases.Frame(200, null);
        Assert.True(stage.Call.Video.Outbound.TryWrite(idle.Frame));
        Assert.True(stage.Call.Video.Outbound.TryWrite(idle));
        Assert.DoesNotContain((byte)200, stage.Picture.Marks);
        await stage.FollowAsync(video, from: TimeSpan.Zero, packets: 2);
        await stage.FinishAsync(playing);
        stage.Leases.AssertAllReturned();

        Assert.True(stage.Call.Video.Outbound.TryWrite(stage.Leases.Frame(201, null)));
        Assert.Equal([1, 2, 3, 201], stage.Picture.Marks);
        Assert.Equal(6, stage.Call.Video.Statistics.Outbound.Source.Frames);
        Assert.Equal(2, stage.Call.Video.Statistics.Outbound.Source.SkippedFrames);
    }

    [Fact]
    public async Task VideoLostAndBack_DuringARun()
    {
        await using var stage = new Stage();
        var video = new Pictures(Every(20, 9));
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 9), video);
        await stage.FollowAsync(video, from: TimeSpan.Zero, packets: 3);

        stage.Route!.SetState(default);
        for (int i = 0; i < 3; i++)
        {
            await stage.SendAsync();
            await Wait.UntilAsync(() => video.Returned >= 4 + i);
        }

        Assert.Equal(3, stage.Picture.Count);
        stage.Route.SetState(new CallVideoState { CanSend = true });
        for (int i = 0; i < 3; i++)
        {
            await stage.SendAsync();
            await Wait.UntilAsync(() => stage.Picture.Count >= 4 + i);
        }

        await stage.FinishAsync(playing);

        Assert.Equal([1, 2, 3, 7, 8, 9], stage.Picture.Marks);
        video.AssertDisposed();
    }

    [Fact]
    public async Task AudioLostAndBack_DuringARun_ThePictureGoesOn()
    {
        await using var stage = new Stage();
        var video = new Pictures(Every(20, 40));
        Task<AudioPlaybackResult> playing = stage.Call.PlayAsync(new GatedAudio(frames: 40), video);
        await stage.FollowAsync(video, from: TimeSpan.Zero, packets: 3);

        stage.Call.SetDirections(canReceive: true, canSend: false);
        for (int i = 0; i < 8; i++)
        {
            int before = stage.Picture.Count;
            stage.Clock.Advance(Frame);
            await Wait.UntilAsync(() => stage.Picture.Count > before);
        }

        int unheard = stage.Picture.Count;
        stage.Call.SetDirections(canReceive: true, canSend: true);
        while (stage.Picture.Count < unheard + 5)
        {
            await stage.SendAsync();
        }

        await stage.Call.Audio.ClearAsync();
        await playing.WaitAsync(Wait.Timeout);
        Assert.Equal(stage.Picture.Marks.Order(), stage.Picture.Marks);
        video.AssertDisposed();
    }

    private static TimeSpan?[] Every(int milliseconds, int count) =>
        [.. Enumerable.Range(0, count).Select(i => (TimeSpan?)TimeSpan.FromMilliseconds(i * milliseconds))];

    private static TimeSpan?[] Ms(params int[] at) => [.. at.Select(ms => (TimeSpan?)TimeSpan.FromMilliseconds(ms))];

    /// <summary>A connected call that sends audio through a paced path and a camera into a recording end.</summary>
    private sealed class Stage : IAsyncDisposable
    {
        public Stage(bool video = true)
        {
            Call = new TestCall("picture", clock: Clock);
            Sink = new PacedSink();
            Picture = new PictureEnd(this);
            if (video)
            {
                Route = Call.SupportCamera();
                Route.SetState(new CallVideoState { CanSend = true });
                Route.AttachSender(Picture, static () => { });
            }

            Call.AttachOutboundTarget(Sink);
            Call.Connect();
        }

        public TestTimeProvider Clock { get; } = new();

        public TestCall Call { get; }

        public PacedSink Sink { get; set; }

        public PictureEnd Picture { get; }

        public CallVideoRoute? Route { get; }

        public Leases Leases { get; } = new();

        public void AdvanceTo(TimeSpan at)
        {
            while (Clock.Elapsed < at)
            {
                Clock.Advance(Tick);
            }
        }

        // One audio packet leaves, then 20 ms pass: the run writes its next frame, and a waiting picture looks again.
        public async Task<TimeSpan> SendAsync()
        {
            await Wait.UntilAsync(() =>
            {
                if (Sink.QueuedDuration > TimeSpan.Zero)
                {
                    return true;
                }

                Clock.Advance(Tick);
                return false;
            });
            TimeSpan at = Clock.Elapsed;
            Sink.Send();
            Clock.Advance(Frame);
            return at;
        }

        /// <summary>
        /// Sends packets one by one. After each, every frame whose sample has left must come before the next packet does (so
        /// within one audio frame of its sample), and none may have come early.
        /// </summary>
        /// <param name="video">The source, or null to only send.</param>
        /// <param name="from">Where on the path's timeline the run's audio starts.</param>
        /// <param name="packets">How many packets to send.</param>
        public async Task FollowAsync(Pictures? video, TimeSpan from, int packets)
        {
            for (int i = 0; i < packets; i++)
            {
                int before = video?.Left(Picture) ?? 0;
                TimeSpan at = await SendAsync();
                if (video is null)
                {
                    continue;
                }

                TimeSpan left = Sink.Sent - from;
                int due = video.Times.Count(time => time < left);
                await Wait.UntilAsync(() => video.Left(Picture) >= due);
                Shown[] shown = [.. Picture.All.Where(frame => video.Owns(frame.Mark))];
                Assert.Equal(due, shown.Length);
                foreach (Shown frame in shown[before..])
                {
                    TimeSpan capture = video.Times[frame.Mark - video.FirstMark];
                    Assert.True(capture < frame.Sent - from, $"Frame {frame.Mark} at {capture} left when only {frame.Sent - from} had.");

                    // Stamped with the time it left: between its packet and one audio frame later.
                    Assert.InRange(frame.Captured, at, at + Frame);
                }
            }
        }

        public async Task FinishAsync(Task playing)
        {
            await Wait.UntilAsync(() =>
            {
                if (playing.IsCompleted)
                {
                    return true;
                }

                Sink.Send();
                Clock.Advance(Tick);
                return false;
            });
        }

        public ValueTask DisposeAsync() => Call.DisposeAsync();
    }

    /// <summary>A frame as it left: its mark, the time it was stamped with, and what of the audio's timeline had left then.</summary>
    private sealed record Shown(byte Mark, TimeSpan Captured, TimeSpan Sent);

    private sealed class PictureEnd(Stage stage) : IVideoSink
    {
        private readonly List<Shown> shown = [];

        public int Count
        {
            get
            {
                lock (shown)
                {
                    return shown.Count;
                }
            }
        }

        public Shown[] All
        {
            get
            {
                lock (shown)
                {
                    return [.. shown];
                }
            }
        }

        public byte[] Marks => [.. All.Select(frame => frame.Mark)];

        public Shown At(int index) => All[index];

        public bool TryWrite(in VideoFrame frame)
        {
            var seen = new Shown(frame.Y.Data.Span[0], frame.CaptureTime ?? TimeSpan.MinValue, stage.Sink.Sent);

            lock (shown)
            {
                shown.Add(seen);
            }

            return true;
        }

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            TryWrite(frame.Frame);
            frame.Dispose();
            return true;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>An outbound path that queues what is written and sends a packet when told to, as a pacer does.</summary>
    private sealed class PacedSink : IClearableAudioSink, IAudioPlaybackTracker
    {
        private readonly object gate = new();
        private IAudioPlaybackObserver? observer;
        private long sent;
        private long queued;
        private int frames;

        public int Frames => Volatile.Read(ref frames);

        public TimeSpan Sent
        {
            get
            {
                lock (gate)
                {
                    return Frame * sent;
                }
            }
        }

        public TimeSpan QueuedDuration
        {
            get
            {
                lock (gate)
                {
                    return Frame * queued;
                }
            }
        }

        public AudioFormat? PreferredFormat => TestCall.Pcm8k;

        public AudioSinkState State => AudioSinkState.Open;

        public AudioPlaybackAccuracy PlaybackAccuracy => AudioPlaybackAccuracy.Sent;

        public void Send()
        {
            lock (gate)
            {
                if (queued > 0)
                {
                    queued--;
                    sent++;
                    observer?.OnPlaybackProgress(Frame * sent);
                }
            }
        }

        public void GetPlaybackPosition(out TimeSpan played, out TimeSpan written)
        {
            lock (gate)
            {
                played = Frame * sent;
                written = Frame * (sent + queued);
            }
        }

        public TimeSpan MarkPlaybackPosition() => Frame * (sent + queued);

        public void SetPlaybackObserver(IAudioPlaybackObserver? next)
        {
            lock (gate)
            {
                observer = next;
            }
        }

        public bool TryWrite(in AudioFrame frame)
        {
            lock (gate)
            {
                queued++;
                frames++;
                return true;
            }
        }

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            TryWrite(frame);
            return ValueTask.CompletedTask;
        }

        public ValueTask ClearAsync(CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                TimeSpan discarded = Frame * queued;
                queued = 0;
                observer?.OnPlaybackCleared(Frame * sent, discarded);
            }

            return ValueTask.CompletedTask;
        }

        public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
        {
            while (QueuedDuration > TimeSpan.Zero)
            {
                await Task.Delay(1, cancellationToken);
            }
        }

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>A voice of 20 ms frames that can run dry at one of them.</summary>
    private sealed class GatedAudio(int frames) : IAudioSource
    {
        private readonly byte[] data = new byte[320];
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int read;

        public int? HoldAt { get; init; }

        public int Read => Volatile.Read(ref read);

        public AudioFormat Format => TestCall.Pcm8k;

        public bool CanChangeFormat => false;

        public AudioSourceState State => AudioSourceState.Open;

        public void Release() => released.TrySetResult();

        public bool TryRead(out AudioFrame frame)
        {
            frame = default;
            return false;
        }

        public async ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (read == HoldAt)
            {
                await released.Task.WaitAsync(cancellationToken);
            }

            if (read >= frames)
            {
                return new AudioReadResult { HasFrame = false };
            }

            Interlocked.Increment(ref read);
            BinaryPrimitives.WriteInt16LittleEndian(data, (short)read);
            return new AudioReadResult { HasFrame = true, Frame = new AudioFrame { Data = data, Format = Format, SamplesPerChannel = 160 } };
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Numbered frames, all ready at once, as a renderer faster than real time has them.</summary>
    private sealed class Pictures(TimeSpan?[] at, byte firstMark = 1) : IVideoSource
    {
        private int read;
        private readonly Leases own = new();

        public byte FirstMark => firstMark;

        public TimeSpan[] Times => [.. at.Select(time => time ?? TimeSpan.MaxValue)];

        public int Returned => own.Returned;

        public int Read => Volatile.Read(ref read);

        public bool Disposed { get; private set; }

        public bool Owns(byte mark) => mark >= firstMark && mark < firstMark + at.Length;

        public int Left(PictureEnd end) => end.All.Count(shown => Owns(shown.Mark));

        public void AssertDisposed() => own.AssertAllReturned();

        public ValueTask<OwnedVideoFrame?> ReadAsync(CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return ValueTask.FromCanceled<OwnedVideoFrame?>(cancellationToken);
            }

            if (read >= at.Length)
            {
                return new ValueTask<OwnedVideoFrame?>((OwnedVideoFrame?)null);
            }

            int index = read++;
            return new ValueTask<OwnedVideoFrame?>(own.Frame((byte)(firstMark + index), at[index]));
        }

        public ValueTask DisposeAsync()
        {
            Disposed = true;
            return ValueTask.CompletedTask;
        }
    }

    /// <summary>A source whose read pays no attention to its token.</summary>
    private sealed class Deaf : IVideoSource
    {
        private readonly TaskCompletionSource<OwnedVideoFrame?> next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int reads;

        public void Yield(OwnedVideoFrame frame) => next.SetResult(frame);

        public void Fail(Exception exception) => next.SetException(exception);

        // One frame; the read after it never ends.
        public ValueTask<OwnedVideoFrame?> ReadAsync(CancellationToken cancellationToken = default) =>
            new(Interlocked.Increment(ref reads) == 1 ? next.Task : new TaskCompletionSource<OwnedVideoFrame?>().Task);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Frames whose leases are counted; each must come back exactly once.</summary>
    private sealed class Leases
    {
        private int rented;
        private int returned;

        public int Returned => Volatile.Read(ref returned);

        public OwnedVideoFrame Frame(byte mark, TimeSpan? captureTime)
        {
            var lease = new Lease(this, new byte[Small.ByteLength]);
            lease.Memory.Span[0] = mark;
            Interlocked.Increment(ref rented);
            return new OwnedVideoFrame
            {
                Frame = VideoFrame.CreateContiguous(Small, lease.Memory) with { CaptureTime = captureTime },
                Lease = lease
            };
        }

        public void AssertAllReturned() => Assert.Equal(Volatile.Read(ref rented), Returned);

        private sealed class Lease(Leases owner, byte[] buffer) : IByteBufferLease
        {
            private int disposed;

            public Memory<byte> Memory => buffer;

            public void Dispose()
            {
                Assert.Equal(0, Interlocked.Exchange(ref disposed, 1));
                Interlocked.Increment(ref owner.returned);
            }
        }
    }
}
