# HPD-Graph.Abstractions

Core abstractions for HPD-Graph - a universal graph execution engine (DAGs plus bounded loop edges). Domain-agnostic interfaces and types for building workflow orchestration systems.

## Install

```bash
dotnet add package HPD-Graph.Abstractions
```

## Use When

Reference this package to write handlers (`IGraphNodeHandler<TContext>`) or to read, write or inspect graphs
without the engine. The engine is `HPD-Graph.Core`.

- `Graph`: `Graph`, `Node` (`Join`: `NodeJoin.Any` default | `AllSucceeded`), `Edge` (`When`, `Upstream`:
  `UpstreamRule`, `IsDefault`, `MaxTraversals`, `Delay`, `FollowUnchangedOutput`).
- `Config`: `GraphConfig`, the serializable form; JSON keys are camelCase, enums are strings
  (`"join": "AllSucceeded"`, `"followUnchangedOutput": true`). Read/write with `GraphConfigSerializer`.
- `Expressions`: the 010 expression model (`Expression`, `ExpressionOperators`) used by edge `when` conditions.
- `Execution`: `NodeExecutionResult` (`Skipped(Reason, Message, Dependency)`, `SkipReason`), `IGraphReadySetExecutor`.
- `Events`: graph and node events, e.g. `NodeSkippedEvent` (`Code`, `Dependency`), raised for every skip.
- `Journal`, `Caching`, `Storage`: store interfaces (`IGraphJournalStore`, `INodeCacheStore`, ...).

```json
{"start":"wait","name":"poll","maxIterations":20,
 "nodes":{"wait":{"handler":"wait"},"check":{"handler":"check"}},
 "edges":[{"from":"wait","to":"check"},
          {"from":"check","to":"wait","followUnchangedOutput":true,"when":{"notEquals":["${state}","Done"]}}]}
```
