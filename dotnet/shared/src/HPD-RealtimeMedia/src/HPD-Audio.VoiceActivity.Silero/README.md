# HPD-Audio.VoiceActivity.Silero

Silero VAD 6.2 for `HPD-Audio.VoiceActivity`, over ONNX Runtime 1.31.0 (CPU). A
`SileroVoiceActivityModel` is loaded once and shared; each audio stream gets its own
`SileroVoiceActivityDetector` (32 ms frames: 512 samples at 16 kHz or 256 at 8 kHz), which carries
the model's recurrent state from frame to frame.

```csharp
using var model = new SileroVoiceActivityModel(new SileroVoiceActivityOptions
{
    ModelPath = "/opt/models/silero_vad.onnx",
});
using var monitor = new VoiceActivityMonitor(model.CreateDetector());
```

## The model file

The package never downloads a model. Loading checks the file's SHA-256 (and length) against the
pinned artifact in `SileroModelArtifact`, then the model's inputs and outputs, and runs one
inference at each rate. A missing file throws `FileNotFoundException` whose message names the file,
its digest and where to get it.

- File: `silero_vad.onnx`, Silero VAD 6.2, MIT license, 2,327,524 bytes,
  SHA-256 `1a153a22f4509e292a94e67d6f9b85e8deb25b4988682b7e174c65279d8788e3`.
- Source: `https://raw.githubusercontent.com/snakers4/silero-vad/be95df9152c0d7618fa1edfeb296fc3dae32376f/src/silero_vad/data/silero_vad.onnx`.

Without `ModelPath`, the model is looked for at `hpd-models/silero_vad.onnx` beside the application
(`SileroModelArtifact.DefaultModelPath`). The package ships the model (MIT, license in
`models/LICENSE`) and copies it there in the output of referencing projects and package consumers, so
`ModelPath` is only an override.

## Install

```bash
dotnet add package HPD-Audio.VoiceActivity.Silero
```

## Use When

Use this package for speech detection that ignores noise, music and other non-speech sound, where
the energy detector in `HPD-Audio.VoiceActivity` would not.
