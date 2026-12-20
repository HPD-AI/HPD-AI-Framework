#nullable enable

using System.Diagnostics;
using System.Net.WebSockets;
using HPD.Calls;
using HPD.Audio.Primitives;
using Xunit.Abstractions;

namespace HPD.Calls.Carriers.Twilio.Tests;

/// <summary>
/// Playback progress through <see cref="TwilioProtocol"/> against <see cref="FakeTwilio"/>, which plays what it receives
/// in real time and echoes each mark once the audio before it has played: carrier-confirmed accuracy, how far the played
/// position trails Twilio's playout, playback marks on Twilio's echo, and the barge-in cut.
/// </summary>
public sealed class TwilioPlaybackTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly AudioFormat Mulaw8k = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };

    [Fact]
    public async Task Played_IsTwilioConfirmed_AndTrailsItsPlayoutByAtMostAbout200Ms()
    {
        await using Harness harness = await Harness.StartAsync();
        Assert.Equal(AudioPlaybackAccuracy.CarrierConfirmed, harness.Call.Audio.Playback.Accuracy);
        Task<AudioPlaybackResult> playing = harness.Call.Audio.PlayAsync(TestAudio.Tone(8000 * 3), Mulaw8k);
        await TestAudio.WaitUntilAsync(() => harness.Twilio.MediaCount > 0);
        await Task.Delay(400);

        var lags = new List<double>();
        while (!playing.IsCompleted && lags.Count < 40)
        {
            TimeSpan reported = harness.Call.Audio.Playback.Played;

            // What FakeTwilio has actually played: real time from the first media message, held back whenever it ran dry.
            // Comparing with its own playout measures the reported position's lag, not the sender's pacing.
            double truth = harness.Twilio.PlayedMilliseconds;
            lags.Add(truth - reported.TotalMilliseconds);
            await Task.Delay(50);
        }

        AudioPlaybackResult result = await playing.WaitAsync(Timeout);
        double Percentile(double p) => lags.Order().ElementAt((int)Math.Round(p * (lags.Count - 1)));
        output.WriteLine(
            $"Played trails Twilio's playout over {lags.Count} samples: min {lags.Min():F1} ms, median {Percentile(0.5):F1} ms, " +
            $"p95 {Percentile(0.95):F1} ms, max {lags.Max():F1} ms; {harness.Twilio.MarksReceived} marks sent, {harness.Twilio.MarksEchoed} echoed.");
        Assert.Equal(new AudioPlaybackResult(TimeSpan.FromSeconds(3), AudioPlaybackOutcome.Completed), result);
        Assert.True(lags.Min() >= -25, $"Played ran {-lags.Min():F1} ms ahead of Twilio.");
        Assert.True(Percentile(0.95) <= 240, $"p95 {Percentile(0.95):F1} ms behind Twilio.");
        Assert.Equal(TimeSpan.FromSeconds(3), harness.Call.Audio.Playback.Played);
        Assert.Equal(0, harness.Twilio.WrongStream);
        Assert.Equal(0, harness.Twilio.UnknownMessages);
    }

    [Fact]
    public async Task Mark_IsReachedOnTwilioEcho()
    {
        await using Harness harness = await Harness.StartAsync();
        var clock = Stopwatch.StartNew();
        await harness.Call.Audio.Outbound.WriteAsync(TestAudio.Frame(TestAudio.Tone(160 * 30)));

        AudioPlaybackMark mark = harness.Call.Audio.Playback.Mark("sentence 1");

        Assert.Equal(TimeSpan.FromMilliseconds(600), mark.Position);
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await mark.Reached.WaitAsync(Timeout));
        output.WriteLine($"Mark at 600 ms reached after {clock.Elapsed.TotalMilliseconds:F1} ms; {harness.Twilio.MarksEchoed} marks echoed.");
        Assert.InRange(clock.Elapsed, TimeSpan.FromMilliseconds(580), TimeSpan.FromMilliseconds(900));
        Assert.Equal(TimeSpan.FromMilliseconds(600), harness.Call.Audio.Playback.Played);
    }

    [Fact]
    public async Task BargeIn_ClearsTwilio_ResolvesTheMarksAsCleared_AndReportsTheCut()
    {
        await using Harness harness = await Harness.StartAsync();
        Task<AudioPlaybackResult> playing = harness.Call.Audio.PlayAsync(TestAudio.Tone(8000 * 3), Mulaw8k);
        await TestAudio.WaitUntilAsync(() => harness.Twilio.MediaCount > 0);
        long first = harness.Twilio.Arrival(0);
        await Task.Delay(300);
        AudioPlaybackMark pending = harness.Call.Audio.Playback.Mark();
        await Task.Delay(300);

        double truth = TestAudio.Milliseconds(Stopwatch.GetTimestamp() - first);
        AudioPlaybackClear cut = await harness.Call.Audio.ClearAsync();
        AudioPlaybackResult result = await playing.WaitAsync(Timeout);

        output.WriteLine($"Cut at {cut.PlayedAt.TotalMilliseconds:F1} ms (Twilio played about {truth:F1} ms), {cut.Discarded.TotalMilliseconds:F1} ms discarded.");
        Assert.Equal(AudioPlaybackOutcome.Cleared, result.Outcome);
        Assert.Equal(cut.PlayedAt, result.Played);
        Assert.InRange(cut.PlayedAt.TotalMilliseconds - truth, -80, 40);
        AudioPlaybackMarkOutcome expected = pending.Position <= cut.PlayedAt ? AudioPlaybackMarkOutcome.Played : AudioPlaybackMarkOutcome.Cleared;
        Assert.Equal(expected, await pending.Reached.WaitAsync(Timeout));
        await TestAudio.WaitUntilAsync(() => harness.Twilio.Clears.Length == 1);
        Assert.Equal(cut.PlayedAt, harness.Call.Audio.Playback.Played);
    }

    [Fact]
    public async Task BargeIn_BeforeAMarkPlays_ResolvesItAsCleared()
    {
        await using Harness harness = await Harness.StartAsync();
        await harness.Call.Audio.Outbound.WriteAsync(TestAudio.Frame(TestAudio.Tone(160 * 50)));
        AudioPlaybackMark end = harness.Call.Audio.Playback.Mark("end of answer");
        await Task.Delay(200);

        AudioPlaybackClear cut = await harness.Call.Audio.ClearAsync();

        Assert.Equal(AudioPlaybackMarkOutcome.Cleared, await end.Reached.WaitAsync(Timeout));
        Assert.Equal(TimeSpan.FromSeconds(1), cut.PlayedAt + cut.Discarded);
        Assert.InRange(cut.PlayedAt, TimeSpan.FromMilliseconds(120), TimeSpan.FromMilliseconds(300));
    }

    private sealed class Harness : IAsyncDisposable
    {
        private Harness(CarrierCall call, FakeTwilio twilio, TwilioCarrier carrier)
        {
            Call = call;
            Twilio = twilio;
            Carrier = carrier;
        }

        public CarrierCall Call { get; }

        public FakeTwilio Twilio { get; }

        public TwilioCarrier Carrier { get; }

        public static async Task<Harness> StartAsync()
        {
            var carrier = new TwilioCarrier(TwilioTestValues.Options(new FakeTwilioApi()));
            (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
            var twilio = new FakeTwilio(client);
            twilio.SendConnected();
            twilio.SendStart();
            ICarrierProtocol protocol = carrier.CreateProtocol();
            CarrierCallInfo info = await CarrierCall.ReadStartAsync(server, protocol, Timeout);
            CarrierCall call = CarrierCall.Start(server, protocol, info, new CarrierCallOptions { Audio = new CallAudioOptions { InboundAudioSink = new CollectingSink() } }, carrier.CallControl);
            return new Harness(call, twilio, carrier);
        }

        public async ValueTask DisposeAsync()
        {
            await Call.DisposeAsync();
            await Twilio.DisposeAsync();
            Carrier.Dispose();
        }
    }
}
