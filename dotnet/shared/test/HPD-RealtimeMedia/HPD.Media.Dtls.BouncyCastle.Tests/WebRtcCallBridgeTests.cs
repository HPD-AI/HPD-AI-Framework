#nullable enable

using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Calls.Bridging;
using HPD.Calls.Rtp;
using HPD.Calls.WebRTC;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using HPD.Video.Pipeline;
using HPD.Video.Primitives;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// <see cref="CallBridge"/> between two WebRTC calls, each with a browser-like peer of its own, in one process and in real time
/// (design V-S8 section 4). What the bridge does with each sentence of the design is tested with fakes beside the package.
/// </summary>
public sealed class WebRtcCallBridgeTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions Options(FakeVideoCodecs codecs) => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        RtcpInterval = TimeSpan.FromMilliseconds(200),
        Codecs = [RtpAudioCodec.Pcmu()],
        TelephoneEvents = false,
        Video = new RtpVideoOptions { Codecs = codecs }
    };

    [Fact]
    public async Task VoiceCameraAndScreenCross_GoOnOverANewPathOfOneLeg_AndTheEndOfOneHangsUpTheOther()
    {
        var codecs = new FakeVideoCodecs();
        using var old = new CutRelay();
        using var fresh = new CutRelay();
        var tap = new Tap();
        await using (var first = new End(codecs, waits: true) { Peer = { Offering = CutRelay.WithoutCandidates, Answering = old.Redirect } })
        await using (var second = new End(codecs))
        {
            await first.ConnectAsync();
            await second.ConnectAsync();
            await using var bridge = CallBridge.Start(first.Call, second.Call, new CallBridgeOptions { Tap = tap });
            Assert.Throws<InvalidOperationException>(() => CallBridge.Start(second.Call, first.Call));

            first.Show(11, 12);
            second.Show(13, 14);
            await UntilAsync(() => second.Sees(11, 12) && first.Sees(13, 14) && first.Heard > 25 && second.Heard > 25, Timeout);
            Assert.DoesNotContain((byte)12, second.Camera.Marks);
            Assert.DoesNotContain((byte)11, second.Screen.Marks);

            // The first peer's network is gone and it comes back on another one: the same calls, the same bridge.
            old.Cut = true;
            await UntilAsync(() => first.Call.State == CallState.Disconnected, TimeSpan.FromSeconds(12));
            first.Peer.Answering = fresh.Redirect;
            await first.Peer.OfferAsync(iceRestart: true);
            await UntilAsync(() => first.Call.State == CallState.Connected, TimeSpan.FromSeconds(8));
            first.Show(21, 22);
            second.Show(23, 24);
            int heardByFirst = first.Heard;
            int heardBySecond = second.Heard;
            await UntilAsync(
                () => second.Sees(21, 22) && first.Sees(23, 24) && first.Heard > heardByFirst + 25 && second.Heard > heardBySecond + 25,
                TimeSpan.FromSeconds(10));
            Assert.False(bridge.Completion.IsCompleted);

            await first.Call.HangUpAsync();
            await bridge.Completion.WaitAsync(Timeout);
            Assert.Same(first.Call, bridge.EndedBy);
            await second.Call.WaitForEndAsync().WaitAsync(Timeout);
            Assert.Equal(CallEnd.HungUp, second.Call.End);

            CallBridgeStatistics statistics = bridge.Statistics;
            foreach (CallBridgeDirectionStatistics direction in new[] { statistics.FirstToSecond, statistics.SecondToFirst })
            {
                Assert.True(direction.Voice.Frames > 25, $"{direction.Voice}");
                Assert.True(direction.Camera.Frames > 0, $"{direction.Camera}");
                Assert.True(direction.Screen.Frames > 0, $"{direction.Screen}");
            }

            Assert.True(tap.Sounds > 0 && tap.Pictures > 0);
        }

        await UntilAsync(
            () => codecs.EncodersMade == codecs.EncodersDisposed && codecs.DecodersMade == codecs.DecodersDisposed && codecs.FramesRented == codecs.FramesReturned,
            TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task AnExceptionOfTheTap_StopsTheBridge_AndLeavesBothCallsToBeBridgedAgain()
    {
        var codecs = new FakeVideoCodecs();
        await using (var first = new End(codecs))
        await using (var second = new End(codecs))
        {
            await first.ConnectAsync();
            await second.ConnectAsync();
            var bridge = CallBridge.Start(first.Call, second.Call, new CallBridgeOptions { Tap = new Tap { Fails = true } });
            first.Show(31, 32);

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => bridge.Completion.WaitAsync(Timeout));
            Assert.Equal("The tap failed.", failure.Message);
            Assert.Null(bridge.EndedBy);
            Assert.Null(first.Call.End);
            Assert.Null(second.Call.End);

            await using var again = CallBridge.Start(first.Call, second.Call);
            await UntilAsync(() => second.Sees(31, 32) && second.Heard > 10, Timeout);
        }

        await UntilAsync(
            () => codecs.EncodersMade == codecs.EncodersDisposed && codecs.DecodersMade == codecs.DecodersDisposed && codecs.FramesRented == codecs.FramesReturned,
            TimeSpan.FromSeconds(10));
    }

    private static async Task UntilAsync(Func<bool> condition, TimeSpan within)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < within, $"The condition did not hold within {within.TotalSeconds} s.");
            await Task.Delay(20);
        }
    }

    // One side: the server's call and the peer at its other end, which talks and, once told, shows a camera and a screen.
    private sealed class End(FakeVideoCodecs codecs, bool waits = false) : IAudioFrameViewSink, IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private WebRtcTransceiver audio = null!;
        private WebRtcTransceiver camera = null!;
        private WebRtcTransceiver screen = null!;
        private Task talking = Task.CompletedTask;
        private Task showing = Task.CompletedTask;
        private byte cameraMark;
        private byte screenMark;
        private int heard;

        public BrowserPeer Peer { get; } = new(waits: waits);

        public WebRtcCall Call => Peer.Call;

        public BrowserPeer.Received Camera { get; private set; } = null!;

        public BrowserPeer.Received Screen { get; private set; } = null!;

        /// <summary>The packets of the other side's voice, not of silence, that reached the peer.</summary>
        public int Heard => Volatile.Read(ref heard);

        public async Task ConnectAsync()
        {
            audio = Peer.AddAudio();
            camera = Peer.AddVideo();
            screen = Peer.AddScreen("shared");
            await Peer.OfferAsync(Options(codecs));
            await Peer.ConnectedAsync();
            AudioPipeline voice = Peer.StartAudio(audio, this);
            talking = TalkAsync(voice.OutboundAudio!);
            Camera = Peer.ReceiveVideo(camera);
            Screen = Peer.ReceiveVideo(screen);
        }

        public void Show(byte onCamera, byte onScreen)
        {
            Volatile.Write(ref cameraMark, onCamera);
            Volatile.Write(ref screenMark, onScreen);
            if (showing.IsCompleted)
            {
                showing = ShowAsync(Peer.SendVideo(camera), Peer.SendVideo(screen));
            }
        }

        /// <summary>Whether the peer has decoded these pictures of the other side.</summary>
        public bool Sees(byte onCamera, byte onScreen) => Camera.Marks.Contains(onCamera) && Screen.Marks.Contains(onScreen);

        public bool TryWrite(in AudioFrameView frame)
        {
            if (frame.Data.IndexOfAnyExcept((byte)0) >= 0)
            {
                Interlocked.Increment(ref heard);
            }

            return true;
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await talking;
            await showing;
            await Peer.DisposeAsync();
            stop.Dispose();
        }

        private async Task TalkAsync(IAudioSink sink)
        {
            AudioFormat format = sink.PreferredFormat!.Value;
            var tone = new byte[format.SampleRate / 50 * 2];
            MemoryMarshal.Cast<byte, short>(tone.AsSpan()).Fill(8000);
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
            try
            {
                while (await timer.WaitForNextTickAsync(stop.Token))
                {
                    _ = sink.TryWrite(new AudioFrame { Data = tone, Format = format, SamplesPerChannel = tone.Length / 2 });
                }
            }
            catch (OperationCanceledException)
            {
            }
        }

        private async Task ShowAsync(VideoPipeline onCamera, VideoPipeline onScreen)
        {
            using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
            try
            {
                while (await timer.WaitForNextTickAsync(stop.Token))
                {
                    onCamera.OutboundVideo!.TryWrite(WebRtcCallVideoTests.Picture(Volatile.Read(ref cameraMark)));
                    onScreen.OutboundVideo!.TryWrite(WebRtcCallVideoTests.Picture(Volatile.Read(ref screenMark)));
                }
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    private sealed class Tap : ICallBridgeTap
    {
        private int sounds;
        private int pictures;

        public bool Fails { get; init; }

        public int Sounds => Volatile.Read(ref sounds);

        public int Pictures => Volatile.Read(ref pictures);

        public void OnAudio(Call from, CallBridgeMedia medium, in AudioFrameView frame) => Interlocked.Increment(ref sounds);

        public void OnPicture(Call from, CallBridgeMedia medium, in VideoFrameView frame)
        {
            if (Fails)
            {
                throw new InvalidOperationException("The tap failed.");
            }

            Interlocked.Increment(ref pictures);
        }
    }
}
