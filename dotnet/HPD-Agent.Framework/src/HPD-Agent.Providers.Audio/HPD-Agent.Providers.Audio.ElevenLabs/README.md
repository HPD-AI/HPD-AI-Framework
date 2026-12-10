# HPD-Agent.Providers.Audio.ElevenLabs

ElevenLabs speech-to-text and text-to-speech adapters for `HPD-Agent.Voice`, the audio package.

## Install

```bash
dotnet add package HPD-Agent.Voice
dotnet add package HPD-Agent.Providers.Audio.ElevenLabs
```

## Authentication

The default secret alias is `ELEVENLABS_API_KEY`. The builder extensions also
accept a `ReadOnlySpan<char>` for runtime-only literal keys.

## Speech-to-text

```csharp
using HPD.Agent;
using HPD.Agent.Providers.Audio.ElevenLabs;

var definition = new AgentConfig()
    .WithChatClient(chatClient)
    .WithElevenLabsSpeechToText(
        model: "scribe_v1",
        language: "en")
    .WithVoice();

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .AddVoice()
    .BuildAsync();
```

The speech-to-text client transcribes callers on voice calls.

The default batch model is `scribe_v1`. `scribe_v2` and
`scribe_v2_realtime` are also advertised. Use `ElevenLabsSttOptions` for
realtime model, audio format, commit strategy, timestamps, and language
detection settings.

## Text-to-speech

```csharp
.WithElevenLabsTextToSpeech(
    model: "eleven_turbo_v2_5",
    voice: voiceId,
    outputFormat: "mp3_44100_128")
.WithVoice(voice => voice with { ReadAloud = ReadAloudMode.Always })
```

The default model is `eleven_turbo_v2_5`. Other supported model IDs include
`eleven_multilingual_v2` and `eleven_flash_v2_5`. The voice ID comes from the
ElevenLabs account and must be supplied explicitly unless configured in an
agent profile.

The adapter supports completed-text synthesis. Progressive output is managed by
HPD and may segment completed model text; provider capability metadata remains
the source of truth for transport-specific behavior.

## Related documentation

- [HPD-Agent error handling](https://github.com/HPD-AI/HPD-AI-Framework/blob/ad6502990d4a04505cf293389651bd926f2dafd5/dotnet/HPD-Agent.Framework/src/HPD-Agent/ErrorHandling/README.md)

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/elevenlabs-audio.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
