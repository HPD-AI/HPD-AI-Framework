# Native tool outputs and retrieval

HPD can replace explicitly marked native tool-result properties with a
`ContentReference`. Unmarked properties stay inline. There is no automatic
size threshold, content-type inference, summarization, or MCP fallback.

## Mark an output

Mark the exact properties that should become retrievable content:

```csharp
public sealed record BacktestResult
{
    public required string RunId { get; init; }
    public required BacktestSummary Summary { get; init; }
    public required string AuthoritativeArtifactId { get; init; }

    [Offload(Sensitivity = ContentSensitivity.Restricted)]
    public required BacktestEvidence Evidence { get; init; }
}
```

`RunId`, `Summary`, and `AuthoritativeArtifactId` remain inline. `Evidence` is
stored as one session-owned bundle and the model receives a `ContentReference`
instead of the complete value. A null marked property remains null.

The source generator discovers marked properties and public fields, including
nested result objects. Result serialization uses the function's effective
`JsonSerializerOptions` and `JsonTypeInfo`.

## Stream a capture

Tool bodies create captures through `FunctionExecutionContext.Outputs` and do
not receive an `IContentStore`:

```csharp
public sealed record CommandResult
{
    public required string Summary { get; init; }

    [Offload]
    public required ContentCapturePart Stdout { get; init; }
}

var stdout = context.Outputs.CreatePart(
    "stdout",
    "text/plain",
    ContentSensitivity.Internal);

await stdout.WriteAsync(bytes);

return new CommandResult
{
    Summary = "completed",
    Stdout = stdout
};
```

All marked values from one result are written as one immutable bundle. The
bundle digest is checked before a reference becomes model-visible. Retrying the
same accepted result reuses the same logical bundle.

## Read stored content

When retrieval is enabled, HPD registers one action-contracted `Content` tool:

- `list` returns bounded metadata and an opaque stable cursor.
- `stat` returns metadata and bundle part names without opening the body.
- `read` returns bounded line or byte ranges, exact version and digest checks,
  and continuation metadata when more content remains.

Content is scoped by session and owned by a thread. Same-session direct forks
may use their source thread's immutable content; unrelated threads cannot.
Session deletion removes the session scope. Application-owned artifacts in
other scopes are unaffected.

## Configure policy

```csharp
var config = new AgentConfig
{
    Name = "analyst",
    ToolOutputs = new ToolOutputSettings
    {
        Enabled = true,
        MaxInlineResultBytes = null, // default: no limit; set a positive byte cap to enforce one
        FailureMode = ToolOutputFailureMode.FailClosed,
        ContentRetrievalEnabled = true,
        RetrievalLimits = new ContentRetrievalLimits
        {
            MaxListResultsPerCall = 50,
            MaxReadBytesPerCall = 64 * 1024,
            MaxReadBytesPerTurn = 256 * 1024,
            MaxReadCallsPerTurn = 8,
            MaxListCallsPerTurn = 8
        }
    }
};
```

`AgentRunConfig.ToolOutputs` is the same `ToolOutputSettings` type: a member the run leaves unset keeps the agent's value, and subagent defaults carry it.
`Enabled` controls new projection only. `ContentRetrievalEnabled` independently
controls access to existing and new references.

`FailClosed` returns a bounded `tool_output_too_large` or
`tool_output_projection_failed` result. `PreserveInline` is an explicit trusted
development escape hatch. `MaxInlineResultBytes` is unset by default: a foreground result and a
background result reach the model whole. A host may set a positive cap; a
foreground result above it then becomes `tool_output_too_large` (or is kept
with `PreserveInline`). The cap is a final delivery guard, not an automatic
offload selector.

## Media in tool results

A tool that returns a picture stores it with `context.Outputs.OffloadAsync(...)`. Each request then sends the newest ones, from
`MaxModelMedia` (default 3) up to twice as many less one, and leaves the older ones out in one step. Every such step changes old
messages, so the provider reads all after them anew. A tool that makes many pictures can ask for a larger number:

```csharp
return await context.Outputs.OffloadAsync(image, keepNewest: 10, cancellationToken);
```

The largest number asked for in the thread counts. A `MaxModelMedia` set on the agent or the run is final, whatever tools ask.
The computer harness asks for 10; `ComputerHarnessConfig.KeepScreenshots` changes that.

## Show result shapes

When result shapes are on, each tool's description sent to the model ends with
a `Returns:` line that gives the tool's result shape:

```
Search open issues by text and state.
Returns: { items: { id: string, title: string, updated: datetime }[], total: integer }
```

Set `ToolOutputs.ShowResultShape` on the agent. A run may override it with
`AgentRunConfig.ToolOutputs` (the same `ToolOutputSettings` type): a member the run leaves unset keeps the agent's value, a set member wins, and `AgentRunConfig.Resets` (for example `/toolOutputs/showResultShape`) returns it to the agent's value.

| Setting | No `ToolGraph` | `ToolGraph` |
| --- | --- | --- |
| unset | off | on |
| `true` | on | on |
| `false` | off | validation error |

ToolGraph needs shapes because a plan references fields of results before
those tools run. A tool that declares no result schema shows `Returns: unknown`.

The shape is compact type text, not JSON Schema. `name?:` means the field may
be missing; `| null` means it may be null; the two are independent. `T[]` is an
array, `{ [key]: T }` an object with free keys, and `"a" | "b"` an enumeration.
String formats replace `string`, with `date-time` written `datetime`. A `$defs`
reference renders as its name, and each named definition is spelled out once
after the shape, separated by `; `, for example
`Issue[]; Issue = { id: string, parent?: Issue | null }`. Deep nesting and text
past the length cap are cut with `…`.

Only the description changes. The input schema, invocation, events and
inspection are unchanged, and with the setting off requests are unchanged.

```json
{
  "name": "analyst",
  "toolOutputs": { "showResultShape": true },
  "toolGraph": { "maxSteps": 32 }
}
```

## Sensitivity levels

`Public`, `Internal`, and `Restricted` classify how carefully content may be
disclosed. They do not replace session/thread authorization or tool
permissions. Bundle sensitivity is the strictest sensitivity of any included
part.

- `Public`: safe to disclose broadly; model-retrievable.
- `Internal`: ordinary application/session data and the default;
  model-retrievable.
- `Restricted`: sensitive financial, personal, proprietary, or diagnostic
  evidence; metadata may be inspected, but the body is not model-retrievable.

## Restricted disclosure policy (future work)

This release implements sensitivity classification and fail-closed handling,
but it does not implement an explicit policy that allows the model to retrieve
`Restricted` content bodies.

Today:

- `Public` and `Internal` content are model-retrievable.
- A bundle containing `Restricted` content is itself `Restricted`.
- The resulting `ContentReference` uses `InternalOnly` disposition.
- `Content.stat` may report metadata, but `Content.read` rejects the body.

Future work must add an explicit, auditable policy for relaxing that boundary.
It must not be encoded in `ContentReference`, which is an address rather than a
credential. At minimum, the policy design needs:

- trusted agent/run/subagent configuration;
- session and thread authorization;
- a maximum permitted sensitivity;
- action-level permission and invocation policy;
- an optional purpose, expiry, and retrieval budget;
- bounded durable audit events;
- interaction with redaction and application-owned artifact policy.

Until that policy exists, applications must keep genuinely restricted data
behind a separately governed application retrieval surface or a redacted
projection. Raising `ContentRetrievalEnabled` or changing the read budget does
not permit `Restricted` reads.

## Delivery and lifetime

Model-retrievable tool output stays symbolic and is never expanded by
compaction. Provider-materialized attachments use
`StoredContentReferenceContent` until `ContentLifecycleMiddleware` converts
them to valid `DataContent`, `HostedFileContent`, or HTTP(S) `UriContent` at the
provider boundary. Internal stored-content schemes are never sent to a
provider.

`ContentReference` reports disposition, persistence lifetime, sensitivity,
expiry, provenance, size, bundle digest, and per-part metadata. It is an
address, not authorization. Session-owned content is a conversational sidecar,
not an authoritative financial, audit, deployment, or compliance artifact.
