# Generated HPD Agent TypeScript SDK

- Generator: `0.1.0`
- IR: `1.0`
- OpenAPI SHA-256: `sha256:a4faa1faaeb5e8da556e60a051677988d84cd84e2230f40e825bf5fee38acb66`
- Input digest: `sha256:6601e6f18271d0f5d8ef8d892588718b871a52a093a10a0044a8c2b63d3fe093`
- IR SHA-256: `sha256:417714cef40273761623a2534f938941ca61807e23be0be11121e0920fff2b0c`
- Operations: 83
- Models: 2660
- Events: 132
- Public inputs: 7
- Supported capabilities: agents, audio, collapsing, composition, content, evaluations, executions, forking, goals, interactions, json, middleware, multimodal-content, provider-authentication, runtime-extensions, server-sent-events, sessions, threads, unknown-events

The generated contract is the primary implementation. The hand-written
runtime owns fetch, retries, ProblemDetails, SSE framing, cursor state,
replay suppression, and the client-tool registry.

Provider WebSocket currently fails explicitly in this target. The
source capability remains visible in `sdk-ir.json`.

The full hosted contract includes the session-first TypeScript client.
Create a session with `client.sessions.create(...)`, then use the
returned thread to observe routed events and send input. The client
exposes generated endpoints through `client.api`.

First-class resources include `client.agents`, `client.composition`,
`session.threads`, `thread.content`, `thread.executions`, and
`client.evaluations`. `client.agents` reads and writes the runtime's
agent definitions (`AgentDefinitionDto`: code and stored agents with
their source, portable config, and process-local parts).
`client.composition` reads what the runtime can run agents with: its
providers, harnesses, middleware, events, and inputs.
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
