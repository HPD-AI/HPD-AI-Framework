# HPD-Agent.Providers.Audio.Silero

Silero VAD 6.2 as an agent's voice activity provider, over `HPD-Audio.VoiceActivity.Silero`, which
ships the model (`silero_vad.onnx`, MIT) and copies it to `hpd-models/` in the application's output.

## Install

```bash
dotnet add package HPD-Agent.Providers.Audio.Silero
```

## Configure

```csharp
using HPD.Agent;
using HPD.Agent.Providers.Audio.Silero;

var definition = new AgentConfig()
    .WithSileroVoiceActivity();                      // the shipped model
    // .WithSileroVoiceActivity("/opt/models/silero_vad.onnx", configure: o => o.IntraOpThreads = 2);
```

In JSON, under `clients`:

```json
"voiceActivity": { "provider": { "key": "silero" }, "providerConfig": { "intraOpThreads": 2 } }
```

`SileroVadOptions` has the model path (null for the shipped model), its SHA-256 (the pinned digest
by default) and the ONNX Runtime thread count. Each call gets a detector of its own (16 kHz, 32 ms
frames, its own recurrent state), released when the call ends; the model loads once per process for
each set of settings. With no voice activity provider configured, calls use Silero with the default
settings.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/audio/voice-calls.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
