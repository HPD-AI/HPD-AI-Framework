#nullable enable

using HPD.Audio.Primitives;
using HPD.Buffers;
using HPD.Calls;
using HPD.Video.Primitives;

namespace HPD.Calls.Tests;

/// <summary>
/// What a bridge needs of a call (V-S8 design sections 4.2 to 4.5): an ended picture, the peer's wish, two wishes to
/// receive, the clock of a pair, and who owns what is sent.
/// </summary>
public sealed class CallBridgingSupportTests
{
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);
    private static readonly VideoFrameFormat Small = new() { PixelFormat = VideoPixelFormat.I420, Width = 4, Height = 4 };

    // --- EndPicture -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task EndPicture_SaysItOnce_AndTheNextWriteSaysThatOneBeganAgain()
    {
        await using var call = new TestCall("end");
        var end = new SendingEnd();
        CallVideoRoute route = Camera(call, end);
        call.Connect();

        // Before the first write there is no picture to end.
        call.Video.EndPicture();
        Assert.Empty(end.Log);

        Assert.True(call.Video.Outbound.TryWrite(Picture(1)));
        call.Video.EndPicture();
        call.Video.EndPicture();
        Assert.Equal(["1", "forget", "ended"], end.Log);

        Assert.True(call.Video.Outbound.TryWrite(Picture(2)));
        Assert.True(call.Video.Outbound.TryWrite(Picture(3)));
        Assert.Equal(["1", "forget", "ended", "2", "began", "3"], end.Log);

        call.Video.EndPicture();
        Assert.Equal(["forget", "ended"], end.Log[^2..]);
        route.ForgetPicture();
    }

    [Fact]
    public async Task EndPicture_DropsWhatWaitsToBeSent_AndWhatWouldBeCarriedOver()
    {
        await using var call = new TestCall("end");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(false, false);
        call.Connect();

        // Written while nothing is sent: kept, then ended. It does not leave when the peer takes video.
        Assert.True(call.Video.Outbound.TryWrite(Picture(1)));
        call.Video.EndPicture();
        var end = new SendingEnd();
        route.AttachSender(end, end.ForceKeyFrame, forgetPicture: end.Forget);
        route.SetDirections(false, true);
        Assert.DoesNotContain("1", end.Log);
        Assert.Equal(1, call.Video.Statistics.Outbound.Source.SkippedFrames);

        // A picture that a replaced sending end held is not brought back.
        Assert.True(call.Video.Outbound.TryWrite(Picture(2)));
        long mark = route.PictureMark;
        route.AttachSender(null, null);
        call.Video.EndPicture();
        var next = new SendingEnd();
        route.AttachSender(next, next.ForceKeyFrame);
        route.CarryPicture(new OwnedVideoFrame { Frame = Picture(2), Lease = new Lease() }, sent: true, mark);
        Assert.Equal(["key"], next.Log);
    }

    [Fact]
    public async Task EndPicture_WithoutVideo_OrAfterTheCall_DoesNothing()
    {
        await using var call = new TestCall("end");
        call.Video.EndPicture();

        var ended = new TestCall("ended");
        var end = new SendingEnd();
        Camera(ended, end);
        ended.Connect();
        Assert.True(ended.Video.Outbound.TryWrite(Picture(1)));
        await ended.HangUpAsync();
        ended.Video.EndPicture();
        Assert.DoesNotContain("ended", end.Log);
    }

    [Fact]
    public async Task EndPicture_WhileAPlaybackSendsAPicture_WaitsForItsEnd_UnlessTheApplicationWritesAgain()
    {
        await using var call = new TestCall("end");
        var end = new SendingEnd();
        CallVideoRoute route = Camera(call, end);
        var sink = new CallPictureTests.PacedSink();
        call.AttachOutboundTarget(sink);
        call.Connect();
        Assert.True(call.Video.Outbound.TryWrite(Picture(1)));

        // The playback goes first: nothing ends while it sends.
        using var cancel = new CancellationTokenSource();
        Task playing = call.PlayAsync(new Silence(), new BoundedVideoFramePipe(1), cancel.Token);
        call.Video.EndPicture();
        Assert.Equal(["1"], end.Log);
        await cancel.CancelAsync();
        await playing.WaitAsync(Wait.Timeout);
        Assert.Equal(["1", "forget", "ended"], end.Log);

        // A write meanwhile says that the picture goes on.
        Assert.True(call.Video.Outbound.TryWrite(Picture(2)));
        end.Log.Clear();
        using var again = new CancellationTokenSource();
        playing = call.PlayAsync(new Silence(), new BoundedVideoFramePipe(1), again.Token);
        call.Video.EndPicture();
        Assert.True(call.Video.Outbound.TryWrite(Picture(3)));
        await again.CancelAsync();
        await playing.WaitAsync(Wait.Timeout);
        Assert.Empty(end.Log);

        // A paused playback holds nothing back.
        using var last = new CancellationTokenSource();
        playing = call.PlayAsync(new Silence(), new BoundedVideoFramePipe(1), last.Token);
        await call.Audio.PauseAsync();
        call.Video.EndPicture();
        Assert.Equal(["forget", "ended"], end.Log);
        await last.CancelAsync();
        await playing.WaitAsync(Wait.Timeout);
        route.ForgetPicture();
    }

    // --- the peer's wish ------------------------------------------------------------------------------------------

    [Fact]
    public async Task PeerRequest_IsWhatTheCallKindSays_AndAPauseHoldsTheSending()
    {
        await using var call = new TestCall("peer");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(false, true);
        call.Connect();
        Assert.Same(VideoReceiveRequest.Full, call.Video.State.PeerRequest);
        Assert.Same(VideoReceiveRequest.Full, default(CallVideoState).PeerRequest);

        var asked = new VideoReceiveRequest { MaxWidth = 320, MaxHeight = 180, MaxFrameRate = 15 };
        route.SetPeerRequest(asked);
        Assert.Equal(asked, call.Video.State.PeerRequest);
        Assert.Equal(VideoPause.None, call.Video.State.SendPause);

        route.SetPeerRequest(VideoReceiveRequest.Paused);
        Assert.Equal(VideoPause.Requested, call.Video.State.SendPause);
        Assert.True(call.Video.State.PeerRequest.IsPaused);

        // A value of 0 or less is no limit, and nothing asked reads as one value.
        route.SetPeerRequest(new VideoReceiveRequest { MaxWidth = 0, MaxFrameRate = -1 });
        Assert.Equal(VideoPause.None, call.Video.State.SendPause);
        Assert.Same(VideoReceiveRequest.Full, call.Video.State.PeerRequest);
        Assert.Equal(new CallVideoState(), new CallVideoState { PeerRequest = new VideoReceiveRequest() });
    }

    // --- two wishes -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task ABridgesWish_LiesBesideTheApplications_AndTheSmallerCounts()
    {
        await using var call = new TestCall("wishes");
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(true, false);
        call.Connect();
        int changes = 0;
        route.AttachReceiveWanted(() => changes++);
        var application = new VideoReceiveRequest { MaxWidth = 640, MaxFrameRate = 10 };
        call.Video.ReceiveRequest = application;

        call.Video.BridgeReceiveRequest = new VideoReceiveRequest { MaxWidth = 320, MaxHeight = 180, MaxFrameRate = 30 };
        Assert.Equal(new VideoReceiveRequest { MaxWidth = 320, MaxHeight = 180, MaxFrameRate = 10 }, route.ReceiveWanted.Request);
        Assert.Equal(application, call.Video.ReceiveRequest);
        Assert.Equal(2, changes);

        // A larger wish of the bridge changes nothing.
        call.Video.BridgeReceiveRequest = new VideoReceiveRequest { MaxWidth = 1280 };
        Assert.Equal(application, route.ReceiveWanted.Request);
        int before = changes;
        call.Video.BridgeReceiveRequest = new VideoReceiveRequest { MaxWidth = 1920 };
        Assert.Equal(before, changes);

        // The bridge's pause stops the taking, and ending it brings the application's wish back.
        await using var read = call.Video.ReadAsync().GetAsyncEnumerator();
        ValueTask<bool> next = read.MoveNextAsync();
        IOwnedVideoFrameSink sink = route.InboundSink;
        call.Video.BridgeReceiveRequest = VideoReceiveRequest.Paused;
        Assert.True(route.ReceiveWanted.IsPaused);
        Assert.Equal(VideoPause.Requested, call.Video.State.ReceivePause);
        Assert.False(sink.TryWrite(new OwnedVideoFrame { Frame = Picture(1), Lease = new Lease() }));

        call.Video.BridgeReceiveRequest = VideoReceiveRequest.Full;
        Assert.False(route.ReceiveWanted.IsPaused);
        Assert.Equal(application, route.ReceiveWanted.Request);
        Assert.True(route.InboundSink.TryWrite(new OwnedVideoFrame { Frame = Picture(2), Lease = new Lease() }));
        Assert.True(await next.AsTask().WaitAsync(Wait.Timeout));
        read.Current.Dispose();
    }

    [Fact]
    public async Task ABridgesClaim_IsOnePerCall_AndGivingItBackTakesItsWishesOff()
    {
        await using var call = new TestCall("claim");
        CallVideoRoute route = call.SupportCamera();
        var reduced = new List<bool>();
        route.AttachSourceReduced(reduced.Add);

        CallBridgeLeg leg = CallBridgeLeg.TryClaim(call)!;
        Assert.Null(CallBridgeLeg.TryClaim(call));
        leg.SetReceiveRequest(call.Video, VideoReceiveRequest.Paused);
        leg.SetReceiveRequest(call.Screen, VideoReceiveRequest.Paused);
        leg.SetReducesSource(call.Video, true);
        leg.SetReducesSource(call.Video, true);
        await using var other = new TestCall("other");
        Assert.Throws<ArgumentException>(() => leg.SetReducesSource(other.Video, true));

        leg.Dispose();
        Assert.Same(VideoReceiveRequest.Full, call.Video.BridgeReceiveRequest);
        Assert.Same(VideoReceiveRequest.Full, call.Screen.BridgeReceiveRequest);
        Assert.Equal([true, false], reduced);

        // Given back: what the old one says changes nothing, and it does not give back another's claim.
        CallBridgeLeg next = CallBridgeLeg.TryClaim(call)!;
        leg.SetReceiveRequest(call.Video, VideoReceiveRequest.Paused);
        Assert.False(leg.TryWrite(call.Video, new OwnedVideoFrame { Frame = Picture(1), Lease = new Lease() }));
        leg.Dispose();
        Assert.Same(VideoReceiveRequest.Full, call.Video.BridgeReceiveRequest);
        Assert.Null(CallBridgeLeg.TryClaim(call));
        next.Dispose();
    }

    // --- one owner of what is sent ----------------------------------------------------------------------------------

    [Fact]
    public async Task APlayback_IsSeenToSend_AndNotWhilePaused_AndOnlyInItsOwnMedia()
    {
        await using var call = new TestCall("owner");
        var end = new SendingEnd();
        Camera(call, end);
        var sink = new CallPictureTests.PacedSink();
        call.AttachOutboundTarget(sink);
        call.Connect();
        using CallBridgeLeg leg = CallBridgeLeg.TryClaim(call)!;
        Assert.False(leg.IsPlaybackSending(call.Audio));
        Assert.False(leg.IsPlaybackSending(call.Video));
        Assert.True(leg.TryWrite(call.Video, new OwnedVideoFrame { Frame = Picture(1), Lease = new Lease() }));

        using var cancel = new CancellationTokenSource();
        Task playing = call.PlayAsync(new Silence(), new BoundedVideoFramePipe(1), cancel.Token);
        Assert.True(leg.IsPlaybackSending(call.Audio));
        Assert.True(leg.IsPlaybackSending(call.Video));
        Assert.False(leg.IsPlaybackSending(call.ScreenAudio));
        Assert.False(leg.IsPlaybackSending(call.Screen));
        var dropped = new Lease();
        Assert.True(leg.TryWrite(call.Video, new OwnedVideoFrame { Frame = Picture(2), Lease = dropped }));
        Assert.True(dropped.Disposed);
        Assert.Equal(["1"], end.Log);

        await call.Audio.PauseAsync();
        Assert.False(leg.IsPlaybackSending(call.Audio));
        Assert.False(leg.IsPlaybackSending(call.Video));
        Assert.True(leg.TryWrite(call.Video, new OwnedVideoFrame { Frame = Picture(3), Lease = new Lease() }));
        Assert.Equal(["1", "3"], end.Log);

        // The application's own writes go on being held until the playback ends.
        Assert.True(call.Video.Outbound.TryWrite(Picture(4)));
        Assert.Equal(["1", "3"], end.Log);

        await cancel.CancelAsync();
        await playing.WaitAsync(Wait.Timeout);
        Assert.False(leg.IsPlaybackSending(call.Audio));

        // A voice alone is a playback of the voice alone.
        using var voiceOnly = new CancellationTokenSource();
        playing = call.Audio.PlayAsync(new Silence(), voiceOnly.Token);
        Assert.True(leg.IsPlaybackSending(call.Audio));
        Assert.False(leg.IsPlaybackSending(call.Video));
        await voiceOnly.CancelAsync();
        await playing.WaitAsync(Wait.Timeout);
    }

    // --- the clock of a pair ------------------------------------------------------------------------------------------

    [Fact]
    public async Task APicture_WaitsUntilTheSoundOfItsMomentHasLeft_AndALateOneNotAtAll()
    {
        await using var pair = new Pair();

        // No sound with a capture time yet: nothing to wait for.
        Assert.True(pair.IsDue(1000));

        pair.Write(1000);
        pair.Write(1020);
        pair.Write(1040);
        Assert.False(pair.IsDue(1030));
        Assert.True(pair.IsDue(990));
        pair.Sink.Send();
        Assert.False(pair.IsDue(1030));
        pair.Sink.Send();
        Assert.True(pair.IsDue(1030));
        Assert.False(pair.IsDue(1050));
        Assert.Equal(TimeSpan.FromMilliseconds(1040), pair.Clock.Left);
    }

    [Fact]
    public async Task ASoundThatPauses_IsWaitedForNoLongerThanItsPause_AndOnlyOnceAllOfItHasLeft()
    {
        await using var pair = new Pair();
        pair.Write(1000);
        long arrived = pair.Time.GetTimestamp();
        pair.Time.Advance(TimeSpan.FromMilliseconds(100));
        Assert.False(pair.Clock.IsDue(TimeSpan.FromSeconds(2), arrived));
        pair.Time.Advance(TimeSpan.FromMilliseconds(1));

        // Paused, but what was written is still queued.
        Assert.False(pair.Clock.IsDue(TimeSpan.FromSeconds(2), arrived));
        pair.Sink.Send();
        Assert.True(pair.Clock.IsDue(TimeSpan.FromSeconds(2), arrived));
    }

    [Fact]
    public async Task APicture_WaitsHalfASecondAtMost()
    {
        await using var pair = new Pair();
        pair.Write(1000);
        long arrived = pair.Time.GetTimestamp();
        pair.Time.Advance(TimeSpan.FromMilliseconds(499));
        Assert.False(pair.Clock.IsDue(TimeSpan.FromMilliseconds(1010), arrived));
        pair.Time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.True(pair.Clock.IsDue(TimeSpan.FromMilliseconds(1010), arrived));
    }

    [Fact]
    public async Task DroppedSound_CountsAsLeft_OnceWhatWasWrittenBeforeItHas()
    {
        await using var pair = new Pair();
        pair.Write(1000);
        pair.Write(1020);
        pair.Clock.Dropped(TimeSpan.FromMilliseconds(1060));
        Assert.False(pair.IsDue(1050));
        pair.Sink.Send();
        Assert.False(pair.IsDue(1050));
        pair.Sink.Send();
        Assert.True(pair.IsDue(1050));

        // With nothing queued it has left at once.
        pair.Clock.Dropped(TimeSpan.FromMilliseconds(1100));
        Assert.True(pair.IsDue(1090));
    }

    [Fact]
    public async Task SoundThatIsNotSent_IsNotWaitedFor_AndAStampIsTheTimeThePictureLeaves()
    {
        await using var pair = new Pair();
        pair.Write(1000);
        pair.Call.SetDirections(canReceive: true, canSend: false);
        Assert.False(pair.Clock.IsForwarding);
        Assert.True(pair.IsDue(1010));

        pair.Time.Advance(TimeSpan.FromSeconds(3));
        var lease = new Lease();
        OwnedVideoFrame stamped = pair.Clock.Stamp(new OwnedVideoFrame { Frame = Picture(1) with { CaptureTime = Frame }, Lease = lease });
        Assert.Equal(pair.Time.Elapsed, stamped.Frame.CaptureTime);
        Assert.Same(lease, stamped.Lease);
    }

    private static VideoFrame Picture(byte mark)
    {
        var data = new byte[Small.ByteLength];
        data[0] = mark;
        return VideoFrame.CreateContiguous(Small, data);
    }

    private static CallVideoRoute Camera(TestCall call, SendingEnd end)
    {
        CallVideoRoute route = call.SupportCamera();
        route.SetDirections(false, true);
        route.AttachSender(end, static () => { }, forgetPicture: end.Forget);
        route.AttachPictureEnded(ended => end.Log.Add(ended ? "ended" : "began"));
        return route;
    }

    private sealed class Pair : IAsyncDisposable
    {
        public Pair()
        {
            Call = new TestCall("pair", clock: Time);
            Call.AttachOutboundTarget(Sink);
            Call.Connect();
            Clock = new PairClock(Call.Audio, Time);
        }

        public TestTimeProvider Time { get; } = new();

        public TestCall Call { get; }

        public CallPictureTests.PacedSink Sink { get; } = new();

        public PairClock Clock { get; }

        // 20 ms of sound captured from this time on.
        public void Write(int milliseconds)
        {
            Assert.True(Call.Audio.Outbound.TryWrite(new AudioFrame { Data = new byte[320], Format = TestCall.Pcm8k, SamplesPerChannel = 160 }));
            Clock.Written(TimeSpan.FromMilliseconds(milliseconds) + Frame, Frame);
        }

        public bool IsDue(int milliseconds) => Clock.IsDue(TimeSpan.FromMilliseconds(milliseconds), Time.GetTimestamp());

        public ValueTask DisposeAsync() => Call.DisposeAsync();
    }

    // A voice that never ends and never says anything, so that a playback runs until it is stopped.
    private sealed class Silence : IAudioSource
    {
        public AudioFormat Format => TestCall.Pcm8k;

        public bool CanChangeFormat => false;

        public AudioSourceState State => AudioSourceState.Open;

        public bool TryRead(out AudioFrame frame)
        {
            frame = default;
            return false;
        }

        public async ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return default;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Lease : IByteBufferLease
    {
        public bool Disposed { get; private set; }

        public Memory<byte> Memory { get; } = new byte[Small.ByteLength];

        public void Dispose() => Disposed = true;
    }

    private sealed class SendingEnd : IVideoSink
    {
        public List<string> Log { get; } = [];

        public void ForceKeyFrame() => Log.Add("key");

        public void Forget() => Log.Add("forget");

        public bool TryWrite(in VideoFrame frame)
        {
            Log.Add(frame.Y.Data.Span[0].ToString(System.Globalization.CultureInfo.InvariantCulture));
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
}
