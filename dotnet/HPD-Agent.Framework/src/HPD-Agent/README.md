# HPD-Agent.Framework

Agent runtime for .NET with model providers, tool harnesses, sessions and threads, durable events, permissions, middleware, and runtime channels.

## Thread-scoped event subscriptions

Subscriptions without a thread key observe the events the runtime owns, including every agent's
runs, but exclude events originating in independently owned subagents:

```csharp
using var local = runtime.Subscribe<TextDeltaEvent>(evt => Console.Write(evt.Text));
```

Use the complete `(SessionId, ThreadId)` key to observe one concrete child invocation:

```csharp
var child = new ThreadKey(childSessionId, childThreadId);
using var exact = runtime.Subscribe<TextDeltaEvent>(child, evt => Console.Write(evt.Text));
```

Request hierarchy explicitly to supervise an entire branch at every depth. Sibling branches are
excluded, and each delivery retains its root-to-origin route:

```csharp
using var subtree = runtime.Subscribe<AgentEvent>(
    child,
    AgentEventHierarchy.ThreadAndDescendants,
    evt => Observe(evt));
```

Thread-keyed subscriptions exclude threadless events. Live descendant delivery multiplexes events
from independent thread journals; it does not merge their journal cursors. Callbacks run on the
subscription's mailbox pump, publication does not wait for callback completion, and disposal stops
observation without stopping execution or event bubbling. Framework infrastructure that truly needs
every owner must opt into global observation explicitly.

## Install

```bash
dotnet add package HPD-Agent.Framework
```

## Use When

Use `HPD-Agent.Framework` when building an agent with a model client,
source-generated function and ToolHarness capabilities, sessions and threads,
durable events, permissions, middleware, and provider-neutral hosting
composition.

Provider and integration packages stay optional:

- use `HPD-Agent.Providers.*` for model clients;
- use `HPD-Agent.MCP` for Model Context Protocol servers;
- use `HPD-Agent.OpenApi` for external REST APIs described by OpenAPI;
- use `HPD-Agent.AspNetCore` for hosted sessions, committed SSE, and uploads;
- use `HPD-Agent.AspNetCore.OpenApi` to publish the hosted API contract.

## Configuration model

Use `AgentConfig` for an agent's definition and `AgentRuntimeBuilder` for what
every agent of the runtime shares:

```csharp
var definition = new AgentConfig
{
    Name = "Support Assistant",
    SystemInstructions = "Resolve support requests accurately."
};

definition.WithChatClient(chatClient);

await using var runtime = await new AgentRuntimeBuilder()
    .WithFileSessionStore("./sessions")
    .WithServiceProvider(services)
    .AddAgent("support", definition)
    .BuildAsync();

var reply = await runtime.RunAsync("Where is my order?");
```

`AgentConfig` data can be serialized, stored, replayed, and shared with generated
clients; concrete clients, callbacks, and other code-only parts set on a definition
are process-local and are not stored. Stores, service providers, secrets, shared
middleware, and event authority are supplied through `AgentRuntimeBuilder`. A code
agent registered with `AddAgent` is read-only and is never written to the agent
store; each agent is built the first time it runs.

Use `AgentRunConfig` for one invocation:

```csharp
var invocation = new AgentRunConfig
{
    SystemInstructions = new()
    {
        Append = "Keep the response concise."
    },
    RuntimeMiddleware = [new RequestAuditMiddleware()]
};

await runtime.RunAsync(
    "Where is order 1042?",
    sessionId: "support-1042",
    threadId: "main",
    runConfig: invocation);
```

`AgentRunConfig` remains one C# options surface. Its portable members participate
in JSON/YAML serialization and durable run policy. Runtime-only members contain
executable host values and are excluded from that document. The full invocation
is snapshotted before execution, so later changes to the original object do not
alter an active run.

Read [Invocation context ownership](https://github.com/HPD-AI/HPD-AI-Framework/blob/ad6502990d4a04505cf293389651bd926f2dafd5/dotnet/HPD-Agent.Framework/src/HPD-Agent/Agent/ContextOwnership.md) before sharing
host objects through run context.

Durable safety and observability policies use nullable sections:

```csharp
definition.Resilience = new ResilienceConfig
{
    Retry = new RetryPolicySection
    {
        FunctionRetries = new() { MaxRetries = 3 }
    },
    CircuitBreaker = new() { MaxConsecutiveCalls = 4 },
    FunctionTimeout = TimeSpan.FromSeconds(30)
};

definition.Privacy = new PrivacyConfig
{
    PII = new PIIProtectionPolicy()
};

definition.Observability = new ObservabilityConfig
{
    Logging = LoggingMiddlewareOptions.Minimal
};
```

`WithRetry`, `WithCircuitBreaker`, `WithErrorTracking`,
`WithTotalErrorThreshold`, `WithFunctionTimeout`, `WithPIIProtection`, and
`WithLogging` write these sections of the definition. The middleware they imply is
derived from each agent's definition when the agent is built, so a persisted
`AgentConfig` gets the same middleware, and one agent's policies never run for
another agent of the same runtime.

Executable policies are process-local parts of the definition: delegates that
only code can supply. They apply when the matching policy section is enabled:

```csharp
definition
    .WithRetry()
    .WithFunctionRetryStrategy(
        (exception, attempt, cancellationToken) =>
            productionPolicy.GetDelayAsync(exception, attempt, cancellationToken));

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", definition)
    .BuildAsync();
```

`WithModelRetryStrategy` and `WithExternalPIIDetector` set the model retry
strategy and the external PII detector.
They live on `ResilienceConfig` and `PrivacyConfig` as members marked
`[ProcessLocal]`. A copy of the definition (`AgentConfig.Clone()`) keeps them, so
an agent the runtime builds from a code definition uses them; a definition that
carries them cannot be stored or serialized (`AgentConfig.ToPortable()` throws
`RuntimeOnlyProviderConfiguration` naming the member's path).

`runtime.Agents` reads code and stored agents through one API. Each
`AgentDefinition` carries its `Source` (`Code` or `Stored`), its portable part as
`Config` (always serializable), and `ProcessLocal`: one `ProcessLocalPart` per
live instance or delegate the portable part leaves out, with its path, kind,
description, and details. The descriptions are read without running user code
(client metadata through `GetService`, delegates through their method, functions
through their name and description, everything else through its type) and never
contain a secret: a literal API key is described as `literalKey: set`.

```csharp
var definition = await runtime.Agents.GetAsync("support");
foreach (var part in definition!.ProcessLocal)
    Console.WriteLine($"{part.Path} ({part.Kind}): {part.Description}");
```

A stored agent has no process-local parts. `Agents.CreateAsync` and
`Agents.UpdateAsync` refuse a definition that carries any with
`AgentDefinitionProcessLocalException` (error code
`agent_definition_process_local`, naming each path), and `Agents.Validate`
reports the same errors; store a code agent's `Config` to copy its portable part.

`runtime.Composition` is what the runtime can run agents with, captured when
`BuildAsync` builds it: `Providers` (key, display name, aliases, families,
documentation link, the secrets each reads, and its models when the runtime has a
model catalog such as `WithModelsDev` from `HPD-Agent.ModelsDev`), `ToolHarnesses`
(activation identity, name, description, inherited harnesses, declared functions
with whether each needs approval, settings type), `Middleware` (identity, name,
settings type, whether it keeps session or thread state), `Events`, and `Inputs`.
Reading it builds no agent and reads no storage.

```csharp
foreach (var harness in runtime.Composition.ToolHarnesses)
    Console.WriteLine($"{harness.Identity}: {harness.Functions.Count} functions");
```

Every definition is checked against the composition: code agents at `BuildAsync`,
stored agents by `Agents.CreateAsync` and `Agents.UpdateAsync`, and any agent when
it is built. `Agents.Validate` returns the same errors without reading storage.
A definition names harnesses by exact activation identity
(`Assembly:Namespace:ClassName`); there is no short-name matching.

| Path | Rule | Error code |
| --- | --- | --- |
| `clients.{family}.provider.key` | a provider of the composition (key or alias) that implements the family, unless the family has a process-local client | `agent_provider_unknown`, `agent_provider_family_unsupported` |
| `toolHarnesses[].name` | an exact activation identity in the composition | `agent_harness_unknown` |
| `toolHarnesses[].functions[]` | something the harness declares | `agent_harness_function_unknown` |
| `middlewares[].name` | a middleware of the composition | `agent_middleware_unknown` |

Each error starts with its code, names the path, and suggests the closest valid
name when there is one. The codes are constants on `AgentCompositionErrorCodes`.

Each `ThreadExecution` lists the `Models` it called: the distinct provider and
model pairs of its model calls and provider operations, in first-use order, read
from the run's journaled usage events.

Stored definitions use `PATCH /agents/{agentId}` with `config` and `metadata`
as independently optional sections. Omitted fields remain unchanged. Supplied
arrays replace the previous array, and an empty array clears it. Nullable
sections use the typed `clear` list, while `clearMetadata` resets metadata.

## Middleware

`IAgentMiddleware` adds cross-cutting behavior around agent turns, iterations, model
calls, functions, runtime lifecycle, and error handling. Override only the hooks your
middleware needs:

```csharp
using HPD.Agent;
using HPD.Agent.Middleware;

public sealed class RequestAuditMiddleware : IAgentMiddleware
{
    public Task BeforeMessageTurnAsync(
        BeforeMessageTurnContext context,
        CancellationToken cancellationToken)
    {
        Console.WriteLine(
            $"{context.AgentName}: {context.UserInputMessages.Count} input message(s)");
        return Task.CompletedTask;
    }
}

var definition = new AgentConfig()
    .WithChatClient(chatClient);

await using var runtime = await new AgentRuntimeBuilder()
    .WithMiddleware(new RequestAuditMiddleware())
    .AddAgent("assistant", definition)
    .BuildAsync();
```

Middleware runs in registration order for `Before*` hooks; `After*` and `OnErrorAsync`
run in reverse order. For wrapper hooks such as `WrapFunctionCallAsync`, the first
registered middleware is outermost. Function middleware scopes also apply to function
wrappers, not only the before/after function hooks.

Middleware referenced from `AgentConfig.Middlewares` is required. A middleware the
runtime's composition does not have refuses the definition when it is registered or
saved (`agent_middleware_unknown`); an unresolved dependency or constructor failure
stops the agent's build with a structured `AgentRunConfigurationException`.

See the [middleware overview](https://hpd-ai.github.io/HPD-Agent/guides/middleware/overview),
[custom middleware guide](https://hpd-ai.github.io/HPD-Agent/guides/middleware/custom-middleware),
and [lifecycle reference](https://hpd-ai.github.io/HPD-Agent/concepts/middleware-lifecycle).

## Supported targets

The core framework, general hosting, ASP.NET Core host, bots, audio, sandbox,
TUI, MCP, evaluation, multi-agent orchestration, and tool-harness packages
target `net10.0` and `net11.0`.

The following HPD Base adapter packages target `net10.0` only because their
upstream HPD Base packages currently target `net10.0`:

- `HPD-Agent.Workflows.HpdBase`
- `HPD-Agent.Stores.HpdBase`
- `HPD-Agent.Evaluations.HpdBase`

Analyzer packages target `netstandard2.0`.

## Audio

`HPD-Agent.Voice` is the audio package. Install it plus one or more audio
provider packages when the agent takes calls, reads replies aloud, or uses a
realtime model:

```bash
dotnet add package HPD-Agent.Voice
dotnet add package HPD-Agent.Providers.Audio.OpenAI
dotnet add package HPD-Agent.Providers.Audio.ElevenLabs
```

`AgentConfig.Voice` (set with `WithVoice`, JSON key `voice`) holds how the
agent behaves on a call: greeting, read-aloud, barge-in, end of turn and
output. `AddVoice` on the runtime builder answers callers; `AddWebRtcCalls`,
`AddSipCalls` or `AddVoiceCalls` (ASP.NET) add the call routes. Uploaded audio
on a run is sent to a realtime model as audio, or transcribed by the agent's
speech-to-text client. Realtime user transcription emits the
`UserAudioTranscriptDelta`, `UserAudioTranscriptCompleted` and
`UserAudioTranscriptFailed` events.

## Event composition

Agent events need one immutable application schema so live events, durable thread
journals, replay, and source-generated Native AOT metadata agree. Applications
usually do not configure this manually:

- An executable or a project with `HpdAgentApplication=true` generates and
  auto-registers one complete application composition.
- A library generates and auto-registers its own event module. When no full
  application composition is present, `AgentRuntimeBuilder` composes the loaded
  generated modules automatically.
- Select with `WithEventApplicationIdentity(...)` only when multiple generated
  applications are loaded into one process.
- Supply `WithEventComposition(...)` for a custom or intentionally core-only
  event surface.

Use the runtime builder's session-store helpers, such as
`WithInMemorySessionStore()` or `WithFileSessionStore(path)`, so the store is
created with the selected composition's codec. A manually created store must use
that same codec.

See [Custom agent events](https://github.com/HPD-AI/HPD-AI-Framework/blob/ad6502990d4a04505cf293389651bd926f2dafd5/dotnet/HPD-Agent.Framework/src/HPD-Agent/CUSTOM_EVENTS.md) for defining event contracts,
choosing `[DurableEvent]`, publishing live versus journaled events, and handling
unknown or stale event contracts.

See [Runtime agent extensions](https://github.com/HPD-AI/HPD-AI-Framework/blob/ad6502990d4a04505cf293389651bd926f2dafd5/dotnet/HPD-Agent.Framework/src/HPD-Agent/RUNTIME_EXTENSIONS.md) for tenant-owned JSON
schemas, validated live/durable output events, and trusted runtime input
handlers that do not require runtime C# compilation.

## ToolHarness construction

ToolHarnesses have exactly one public constructor and one generated activation
path. Harness settings use `IConfig<T>`; constructor dependencies are
Agent-scoped services. Invalid constructor shapes and dependency defaults fail
compilation with `HPDHIN009` through `HPDHIN013`.

```csharp
agentConfig
    .WithToolHarness<SearchHarness>(options =>
        options.Configure(new SearchSettings { MaxResults = 20 })
            .UseDependency(searchClient));

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", agentConfig)
    .BuildAsync();
```

The effective `AgentConfig.ToolHarnesses` contains the selected harness,
function filters, and encoded typed settings. The portable definition can be
stored and rebuilt without repeating those builder calls. Dependency instances
remain host-owned.

See [ToolHarness construction](https://github.com/HPD-AI/HPD-AI-Framework/blob/ad6502990d4a04505cf293389651bd926f2dafd5/dotnet/HPD-Agent.Framework/src/HPD-Agent/Tools/TOOL_HARNESS_CONSTRUCTION.md) for settings,
run overrides, dependency ownership, supplied instances, and migration.

## Skills

Use a skill when the model needs focused workflow instructions plus a bounded
set of functions, resources, or scripts that should remain hidden until the
workflow is relevant.

```csharp
public sealed partial class DataTools
{
    [Skill]
    public static Skill Analyze() => Skill.Create(
        "data_analysis",
        "Validates and analyzes datasets.",
        SkillInstructions.FromText("Validate the dataset before analysis."));
}

var definition = new AgentConfig { Name = "data-agent" }
    .WithToolHarness<DataTools>();

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("data-agent", definition)
    .BuildAsync();
```

Skills can be declared in C#, imported from `SKILL.md` directories, or installed
through a versioned managed store. Package versions are immutable, invalid
reloads retain the last valid capability epoch, and external scripts require a
host-provided `ISkillScriptRunner`.

See the [complete Skills guide](https://github.com/HPD-AI/HPD-AI-Framework/blob/ad6502990d4a04505cf293389651bd926f2dafd5/dotnet/HPD-Agent.Framework/src/HPD-Agent/Skills/README.md) for directory metadata,
resources, script contracts, store selection, and
`RefreshCapabilitiesAsync()` reload instructions.

## MCP and OpenAPI integrations

HPD-Agent imports external capabilities through optional packages:

- `HPD-Agent.MCP` consumes MCP servers using Streamable HTTP or stdio.
- `HPD-Agent.OpenApi` turns OpenAPI-described REST operations into agent tools.
- `HPD-Agent.AspNetCore.OpenApi` publishes the application's own ASP.NET Core API
  as an OpenAPI 3.1 document.

All three participate in the same capability catalog, permissions, tool
visibility, and revision lifecycle. MCP tools require permission by default;
OpenAPI tools do not.

See [MCP and OpenAPI integrations](https://github.com/HPD-AI/HPD-AI-Framework/blob/ad6502990d4a04505cf293389651bd926f2dafd5/dotnet/HPD-Agent.Framework/src/HPD-Agent/MCP_OPENAPI.md) for package selection,
authentication boundaries, generated-code contracts, Native AOT behavior, and
troubleshooting.

For explicit native result offloading and the bounded `Content` retrieval tool,
see [Native tool outputs and retrieval](https://github.com/HPD-AI/HPD-AI-Framework/blob/ad6502990d4a04505cf293389651bd926f2dafd5/dotnet/HPD-Agent.Framework/src/HPD-Agent/Tools/TOOL_OUTPUTS.md).

To send the model less of a tool's input schema, see [Tool input schemas](Tools/TOOL_INPUTS.md).

## Compatibility

HPD-Agent is in pre-1.0 stabilization. Public APIs, serialized events, and
persistence formats remain subject to breaking changes while further compatibility
testing is completed. The 1.0 compatibility commitment begins with `1.0.0`. The
current conversation model is session-owned threads with event-sourced thread history.

## Session Fork Graph

Use `agent.GetThreadGraphAsync(sessionId)` when rendering thread/fork
navigation. It returns the session's thread descriptors and its fork groups.
`Thread.ForkedFrom` is direct lineage; a fork group is a branch choice: a source
thread and the forks that diverge from the same message, with the branch control
placed on the message where each branch differs.

## Environment

An environment is the place where a runtime's agents work: it has folders, programs, services, desktops and sandboxes. An agent gets what its
harnesses need from it. `UseEnvironment` gives it less, puts it in another place, or names what it uses when there are several.

```csharp
using HPD.Environment.HostProcess;

await using var runtime = await new AgentRuntimeBuilder()
    .WithEnvironment(new LocalEnvironment(workspacePath))
    .AddAgent("coder", coder)
    .AddAgent("reviewer", reviewer.UseEnvironment(e => e.Files(readOnly: true).Commands(false)))
    .BuildAsync();
```

```csharp
new LocalEnvironment(workspacePath) { Desktops = { ["office"] = new() }, Services = { ["db"] = new ShopDatabase() } }

new AgentConfig().WithToolHarness<ComputerToolHarness>()            // gets "office"
agent.UseEnvironment(e => e.Desktop("qa").Services("db"))           // names what it uses
agent.UseEnvironment("gpu", e => e.Sandbox("train"))                // works in the environment added as "gpu"
```

The same words are stored with the agent: `environment: { name: gpu, sandbox: train, services: [db] }`.

`LocalEnvironment` uses this computer, `DockerEnvironment` containers and `AppleVirtualizationEnvironment` a virtual machine. A runtime with an
agent whose harness needs files, commands or a desktop that the environment does not have is refused when it is built.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/getting-started/hello-agent.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
