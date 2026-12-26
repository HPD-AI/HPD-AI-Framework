# HPD-Graph.Core

Core implementation of HPD-Graph - a universal graph execution engine (DAGs plus bounded loop edges) with support for parallel execution, a durable execution journal, and content-addressable caching.

## Install

```bash
dotnet add package HPD-Graph.Core
```

## Use When

Use this package to build and run graphs: `GraphBuilder` (code), `GraphConfigCompiler` (`GraphConfig` JSON),
`GraphOrchestrator<TContext>` (execution), the 010 expression evaluator (`ExpressionRegistry`), in-memory and JSON
journal and definition stores, and an in-memory node cache.

## Example

Handlers are `IGraphNodeHandler<GraphContext>` services; a node's `handlerName` picks one by `HandlerName`.

```csharp
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Core.Builders;
using HPD.Graph.Core.Context;
using HPD.Graph.Core.Orchestration;

var graph = new GraphBuilder().WithName("diamond")
    .AddHandlerNode("a", "a", "a")
    .AddHandlerNode("left", "left", "left")
    .AddHandlerNode("right", "right", "right")
    .AddHandlerNode("join", "join", "join", node => node.JoinAllSucceeded())
    .Start("a")
    .From("a").To("left", "right").Done()
    .From("left").To("join").Done()
    .From("right").To("join")
        .When(Expression.Operator("equals", Expression.Path("$nodes.left.output"), Expression.Constant("left")))
        .Done()
    .Build();

// services: an IServiceProvider with handlers "a", "left", "right" and "join" registered.
var context = new GraphContext(Guid.NewGuid().ToString(), graph, services);
await new GraphOrchestrator<GraphContext>(services).ExecuteAsync(context);
```

- Join: by default (`NodeJoin.Any`) a node runs when any incoming edge from a completed node holds. With
  `JoinAllSucceeded()` (`"join": "AllSucceeded"`) it is skipped, without evaluating its conditions, when a dependency
  was skipped or failed (`SkipReason.DependencySkipped`/`DependencyFailed`). Under `Any`, a condition that reads a
  skipped node's output (`$nodes.left.output`) is `missing_value` and stops the graph; guard it with
  `coalesce`/`exists`. An `Upstream` rule on an incoming edge overrides the join mode.
- Polling loops: a back edge is not followed when its source's output is unchanged since the pass began. Opt out per
  edge with `.AddEdge("check", "wait", edge => edge.When(...).FollowUnchangedOutput())`; it stays bounded by
  `WithMaxTraversals` and `WithMaxIterations`. A loop edge's `WithDelay` is applied before the target runs again:
  under 30 s it waits in place; from 30 s the run suspends (`GraphSuspendedException`, reason `GraphSuspensionReasons.EdgeDelay`) until the
  journaled deadline.
- Ready sets run through the `readySetExecutor` constructor argument, else an `IGraphReadySetExecutor` service, else
  `DefaultGraphReadySetExecutor`. Sub-graphs and map items use the outer orchestrator's executor.
- Edge retry policies (`EdgeRetryPolicy`): while the condition fails the run suspends until the next check;
  `MaxRetries` (checks after the first) and `MaxWaitTime` (from the first failed check) are counted from the journal,
  so they hold across resumes, and when they run out `FailGraph` fails the run (`GraphEdgeRetryExhaustedException`)
  and `SkipNode` skips the target (`SkipReason.MaxAttemptsExceeded`). The condition is either a `RetryCondition`
  delegate (runtime only) or an `Until` expression (JSON `"until"`), read like an edge `when` against the source's
  outputs; the delegate wins when both are set. `Until` is checked when the graph loads and its functions when the run
  starts, its non-deterministic values are journaled per check, and it round-trips through `GraphConfig`.
- Every call to `ExecuteAsync` or `ResumeAsync` reports `GraphExecutionStartedEvent` and `GraphExecutionCompletedEvent`;
  a resume's started event carries the journal sequence of the original start. Iteration and back-edge events of the
  part a resume replays are not reported again.
- External tasks: `Suspended.ForExternalTask(token, maxWaitTime)` journals a deadline; a resume after it with no
  answer fails the node with error code `EXTERNAL_TASK_TIMEOUT`.
- Maps can name their item graph by reference (`WithMapRef("upper")`, `mapProcessorGraphRef`), and sub-graph nodes
  their graph (`WithSubGraphRef("inner")`, `subGraphRef`). The graph is found in the `graphRegistry` given to the
  orchestrator. References are checked when a run starts or resumes, including those in nested graphs and in graphs
  found by reference; a missing registry or graph fails the run before any node runs. `GraphValidator` warns
  `MAP_PROCESSOR_REF_UNCHECKED` and `SUBGRAPH_REF_UNCHECKED`.
- A node that requires an artifact (`WithRequiresArtifacts`) runs after the nodes of its graph that produce it; a
  cycle of edges and requirements is the validation error `ARTIFACT_DEPENDENCY_CYCLE`.
- Partition dependencies (`WithPartitionDependencies(PartitionDependencyMapping.WeeklyFromDaily())`): materializing
  or backfilling partition P runs only the producer partitions P maps to, and each partition's lineage records them.
- Caching (`cacheStore` with `fingerprintCalculator`) reuses a node's result while its settings, its inputs, what is
  before it and its partition are the same. A handler that reads a file or a table by itself implements
  `IGraphNodeDataVersion<TContext>` and says which contents it would read; without that, changed contents go unnoticed.
  Materializing and backfilling go by the same rule. `HPD-Graph.Base` keeps results, artifacts and snapshots in HPD.Base.
