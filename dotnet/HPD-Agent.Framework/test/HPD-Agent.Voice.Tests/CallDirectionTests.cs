using HPD.Agent.Voice.Pipeline.Realtime;
using HPD.Audio.Primitives;
using HPD.Calls;
using static HPD.Agent.Voice.Tests.VoiceTestRuntime;

namespace HPD.Agent.Voice.Tests;

/// <summary>A voice agent needs audio both ways once connected, and waits out a direction that goes off later.</summary>
public sealed class CallDirectionTests
{
    private const string Caller = "+15550002222";

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ACallWithoutAudioBothWays_IsHungUp_BeforeAnythingIsSetUp(bool canReceive, bool canSend)
    {
        var pipeline = new FakePipeline();
        await using var runtime = await BuildAsync(pipeline: pipeline);
        var call = new FakeCall(Caller, canReceive: canReceive, canSend: canSend);

        await runtime.AnswerCallAsync(call).WaitAsync(Wait);

        Assert.Equal(CallState.Closed, call.State);
        Assert.Equal(CallEnd.HungUp, call.End);
        Assert.Empty(pipeline.Setups);
    }

    [Fact]
    public async Task APlayback_StartedAsTheCallSendsAgain_IsNeverRefused()
    {
        await using var call = new FakeCall(Caller);
        for (var i = 0; i < 300; i++)
        {
            var player = new CallAudioPlayer(call);
            call.SetDirections(canReceive: true, canSend: false);
            using var together = new Barrier(2);
            var back = Task.Run(() =>
            {
                together.SignalAndWait();
                call.SetDirections(canReceive: true, canSend: true);
            });
            together.SignalAndWait();
            var result = await player.PlayAsync(OneFrame(), default).WaitAsync(Wait);
            Assert.Equal(AudioPlaybackOutcome.Completed, result.Outcome);
            await back;
        }
    }

    [Fact]
    public async Task APlayback_WaitsWhileTheCallDoesNotSend_AndPlaysOnceItDoes()
    {
        await using var call = new FakeCall(Caller);
        var player = new CallAudioPlayer(call);
        call.SetDirections(canReceive: true, canSend: false);

        var playing = player.PlayAsync(OneFrame(), default);
        Assert.False(playing.IsCompleted);
        // Resuming a pause does not end the wait for the call.
        await player.PauseAsync(default);
        player.Resume();
        Assert.False(playing.IsCompleted);
        call.SetDirections(canReceive: true, canSend: true);

        var result = await playing.WaitAsync(Wait);
        Assert.Equal(AudioPlaybackOutcome.Completed, result.Outcome);
        Assert.Equal(TimeSpan.FromMilliseconds(20), result.Played);
    }

    [Fact]
    public async Task APlaybackWaitingToSend_EndsWithTheCall_OrWithAClear()
    {
        var call = new FakeCall(Caller);
        var player = new CallAudioPlayer(call);
        call.SetDirections(canReceive: true, canSend: false);

        var cleared = player.PlayAsync(OneFrame(), default);
        await player.ClearAsync(default);
        Assert.Equal(AudioPlaybackOutcome.Cleared, (await cleared.WaitAsync(Wait)).Outcome);

        var playing = player.PlayAsync(OneFrame(), default);
        Assert.False(playing.IsCompleted);
        await call.HangUpAsync();
        Assert.Equal(AudioPlaybackOutcome.CallEnded, (await playing.WaitAsync(Wait)).Outcome);
    }

    // The frame is there at once, so PlayAsync has reached its wait for the call by the time it returns.
    private static async IAsyncEnumerable<AudioFrame> OneFrame()
    {
        await Task.CompletedTask;
        yield return new AudioFrame
        {
            Data = new byte[640],
            Format = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 16000, ChannelCount = 1 },
            SamplesPerChannel = 320
        };
    }
}
