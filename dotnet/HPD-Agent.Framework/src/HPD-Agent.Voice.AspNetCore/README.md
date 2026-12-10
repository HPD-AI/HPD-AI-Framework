# HPD-Agent.Voice.AspNetCore

ASP.NET Core hosting for phone and browser calls answered by a hosted HPD agent runtime.

## Install

```bash
dotnet add package HPD-Agent.Voice.AspNetCore
```

## Use when

Use this package when an ASP.NET Core application hosts the call transports and HTTP endpoints for `HPD-Agent.Voice`.

## Register and map calls

1. Register the agent runtime with `AddHPDAgentRuntime`, configure its agents and their model/speech clients, and call `AddVoice` on the runtime builder.
2. Call `services.AddVoiceCalls()` to register the application's call host. For a named runtime, pass the same name to `AddVoiceCalls(runtimeName: ...)`.
3. Add transports to the returned builder with `AddWebRtc`, `AddSip`, or `AddTwilio`.
4. Call `app.MapVoiceCalls()` to map WebRTC signaling and carrier webhooks. Carrier media sockets also require `app.UseWebSockets()`.

`AddVoiceCalls` owns the application's single call-host registration; register additional transports on its returned builder.

When a WebRTC route is registered, the integration also maps `POST`, `PATCH`, and `DELETE` at `/sessions/{sessionId}/threads/{threadId}/voice` for opening a call on a thread, submitting ICE candidates, and hanging up. The offer accepts an optional `agentId` query parameter.

Apply the application's authorization conventions to the endpoints returned by `MapVoiceCalls`. If the Agent API has a route prefix, map voice calls in a route group with the same prefix. Configure transport authentication and caller identification for the routes your application exposes.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/audio/voice-calls.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
