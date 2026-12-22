# Tool input schemas

A tool with nested arguments can cost thousands of tokens on every request,
because its JSON Schema spells out each shape everywhere it is used. The mode
of a tool decides how much of that schema the model is sent:

| Mode | What the model gets |
| --- | --- |
| `Full` | The JSON Schema. The default. |
| `Compact` | The same contract as short text, generated from the schema. |
| `Hidden` | Only the top-level fields. The tool's description must explain the rest. |

Only what is sent changes. The tool still checks every call against its full
schema, and permissions, plans and inspection use the full schema too.

## Choose a mode

As the author of a tool:

```csharp
[AIFunction(InputSchema = InputSchemaMode.Compact)]
public Task<Report> Run(Request request) => ...
```

As the user of tools, including MCP and client tools, by the name the model sees:

```csharp
config.WithToolInputs(t => t.Use(InputSchemaMode.Compact, "Run", "search"));
config.WithToolInputs(t => t with { Default = InputSchemaMode.Compact });
```

```json
{ "toolInputs": { "default": "compact", "tools": { "Run": "hidden" } } }
```

A run may do the same with `AgentRunConfig.ToolInputs`. The first of these that
says something wins: the run's entry for the tool, the agent's entry, the
author's declaration, the run's `Default`, the agent's `Default`, `Full`. A name
no visible tool has does nothing.

## Compact

```
{ steps: ({ step: "press" /* Presses it. */ | "check" /* Checks it. */, find?: Find | null } | { step: "type", find?: Find | null, text: string /* The text to type. */ })[] /* 1 to 64 items */ }
Find = { name?: string /* The element's name. */, nth?: integer }
```

The notation is the one of [result shapes](TOOL_OUTPUTS.md#show-result-shapes).
An input also needs its limits, defaults and descriptions: they follow the field
in `/* ... */`, and the same comment on a field of the same name is written once.
A shape used more than once gets a name and is written once. Union cases that
differ only in one literal are one case, with each case's description beside its
literal. Nothing is cut.

Descriptions come from `[Description]` on parameters, properties, and the types
themselves, union cases included. Fields are listed in the order they are declared.

The text is the description of the top-level field it belongs to. Fields that
are scalars, or lists of scalars, keep their schema. The full schema is sent
instead when the text would not be shorter, when no argument is nested, or when
the arguments as a whole are a union.

Compact saves the most when a shape repeats. Measure accuracy as well as size
before making it a tool's default: a provider that holds the model to a JSON
Schema has less to hold it to, so tools in `Compact` and `Hidden` are sent as
not strict.

## A refused call

When an argument is refused, the error carries `expected`: the shape of the
object that holds the wrong field, in the union case the call itself chose. This
is so in every mode. A long shape is given without its comments.

```json
{ "property": "steps[0].text", "error_code": "unknown_property", "expected": "{ step: \"press\", find?: { ... } | null }" }
```
