# HPD-Agent.Workflows

Graphs of agents and code steps running on an `AgentRuntime`, built on HPD-Graph. Workflow agents share the runtime's stores, secrets, permissions, middleware, and events.

## Install

```bash
dotnet add package HPD-Agent.Workflows
```

Add the provider packages used by your agents. The following example uses `HPD-Agent.Providers.OpenAI` and requires that provider's credentials.

## Use when

Use a workflow when your application defines the order of work, routing, or approval steps. Each agent node runs an agent in a session and thread of the runtime. Use a subagent tool when an agent should decide during its turn whether to call a specialist.

## Build and run a workflow

```csharp
using HPD.Agent;
using HPD.Agent.Providers.OpenAI;
using HPD.Agent.Workflows;

var researcher = new AgentConfig { SystemInstructions = "Find the relevant facts." }
    .WithOpenAI("gpt-5-mini");
var writer = new AgentConfig { SystemInstructions = "Write a concise report from the facts." }
    .WithOpenAI("gpt-5-mini");

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("researcher", researcher, isDefault: true)
    .AddAgent("writer", writer)
    .AddWorkflow("report", AgentWorkflow.Create("report")
        .AddAgent("research", "researcher")
        .AddAgent("write", "writer")
        .Start("research")
        .From("research").To("write").Done())
    .BuildAsync();

var result = await runtime.RunWorkflowAsync("report", "Explain the outage.").Completion;
Console.WriteLine(result.Success ? result.Output : result.Error);
```

`AgentWorkflow.Create` returns an HPD-Graph `GraphBuilder`. The start nodes and edges define execution order; `AddWorkflow` validates the graph when the runtime is built. An agent node receives the request and the answers from its incoming nodes unless its input is customized.

## Workflow files

YAML and JSON use the HPD-Graph document format:

```yaml
start: [research]
nodes:
  research: { agentId: researcher }
  write:
    agentFile: agents/writer.yaml
    run:
      systemInstructions:
        append: Keep the report short.
edges:
  - { from: research, to: write }
```

Load the file with `AgentWorkflow.FromFile("report.yaml")` and register its `GraphConfig` with `builder.AddWorkflow("report", config)`, or save it with `runtime.Workflows.CreateAsync`. A node uses one of `agentId` (an agent registered in the runtime), `agent` (an inline definition), or `agentFile` (a definition read relative to the workflow file).

`AgentWorkflow.Parse` reads a workflow from text and cannot resolve `agentFile` references. `graphId` and `name` are optional in files; registration or storage supplies the workflow's identity. Per-node run settings use `run`; shared settings belong under `config`.

## Routing, outputs, and approvals

HPD-Graph supplies conditional edges, loops, maps, subgraphs, failure handling, and approvals. Agent nodes add structured output, handoffs, input templates, thread retention, and per-run agent settings. Register code steps with `AddWorkflowHandler`, and functions that expressions call (a function that returns a boolean is a condition) with `AddWorkflowFunction`.

Observe a run through its root thread and descendants. Approval and permission requests use the runtime's ordinary event and response mechanisms. Workflows and their agents use the runtime's composition and authorization rules.

## Durable runs and hosting

`runtime.Workflows` manages stored definitions. `runtime.WorkflowRuns` lists unfinished runs, and `QueueWorkflowAsync` queues work for a running runtime to execute. Configure stores and queues with `WithWorkflowStore` and `WithWorkflowQueue`; durable execution also requires durable session storage.

- `HPD-Agent.Workflows.HpdBase` supplies an HPD Base store and queue.
- `HPD-Agent.Workflows.AspNetCore` exposes workflow definitions, runs, resume, and cancellation over HTTP.
- A runtime channel can answer with a workflow through `WorkflowBinding`.

## Migration

This package replaces `HPD-Agent.MultiAgent`. Use `AgentWorkflow`, runtime registration, and the HPD-Graph `nodes` / `edges` format. The former multi-agent configuration format and saved graphs are incompatible with the current workflow format; rewrite definitions and start with compatible stores before running them.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/workflows/overview.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
