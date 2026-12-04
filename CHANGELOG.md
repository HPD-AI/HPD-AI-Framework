# Changelog

All notable changes to the HPD AI Framework are documented in this file.

## Unreleased

### Workflows replace multi-agent orchestration

**Breaking.** These changes have no aliases or migration.

| Before | After |
| --- | --- |
| `HPD-MultiAgent`, `HPD.MultiAgent.*` | `HPD-Agent.Workflows`, `HPD.Agent.Workflows.*` |
| `[MultiAgent]`, `[MultiAgent<T>]` returning `AgentWorkflowInstance` | `[Workflow]`, `[Workflow<T>]` returning `GraphBuilder`, `GraphConfig`, or `WorkflowRef` |
| `StreamEvents` on the attribute | Removed. A workflow's events are always seen under the caller's thread |
| `ToolCallType`, `HPDCapabilityKind`, `CapabilityFunctionKind` value `MultiAgent` | `Workflow` |
| `AgentOperationSourceKind.MultiAgent` | Removed. Workflow operations use `Workflow`; `ProviderOperation` keeps its saved value |
| `IMultiAgentWorkflow`, `MultiAgentRuntime` | Removed |

**Saved data:** a thread in which an agent called a `[MultiAgent]` tool no longer loads.

A workflow tool call returns the output node's answer, not every node's text. A workflow is registered with `AddWorkflow` or returned by a `[Workflow]` method, and run with `RunWorkflowAsync`.

A workflow file is an HPD-Graph file, read with `AgentWorkflow.FromFile`. A node names a registered agent (`agentId`), writes its own (`agent`), or names a file beside the workflow file (`agentFile`).

`runtime.Workflows` creates, reads, updates, and deletes saved workflows, and `RunWorkflowAsync` runs them. They live in an HPD-Graph definition store, given with `WithWorkflowStore`; `HPD-Agent.Workflows.HpdBase` has a durable one. A run keeps the revision it started with. `IGraphDefinitionStore` gains `CreateAsync`, `SaveIfUnchangedAsync`, and `PersistenceCapability`.

A workflow run that the application stopped can be resumed: `runtime.WorkflowRuns` lists, resumes, and cancels runs. A run keeps its run configs. A workflow and its nodes take subagent run configs as well as run configs. Graph checkpoints carry the whole run state, and `IGraphDefinitionStore` now also keeps executions, checkpoints, and claims, so custom stores must implement them.

`QueueWorkflowAsync` runs a workflow later or in the background, with a due time and an idempotency key, and `runtime.WorkflowRuns.CancelAsync` cancels it. The queue is in memory unless `WithWorkflowQueue` gives another; `HPD-Agent.Workflows.HpdBase` has a durable one.

**Breaking.** The hosted multi-agent API is replaced. `MapHPDMultiAgentApi`, `IHPDMultiAgentWorkflowBackend`, its types, and `AddHPDMultiAgentHpdBase` are removed. `MapHPDWorkflowApi` maps the workflow routes of a hosted runtime, with `HpdWorkflowClient` for .NET and `WorkflowClient` for TypeScript.

The old multi-agent types are removed, with their configuration files, conversation policies, router agents, and `WorkflowHostBinding`. `WorkflowTracing` replaces `WorkflowTracingObserver`; `MetricsObserver` and `WorkflowMetrics` have no replacement.

### HPD-Graph

**Breaking.** Graphs are written in one format: `start`, `output`, node ids as keys, `handler`, `with`, `when`, `limit`, and `cases`. The old member names are refused, so saved graphs and queued activations in the old form no longer load.

Comparisons are case-sensitive unless a condition says otherwise, values of different kinds do not compare, and a default edge is followed only when no other conditional edge from its node is.

A map node writes its results as the `results` output, not as a bare list, and runs every item at once unless `maxParallel` limits it. A sub-graph or map item returns its output nodes' outputs, and starts without the outer graph's node results.

**Breaking.** A node asks a person only through `RequiresApproval`. `Suspended.ForHumanApproval`, `SuspendReason.HumanApproval`, `NodeApprovalTimeoutEvent`, `SuspensionOutcome`, and `SuspensionOptions` (with `WithSuspensionOptions`, `WithActiveWait`, `WithImmediateSuspend`, and the `suspensionOptions` document key) are removed. A node that suspends for an external task saves its checkpoint and stops the run; it no longer waits in process for an answer, and a checkpoint that cannot be saved fails the run. `ExecuteStreamingAsync` and `StreamingOptions` are removed; subscribe to the context's event coordinator.

**Breaking.** HPD-Graph sets no limits of its own: no iteration limit (it was 10, or 25 with iteration options), no limit on nodes running at once (it was four per processor), and no polling wait limit (it was an hour). `IterationOptions.MaxIterations` is removed. A limit that is set must allow something to happen. `[Workflow]` tools have no timeout unless `TimeoutSeconds` is set (it was 300). A loop whose condition never fails now runs until it is cancelled.

## HPD-Agent 0.9.7 - 2026-11-21

### Highlights

- Debugging is built into the coding harness, which now uses Environment sandbox bindings.
- Preserve image tool results, restore thread history, and preserve external function input contracts.
- Expose agent resources and add optional host-defined configuration validation limits.
- Preserve deferred provider selection while reporting missing clients, models, local model paths, credentials, and provider configuration through structured setup diagnostics.
- Expand Agent Studio creation, inspection, lifecycle, and observability capabilities; Studio follows a separate release path.

### Agent client setup diagnostics

Provider validation now returns stable `ProviderValidationIssue` values instead of English-only error strings. Provider resolution and authentication failures expose `ClientSetupDiagnostic` through typed exceptions and `MessageTurnErrorEvent.ClientSetup`. Direct `RunAsync(...)` callers still receive the exception and must catch `IClientSetupFailure` when the host should continue.

The generated TypeScript event contract includes `clientSetup` on `MESSAGE_TURN_ERROR`.

### Agent sandbox package consolidation

`HPD-Agent.Framework` now includes `WithSandbox(...)`. Remove the retired
Agent sandbox package references, install the Environment provider for your
backend, and pass that provider to `WithSandbox(...)`.

| Retired NuGet package | Replacement packages |
| --- | --- |
| `HPD-Agent.Sandbox`, `HPD-Agent.Sandbox.Core` | `HPD-Agent.Framework` and the selected Environment provider |
| `HPD-Agent.Sandbox.HostProcess`, `HPD-Agent.Sandbox.Local` | `HPD-Agent.Framework` and `HPD-Environment.HostProcess` |
| `HPD-Agent.Sandbox.HostContainers` | `HPD-Agent.Framework` and `HPD-Environment.HostContainers` |
| `HPD-Agent.Sandbox.VirtualMachine` | `HPD-Agent.Framework` and `HPD-Environment.Virtualization.Apple` |

Provider configuration and default workspace authorization live in host setup.
A run document can select an approved workspace by ID:

```yaml
workspace:
  id: repo-a
```

For release, publish the replacement packages first. Then deprecate the retired
package versions on NuGet.org as **Legacy**, with `HPD-Agent.Framework` as the
recommended alternate and the relevant provider named in the migration message.

## HPD-Agent 0.9.6 - 2026-11-15

### Pre-1.0 release

- HPD-Agent and its coordinated release-train packages now target `0.9.6`.
  Public APIs, serialized events, persistence formats, hosted integration
  surfaces, and generated SDK contracts remain pre-1.0.

### Added

- The session-first TypeScript client now covers stored agents, sessions,
  threads, content, executions, subagents, evaluations, observations, history
  projection, client tools, and generated client families.
- Portable OpenAPI authoring schemas now expose reference-aware generated model
  types for tool definitions, harnesses, middleware, clients, and provider
  authentication.
- The TypeScript SDK exposes a generated-model-backed `model(...)` helper and
  typed client-tool harness definitions.
- Headless thread controllers now support extensible projections, tool work
  parts, timeline and revision APIs, branch navigation, and fork controls.
- Portable agent definitions support partial updates, explicit section and
  metadata clearing, and rejection of unknown configuration fields.
- Tool-harness builder configuration and named executable policies now
  materialize into durable agent policy and runtime configuration.

### Changed

- HPD-Agent runtime packages now target .NET 10 LTS and .NET 11 STS. .NET 8
  and .NET 9 reached end of support on 2026-11-10 and are no longer part of
  the package support matrix.
- Agent configuration validation now distinguishes structural validity from
  operating-policy ceilings. User-authored agent definitions own turns, retries,
  and resilience thresholds; hosts can opt into explicit limits through
  `HPDAgentHostOptions.ValidationLimits`.
- The event precompiler now targets .NET 10 and uses major-version runtime
  roll-forward, so it runs on .NET 10 or a newer installed runtime.
- Source generators and the event precompiler now use Roslyn 5.12.
- ASP.NET Core OpenAPI packages select the matching .NET 10 or .NET 11
  dependency and OpenAPI model surface per target framework.
- `AgentRunConfig` is the single invocation surface for stored and direct agent
  runs. Serialized agent definitions own durable configuration while execution
  configuration applies to one run.
- Public Agent and client-tool authoring types now derive from the generated SDK
  contract and no longer maintain parallel portable model definitions.

### Fixed

- Provider history and distributed-chat caching now stay aligned when cached
  responses are reused across turns.
- Windows host-process isolation and multi-target framework build compatibility
  received pre-release hardening.
- The event precompiler is now visible in the solution restore graph, avoiding a
  clean-build failure when its generated project assets have not been created.

## HPD-Agent 0.9.5 - 2026-11-09

### Pre-1.0 release

- HPD-Agent and its coordinated release-train packages now target `0.9.5`.
  APIs, serialized events, persistence contracts, and hosted integration
  surfaces remain pre-1.0 while compatibility testing continues.
- Hosted DTOs, route names, service contracts, persistence projections, and TUI
  runtime interfaces are tracked 1.0 compatibility candidates.
- Error formatting continues to include detailed exception messages by default.
  Applications that expose model-facing errors should set
  `IncludeDetailedErrorsInChat` to `false` when tool exception text is sensitive.

### Added

- Added an OpenAPI 3.1-driven SDK generation pipeline with a versioned,
  deterministic SDK IR, conformance fixtures, and C#, TypeScript, Python, and Go
  generators. Generated C# clients use the new `HPD-Agent.Client` runtime for
  bounded retries, resumable SSE cursors, replay-safe request policy, typed
  client tools, and AOT-safe serialization.
- Added runtime-owned event and input extension schemas. Applications can
  validate, persist, discover, authorize, publish, and dispatch tenant-defined
  live or durable events and trusted inputs without recompiling core event
  classes. Generated SDK clients can materialize typed runtime-extension
  payloads from the runtime catalog.
- Added backend-neutral `HPD-Agent.Sandbox` composition with capability
  admission, shared process/workspace bindings, and adapters for HPD Environment
  Host Process, Host Containers, and Apple Virtual Machine backends.
- Added `HPD-Environment.Search.Ripgrep` with verified ripgrep bundles for
  macOS arm64/x64 and Linux x64/arm64. Workspace search now provisions and
  invokes the bundled executable through the selected Environment process
  boundary, with managed search retained as the compatibility fallback.
- Added explicit native tool-output offloading through `[Offload]`, run-level
  `ToolOutputConfig`, immutable content bundles, sensitivity classification,
  and bounded `Content` list/stat/read retrieval scoped to a session and owned
  by a thread. Restricted content metadata remains inspectable while restricted
  bodies are not model-retrievable.

### Changed

- Agent applications construct runtimes through `AgentBuilder`; the prepared
  `Agent` constructor is internal so ownership and provider lifecycle remain
  builder-managed.
- Runtime-defined durable extension events are explicitly recorded in the
  first-party durable-event compatibility inventory.
- Event durability now distinguishes canonical recovery and replay facts from
  live diagnostics; execution snapshots, retries, content-storage mechanics,
  and skill/read/script activity remain observable without entering thread
  journals.
- `AgentBuilder` can override overridable event durability before the session
  store is created. Recovery-critical events marked required-durable reject
  live-only overrides.
- Event contracts carry generated JSON-shape digests. Public subagent
  discriminators use the canonical `SUBAGENT_*` prefix.
- Streaming text and reasoning deltas are coalesced above the session-store
  abstraction, including for custom stores that do not implement
  `IThreadDeltaStore`.
- Event and input envelopes require wire version `1.0`; missing, null, or
  unsupported versions fail closed.
- Application capability composition is source-generated and shared across
  ASP.NET and Native AOT hosts.
- ToolHarness construction, retry lifecycle, permission authorization, sandbox
  escalation, and native tool-output retrieval use the planned 1.0 contracts.
- Middleware `OnErrorAsync` now observes terminal model, function, iteration,
  message-turn, input, runtime, and thread-fork failures exactly once.
- Configured middleware is required: missing registry entries, unresolved
  dependencies, and constructor failures now stop agent construction.
- Function middleware scopes apply consistently to `BeforeFunctionAsync`,
  `WrapFunctionCallAsync`, and `AfterFunctionAsync`; skill scopes use typed
  capability relationships.
- Provider composition now merges compatible backend contributions from
  packages that add different client families to the same provider.
- Communication tools are now opt-in capabilities: `Parent` is enabled only for
  controlled subagents or explicit builder configuration, and `AskUser` is
  disabled by default. Function retry behavior resolves replay safety from the
  exact HPD function or action contract.
- Realtime user-transcript failures expose structured provider code, category,
  retryability, status, request ID, and retry-delay details.
- `HPD-Agent.Audio.LiveKit` is packaged with its managed transport and verified
  native assets.
- The 0.9.5 packages retain the required prerelease Azure OpenAI SDK and NLP
  evaluation package; the prerelease scope is limited to those upstream
  dependencies and is documented in the release notes.
- The `HPD-Agent.Audio` public surface is now explicitly baselined. Runtime
  clocks, ID factories, deterministic runners, fake providers, in-memory
  projection helpers, and low-level output implementation services are internal.
- Version suffixes were removed from audio and audio-provider type names and
  implementation file names. Protocol-version information remains in schema
  identifiers, payload tags, and genuine legacy compatibility contracts.
- The evaluation consumer surface is limited to builder extensions, evaluators,
  datasets, reports, persistence contracts, events, and documented value types.
  Live evaluation middleware, judge-trace middleware, generated state
  registries, and source-generator diagnostics are internal.
- Deterministic and NLP evaluator implementations are factory-backed behind
  `Eval`, while built-in red-team plugins and strategies are created through
  stable factories. Their concrete implementations remain internal.
- A core evaluator registry now supplies stable IDs, default policies, judge
  requirements, metric names, and required contexts to the hosted catalog.
- Evaluation metrics now honor explicit `EvaluationMetricInterpretation.Failed`
  values before applying HPD's numeric pass-rate fallback.
- Structured batch inputs require an explicit `RunEvalsOptions<T>.InputFormatter`;
  HPD no longer silently sends `ToString()` output to the agent.
- Live evaluation defaults deterministic evaluators to `MustAlwaysPass` and
  model-judged or custom evaluators to `TrackTrend`. Global judge fallback is
  configured through `UseEvaluationJudgeConfig`.
- Evaluation packages now have a dedicated public API baseline and runnable
  package documentation.
- Optional HPD Base adapters now provide restart-durable agent definitions,
  session metadata, atomic thread journals, streaming-delta recovery,
  evaluation scores/runs, immutable dataset versions, case history, and diffs.
  The adapters target `net10.0` to match HPD Base.
- Durable dataset storage requires source-generated input metadata through
  `DatasetCodec<TInput>`, avoiding reflection-based generic persistence.
- Live evaluation publishes `EVAL_PERSISTENCE_FAILED` when score persistence
  fails instead of silently losing the result.
- Evaluation HTTP endpoints distinguish validation errors (`400`), missing
  stores (`503`), cancellation, and unexpected storage failures (`500`).
- Generated event-module providers now use stable module-derived names rather
  than hash-suffixed public type names.
- The skills consumer surface is limited to authoring and extension contracts.
  Capability projection, generated function references, content-store sources,
  and script argument construction are internal. Validated skill and script
  instances can only be produced through their factories.

### Breaking

- Removed the durable `ITERATION_CONTEXT_SNAPSHOT` event and its snapshot
  models. It duplicated model-bound context and schemas without participating
  in execution recovery or thread projection. Journals containing this
  discriminator are intentionally not replay-compatible with the planned 1.0
  contract.
- Removed unsupported model-iteration and session skill activation lifetimes,
  along with the redundant `SkillRuntimeOptions.ActivationLifetime` setting.
  Skills activate for the remainder of the current message turn.
- Sandbox package identities were reorganized around the Environment provider
  boundary. `HPD-Agent.Sandbox.Core` and `HPD-Agent.Sandbox.Local` were removed;
  use `HPD-Agent.Sandbox` plus the relevant `HPD-Agent.Sandbox.HostProcess`,
  `HPD-Agent.Sandbox.HostContainers`, or `HPD-Agent.Sandbox.VirtualMachine`
  adapter. The former
  `HPD-Agent.Sandbox.AppleVirtualization` package is now
  `HPD-Agent.Sandbox.VirtualMachine`.
- Environment package identities were reorganized.
  `HPD-Environment.Abstractions` became `HPD-Environment.Contracts`;
  `HPD-Environment.AppleVirtualization` became
  `HPD-Environment.Virtualization.Apple`; and `HPD-Environment.Local` was
  replaced by the separate `HPD-Environment.HostProcess` and
  `HPD-Environment.HostContainers` providers.
- HPD Base NuGet IDs changed from `HPD.Base.*` to `HPD-Base.*`. Assembly names
  and `HPD.Base` namespaces remain unchanged.

### Fixed

- Generated ASP.NET bot webhook routes now execute adapter responses, preserving
  status codes, headers, and bodies for platform verification and error signaling.
- `MapHPDBots()` now lets each adapter apply its own default mapping, including
  the Microsoft 365 Agents SDK endpoint used by Teams.
- MCP and OpenAPI implementation types no longer leak into the 1.0-targeted consumer
  surface. Generated-code bridges are hidden from IntelliSense, and package docs
  now provide complete setup, permission, authentication, and response-shaping
  examples. A central MCP/OpenAPI guide documents package selection, public API
  boundaries, Native AOT, and troubleshooting.
- OpenAPI source loading now emits structured warnings for skipped operations and
  fails with `OpenApiSourceProducedNoOperations` instead of silently producing an
  empty tool catalog. `AllowEmptyCatalog` provides an explicit opt-in.
- Retry middleware now resolves the selected provider error handler at build time
  and routes OpenAPI functions through `OpenApiErrorHandler` for status and
  `Retry-After` classification.
- Bot streaming failures are reported through `ILogger` without logging user
  message content to the console.
- Bot NuGet packages now include package-specific setup documentation.
- Skill declarations reject provider-unsafe model names at runtime and with
  `HPDSKILL019` during source generation.
- Malformed directory-skill metadata now identifies the exact skill file,
  script path, and missing or invalid field.
- Windows coding file mutations now reject reserved device names and trailing
  whitespace/dot variants before path resolution can redirect the operation to
  a device. Command-output and language-server readers now share files with
  concurrent Windows readers instead of failing on mandatory sharing locks.
- Evaluation report percentages now use invariant numeric formatting.
- Shipping projects now build warning-clean under warnings-as-errors.
  Reflection-based serialization and enum paths were replaced with generated
  metadata, nullable and AOT contracts were corrected, and analyzer release
  tracking was added.

### Deprecated

- `HPD-Agent.ToolHarness.FileSystem` is deprecated. It remains available for
  migration but is not a supported workspace-isolation or command-execution
  security boundary. New applications should use
  `HPD-Agent.ToolHarness.Coding` for trusted coding workspaces or an HPD sandbox
  runtime for untrusted workloads.

### Release and validation

- NuGet publication now requires the reusable cross-platform build-and-test gate.
- The release train validates checked-in DX, audio, evaluation, MultiAgent, MCP,
  and OpenAPI public API baselines before publication.
- The Agent package train includes the client, provider-neutral MultiAgent
  ASP.NET Core routes, and ASP.NET Core OpenAPI and evaluation integrations.
- The release train now publishes HPD Base and `HPD-Graph.Base` between the
  shared foundations and Agent packages, waits for each version to become
  available on NuGet, and then publishes all three `net10.0` HPD Base Agent
  adapters against those exact dependency versions.
- The composed release publishes Auth Core and ControlPlane before Base, then
  publishes the remaining Auth packages after Base. This preserves the real
  dependency direction without requiring an externally supplied Auth version.
- `HPD-Agent.MultiAgent.AspNetCore` remains provider-neutral. Its optional
  `HPD-Agent.MultiAgent.HpdBase` adapter is included after the coordinated
  HPD Base and HPD Graph releases. `HPD-Agent.Studio` retains its separate
  release path.

## 0.9.2 - 2026-11-02

### Added

- Declarative MCP server and OAuth configuration through `AgentConfig`.
- Source-generated permission descriptors and MCP capability-to-permission resolution.
- Inheritable tool-harness capabilities with centralized activation and sub-agent configuration overrides.
- Function-level capability collapsing through generated metadata and selectors.
- Unified declarative workflow runtime with typed output contracts, graph-host bindings, recovery validation, and node result metadata.
- Structured-output resolution and canonical tool-argument handling across nested agent projections.
- Scoped command, debugging, exploration, and tool-call activity state, including turn-scoped sandbox capability approval.
- A single-input `Release HPD Agent and Dependencies` workflow that publishes the complete Agent dependency train in dependency order.

### Changed

- HPD-Environment now owns process-isolation planning contracts, sandbox plans, domain-pattern parsing, and the sandbox isolation compiler/planner implementation.
- HPD-Agent now consumes those contracts from HPD-Environment; Environment no longer depends on Agent packages or Agent build targets.
- Environment Apple Virtualization packages now have a clean dependency direction: Environment must be published before Agent.
- Agent configuration serialization now shares the framework YAML/JSON configuration bridge.

### Fixed

- Workflow execution now drains pending event inboxes before reporting completion.
- Execute-command completion and output handling now preserve terminal results during streaming and completion transitions.
- YAML and JSON configuration serialization now use a consistent document and bridge representation.

### Breaking

- Sandbox planning contracts including `SandboxExecutionContext`, `SandboxEnforcementLocation`, `SandboxPlanEnvelope`, `ISandboxPlanner`, and `SandboxIsolationPlan` moved from `HPD.Agent.Sandbox.ProcessIsolation` to `HPD.Environment.Contracts`.
- `DomainPattern` and `DomainPatternKind` moved from `HPD.Agent.Sandbox.Policy` to `HPD.Environment.Contracts`.
- `SandboxIsolationPlanner` and `SandboxIsolationCompiler` moved from `HPD.Agent.Sandbox.ProcessIsolation` to `HPD.Environment.Runtime`.
- Consumers of those types must update namespace imports and publish HPD-Environment before HPD-Agent.
- The serialized sandbox-plan schema identifier remains `hpd.agent.sandbox.plan` for wire compatibility.
