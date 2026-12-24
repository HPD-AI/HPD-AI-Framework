#nullable enable

using HPD.Calls;
using HPD.Audio.Primitives;

namespace HPD.Calls.Tests;

/// <summary>
/// <see cref="CallAudio.Playback"/> over a sink that tracks its own playback (driven by the test) and over one that does
/// not: the timeline, marks and their order and bound, clears and their cut, the call ending, re-attachment, the events
/// and their drop counter, and what <see cref="CallAudio.PlayAsync(IAudioSource, CancellationToken)"/> reports.
/// </summary>
public sealed class PlaybackProgressTests
{
    private static readonly AudioFormat Mono8k = TestCall.Pcm8k;
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task Timeline_StartsAtZero_AndFollowsTheTrackingSink()
    {
        await using var call = new TestCall("timeline");
        Assert.Equal(TimeSpan.Zero, call.Audio.Playback.Played);
        Assert.Equal(TimeSpan.Zero, call.Audio.Playback.Queued);
        Assert.Equal(AudioPlaybackAccuracy.Sent, call.Audio.Playback.Accuracy);

        var sink = new TrackingSink(Mono8k) { Accuracy = AudioPlaybackAccuracy.CarrierConfirmed };
        call.AttachOutboundTarget(sink);
        call.Connect();
        Assert.Equal(AudioPlaybackAccuracy.CarrierConfirmed, call.Audio.Playback.Accuracy);

        WriteFrames(call, 5);
        Assert.Equal(TimeSpan.Zero, call.Audio.Playback.Played);
        Assert.Equal(Frame * 5, call.Audio.Playback.Queued);

        sink.Play(Frame * 2);
        Assert.Equal(Frame * 2, call.Audio.Playback.Played);
        Assert.Equal(Frame * 3, call.Audio.Playback.Queued);
    }

    [Fact]
    public async Task Mark_AtAnEmptyQueue_ResolvesPlayedAtOnce_WithAnEvent()
    {
        await using var call = ConnectedCall(out TrackingSink sink);
        await using IAsyncEnumerator<AudioPlaybackEvent> events = call.Audio.Playback.ReadEventsAsync().GetAsyncEnumerator();
        Task<bool> next = events.MoveNextAsync().AsTask();

        AudioPlaybackMark mark = call.Audio.Playback.Mark("empty");

        Assert.True(mark.Reached.IsCompleted);
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await mark.Reached);
        Assert.Equal(TimeSpan.Zero, mark.Position);
        Assert.Equal("empty", mark.Name);
        Assert.True(await next.WaitAsync(Wait.Timeout));
        Assert.Equal(AudioPlaybackEventKind.MarkReached, events.Current.Kind);
        Assert.Same(mark, events.Current.Mark);
    }

    [Fact]
    public async Task Marks_ResolveInOrder_AsThePlayedPositionReachesThem()
    {
        await using var call = ConnectedCall(out TrackingSink sink);
        WriteFrames(call, 2);
        AudioPlaybackMark first = call.Audio.Playback.Mark("first");
        WriteFrames(call, 3);
        AudioPlaybackMark second = call.Audio.Playback.Mark("second");
        AudioPlaybackMark third = call.Audio.Playback.Mark("third");

        Assert.Equal(Frame * 2, first.Position);
        Assert.Equal(Frame * 5, second.Position);
        Assert.Equal(Frame * 5, third.Position);
        Assert.Equal(3, sink.MarksPlaced);

        sink.Play(Frame);
        Assert.False(first.Reached.IsCompleted);
        sink.Play(Frame * 2);
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await first.Reached.WaitAsync(Wait.Timeout));
        Assert.False(second.Reached.IsCompleted);

        sink.Play(Frame * 5);
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await second.Reached.WaitAsync(Wait.Timeout));
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await third.Reached.WaitAsync(Wait.Timeout));
    }

    [Fact]
    public async Task Clear_ResolvesPendingMarksAsCleared_AndReturnsTheSinksCut()
    {
        await using var call = ConnectedCall(out TrackingSink sink);
        await using IAsyncEnumerator<AudioPlaybackEvent> events = call.Audio.Playback.ReadEventsAsync().GetAsyncEnumerator();
        Task<bool> next = events.MoveNextAsync().AsTask();
        WriteFrames(call, 10);
        AudioPlaybackMark early = call.Audio.Playback.Mark();
        WriteFrames(call, 10);
        AudioPlaybackMark late = call.Audio.Playback.Mark();
        sink.Play(Frame * 4);

        AudioPlaybackClear cut = await call.Audio.ClearAsync();

        Assert.Equal(new AudioPlaybackClear(Frame * 4, Frame * 16), cut);
        Assert.Equal(AudioPlaybackMarkOutcome.Cleared, await early.Reached.WaitAsync(Wait.Timeout));
        Assert.Equal(AudioPlaybackMarkOutcome.Cleared, await late.Reached.WaitAsync(Wait.Timeout));
        Assert.Equal(1, sink.Clears);
        Assert.Equal(Frame * 4, call.Audio.Playback.Played);
        Assert.Equal(TimeSpan.Zero, call.Audio.Playback.Queued);

        Assert.True(await next.WaitAsync(Wait.Timeout));
        AudioPlaybackEvent cleared = events.Current;
        Assert.Equal(AudioPlaybackEventKind.Cleared, cleared.Kind);
        Assert.Equal(cut, cleared.Clear);
        Assert.Equal(cut.PlayedAt, cleared.Position);

        // The timeline continues from the cut.
        WriteFrames(call, 1);
        Assert.Equal(Frame * 5, call.Audio.Playback.Mark().Position);
    }

    [Fact]
    public async Task Clear_ThroughTheSinkDirectly_StillResolvesMarksAndReportsTheCut()
    {
        await using var call = ConnectedCall(out TrackingSink sink);
        WriteFrames(call, 3);
        AudioPlaybackMark mark = call.Audio.Playback.Mark();

        await ((IClearableAudioSink)call.Audio.Outbound).ClearAsync();

        Assert.Equal(AudioPlaybackMarkOutcome.Cleared, await mark.Reached.WaitAsync(Wait.Timeout));
    }

    [Fact]
    public async Task Clear_OnASinkThatReportsNoCut_CutsWhereThePlaybackStands()
    {
        await using var call = ConnectedCall(out TrackingSink sink);
        sink.ReportClears = false;
        WriteFrames(call, 3);
        sink.Play(Frame);
        AudioPlaybackMark mark = call.Audio.Playback.Mark();

        AudioPlaybackClear cut = await call.Audio.ClearAsync();

        Assert.Equal(new AudioPlaybackClear(Frame, Frame * 2), cut);
        Assert.Equal(AudioPlaybackMarkOutcome.Cleared, await mark.Reached.WaitAsync(Wait.Timeout));
    }

    [Fact]
    public async Task Clear_OnACallThatDoesNotSend_DiscardsNothing()
    {
        await using var call = new TestCall("silent", canSend: false);

        Assert.Equal(default, await call.Audio.ClearAsync());

        await using var late = new TestCall("late", createEndpoints: false);
        Assert.Equal(default, await late.Audio.ClearAsync());
    }

    [Fact]
    public async Task CallEnd_ResolvesPendingMarksAsCallEnded_AndEndsTheEventReaders()
    {
        var call = ConnectedCall(out TrackingSink sink);
        WriteFrames(call, 3);
        AudioPlaybackMark mark = call.Audio.Playback.Mark();
        Task<List<AudioPlaybackEvent>> reading = ReadAllEventsAsync(call);

        await call.HangUpAsync();

        Assert.Equal(AudioPlaybackMarkOutcome.CallEnded, await mark.Reached.WaitAsync(Wait.Timeout));
        await reading.WaitAsync(Wait.Timeout);
        AudioPlaybackMark after = call.Audio.Playback.Mark();
        Assert.Equal(AudioPlaybackMarkOutcome.CallEnded, await after.Reached);
        Assert.Empty(await ReadAllEventsAsync(call).WaitAsync(Wait.Timeout));
        Assert.Null(sink.Observer);
    }

    [Fact]
    public async Task CallFailure_ResolvesPendingMarksAsCallEnded()
    {
        await using var call = ConnectedCall(out _);
        WriteFrames(call, 3);
        AudioPlaybackMark mark = call.Audio.Playback.Mark();

        call.FailWith(CallFailure.MediaTimeout);

        Assert.Equal(AudioPlaybackMarkOutcome.CallEnded, await mark.Reached.WaitAsync(Wait.Timeout));
    }

    [Fact]
    public async Task Marks_AreBoundedAt256Pending_WithInvalidOperationException()
    {
        await using var call = ConnectedCall(out TrackingSink sink);
        WriteFrames(call, 1);
        var marks = new List<AudioPlaybackMark>();
        for (int i = 0; i < AudioPlayback.MaxPendingMarks; i++)
        {
            marks.Add(call.Audio.Playback.Mark());
        }

        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() => call.Audio.Playback.Mark());
        Assert.Contains("256", refused.Message, StringComparison.Ordinal);
        Assert.Equal(AudioPlayback.MaxPendingMarks, sink.MarksPlaced);

        // Once they resolve there is room again; a mark at the empty queue never counts against the bound.
        sink.Play(Frame);
        await Task.WhenAll(marks.Select(mark => mark.Reached)).WaitAsync(Wait.Timeout);
        Assert.All(marks, mark => Assert.Equal(AudioPlaybackMarkOutcome.Played, mark.Reached.Result));
        WriteFrames(call, 1);
        Assert.False(call.Audio.Playback.Mark().Reached.IsCompleted);
    }

    [Fact]
    public async Task Events_ReportStartedMarkReachedClearedAndDrained_PerChangeNotPerFrame()
    {
        await using var call = ConnectedCall(out TrackingSink sink);
        Task<List<AudioPlaybackEvent>> reading = ReadAllEventsAsync(call);
        await Task.Delay(20);
        WriteFrames(call, 10);
        AudioPlaybackMark mark = call.Audio.Playback.Mark();
        sink.Start();
        for (int i = 1; i <= 10; i++)
        {
            sink.Play(Frame * i);
        }

        sink.Drain();
        WriteFrames(call, 5);
        sink.Start();
        await call.Audio.ClearAsync();
        await call.HangUpAsync();

        List<AudioPlaybackEvent> events = await reading.WaitAsync(Wait.Timeout);
        Assert.Equal(
            [AudioPlaybackEventKind.Started, AudioPlaybackEventKind.MarkReached, AudioPlaybackEventKind.Drained, AudioPlaybackEventKind.Started, AudioPlaybackEventKind.Cleared],
            events.Select(change => change.Kind));
        Assert.Equal(TimeSpan.Zero, events[0].Position);
        Assert.Same(mark, events[1].Mark);
        Assert.Equal(Frame * 10, events[2].Position);
        Assert.Equal(Frame * 10, events[3].Position);
        Assert.Equal(new AudioPlaybackClear(Frame * 10, Frame * 5), events[4].Clear);
    }

    [Fact]
    public async Task Events_AReaderThatFallsBehind_LosesTheOldest_AndTheDropsAreCounted()
    {
        await using var call = ConnectedCall(out _);
        await using IAsyncEnumerator<AudioPlaybackEvent> events = call.Audio.Playback.ReadEventsAsync().GetAsyncEnumerator();
        Task<bool> first = events.MoveNextAsync().AsTask();

        // Each mark at the empty queue reaches at once: one MarkReached event each.
        _ = call.Audio.Playback.Mark("0");
        Assert.True(await first.WaitAsync(Wait.Timeout));
        Assert.Equal("0", events.Current.Mark!.Name);

        // The reader is not reading now: of 200 more events it holds the newest 128 and drops 72.
        for (int i = 1; i <= 200; i++)
        {
            _ = call.Audio.Playback.Mark(i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        Assert.Equal(72, call.Audio.Playback.DroppedEvents);
        Assert.True(await events.MoveNextAsync());
        Assert.Equal("73", events.Current.Mark!.Name);
    }

    [Fact]
    public async Task Reattach_ContinuesTheTimeline_AndClearsMarksLeftOnTheOldPath()
    {
        await using var call = ConnectedCall(out TrackingSink first);
        WriteFrames(call, 10);
        first.Play(Frame * 6);
        AudioPlaybackMark stranded = call.Audio.Playback.Mark();
        Task<List<AudioPlaybackEvent>> reading = ReadAllEventsAsync(call);
        await Task.Delay(20);

        var second = new TrackingSink(Mono8k);
        second.Advance(Frame * 50);
        call.AttachOutboundTarget(second);

        Assert.Equal(AudioPlaybackMarkOutcome.Cleared, await stranded.Reached.WaitAsync(Wait.Timeout));
        Assert.Null(first.Observer);
        Assert.Equal(Frame * 6, call.Audio.Playback.Played);
        WriteFrames(call, 2);
        AudioPlaybackMark next = call.Audio.Playback.Mark();
        Assert.Equal(Frame * 8, next.Position);

        // The old path's progress no longer counts; the new path's does.
        first.Play(Frame * 10);
        Assert.Equal(Frame * 6, call.Audio.Playback.Played);
        second.Play(Frame * 52);
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await next.Reached.WaitAsync(Wait.Timeout));
        Assert.Equal(Frame * 8, call.Audio.Playback.Played);

        await call.HangUpAsync();
        List<AudioPlaybackEvent> events = await reading.WaitAsync(Wait.Timeout);
        AudioPlaybackEvent cleared = Assert.Single(events, change => change.Kind == AudioPlaybackEventKind.Cleared);
        Assert.Equal(new AudioPlaybackClear(Frame * 6, Frame * 4), cleared.Clear);
    }

    [Fact]
    public async Task Detach_ResolvesPendingMarksAsCleared()
    {
        await using var call = ConnectedCall(out _);
        WriteFrames(call, 3);
        AudioPlaybackMark mark = call.Audio.Playback.Mark();

        call.SetDirections(canReceive: true, canSend: false);

        Assert.Equal(AudioPlaybackMarkOutcome.Cleared, await mark.Reached.WaitAsync(Wait.Timeout));
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await call.Audio.Playback.Mark().Reached);
    }

    [Fact]
    public async Task Play_Completed_ReportsTheWholePlayback()
    {
        await using var call = ConnectedCall(out TrackingSink sink);
        sink.PlayOnFlush = true;
        WriteFrames(call, 3);
        sink.Play(Frame * 3);

        AudioPlaybackResult result = await call.Audio.PlayAsync(new short[160 * 5], Mono8k).WaitAsync(Wait.Timeout);

        Assert.Equal(new AudioPlaybackResult(Frame * 5, AudioPlaybackOutcome.Completed), result);
        Assert.Equal(Frame * 8, call.Audio.Playback.Played);
    }

    [Fact]
    public async Task Play_Cleared_ReportsWhatPlayedUpToTheCut()
    {
        var clock = new TestTimeProvider();
        await using var call = ConnectedCall(out TrackingSink sink, clock);
        WriteFrames(call, 2);
        sink.Play(Frame * 2);
        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(new short[8000], Mono8k);
        await Wait.UntilAsync(() => sink.Written >= 7);
        clock.Advance(Frame);
        await Wait.UntilAsync(() => sink.Written >= 8);

        // Six frames of the playback written (its 100 ms lead and one tick); three played when the clear lands.
        sink.Play(Frame * 5);
        AudioPlaybackClear cut = await call.Audio.ClearAsync();
        AudioPlaybackResult result = await playing.WaitAsync(Wait.Timeout);

        Assert.Equal(Frame * 5, cut.PlayedAt);
        Assert.Equal(new AudioPlaybackResult(Frame * 3, AudioPlaybackOutcome.Cleared), result);
    }

    [Fact]
    public async Task Play_ClearedFromTheSinkItself_AlsoEndsWithCleared()
    {
        var clock = new TestTimeProvider();
        await using var call = ConnectedCall(out TrackingSink sink, clock);
        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(new short[8000], Mono8k);
        await Wait.UntilAsync(() => sink.Written >= 1);
        sink.Play(Frame);

        await ((IClearableAudioSink)call.Audio.Outbound).ClearAsync();
        AudioPlaybackResult result = await playing.WaitAsync(Wait.Timeout);

        Assert.Equal(new AudioPlaybackResult(Frame, AudioPlaybackOutcome.Cleared), result);
    }

    [Fact]
    public async Task Play_CanceledAndCallEnded_ReportWhatHadPlayed()
    {
        var clock = new TestTimeProvider();
        var call = ConnectedCall(out TrackingSink sink, clock);
        using var cancel = new CancellationTokenSource();
        Task<AudioPlaybackResult> canceled = call.Audio.PlayAsync(new short[8000], Mono8k, cancel.Token);
        await Wait.UntilAsync(() => sink.Written >= 5);
        clock.Advance(Frame);
        await Wait.UntilAsync(() => sink.Written >= 6);
        sink.Play(Frame);
        cancel.Cancel();
        Assert.Equal(new AudioPlaybackResult(Frame, AudioPlaybackOutcome.Canceled), await canceled.WaitAsync(Wait.Timeout));

        long before = sink.Written;
        Task<AudioPlaybackResult> ended = call.Audio.PlayAsync(new short[8000], Mono8k);
        await Wait.UntilAsync(() => sink.Written >= before + 5);
        sink.Play(Frame * (before + 1));
        await call.HangUpAsync();
        Assert.Equal(new AudioPlaybackResult(Frame, AudioPlaybackOutcome.CallEnded), await ended.WaitAsync(Wait.Timeout));
    }

    [Fact]
    public async Task ForwardedSink_CountsWhatIsHandedOver_AndReportsStartedAndDrainedOnTheCallsClock()
    {
        var clock = new TestTimeProvider();
        await using var call = new TestCall("forwarded", clock: clock);
        var target = new RecordingClearableSink(Mono8k, clock);
        call.AttachOutboundTarget(target);
        call.Connect();
        Task<List<AudioPlaybackEvent>> reading = ReadAllEventsAsync(call);
        await Task.Delay(20);

        Assert.Equal(AudioPlaybackAccuracy.Sent, call.Audio.Playback.Accuracy);
        WriteFrames(call, 3);
        Assert.Equal(Frame * 3, call.Audio.Playback.Played);
        Assert.Equal(TimeSpan.Zero, call.Audio.Playback.Queued);
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await call.Audio.Playback.Mark().Reached);

        // 60 ms of audio plays out in real time; the drain follows 30 ms after its end.
        clock.Advance(TimeSpan.FromMilliseconds(80));
        clock.Advance(TimeSpan.FromMilliseconds(20));
        await call.HangUpAsync();
        List<AudioPlaybackEvent> events = await reading.WaitAsync(Wait.Timeout);

        Assert.Equal(
            [AudioPlaybackEventKind.Started, AudioPlaybackEventKind.MarkReached, AudioPlaybackEventKind.Drained],
            events.Select(change => change.Kind));
        Assert.Equal(Frame * 3, events[2].Position);
    }

    private static TestCall ConnectedCall(out TrackingSink sink, TimeProvider? clock = null)
    {
        var call = new TestCall("playback", clock: clock);
        sink = new TrackingSink(Mono8k);
        call.AttachOutboundTarget(sink);
        call.Connect();
        return call;
    }

    private static void WriteFrames(Call call, int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            Assert.True(call.Audio.Outbound.TryWrite(new AudioFrame { Data = new byte[320], Format = Mono8k, SamplesPerChannel = 160 }));
        }
    }

    private static async Task<List<AudioPlaybackEvent>> ReadAllEventsAsync(Call call)
    {
        var events = new List<AudioPlaybackEvent>();
        await foreach (AudioPlaybackEvent change in call.Audio.Playback.ReadEventsAsync())
        {
            events.Add(change);
        }

        return events;
    }
}

/// <summary>
/// An outbound sink with its own playback timeline that the test drives: writes queue, <see cref="Play"/> moves the
/// played position and reports it, and clears report their cut, as a call kind's sink does.
/// </summary>
internal sealed class TrackingSink(AudioFormat format) : IClearableAudioSink, IAudioPlaybackTracker
{
    private readonly object gate = new();
    private long played;
    private long written;
    private int frames;

    public AudioPlaybackAccuracy Accuracy { get; set; } = AudioPlaybackAccuracy.Sent;

    public bool ReportClears { get; set; } = true;

    public bool PlayOnFlush { get; set; }

    public IAudioPlaybackObserver? Observer { get; private set; }

    public int MarksPlaced { get; private set; }

    public int Clears { get; private set; }

    public long Written => Volatile.Read(ref frames);

    public AudioFormat? PreferredFormat => format;

    public AudioSinkState State => AudioSinkState.Open;

    public AudioPlaybackAccuracy PlaybackAccuracy => Accuracy;

    public TimeSpan QueuedDuration
    {
        get
        {
            lock (gate)
            {
                return TimeSpan.FromTicks(written - played);
            }
        }
    }

    public void GetPlaybackPosition(out TimeSpan playedPosition, out TimeSpan writtenPosition)
    {
        lock (gate)
        {
            playedPosition = TimeSpan.FromTicks(played);
            writtenPosition = TimeSpan.FromTicks(written);
        }
    }

    public TimeSpan MarkPlaybackPosition()
    {
        lock (gate)
        {
            MarksPlaced++;
            return TimeSpan.FromTicks(written);
        }
    }

    public void SetPlaybackObserver(IAudioPlaybackObserver? observer)
    {
        lock (gate)
        {
            Observer = observer;
        }
    }

    /// <summary>Moves the timeline as if audio had been written and played before the call attached.</summary>
    public void Advance(TimeSpan by)
    {
        lock (gate)
        {
            played += by.Ticks;
            written += by.Ticks;
        }
    }

    /// <summary>Moves the played position to <paramref name="position"/> and reports it.</summary>
    public void Play(TimeSpan position)
    {
        lock (gate)
        {
            played = Math.Min(written, position.Ticks);
            Observer?.OnPlaybackProgress(TimeSpan.FromTicks(played));
        }
    }

    public void Start()
    {
        lock (gate)
        {
            Observer?.OnPlaybackStarted(TimeSpan.FromTicks(played));
        }
    }

    public void Drain()
    {
        lock (gate)
        {
            Observer?.OnPlaybackDrained(TimeSpan.FromTicks(played));
        }
    }

    public bool TryWrite(in AudioFrame frame)
    {
        lock (gate)
        {
            written += frame.Duration.Ticks;
            frames++;
        }

        return true;
    }

    public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TryWrite(frame);
        return ValueTask.CompletedTask;
    }

    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            Clears++;
            long discarded = written - played;
            written = played;
            if (ReportClears)
            {
                Observer?.OnPlaybackCleared(TimeSpan.FromTicks(played), TimeSpan.FromTicks(discarded));
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken = default)
    {
        if (PlayOnFlush)
        {
            lock (gate)
            {
                played = written;
                Observer?.OnPlaybackProgress(TimeSpan.FromTicks(played));
            }
        }

        return ValueTask.CompletedTask;
    }

    public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
