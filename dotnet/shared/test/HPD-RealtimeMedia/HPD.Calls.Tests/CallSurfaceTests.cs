#nullable enable

using HPD.Audio.Primitives;
using HPD.Calls;

namespace HPD.Calls.Tests;

/// <summary>
/// The call model of design section 7.1: <see cref="Call.Audio"/> and <see cref="Call.Dtmf"/> hold the members that moved off
/// the call, <see cref="Call.Media"/> says what the call carries, and a dial request for a kind the route does not carry is
/// refused with <see cref="CallFailure.MediaNotSupported"/>.
/// </summary>
public sealed class CallSurfaceTests
{
    [Fact]
    public async Task AudioAndDtmf_AreNeverNull_AndAreTheSameObjectsForTheWholeCall()
    {
        await using var call = new TestCall("surface");

        CallAudio audio = call.Audio;
        CallDtmf dtmf = call.Dtmf;
        Assert.NotNull(audio);
        Assert.NotNull(dtmf);
        Assert.Same(audio, call.Audio);
        Assert.Same(dtmf, call.Dtmf);
        Assert.Same(audio.Inbound, call.Audio.Inbound);
        Assert.Same(audio.Outbound, call.Audio.Outbound);
    }

    [Fact]
    public async Task Media_IsAudio_ByDefault_AndIsAFlagsEnumOfAudioAndVideo()
    {
        await using var call = new TestCall("media");

        Assert.Equal(CallMediaKinds.Audio, call.Media);
        Assert.Equal(1, (int)CallMediaKinds.Audio);
        Assert.Equal(2, (int)CallMediaKinds.Video);
        Assert.Equal(0, (int)CallMediaKinds.None);
        Assert.True(typeof(CallMediaKinds).IsDefined(typeof(FlagsAttribute), inherit: false));
        Assert.Equal(CallMediaKinds.Audio | CallMediaKinds.Video, (CallMediaKinds)3);
    }

    [Fact]
    public async Task Statistics_SplitsTheCallCounters_FromTheAudioCounters()
    {
        await using var call = new TestCall("stats") { Dropped = 7 };

        Assert.Null(call.Statistics.RoundTripTime);
        Assert.Equal(new AudioStatistics { DroppedPackets = 7 }, call.Audio.Statistics);

        call.Dropped = 9;
        Assert.Equal(9, call.Audio.Statistics.DroppedPackets);
    }

    [Fact]
    public async Task DtmfCanSend_FollowsTheCallKindsHook()
    {
        await using var plain = new TestCall("plain");
        Assert.False(plain.Dtmf.CanSend);
        Assert.Throws<NotSupportedException>(() => plain.Dtmf.SendAsync("1"));
    }

    [Fact]
    public async Task DtmfSend_ChecksItsArguments_BeforeTheCallKindIsAsked()
    {
        await using var call = new TestCall("args");

        Assert.Throws<ArgumentNullException>(() => call.Dtmf.SendAsync(null!));
        Assert.Throws<ArgumentException>(() => call.Dtmf.SendAsync(""));
        Assert.Throws<ArgumentException>(() => call.Dtmf.SendAsync("1x"));
        Assert.Throws<ArgumentOutOfRangeException>(() => call.Dtmf.SendAsync("1", TimeSpan.FromMilliseconds(39)));
        Assert.Throws<ArgumentOutOfRangeException>(() => call.Dtmf.SendAsync("1", TimeSpan.FromSeconds(6)));
    }

    [Fact]
    public async Task Options_HoldTheAudioOptions_WithTheOldDefaults_AndRefuseABadCapacity()
    {
        var defaults = new CallAudioOptions();
        Assert.Null(defaults.InboundAudioSink);
        Assert.Equal(50, defaults.InboundFrameCapacity);
        Assert.False(defaults.DetectInBandDtmf);
        Assert.Equal(defaults, new TestOptions().Audio);

        var zero = new TestOptions { Audio = new CallAudioOptions { InboundFrameCapacity = 0 } };
        Assert.Throws<ArgumentOutOfRangeException>(() => new OptionsCall(zero));
        var missing = new TestOptions { Audio = null! };
        Assert.Throws<ArgumentNullException>(() => new OptionsCall(missing));

        // The audio options apply: a sink receives the frames and the inbound source is already completed.
        var sink = new CountingSink();
        await using var direct = new TestCall("direct", inboundSink: sink);
        Assert.Equal(AudioSourceState.Completed, direct.Audio.Inbound.State);
        Assert.Throws<InvalidOperationException>(() => direct.Audio.ReadAsync());
    }

    [Fact]
    public void DialRequest_AsksForAudio_ByDefault_AndRefusesWhatTheRouteDoesNotCarry()
    {
        var request = new CallDialRequest { To = "+15550001111" };
        Assert.Equal(CallMediaKinds.Audio, request.Media);
        request.RequireMedia(CallMediaKinds.Audio);
        request.RequireMedia(CallMediaKinds.Audio | CallMediaKinds.Video);

        CallException refused = Assert.Throws<CallException>(() => (request with { Media = CallMediaKinds.Video }).RequireMedia(CallMediaKinds.Audio));
        Assert.Equal(CallFailure.MediaNotSupported, refused.Reason);
        CallException both = Assert.Throws<CallException>(() => (request with { Media = CallMediaKinds.Audio | CallMediaKinds.Video }).RequireMedia(CallMediaKinds.Audio));
        Assert.Equal(CallFailure.MediaNotSupported, both.Reason);
        (request with { Media = CallMediaKinds.Audio | CallMediaKinds.Video }).RequireMedia(CallMediaKinds.Audio | CallMediaKinds.Video);

        Assert.Throws<ArgumentException>(() => (request with { Media = CallMediaKinds.None }).RequireMedia(CallMediaKinds.Audio));
    }

    private sealed record TestOptions : CallOptions;

    private sealed class OptionsCall(CallOptions options) : Call("options", CallDirection.Inbound, new CallIdentity("test"), options)
    {
        public override CallStatistics Statistics => default;

        protected override AudioStatistics ReadAudioStatistics() => default;

        protected override ValueTask OnClosingAsync() => ValueTask.CompletedTask;
    }

    private sealed class CountingSink : IAudioFrameViewSink
    {
        public bool TryWrite(in AudioFrameView frame) => true;
    }
}
