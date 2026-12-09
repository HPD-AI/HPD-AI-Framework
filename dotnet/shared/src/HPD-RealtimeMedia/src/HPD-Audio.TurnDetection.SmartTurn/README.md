# HPD-Audio.TurnDetection.SmartTurn

Pipecat Smart Turn v3 for `HPD-Audio.TurnDetection`, over ONNX Runtime 1.31.0 (CPU).
`SmartTurnDetector` is an `IEndOfTurnDetector` that reads the last 8 s of 16 kHz mono audio,
computes Whisper log-mel features (80 bands by 800 frames) and returns the model's probability that
the speaker finished. Run it once silence passes about 200 ms (`VoiceActivityEventKind.EndOfTurnCheck`).

```csharp
using var smartTurn = new SmartTurnDetector(new SmartTurnOptions
{
    ModelPath = "/opt/models/smart-turn-v3.2-cpu.onnx",
});
EndOfTurnResult result = await smartTurn.DetectAsync(
    new EndOfTurnRequest { Audio = monitor.GetRecentAudio(EndOfTurnAudio.MaximumDuration) }, ct);
```

The audio must be 16 kHz mono; the detector cannot check the rate. Longer audio is cut to its last
8 s and shorter audio is padded with zeros.

## The model file

The package never downloads a model. Loading checks the model's input (`input_features`, float,
`[batch, 80, 800]`); a missing file throws `FileNotFoundException` whose message names the file and
where to get it. The output must be a probability (the published export ends in a sigmoid); any
other value throws `InvalidDataException`.

- File: `smart-turn-v3.2-cpu.onnx` (int8, about 8 MB), BSD 2-Clause, from
  `https://huggingface.co/pipecat-ai/smart-turn-v3`.

Without `ModelPath`, the model is looked for at `hpd-models/smart-turn-v3.2-cpu.onnx` beside the
application (`SmartTurnModelArtifact.DefaultModelPath`). The package ships the model (BSD-2-Clause,
license in `models/LICENSE`), pinned by `SmartTurnModelArtifact.Sha256`, and copies it there in the
output of referencing projects and package consumers, so `ModelPath` is only an override.

The feature extraction follows the reference inference (`WhisperFeatureExtractor(chunk_length=8)`
with `do_normalize=True`; short audio gets zeros in front and the whole 8 s window is normalized) and is
isolated in `SmartTurnFeatureExtractor`.

## Install

```bash
dotnet add package HPD-Audio.TurnDetection.SmartTurn
```

## Use When

Use this package to tell, from the sound of the speech, whether a pause ends the turn, so a voice
agent can answer quickly after a finished sentence and wait through a hesitation.
