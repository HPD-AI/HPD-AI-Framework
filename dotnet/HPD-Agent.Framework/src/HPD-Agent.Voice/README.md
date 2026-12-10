# HPD-Agent.Voice

Phone and browser calls answered by the agents of an `AgentRuntime`, using chat models with speech-to-text and text-to-speech, or realtime models.

## Install

```bash
dotnet add package HPD-Agent.Voice
```

## Use when

Use this package to connect WebRTC, SIP, Twilio Media Streams, or LiveKit calls to an agent. It provides caller conversations, speech turn handling, barge-in, spoken approvals, call middleware, and outbound dialing through a configured route.

## Configure calls

- Set the agent's voice behavior with `AgentConfig.WithVoice`: greetings, approvals, read-aloud, interruptions, and end-of-turn settings.
- Set who answers and how caller conversations are retained with `AgentRuntimeBuilder.AddVoice` and `VoiceOptions`.
- Add runtime-owned routes with `AddWebRtcCalls`, `AddSipCalls`, `AddTwilioCalls`, or `AddLiveKitCalls`.
- For an ASP.NET Core application, use `HPD-Agent.Voice.AspNetCore` and its `AddVoiceCalls` / `MapVoiceCalls` integration.

Configure the agent's model and speech clients before answering calls. A chat-model call needs speech recognition and synthesis clients; a realtime-model call uses its realtime client. Routes also need their transport, credentials, and caller identification settings.

Each caller normally has one runtime channel, so later calls continue the caller's conversation. A call can also attach to an existing session and thread. `runtime.DialAsync` places an outbound call through a configured dialer, and `runtime.AnswerCallAsync` accepts a connected call from a call host your application owns.

## Migration from 0.9.7

This package replaces `HPD-Agent.Audio` and its Agent LiveKit packages. Move the agent's `audio` configuration to `voice` and configure call routes separately. The replacement uses HPD RealtimeMedia's managed call stack; the removed Agent LiveKit native-assets package is not required.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/audio/voice-calls.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
