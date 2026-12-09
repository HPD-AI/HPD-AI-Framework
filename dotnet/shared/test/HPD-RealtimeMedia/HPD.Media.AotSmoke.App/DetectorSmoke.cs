#nullable enable

using System.Buffers.Binary;
using HPD.Audio.Primitives;
using HPD.Audio.TurnDetection;
using HPD.Audio.VoiceActivity;

/// <summary>
/// The detector block of the AOT smoke app, on the base packages only (no ONNX Runtime): the energy detector and the
/// acoustic endpointer through <c>VoiceActivityMonitor</c> on 48 kHz stereo frames, a pause that asks an
/// <c>IEndOfTurnDetector</c> with the last 8 s of 16 kHz audio and waits longer when it answers "incomplete", and the
/// turn ending on the silence timeout.
/// </summary>
internal static class DetectorSmoke
{
    public static void Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task RunAsync()
    {
        using var monitor = new VoiceActivityMonitor(new EnergyVoiceActivityDetector());
        IEndOfTurnDetector detector = new IncompleteDetector();
        var events = new List<VoiceActivityEvent>();
        var seen = new List<VoiceActivityEventKind>();
        int frame = 0;
        TimeSpan? timeoutDue = null;

        foreach ((double amplitude, int frames) in new[] { (0.0, 25), (0.3, 50), (0.0, 150) })
        {
            for (int index = 0; index < frames; index++, frame++)
            {
                monitor.Write(Stereo48kFrame(amplitude, frame), events);
                foreach (VoiceActivityEvent e in events)
                {
                    seen.Add(e.Kind);
                    if (e.Kind == VoiceActivityEventKind.EndOfTurnCheck)
                    {
                        float[] audio = monitor.GetRecentAudio(EndOfTurnAudio.MaximumDuration);
                        EndOfTurnResult result = await detector.DetectAsync(new EndOfTurnRequest { Audio = audio, Language = "en" }, CancellationToken.None);
                        if (audio.Length != (int)(monitor.Endpointer.Position.Ticks * 16_000 / TimeSpan.TicksPerSecond) ||
                            result.Probability >= 0.5 ||
                            !monitor.Endpointer.SetSilenceTimeout(TimeSpan.FromMilliseconds(1500)))
                        {
                            throw new InvalidOperationException("The end-of-turn check did not get the recent audio or could not wait longer.");
                        }

                        timeoutDue = monitor.Endpointer.SilenceStart + TimeSpan.FromMilliseconds(1500);
                    }
                    else if (e.Kind == VoiceActivityEventKind.SilenceTimeout && e.Position != timeoutDue)
                    {
                        throw new InvalidOperationException($"The longer wait ended at {e.Position}, not {timeoutDue}.");
                    }
                }

                events.Clear();
            }
        }

        VoiceActivityEventKind[] expected =
        [
            VoiceActivityEventKind.SpeechStarted,
            VoiceActivityEventKind.SpeechStopped,
            VoiceActivityEventKind.EndOfTurnCheck,
            VoiceActivityEventKind.SilenceTimeout,
        ];
        if (!seen.SequenceEqual(expected) || monitor.Endpointer.State != VoiceActivityEndpointingState.Idle)
        {
            throw new InvalidOperationException($"The detector smoke saw {string.Join(", ", seen)}.");
        }

        Console.WriteLine("Detector smoke: energy VAD, endpointing and the end-of-turn contract.");
    }

    private static AudioFrame Stereo48kFrame(double amplitude, int frame)
    {
        var data = new byte[960 * 2 * 2];
        for (int index = 0; index < 960; index++)
        {
            short sample = (short)Math.Round(amplitude * 32767 * Math.Sin(2 * Math.PI * 300 * ((frame * 960) + index) / 48_000.0));
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(index * 4), sample);
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan((index * 4) + 2), sample);
        }

        return new AudioFrame
        {
            Data = data,
            Format = new AudioFormat { SampleRate = 48_000, ChannelCount = 2, SampleFormat = AudioSampleFormat.Pcm16 },
            SamplesPerChannel = 960,
        };
    }

    private sealed class IncompleteDetector : IEndOfTurnDetector
    {
        public ValueTask<EndOfTurnResult> DetectAsync(EndOfTurnRequest request, CancellationToken ct) =>
            ValueTask.FromResult(new EndOfTurnResult(request.Audio.IsEmpty ? 1 : 0.2));
    }
}
