#nullable enable

using HPD.Audio.Primitives;
using HPD.Calls;

namespace HPD.Calls.Tests;

// A route that does not carry the screen's sound (design V-S8 section 3.1).
public sealed class CallScreenAudioTests
{
    [Fact]
    public async Task WhereARouteHasNoScreenSound_TheAudioIsThereAndDoesNothing()
    {
        await using var call = new TestCall("screen");
        CallAudio sound = call.ScreenAudio;

        Assert.True(call.Audio.IsSupported);
        Assert.False(sound.IsSupported);
        Assert.NotSame(call.Audio, sound);
        Assert.False(sound.State.CanSend);
        Assert.False(sound.State.CanReceive);
        Assert.False((await sound.Inbound.ReadAsync()).HasFrame);
        var frame = new AudioFrame { Data = new byte[3840], Format = sound.Outbound.PreferredFormat!.Value, SamplesPerChannel = 960 };
        Assert.False(sound.Outbound.TryWrite(frame));
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await sound.Outbound.WriteAsync(frame));
        // As for a picture the route lacks: the one state, which says neither way, and the end.
        var states = new List<CallAudioState>();
        await foreach (CallAudioState state in sound.ReadStatesAsync())
        {
            states.Add(state);
        }

        Assert.Equal([default(CallAudioState)], states);

        CallException refused = await Assert.ThrowsAsync<CallException>(
            () => sound.PlayAsync(AudioSources.Tone(700, frame.Format, TimeSpan.FromMilliseconds(100))));
        Assert.Equal(CallFailure.InvalidState, refused.Reason);
    }
}
