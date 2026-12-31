# ToolHarness construction

HPD constructs a ToolHarness once when an Agent is built and reuses that
instance for every run of the Agent. Construction is generated at compile time:
HPD does not select constructors by reflection or repair an invalid service
graph at runtime.

## Constructor contract

A concrete ToolHarness must expose exactly one public instance constructor.

Supported constructor parameters are:

- `IConfig<T>` for typed harness settings.
- Required reference-type services resolved through the construction context.
- Optional reference-type services with their declared fallback.
- Optional primitives or enums with their declared fallback.
- `ISecretResolver` as a normal reference-type service.

Required value types and `ref`, `in`, `out`, pointer, or inaccessible parameter
types are not supported. Values such as an `int` belong in a settings record,
not in the service constructor.

The generator emits one direct constructor call. The same contract is used for
Native AOT.

## Define settings

A harness's or middleware's settings are one record marked `[AgentConfig]`. It is the same record in the agent
definition and in a run; there is no second "overrides" type.

```csharp
[AgentConfig]
public sealed partial record SearchSettings
{
    [RunConfig(Combine.Replace)] public partial int MaxResults { get; init; } = 10;
    public partial string Index { get; init; } = "main";
}
```

Members are `partial` properties with `{ get; init; }`, so the generator can track which a document or a run set. Supported
member types are the ones every settings record supports: scalars, enums, `TimeSpan`, nullable forms of those,
`ImmutableArray<T>`, `ImmutableDictionary<string,string>?`, `ImmutableDictionary<string,object>?`, nested `[AgentConfig]` groups and
`[SettingsValue]` records. A component's settings travel as JSON, so a `[ProcessLocal]` member is an error (`HPDCFG001`).

`[RunConfig(Combine.X)]` opts a member into per-run changes and says how a run's value combines with the one beneath it
(`Replace`, `Narrow` or `Subset`). An unmarked member is construction-only; a run that sets it is refused. A reset
(`/maxResults`, or `/middlewares/{identity}/limit` for a middleware a harness declares) returns a member to the agent definition's value.

A middleware that a harness declares can take the harness's own record, `IConfig<TheHarnessConfig>`. It then reads the harness's settings, and has
no entry of its own under `middlewares`.

## Take the settings: two tiers

A record with **no** `[RunConfig]` member cannot change per run, so the component takes it directly:

```csharp
public sealed class IndexHarness(IndexSettings settings) { ... }   // IndexSettings has no [RunConfig] member
```

A record **with** `[RunConfig]` members is taken as `IConfig<T>` and read where it is used, so a run's change is seen:

```csharp
public sealed class SearchHarness(IConfig<SearchSettings> settings, ISearchClient client)
{
    [AIFunction]
    public Task<string> Search(string query, FunctionExecutionContext context)
        => client.SearchAsync(query, settings.For(context).MaxResults);
}
```

`settings.AgentDefaults` is the agent's value, for constructors, start and stop. Taking a record that has `[RunConfig]` members
plainly is a compile-time error (`HPDCFG020`): the component would read the agent's value and silently ignore every run.

## Declare a ToolHarness

```csharp
public sealed class SearchHarness(
    IConfig<SearchSettings> settings,
    ISearchClient client)
{
    [AIFunction]
    public async Task<string> Search(
        string query,
        FunctionExecutionContext context)
    {
        var effective = settings.For(context);
        return await client.SearchAsync(query, effective.MaxResults);
    }
}
```

The settings handle is valid only for the exact built Agent and harness owner
that created it.

## Register and configure

```csharp
agentConfig
    .WithToolHarness<SearchHarness>(options =>
        options.Configure(new SearchSettings
        {
            MaxResults = 20
        })
        .UseDependency(searchClient));

await using var runtime = await new AgentRuntimeBuilder()
    .AddAgent("assistant", agentConfig)
    .BuildAsync();
```

`WithToolHarness` records the selected harness and encoded settings in
`AgentConfig.ToolHarnesses`. Persisting or exporting that configuration and
rebuilding without the original fluent calls produces the same portable harness
selection. Supplied dependencies and preconstructed harness instances remain
host-owned and do not enter the configuration document. Code-authored
references use the generated owner's stable identity. Hand-authored JSON/YAML
may keep using the short class name while it is unambiguous.

Dependency precedence is:

```text
UseDependency
-> application DI
-> generated dependency default
-> missing-dependency error
```

Application constructors are Agent-scoped. Do not inject a service tied to one
accepted input. Per-input services belong in execution-owned ToolHarness
middleware or `FunctionExecutionContext.Services`.

## Stop early for the user

A user can send a message while a function runs. The model reads it only after the function returns. A function that does
several things in a row can look between them and return what it has done so far:

```csharp
foreach (var file in files)
{
    if (context.UserInputWaiting)
        return $"Stopped after {done} of {files.Count}: the user sent a message.";
    await MoveAsync(file, cancellationToken);
    done++;
}
```

Nothing is cancelled for you, and a function that never looks behaves as before. Notifications do not count, and in a
background operation it is always false.

## Declare a dependency default

```csharp
[ToolHarnessDependency(
    typeof(ISearchClient),
    typeof(DefaultSearchClient))]
public sealed class SearchHarness(
    IConfig<SearchSettings> settings,
    ISearchClient client)
{
}
```

The implementation must be concrete, accessible, assignable to the declared
service, and expose one supported public constructor. A service may have only
one default in a base/derived harness hierarchy.

## Per-run overrides

```csharp
var runConfig = new AgentRunConfig();

runConfig.Harnesses
    .For<SearchHarness>()
    .Override(new SearchSettings
    {
        MaxResults = 5
    });

var result = await runtime.RunAsync(
    "Find the latest filing",
    runConfig: runConfig);
```

The run uses the same `SearchSettings` record as the agent. A member the run
leaves unset keeps its resolved value, and only the members the run sets are
written to its JSON. Nested groups layer member by member. A list follows the
member's `[RunConfig]` rule: `Replace` swaps the list, `Narrow` must keep every
lower item, `Subset` must stay inside the lower list. A run that sets a member
without `[RunConfig]` is refused with `override_not_overridable` and the
member's path. A reset returns a member to the agent definition's value:

```csharp
runConfig.Harnesses
    .For<SearchHarness>()
    .Override(new SearchSettings(), "/maxResults");
```

The portable JSON/YAML form uses the same rules:

```yaml
harnesses:
  - name: SearchHarness
    config:
      maxResults: 5
```

## Supplied instances

To retain caller-owned construction state, register an existing instance:

```csharp
var harness = new ReportingHarness(existingDatabase);
builder.WithToolHarness(harness);
```

HPD uses and does not dispose the supplied object. Construction configuration,
dependency replacement, and per-run configuration are unavailable for a
supplied instance because HPD did not create or bind it.

## Ownership

| Acquisition | Disposal owner |
| --- | --- |
| HPD-created ToolHarness | Built Agent |
| HPD-created dependency default | Built Agent |
| Application DI service | Application provider |
| `UseDependency(instance)` | Caller |
| `WithToolHarness(instance)` | Caller |

Failed Agent construction rolls back HPD-created objects. Constructors that
allocate internal resources and then throw must clean up their own partial
state because HPD never receives the failed object.

## Compile-time diagnostics

```text
HPDHIN009  No public constructor
HPDHIN010  Multiple public constructors
HPDHIN011  Unsupported constructor parameter
HPDHIN012  Invalid dependency default
HPDHIN013  Duplicate dependency default
```

These are errors. They identify the harness, constructor, parameter, or
dependency declaration that must change.

## Migration

- Consolidate multiple public constructors into one.
- Make helper constructors non-public.
- Replace a plain `SomeConfig` constructor parameter with
  `IConfig<SomeConfig>`.
- Move required primitive values into harness settings.
- Move per-input services into execution middleware.
- Register a supplied instance when the application owns construction.

There is no constructor-selection attribute, reflection fallback, or
compatibility mode.
