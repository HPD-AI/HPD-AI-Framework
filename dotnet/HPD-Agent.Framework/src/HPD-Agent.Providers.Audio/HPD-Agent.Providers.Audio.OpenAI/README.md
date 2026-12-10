# HPD-Agent.Providers.Audio.OpenAI

OpenAI speech-to-text, text-to-speech, and realtime adapters for
`HPD-Agent.Voice`, the audio package.

## Install

```bash
dotnet add package HPD-Agent.Voice
dotnet add package HPD-Agent.Providers.Audio.OpenAI
dotnet add package HPD-Agent.Providers.OpenAI
```

The package registers the `openai/platform` provider contribution. It composes
with `HPD-Agent.Providers.OpenAI`, so the same application can use OpenAI chat,
embeddings, STT, TTS, and realtime clients without duplicate provider
registration.

## Authentication

The default secret aliases are:

- `OPENAI_API_KEY`
- `OPENAI_ENDPOINT`

For runtime-only literal keys, use the `ReadOnlySpan<char>` overloads of the
builder extensions. HPD registers the key without persisting it in agent
configuration.

## Speech-to-text

```csharp
using HPD.Agent;
using HPD.Agent.Providers.Audio.OpenAI;

var definition = new AgentConfig()
    .WithChatClient(chatClient)
    .WithOpenAISpeechToText("gpt-4o-transcribe")
    .WithVoice();

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .AddVoice()
    .BuildAsync();
```

The speech-to-text client transcribes callers on voice calls.

Supported audio models include `whisper-1`, `gpt-4o-transcribe`,
`gpt-4o-mini-transcribe`, and `gpt-transcribe`. Use `OpenAISttOptions` for
response format, prompt, temperature, timestamps, and logprobs.

## Text-to-speech

```csharp
.WithOpenAITextToSpeech(
    model: "gpt-4o-mini-tts",
    voice: "alloy",
    outputFormat: "mp3")
.WithVoice(voice => voice with { ReadAloud = ReadAloudMode.Always })
```

Supported TTS models are `tts-1`, `tts-1-hd`, and `gpt-4o-mini-tts`. The OpenAI
adapter supports completed-text synthesis; it does not advertise provider-native
incremental text input.

## Realtime

```csharp
.WithOpenAIRealtime("gpt-realtime")
.WithTransport(AgentModelTransportMode.Realtime)
```

`WithOpenAIRealtime` adds the realtime client but does not select the
transport; runs use Chat unless the run, the agent (`WithTransport`), or the
runtime (`WithDefaultTransport`) selects Realtime. The default realtime model is `gpt-realtime`. Realtime failures and user input
transcripts are observable through `AgentEvent` subscriptions. Input transcript
failures include structured `ProviderErrorInfo` when the provider supplies an
error code.

## Related documentation

- [HPD-Agent error handling](https://github.com/HPD-AI/HPD-AI-Framework/blob/ad6502990d4a04505cf293389651bd926f2dafd5/dotnet/HPD-Agent.Framework/src/HPD-Agent/ErrorHandling/README.md)

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/providers/openai-audio.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
