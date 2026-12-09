# Generated HPD Agent TypeScript SDK

- Generator: `0.1.0`
- IR: `1.0`
- OpenAPI SHA-256: `sha256:c665c667b00abf24b797c24d54a6a344b01c3b252471e43ed68826bbab29c8f2`
- Input digest: `sha256:09bafb663650c22255fdae3cdcbe85596a174e8c344bda688b7d2f4129759046`
- IR SHA-256: `sha256:9103b0eaebef48312883cce179e1d3703816cc76f5f62c638766eeb4ce96efca`
- Operations: 75
- Models: 2581
- Events: 137
- Public inputs: 6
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
