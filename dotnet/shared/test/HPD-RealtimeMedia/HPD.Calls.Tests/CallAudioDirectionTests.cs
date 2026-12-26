#nullable enable

using HPD.Audio.Primitives;
using HPD.Calls;

namespace HPD.Calls.Tests;

/// <summary>Audio directions that go off and come back during a call (V-S5 design section 2.2).</summary>
public sealed class CallAudioDirectionTests
{
    private static readonly AudioFormat Mono8k = TestCall.Pcm8k;
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);

    private static AudioFrame Silence() => new() { Data = new byte[320], Format = Mono8k, SamplesPerChannel = 160 };

    private static bool Receive(TestCall call, byte marker = 0)
    {
        var pcm = new byte[320];
        pcm[0] = marker;
        return call.WriteInbound(new AudioFrameView(pcm, Mono8k, 160));
    }

    [Fact]
    public async Task Receive_OffAndOn_AWaitingReaderGetsTheNextFrame_MarkedAsADiscontinuity()
    {
        var call = new TestCall("receive");
        await using IAsyncEnumerator<AudioFrame> reader = call.Audio.ReadAsync().GetAsyncEnumerator();
        Assert.True(Receive(call, 1));
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(AudioFrameFlags.None, reader.Current.Flags & AudioFrameFlags.Discontinuity);
        ValueTask<bool> waiting = reader.MoveNextAsync();

        call.SetDirections(canReceive: false, canSend: true);
        Assert.False(Receive(call, 2));
        Assert.False(waiting.IsCompleted);
        call.SetDirections(canReceive: true, canSend: true);
        Assert.True(Receive(call, 3));

        Assert.True(await waiting.AsTask().WaitAsync(Wait.Timeout));
        Assert.Equal(3, reader.Current.Data.Span[0]);
        Assert.Equal(AudioFrameFlags.Discontinuity, reader.Current.Flags & AudioFrameFlags.Discontinuity);

        Assert.True(Receive(call, 4));
        Assert.True(await reader.MoveNextAsync());
        Assert.Equal(AudioFrameFlags.None, reader.Current.Flags & AudioFrameFlags.Discontinuity);
        await call.DisposeAsync();
        Assert.False(await reader.MoveNextAsync());
    }

    [Fact]
    public async Task Receive_Off_DropsWhatWaited()
    {
        await using var call = new TestCall("drop");
        Assert.True(Receive(call, 1));

        call.SetDirections(canReceive: false, canSend: true);
        call.SetDirections(canReceive: true, canSend: true);
        Assert.True(Receive(call, 2));

        Assert.True(call.Audio.Inbound.TryRead(out AudioFrame frame));
        Assert.Equal(2, frame.Data.Span[0]);
        Assert.False(call.Audio.Inbound.TryRead(out _));
    }

    [Fact]
    public async Task Receive_WithAnInboundSink_TakesNothingWhileOff_AndMarksTheFirstAfter()
    {
        var sink = new FlagSink();
        await using var call = new TestCall("sink", inboundSink: sink);
        Assert.True(Receive(call));

        call.SetDirections(canReceive: false, canSend: true);
        Assert.False(Receive(call));
        Assert.Single(sink.Flags);
        call.SetDirections(canReceive: true, canSend: true);
        Assert.True(Receive(call));
        Assert.True(Receive(call));

        Assert.Equal([AudioFrameFlags.None, AudioFrameFlags.Discontinuity, AudioFrameFlags.None], sink.Flags);
    }

    [Fact]
    public async Task Send_OffAndOn_WritesReachTheSameSinkAgain()
    {
        await using var call = new TestCall("send", canSend: false);
        var target = new RecordingClearableSink(Mono8k);
        call.AttachOutboundTarget(target);
        Assert.True(call.Audio.Outbound.TryWrite(Silence()));
        Assert.Equal(0, target.Count);

        call.SetDirections(canReceive: true, canSend: true);
        Assert.True(call.Audio.Outbound.TryWrite(Silence()));
        Assert.Equal(1, target.Count);

        call.SetDirections(canReceive: true, canSend: false);
        Assert.Equal(1, target.Clears);
        await call.Audio.Outbound.WriteAsync(Silence());
        Assert.Equal(1, target.Count);
        Assert.Equal(AudioSinkState.Open, call.Audio.Outbound.State);

        call.SetDirections(canReceive: true, canSend: true);
        await call.Audio.Outbound.WriteAsync(Silence());
        Assert.Equal(2, target.Count);
    }

    [Fact]
    public async Task Send_OffDuringAPlayback_GoesOnUnheard_AndReportsOnlyWhatWasSent()
    {
        var clock = new TestTimeProvider();
        await using var call = new TestCall("playing", clock: clock);
        var target = new TrackingSink(Mono8k);
        call.AttachOutboundTarget(target);
        call.Connect();

        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(new short[160 * 20], Mono8k);
        await Wait.UntilAsync(() => target.Written >= 5);
        target.Play(Frame * 5);
        call.SetDirections(canReceive: true, canSend: false);
        long sent = target.Written;
        Assert.Equal(Frame * 5, call.Audio.Playback.Played);
        await Wait.UntilAsync(() =>
        {
            clock.Advance(Frame);
            return playing.IsCompleted;
        });

        Assert.Equal(sent, target.Written);
        Assert.Equal(new AudioPlaybackResult(Frame * 5, AudioPlaybackOutcome.Completed), await playing);
        Assert.Equal(Frame * 5, call.Audio.Playback.Played);
    }

    [Fact]
    public async Task Send_OffAndOnDuringAPlayback_CountsWhatWasSentBeforeAndAfter()
    {
        var clock = new TestTimeProvider();
        await using var call = new TestCall("playing", clock: clock);
        var target = new TrackingSink(Mono8k) { PlayOnFlush = true };
        call.AttachOutboundTarget(target);
        call.Connect();

        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(new short[160 * 30], Mono8k);
        await Wait.UntilAsync(() => target.Written >= 5);
        target.Play(Frame * 5);
        call.SetDirections(canReceive: true, canSend: false);
        for (int i = 0; i < 10; i++)
        {
            clock.Advance(Frame);
        }

        call.SetDirections(canReceive: true, canSend: true);
        await Wait.UntilAsync(() =>
        {
            target.Play(TimeSpan.MaxValue);
            clock.Advance(Frame);
            return playing.IsCompleted;
        });

        AudioPlaybackResult result = await playing;
        Assert.Equal(AudioPlaybackOutcome.Completed, result.Outcome);
        Assert.InRange(result.Played, Frame * 6, Frame * 29);
        Assert.Equal(result.Played, call.Audio.Playback.Played);
    }

    [Fact]
    public async Task ReadStates_StartsAtTheCurrentState_ForSeveralReaders_AndEndsWithTheCall()
    {
        var call = new TestCall("states", canReceive: false);
        Task<List<CallAudioState>> first = ReadAllStatesAsync(call);
        call.SetDirections(canReceive: true, canSend: true);
        call.SetDirections(canReceive: true, canSend: true);
        Task<List<CallAudioState>> second = ReadAllStatesAsync(call);
        call.SetDirections(canReceive: true, canSend: false);
        await call.HangUpAsync();

        var both = new CallAudioState { CanReceive = true, CanSend = true };
        var receiving = new CallAudioState { CanReceive = true };
        Assert.Equal([new CallAudioState { CanSend = true }, both, receiving], await first.WaitAsync(Wait.Timeout));
        Assert.Equal([both, receiving], await second.WaitAsync(Wait.Timeout));
        Assert.Equal([receiving], await ReadAllStatesAsync(call).WaitAsync(Wait.Timeout));
    }

    private static async Task<List<CallAudioState>> ReadAllStatesAsync(Call call)
    {
        var states = new List<CallAudioState>();
        await foreach (CallAudioState state in call.Audio.ReadStatesAsync())
        {
            states.Add(state);
        }

        return states;
    }

    private sealed class FlagSink : IAudioFrameViewSink
    {
        public List<AudioFrameFlags> Flags { get; } = [];

        public bool TryWrite(in AudioFrameView frame)
        {
            Flags.Add(frame.Flags);
            return true;
        }
    }
}
