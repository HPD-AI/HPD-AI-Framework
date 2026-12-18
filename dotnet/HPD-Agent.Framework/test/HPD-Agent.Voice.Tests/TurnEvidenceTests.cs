using System.Runtime.CompilerServices;
using HPD.Agent.Providers;
using HPD.Agent.Voice.Pipeline;
using HPD.Agent.Voice.Pipeline.Inbound;
using HPD.Agent.Voice.Pipeline.Turns;
using HPD.Audio.Primitives;
using HPD.Audio.TurnDetection;
using HPD.Audio.TurnDetection.SmartTurn;
using HPD.Audio.VoiceActivity;
using HPD.Audio.VoiceActivity.Silero;

namespace HPD.Agent.Voice.Tests;

/// <summary>Voice activity and end-of-turn scores from the caller's audio, through the pump.</summary>
public sealed class TurnEvidenceTests
{
    // Phone audio: 1 s quiet, 600 ms of a loud tone, 2 s quiet, in 20 ms frames at 8 kHz.
    private static async IAsyncEnumerable<AudioFrame> PhoneAudio([EnumeratorCancellation] CancellationToken ct = default)
    {
        const int samples = 160;
        for (var i = 0; i < 180; i++)
        {
            await Task.Yield();
            var loud = i is >= 50 and < 80;
            yield return new AudioFrame
            {
                Data = loud ? TestAudio.Sine(8_000, 1, samples, 300, 0.3, offset: i * (long)samples) : new byte[samples * 2],
                Format = TestAudio.Format(8_000, 1),
                SamplesPerChannel = samples
            };
        }
    }

    [Fact]
    public async Task EnergyVad_AndAnEndOfTurnDetector_GiveEvidenceInAudioOrder()
    {
        var detector = new RecordingDetector(0.8);
        await using var pump = new InboundAudioPump(PhoneAudio);
        await using var source = new VoiceActivityTurnEvidence(
            TurnDetectors.CreateEnergyVoiceActivity(), detector, new VoiceTurnSettings());
        var audio = pump.Subscribe("turn", 200);
        await pump.RunAsync(CancellationToken.None);

        var evidence = new List<TurnEvidence>();
        await foreach (var item in source.ReadAsync(audio, CancellationToken.None))
            evidence.Add(item);

        var started = Assert.Single(evidence.OfType<TurnEvidence.SpeechStarted>());
        var stopped = Assert.Single(evidence.OfType<TurnEvidence.SpeechStopped>());
        var score = Assert.Single(evidence.OfType<TurnEvidence.EndOfTurnScore>());
        Assert.InRange(started.Position.TotalMilliseconds, 980, 1040);
        Assert.InRange(stopped.Position.TotalMilliseconds, 1580, 1660);
        Assert.Equal(0.8, score.Probability);
        Assert.Equal(stopped.Position + TimeSpan.FromMilliseconds(200), score.Position);
        Assert.Equal(evidence.Select(e => e.Position).Order(), evidence.Select(e => e.Position));

        // The detector heard the turn, from just before its first speech: about 0.5 + 0.6 + 0.2 s, at 16 kHz.
        var heard = TimeSpan.FromSeconds((double)Assert.Single(detector.Lengths) / EndOfTurnAudio.SampleRate);
        Assert.InRange(heard.TotalMilliseconds, 1200, 1400);

        // The pause is reported as it lengthens, up to the endpointer's timeout (the incomplete silence).
        var silences = evidence.OfType<TurnEvidence.Silence>().ToList();
        Assert.True(silences.Count >= 10, $"{silences.Count} silence reports");
        Assert.All(silences, s => Assert.Equal(stopped.Position, s.Position - s.Duration));
        Assert.Equal(silences.Select(s => s.Duration).Order(), silences.Select(s => s.Duration));
        Assert.InRange(silences[^1].Duration.TotalMilliseconds, 1400, 1500);
    }

    [Fact]
    public async Task EvidenceFromAudio_EndsATurn_ThroughTheReducer()
    {
        var time = new ManualTimeProvider();
        await using var pump = new InboundAudioPump(PhoneAudio);
        await using var source = new VoiceActivityTurnEvidence(
            TurnDetectors.CreateEnergyVoiceActivity(), new RecordingDetector(0.9), new VoiceTurnSettings());
        var reducer = new EndOfTurnReducer(new VoiceTurnSettings(), time);
        var audio = pump.Subscribe("turn", 200);
        await pump.RunAsync(CancellationToken.None);

        var decisions = new List<(TurnEvidence Evidence, EndOfTurnDecision Decision)>();
        await foreach (var item in source.ReadAsync(audio, CancellationToken.None))
        {
            decisions.Add((item, reducer.Reduce(item)));
            if (item is TurnEvidence.SpeechStopped)
                reducer.Reduce(Evidence.Final("what are your hours"));
        }

        var commit = Assert.Single(decisions, d => d.Decision == EndOfTurnDecision.Commit);
        var stopped = decisions.Select(d => d.Evidence).OfType<TurnEvidence.SpeechStopped>().Single();
        // A complete score: the turn ends on the first report at or past 300 ms of silence.
        var silence = Assert.IsType<TurnEvidence.Silence>(commit.Evidence);
        Assert.InRange((silence.Position - stopped.Position).TotalMilliseconds, 300, 400);
    }

    [Fact]
    public void EndpointerSettings_FollowTheTurnSettings_InOrder()
    {
        var defaults = VoiceActivityTurnEvidence.EndpointingFor(new VoiceTurnSettings());
        Assert.Equal(TimeSpan.FromMilliseconds(100), defaults.MinimumSilenceDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(200), defaults.EndOfTurnCheckDelay);
        Assert.Equal(TimeSpan.FromMilliseconds(1500), defaults.SilenceTimeout);
        Assert.Equal(TimeSpan.FromSeconds(3), defaults.MaximumSilence);

        var tight = VoiceActivityTurnEvidence.EndpointingFor(
            new VoiceTurnSettings { CompleteSilence = TimeSpan.FromMilliseconds(80), IncompleteSilence = TimeSpan.FromSeconds(5) });
        Assert.Equal(TimeSpan.FromMilliseconds(80), tight.MinimumSilenceDuration);
        Assert.Equal(TimeSpan.FromMilliseconds(80), tight.EndOfTurnCheckDelay);
        Assert.Equal(TimeSpan.FromSeconds(5), tight.SilenceTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), tight.MaximumSilence);
        _ = new VoiceActivityEndpointer(tight); // valid
    }

    [Fact]
    public async Task WithNoDetectorClients_TheDefaultsAreSileroAndSmartTurn()
    {
        using var vad = await TurnDetectors.CreateVoiceActivityAsync(null, null, default);
        Assert.IsType<SileroVoiceActivityDetector>(vad);
        Assert.Equal(16_000, vad.SampleRate);
        Assert.IsType<SmartTurnDetector>(await TurnDetectors.CreateEndOfTurnAsync(null, null, default));
    }

    [Fact]
    public void TheEnergyDetector_ReadsTheRateCallsDetectAt()
    {
        using var vad = TurnDetectors.CreateEnergyVoiceActivity();
        Assert.IsType<EnergyVoiceActivityDetector>(vad);
        Assert.Equal(16_000, vad.SampleRate);
    }

    private sealed class RecordingDetector(double probability) : IEndOfTurnDetector
    {
        public List<int> Lengths { get; } = [];

        public ValueTask<EndOfTurnResult> DetectAsync(EndOfTurnRequest request, CancellationToken ct)
        {
            Lengths.Add(request.Audio.Length);
            return ValueTask.FromResult(new EndOfTurnResult(probability));
        }
    }

    [Fact]
    public async Task EvidencePositions_AreOnThePumpsClock_WhenTheConsumerLostFrames()
    {
        await using var source = new VoiceActivityTurnEvidence(
            TurnDetectors.CreateEnergyVoiceActivity(), null, new VoiceTurnSettings());
        var format = TestAudio.Format(16_000, 1);
        const int samples = 320; // 20 ms
        var audio = System.Threading.Channels.Channel.CreateUnbounded<InboundAudioFrame>();
        // 500 ms quiet at 0-500 ms, then 1.5 s of audio lost, then 600 ms tone and 1 s quiet from 2.0 s on.
        for (var i = 0; i < 25; i++)
            audio.Writer.TryWrite(new InboundAudioFrame(new byte[samples * 2], format, samples, TimeSpan.FromMilliseconds(20 * i)));
        for (var i = 0; i < 80; i++)
        {
            var loud = i < 30;
            audio.Writer.TryWrite(new InboundAudioFrame(
                loud ? TestAudio.Sine(16_000, 1, samples, 300, 0.3, offset: i * (long)samples) : new byte[samples * 2],
                format, samples, TimeSpan.FromMilliseconds(2000 + 20 * i)));
        }
        audio.Writer.Complete();

        var evidence = new List<TurnEvidence>();
        await foreach (var item in source.ReadAsync(audio.Reader, CancellationToken.None))
            evidence.Add(item);

        var started = Assert.Single(evidence.OfType<TurnEvidence.SpeechStarted>());
        var stopped = Assert.Single(evidence.OfType<TurnEvidence.SpeechStopped>());
        // On the monitor's own count these would be about 500 ms and 1100 ms.
        Assert.InRange(started.Position.TotalMilliseconds, 1980, 2100);
        Assert.InRange(stopped.Position.TotalMilliseconds, 2560, 2680);
        Assert.All(evidence.OfType<TurnEvidence.Silence>(), s => Assert.Equal(stopped.Position, s.Position - s.Duration));
    }

    [Fact]
    public void PumpClock_MapsEachPositionWithTheOffsetOfItsStretch()
    {
        var clock = new VoiceActivityTurnEvidence.PumpClock();
        clock.Align(TimeSpan.Zero, TimeSpan.Zero);
        clock.Align(TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(2000)); // 1.5 s lost
        clock.Align(TimeSpan.FromMilliseconds(520), TimeSpan.FromMilliseconds(2020));

        Assert.Equal(TimeSpan.FromMilliseconds(400), clock.ToPump(TimeSpan.FromMilliseconds(400)));
        Assert.Equal(TimeSpan.FromMilliseconds(2100), clock.ToPump(TimeSpan.FromMilliseconds(600)));
    }
}
