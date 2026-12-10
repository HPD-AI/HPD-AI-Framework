# HPD-Agent.AspNetCore

ASP.NET Core hosting layer for HPD-Agent Framework. Provides minimal-code APIs with committed, resumable SSE observation.

## Install

```bash
dotnet add package HPD-Agent.AspNetCore
```

## Use When

Use `HPD-Agent.AspNetCore` when an agent must expose session and thread
lifecycle, deduplicated input submission, content upload/download, execution
control, runtime state, and committed resumable SSE through ASP.NET Core.

Host a runtime with `AddHPDAgentRuntime(...)` and map its endpoints with
`MapHPDAgent(...)`. Add `HPD-Agent.AspNetCore.OpenApi` when consumers need
the generated OpenAPI 3.1 contract or the deterministic HPD C# client.

## Hosting a runtime

```csharp
builder.Services.AddHPDAgentRuntime("support", runtime => runtime
    .WithFileSessionStore("./data")
    .AddAgent("assistant", assistant, isDefault: true)
    .AddAgent("planner", planner));

var app = builder.Build();
app.MapGroup("/support").MapHPDAgent("support");
```

The recipe is the same `AgentRuntimeBuilder` chain a console app uses; the
generated provider, event, and input composition and the application's service
provider are applied first. The name (`"support"`) selects the runtime in
`MapHPDAgent` and keys its services; it is not an agent id. The unnamed
overload, `AddHPDAgentRuntime(runtime => ...)`, hosts the runtime `MapHPDAgent()`
maps. A recipe that needs application services takes them as its first
parameter: `AddHPDAgentRuntime("support", (services, runtime) => ...)`.

A runtime with no code agents serves only stored agents. It has no default
agent, so every input names its agent.

## Agents and composition routes

Every route is the runtime read of the same name.

| Route | Runtime read |
| --- | --- |
| `GET /agents`, `GET /agents/{agentId}` | `runtime.Agents.ListAsync`, `GetAsync`: code and stored agents as `AgentDefinitionDto` |
| `POST /agents`, `PATCH /agents/{agentId}`, `DELETE /agents/{agentId}` | `runtime.Agents.CreateAsync`, `UpdateAsync`, `DeleteAsync` (stored agents only) |
| `GET /composition/providers`, `/composition/harnesses`, `/composition/middleware` | `runtime.Composition.Providers`, `.ToolHarnesses`, `.Middleware` |
| `GET /composition/events`, `/composition/inputs` | `runtime.Composition.Events`, `.Inputs`, with their compatibility digests |

A refused definition returns `400` with validation errors keyed by code
(`agent_definition_process_local`, `agent_provider_unknown`,
`agent_provider_family_unsupported`, `agent_harness_unknown`,
`agent_harness_function_unknown`, `agent_middleware_unknown`, or `config`),
each naming its definition path. A code agent's id returns `409` as a problem
whose `code` is `agent_definition_read_only`; an existing stored id on create is
`agent_definition_exists`, and a stored agent that changed after it was read is
`agent_definition_changed`.

`MapHPDAgent(options => options.MapComposition = false)` leaves the
composition routes out; `MapAgents = false` leaves the agent definition routes
out.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/hosting/aspnet-core.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
