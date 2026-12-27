#nullable enable

using System.Diagnostics;
using System.Net.WebSockets;
using HPD.Calls;
using HPD.Audio.Codecs;
using HPD.Audio.Codecs.G711;
using HPD.Audio.Primitives;
using HPD.Media.TestSupport;
using Xunit.Abstractions;

namespace HPD.Calls.Carriers.Tests;

/// <summary>
/// Playback progress on a carrier call against <see cref="FakeCarrierPeer"/>, which plays what it receives in real time
/// and echoes marks once the audio before them has played: carrier-confirmed accuracy with internal marks every 200 ms,
/// progress only on echoes, playback marks reached on their echo, the clear's cut, and the fallback to sent accuracy for a
/// carrier without marks.
/// </summary>
[Collection(TimingCollection.Name)]
public sealed class CarrierPlaybackTests(ITestOutputHelper output)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task WithMarks_AccuracyIsCarrierConfirmed_WithAnInternalMarkEvery200Ms()
    {
        await using Harness harness = await Harness.StartAsync();
        Assert.Equal(AudioPlaybackAccuracy.CarrierConfirmed, harness.Call.Audio.Playback.Accuracy);

        await harness.Call.Audio.Outbound.WriteAsync(TestAudio.Frame(TestAudio.Tone(160 * 100)));
        await TestAudio.WaitUntilAsync(() => harness.Call.Audio.Playback.Played == TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5));

        // Ten marks for 2 s of audio, the last one at its end; the echo of each moved the played position.
        CarrierCallStatistics statistics = harness.Call.CarrierStatistics;
        output.WriteLine($"{statistics.MarksSent} marks sent, {statistics.MarksAcknowledged} echoed, {harness.Peer.MarksReceived} received.");
        Assert.InRange(harness.Peer.MarksReceived, 10, 11);
        Assert.Equal(harness.Peer.MarksReceived, harness.Peer.MarksEchoed);
        Assert.Equal(TimeSpan.Zero, harness.Call.Audio.Playback.Queued);
    }

    [Fact]
    public async Task ResampledCall_StaysCarrierConfirmed_AndCountsPlayedAtTheCallsRate()
    {
        // The application writes 16 kHz; the carrier plays 8 kHz behind the resampler. The tracker is the carrier sink.
        await using Harness harness = await Harness.StartAsync(sampleRate: 16000);
        Assert.Equal(AudioPlaybackAccuracy.CarrierConfirmed, harness.Call.Audio.Playback.Accuracy);
        Assert.Equal(16000, harness.Call.Audio.Outbound.PreferredFormat!.Value.SampleRate);

        AudioFormat format = harness.Call.Audio.Outbound.PreferredFormat!.Value;
        for (int i = 0; i < 50; i++)
        {
            await harness.Call.Audio.Outbound.WriteAsync(new AudioFrame { Data = new byte[320 * 2], Format = format, SamplesPerChannel = 320 });
        }

        await TestAudio.WaitUntilAsync(() => harness.Call.Audio.Playback.Played == TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(5));
        Assert.True(harness.Peer.MarksEchoed >= 5);
    }

    [Fact]
    public async Task InternalMarks_KeepTheir200MsInterval_WhenTheCarrierBufferTouchesEmptyBetweenFrames()
    {
        // A producer slightly slower than real time lets the carrier's buffer run empty before each frame. Every frame
        // then starts a new talkspurt for the pacing estimate, but the audio since the last mark is still unconfirmed:
        // a mark must still follow each 200 ms of it.
        await using Harness harness = await Harness.StartAsync();
        AudioFrame frame = TestAudio.Frame(TestAudio.Tone(160));
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(30));
        for (int i = 0; i < 30; i++)
        {
            await timer.WaitForNextTickAsync();
            await harness.Call.Audio.Outbound.WriteAsync(frame);
        }

        // 600 ms of audio over 900 ms, gaps of 10 ms, too short for the closing mark (60 ms without audio).
        int marks = harness.Peer.MarksReceived;
        output.WriteLine($"{marks} marks for 600 ms of audio written 30 ms apart.");
        Assert.InRange(marks, 2, 3);
        await TestAudio.WaitUntilAsync(() => harness.Call.Audio.Playback.Played == TimeSpan.FromMilliseconds(600), Timeout);
    }

    [Fact]
    public async Task Played_AdvancesOnlyOnEchoes()
    {
        await using Harness harness = await Harness.StartAsync(echoMarks: false);
        await harness.Call.Audio.Outbound.WriteAsync(TestAudio.Frame(TestAudio.Tone(160 * 25)));

        await TestAudio.WaitUntilAsync(() => harness.Peer.MediaCount == 25, TimeSpan.FromSeconds(3));
        await Task.Delay(300);

        Assert.True(harness.Peer.MarksReceived >= 2);
        Assert.Equal(TimeSpan.Zero, harness.Call.Audio.Playback.Played);
        Assert.Equal(TimeSpan.FromMilliseconds(500), harness.Call.Audio.Playback.Queued);
        Assert.False(harness.Call.Audio.Playback.Mark().Reached.IsCompleted);
    }

    [Fact]
    public async Task UserMark_IsReachedOnTheCarriersEcho()
    {
        await using Harness harness = await Harness.StartAsync();
        var clock = Stopwatch.StartNew();
        await harness.Call.Audio.Outbound.WriteAsync(TestAudio.Frame(TestAudio.Tone(160 * 25)));

        AudioPlaybackMark mark = harness.Call.Audio.Playback.Mark("greeting");
        Assert.Equal(TimeSpan.FromMilliseconds(500), mark.Position);
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await mark.Reached.WaitAsync(Timeout));
        double reachedAfter = clock.Elapsed.TotalMilliseconds;

        // The carrier plays the 500 ms in real time from the first frame; the echo follows the last sample.
        output.WriteLine($"Mark at 500 ms reached after {reachedAfter:F1} ms.");
        Assert.InRange(reachedAfter, 480, 800);
        Assert.Equal(TimeSpan.FromMilliseconds(500), harness.Call.Audio.Playback.Played);
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await harness.Call.Audio.Playback.Mark().Reached);
    }

    [Fact]
    public async Task Clear_ResolvesPendingMarksAsCleared_AndReportsTheCut()
    {
        await using Harness harness = await Harness.StartAsync();
        await harness.Call.Audio.Outbound.WriteAsync(TestAudio.Frame(TestAudio.Tone(160 * 100)));
        AudioPlaybackMark end = harness.Call.Audio.Playback.Mark();
        long start = Stopwatch.GetTimestamp();
        await TestAudio.WaitUntilAsync(() => harness.Peer.MediaCount > 0);
        await Task.Delay(500);

        TimeSpan truth = Received(harness.Peer) - harness.Peer.Buffered;
        AudioPlaybackClear cut = await harness.Call.Audio.ClearAsync();
        double elapsed = TestAudio.Milliseconds(Stopwatch.GetTimestamp() - start);

        output.WriteLine($"Cut after {elapsed:F1} ms: played at {cut.PlayedAt.TotalMilliseconds:F1} ms (carrier played {truth.TotalMilliseconds:F1} ms), discarded {cut.Discarded.TotalMilliseconds:F1} ms.");
        Assert.Equal(AudioPlaybackMarkOutcome.Cleared, await end.Reached.WaitAsync(Timeout));
        Assert.Equal(TimeSpan.FromSeconds(2), cut.PlayedAt + cut.Discarded);
        Assert.InRange((cut.PlayedAt - truth).TotalMilliseconds, -60, 60);
        Assert.Equal(cut.PlayedAt, harness.Call.Audio.Playback.Played);
        Assert.Equal(TimeSpan.Zero, harness.Call.Audio.Playback.Queued);
        await TestAudio.WaitUntilAsync(() => harness.Peer.Clears.Length == 1);

        // The timeline continues from the cut.
        await harness.Call.Audio.Outbound.WriteAsync(TestAudio.Frame(TestAudio.Tone(160 * 5)));
        AudioPlaybackMark next = harness.Call.Audio.Playback.Mark();
        Assert.Equal(cut.PlayedAt + TimeSpan.FromMilliseconds(100), next.Position);
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await next.Reached.WaitAsync(Timeout));
    }

    [Fact]
    public async Task Played_LagsTheCarrierByAtMostAbout200Ms_DuringContinuousSpeech()
    {
        await using Harness harness = await Harness.StartAsync();
        Task<AudioPlaybackResult> playing = harness.Call.Audio.PlayAsync(TestAudio.Tone(8000 * 4), new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 });
        await Task.Delay(500);
        await using var stalls = new StallMonitor();
        var lags = new List<double>();
        var buffered = new List<double>();
        while (!playing.IsCompleted && lags.Count < 60)
        {
            TimeSpan reported = harness.Call.Audio.Playback.Played;
            TimeSpan carrierBuffer = harness.Peer.Buffered;
            TimeSpan truth = Received(harness.Peer) - carrierBuffer;
            lags.Add((truth - reported).TotalMilliseconds);
            buffered.Add(carrierBuffer.TotalMilliseconds);
            await Task.Delay(50);
        }

        AudioPlaybackResult result = await playing.WaitAsync(Timeout);
        double Percentile(double p) => lags.Order().ElementAt((int)Math.Min(lags.Count - 1, Math.Round(p * (lags.Count - 1))));
        CarrierCallStatistics statistics = harness.Call.CarrierStatistics;
        output.WriteLine(
            $"Lag behind the carrier over {lags.Count} samples: min {lags.Min():F1} ms, median {Percentile(0.5):F1} ms, p95 {Percentile(0.95):F1} ms, " +
            $"max {lags.Max():F1} ms; {statistics.MarksSent} marks sent for 4 s; carrier buffer {buffered.Min():F1}-{buffered.Max():F1} ms, " +
            $"median {buffered.Order().ElementAt(buffered.Count / 2):F1} ms; {stalls}.");

        // PlayAsync's 100 ms lead keeps the carrier's buffer near its playout lead (100 ms), not on a single frame.
        Assert.InRange(buffered.Order().ElementAt(buffered.Count / 2), 60, 140);

        // The carrier plays on while the machine runs nothing, so a stall takes its length out of the buffer. Nothing else may.
        Assert.True(buffered.Min() >= 20 - stalls.Longest.TotalMilliseconds, $"The carrier's buffer fell to {buffered.Min():F1} ms; {stalls}.");
        Assert.InRange(statistics.MarksSent, 18, 30);
        Assert.Equal(new AudioPlaybackResult(TimeSpan.FromSeconds(4), AudioPlaybackOutcome.Completed), result);
        Assert.True(lags.Min() >= -5, $"Played ran {-lags.Min():F1} ms ahead of the carrier.");
        Assert.True(Percentile(0.95) <= 260, $"p95 lag {Percentile(0.95):F1} ms.");
        Assert.Equal(TimeSpan.FromSeconds(4), harness.Call.Audio.Playback.Played);
    }

    [Fact]
    public async Task PlayAsync_PausedAndResumed_ClearsTheCarrier_AndResendsFromThePausePoint()
    {
        await using Harness harness = await Harness.StartAsync();
        var format = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };
        var random = new Random(18);
        short[] audio = new short[8000 * 2];
        for (int i = 0; i < audio.Length; i++)
        {
            audio[i] = (short)random.Next(-8000, 8000);
        }

        Task<AudioPlaybackResult> playing = harness.Call.Audio.PlayAsync(audio, format);
        await Task.Delay(600);
        TimeSpan truth = Received(harness.Peer) - harness.Peer.Buffered;
        AudioPlaybackPause pause = await harness.Call.Audio.PauseAsync();

        // Carrier-confirmed: the pause point is the confirmed position plus the time since, and the carrier dropped the rest.
        output.WriteLine($"Paused at {pause.PausedAt.TotalMilliseconds:F1} ms (carrier played {truth.TotalMilliseconds:F1} ms), holding {pause.Held.TotalMilliseconds:F1} ms.");
        Assert.True(pause.Paused);
        Assert.InRange((pause.PausedAt - truth).TotalMilliseconds, -60, 60);
        Assert.InRange(pause.Held, TimeSpan.FromTicks(1), TimeSpan.FromMilliseconds(300));
        await TestAudio.WaitUntilAsync(() => harness.Peer.Clears.Length == 1);
        int clearedAt = harness.Peer.Clears[0].MediaIndex;
        int receivedAtClear = 0;
        for (int i = 0; i < clearedAt; i++)
        {
            receivedAtClear += harness.Peer.Length(i);
        }

        await Task.Delay(300);
        Assert.Equal(clearedAt, harness.Peer.MediaCount);
        Assert.Equal(pause.PausedAt, harness.Call.Audio.Playback.Played);

        Assert.True(harness.Call.Audio.Resume());
        AudioPlaybackResult result = await playing.WaitAsync(Timeout);

        // The pause fell inside a frame, so the resent audio is framed anew and its last frame is padded with silence.
        Assert.Equal(AudioPlaybackOutcome.Completed, result.Outcome);
        Assert.InRange(result.Played, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2) + Frame);
        Assert.Equal(result.Played, harness.Call.Audio.Playback.Played);

        // After the clear the carrier receives the audio from the pause point on: once, and all of it.
        short[] received = harness.Peer.ReceivedAudio();
        int pausedAt = (int)Math.Round(pause.PausedAt.Ticks * 8000.0 / TimeSpan.TicksPerSecond);
        int padding = (int)((result.Played - TimeSpan.FromSeconds(2)).Ticks * 8000 / TimeSpan.TicksPerSecond);
        Assert.Equal(audio.Length - pausedAt + padding, received.Length - receivedAtClear);
        short[] expected = [.. audio.Skip(pausedAt).Select(sample => G711Codec.DecodeSample(G711Codec.EncodeSample(sample, AudioEncoding.Pcmu), AudioEncoding.Pcmu))];
        Assert.Equal(expected, received.AsSpan(receivedAtClear, expected.Length).ToArray());
    }

    [Fact]
    public async Task Events_StartAndDrainPerTalkspurt()
    {
        await using Harness harness = await Harness.StartAsync();
        var events = new List<AudioPlaybackEvent>();
        var drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task reading = Task.Run(async () =>
        {
            await foreach (AudioPlaybackEvent change in harness.Call.Audio.Playback.ReadEventsAsync())
            {
                lock (events)
                {
                    events.Add(change);
                }

                if (change.Kind == AudioPlaybackEventKind.Drained)
                {
                    drained.TrySetResult();
                }
            }
        });
        await Task.Delay(50);

        await harness.Call.Audio.Outbound.WriteAsync(TestAudio.Frame(TestAudio.Tone(160 * 15)));
        await drained.Task.WaitAsync(Timeout);
        await harness.Call.HangUpAsync();
        await reading.WaitAsync(Timeout);

        Assert.Equal([AudioPlaybackEventKind.Started, AudioPlaybackEventKind.Drained], events.Select(change => change.Kind));
        Assert.Equal(TimeSpan.FromMilliseconds(300), events[1].Position);
    }

    [Fact]
    public async Task WithoutMarks_AccuracyIsSent_AndPlayedFollowsWhatWasSent()
    {
        await using Harness harness = await Harness.StartAsync(protocol: new FakeJsonProtocol(marks: false));
        Assert.Equal(AudioPlaybackAccuracy.Sent, harness.Call.Audio.Playback.Accuracy);

        await harness.Call.Audio.Outbound.WriteAsync(TestAudio.Frame(TestAudio.Tone(160 * 25)));
        AudioPlaybackMark mark = harness.Call.Audio.Playback.Mark();
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await mark.Reached.WaitAsync(Timeout));
        Assert.Equal(TimeSpan.FromMilliseconds(500), harness.Call.Audio.Playback.Played);
        Assert.Equal(25, harness.Peer.MediaCount);
        Assert.Equal(0, harness.Peer.MarksReceived);

        // The local estimate drains it; a clear then has nothing left to cut.
        await Task.Delay(300);
        AudioPlaybackClear cut = await harness.Call.Audio.ClearAsync();
        Assert.Equal(new AudioPlaybackClear(TimeSpan.FromMilliseconds(500), TimeSpan.Zero), cut);
    }

    [Fact]
    public async Task CallEnd_ResolvesPendingMarksAsCallEnded()
    {
        Harness harness = await Harness.StartAsync(echoMarks: false);
        await harness.Call.Audio.Outbound.WriteAsync(TestAudio.Frame(TestAudio.Tone(160 * 25)));
        AudioPlaybackMark mark = harness.Call.Audio.Playback.Mark();

        await harness.DisposeAsync();

        Assert.Equal(AudioPlaybackMarkOutcome.CallEnded, await mark.Reached.WaitAsync(Timeout));
    }

    /// <summary>Gets the audio the fake carrier received, played or buffered.</summary>
    private static TimeSpan Received(FakeCarrierPeer peer) => TimeSpan.FromTicks(peer.ReceivedAudio().Length * TimeSpan.TicksPerSecond / 8000);

    /// <summary>A started carrier call and a fake carrier that may leave marks unechoed.</summary>
    private sealed class Harness : IAsyncDisposable
    {
        private Harness(CarrierCall call, FakeCarrierPeer peer)
        {
            Call = call;
            Peer = peer;
        }

        public CarrierCall Call { get; }

        public FakeCarrierPeer Peer { get; }

        public static async Task<Harness> StartAsync(bool echoMarks = true, FakeJsonProtocol? protocol = null, int? sampleRate = null)
        {
            (WebSocket server, WebSocket client) = LoopbackStream.CreateSocketPair();
            var peer = new FakeCarrierPeer(client, echoMarks: echoMarks);
            peer.SendConnected();
            peer.SendStart("CA1");
            protocol ??= new FakeJsonProtocol();
            CarrierCallInfo info = await CarrierCall.ReadStartAsync(server, protocol, TimeSpan.FromSeconds(5));
            CarrierCall call = CarrierCall.Start(server, protocol, info, new CarrierCallOptions { Audio = new CallAudioOptions { InboundAudioSink = new CollectingSink() }, SampleRate = sampleRate }, null);
            return new Harness(call, peer);
        }

        public async ValueTask DisposeAsync()
        {
            await Call.DisposeAsync();
            await Peer.DisposeAsync();
        }
    }
}
