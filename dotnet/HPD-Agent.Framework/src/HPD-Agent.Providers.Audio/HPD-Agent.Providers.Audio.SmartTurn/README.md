# HPD-Agent.Providers.Audio.SmartTurn

Pipecat Smart Turn v3 as an agent's end-of-turn provider, over `HPD-Audio.TurnDetection.SmartTurn`,
which ships the model (`smart-turn-v3.2-cpu.onnx`, BSD 2-Clause) and copies it to `hpd-models/` in the
application's output.

## Install

```bash
dotnet add package HPD-Agent.Providers.Audio.SmartTurn
```

## Configure

```csharp
using HPD.Agent;
using HPD.Agent.Providers.Audio.SmartTurn;

var definition = new AgentConfig()
    .WithSmartTurnEndOfTurn();                       // the shipped model
    // .WithSmartTurnEndOfTurn("/opt/models/smart-turn-v3.2-cpu.onnx", configure: o => o.IntraOpThreads = 2);
```

In JSON, under `clients`:

```json
"endOfTurn": { "provider": { "key": "smart-turn" }, "providerConfig": { "intraOpThreads": 2 } }
```

`SmartTurnEndOfTurnOptions` has the model path (null for the shipped model), its SHA-256 (the pinned
digest by default) and the ONNX Runtime thread count. A call asks the detector once the caller has
paused; with no end-of-turn provider configured, calls use the same detector with the default
settings. The model loads once per process for each set of settings and is shared by every agent and
call that uses it; its detections are serialized.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/audio/voice-calls.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
