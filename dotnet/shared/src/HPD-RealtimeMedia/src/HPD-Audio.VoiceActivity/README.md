# HPD-Audio.VoiceActivity

Voice activity detection and acoustic endpointing for HPD realtime media, with no native
dependencies and no agent types.

- `IVoiceActivityDetector`: scores fixed-size frames of mono float audio (a PCM16 sample divided
  by 32768) for speech, 0 to 1.
- `EnergyVoiceActivityDetector`: the fallback detector, by level above an adaptive noise floor. It
  tells sound from quiet, not speech from other sound; use `HPD-Audio.VoiceActivity.Silero` for
  speech.
- `VoiceActivityEndpointer`: turns per-frame scores into `SpeechStarted`, `SpeechStopped`,
  `SpeechResumed`, `EndOfTurnCheck` (silence passed 200 ms: ask an end-of-turn detector),
  `SilenceTimeout` (silence passed 800 ms: the turn ended on silence alone) and
  `MaximumTurnReached`, with hysteresis and silence timers on the stream's own clock.
  `SetSilenceTimeout` waits longer for one pause (up to `MaximumSilence`, 3 s), and `EndTurn`
  ends the turn when a detector judged it complete.
- `VoiceActivityMonitor`: feeds a 16 kHz detector from `AudioFrame`s (PCM16, mono or stereo, any
  rate `AudioResampler` supports), runs the endpointer, and keeps the last 8 s of 16 kHz audio for
  an end-of-turn detector (`CopyRecentAudio`).

```csharp
using var monitor = new VoiceActivityMonitor(new EnergyVoiceActivityDetector());
var events = new List<VoiceActivityEvent>();

monitor.Write(frame, events);
foreach (VoiceActivityEvent e in events)
{
    if (e.Kind == VoiceActivityEventKind.EndOfTurnCheck)
    {
        float[] audio = monitor.GetRecentAudio(TimeSpan.FromSeconds(8));
        // Ask an IEndOfTurnDetector (HPD-Audio.TurnDetection); then monitor.Endpointer.EndTurn()
        // or monitor.Endpointer.SetSilenceTimeout(TimeSpan.FromSeconds(1.5)).
    }
}
events.Clear();
```

## Install

```bash
dotnet add package HPD-Audio.VoiceActivity
```

## Use When

Use this package to find speech and the pauses in it on a live audio stream, for example to tell
when a caller has finished speaking.
