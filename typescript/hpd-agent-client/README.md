# Generated HPD Agent TypeScript SDK

- Generator: `0.1.0`
- IR: `1.0`
- OpenAPI SHA-256: `sha256:0fe3563bc0957fd0f3006f6166414362b39fe0c8344406472661abb68ff6b5a7`
- Input digest: `sha256:5e75f5775601a8c434a5317c837556ad677ad2dac92723a999f3819364b0d2b0`
- IR SHA-256: `sha256:076cfecfa88fef46162c8a184b14ca4d22b4e277ef8b617d5adaeb82b76e201a`
- Operations: 71
- Models: 2680
- Events: 138
- Public inputs: 7
- Supported capabilities: agents, audio, collapsing, content, evaluations, executions, forking, goals, interactions, json, middleware, multimodal-content, provider-authentication, runtime-extensions, server-sent-events, sessions, threads, unknown-events

The generated contract is the primary implementation. The hand-written
runtime owns fetch, retries, ProblemDetails, SSE framing, cursor state,
replay suppression, and the client-tool registry.

Provider WebSocket currently fails explicitly in this target. The
source capability remains visible in `sdk-ir.json`.

The full hosted contract includes the session-first TypeScript client.
Create a session with `client.sessions.create(...)`, then use the
returned thread to observe routed events and send input. The client
exposes generated endpoints through `client.api`.

First-class resources include `client.agents`, `session.threads`,
`thread.content`, `thread.executions`, and `client.evaluations`.
`thread.history()` returns a finite protocol-level message projection.

Agent definitions and per-run overrides use the generated
`AgentConfig`, `AgentConfigUpdate`, and `AgentRunConfig` objects.
`ToolHarnessReference` and `MiddlewareReference` support string and rich
object forms. The `model(...)` helper returns a generated
`ChatClientConfig` fragment.

```ts
const config = {
  name: 'Support Assistant',
  clients: { chat: model('openai', 'gpt-5-mini') },
  toolHarnesses: ['SupportTools'],
} satisfies AgentConfig;
```

Every generated service operation accepts a second `RequestOptions`
argument. Client-wide and per-call abort signals compose, and request
timeouts cover JSON, multipart, binary, and SSE transport operations.

Observation resolves when the stream opens. Await `observation.done`
for terminal stream or handler errors.
