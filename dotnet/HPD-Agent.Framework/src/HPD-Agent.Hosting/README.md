# HPD-Agent.Hosting

Hosting services and DTOs for HPD-Agent runtimes, including agent definitions, composition, capabilities, sessions, threads, and execution tracking.

## Install

```bash
dotnet add package HPD-Agent.Hosting
```

## Use When

Use this package to build a custom host or transport over the Agent runtime services and DTOs. For an ASP.NET Core HTTP API, use `HPD-Agent.AspNetCore`.

## Compatibility

Starting with `1.0.0`, hosted DTOs, documented route names, service contracts,
and persistence projections follow semantic versioning. Breaking changes require
a new major version and a documented migration path. The current hosting model
uses sessions containing threads.

## Agents and composition

`HPDAgentHost` holds one `AgentRuntime` (`host.Runtime`). Each hosting service
maps a runtime read to its DTOs and adds nothing else:

| Service | Runtime read | DTOs |
| --- | --- | --- |
| `IAgentDefinitionService` | `runtime.Agents` | `AgentDefinitionDto` (`id`, `source`, `config`, `processLocal`, `owner`, `metadata`, `isDefault`, `isEditable`, timestamps) |
| `IAgentCompositionService` | `runtime.Composition` | `ProviderDescriptorDto`, `ToolHarnessDescriptorDto`, `MiddlewareDescriptorDto`, `EventCatalogDto`, `InputCatalogDto` |
| `IAgentCapabilityService` | `runtime.InspectCapabilitiesAsync(agentId)` | `AgentCapabilitiesDto` |
| `IAgentThreadExecutionService` | `runtime.Executions` | `ThreadExecutionDto`, including the `models` each run called |

A definition the runtime refuses is a validation error keyed by its code:
`agent_definition_process_local` and the `AgentCompositionErrorCodes` values
(`agent_provider_unknown`, `agent_provider_family_unsupported`,
`agent_harness_unknown`, `agent_harness_function_unknown`,
`agent_middleware_unknown`), each error naming its definition path. Errors
without a code are under `config`. Creating, changing, or deleting a code
agent's id is a conflict with `AgentDefinitionErrorCodes.ReadOnly`
(`agent_definition_read_only`).

## Fork Groups

Hosting DTOs expose fork groups, but hosting does not define fork semantics.
`AgentThreadService` maps `runtime.GetThreadGraphAsync(sessionId)` from `HPD-Agent`.

Call the same method when building custom hosts so ASP.NET, TUI, desktop, and
tests all agree on thread/fork navigation.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/hosting/hosted-lifecycle-and-recovery.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
