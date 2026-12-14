# HPD-Graph.SourceGenerator

Source generator for HPD-Graph socket attributes - generates bridge code between clean handler methods and IGraphNodeHandler interface.

## Install

```bash
dotnet add package HPD-Graph.SourceGenerator
```

## Use When

Use this package to write handlers as plain `ExecuteAsync` methods with socket attributes instead of implementing
`IGraphNodeHandler<TContext>` by hand. It ships as an analyzer (`analyzers/dotnet/cs`) and generates:

- For a `partial` class marked `[GraphNodeHandler]` whose `ExecuteAsync` has `[InputSocket]` parameters or returns a
  type with `[OutputSocket]` properties: `{Class}.Sockets.g.cs`, implementing `IGraphNodeHandler<TContext>`
  (`HandlerName` unless declared, input extraction, output mapping) and, when the class has a nested `Config` class,
  a `GetNodeConfig()` helper that reads the node's `config` JSON.
- `AddGenerated{Context}Handlers(this IServiceCollection)` (namespace `HPD.Graph.Extensions`, e.g.
  `AddGeneratedGraphContextHandlers`), registering each handler, its invoker and `GeneratedHandlerCatalog`.
- `AddGeneratedMapRouters(this IServiceCollection)` for classes marked `[MapRouter]`.

Diagnostics: `HPDG001` duplicate handler name (error), `HPDG002` socket type not JSON-serializable (warning).
`HPDG010` (error) applies only to `HPD-Graph.Abstractions` itself, where the generator builds the expression operator
table from `[ExpressionOperator]`/`[ExpressionOption]`: an option must not have an operator's name.
