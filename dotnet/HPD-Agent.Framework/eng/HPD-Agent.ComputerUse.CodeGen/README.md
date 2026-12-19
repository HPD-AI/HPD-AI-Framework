# HPD computer harness vocabulary generator

Converts the pinned computer harness vocabularies into checked-in C# for
`HPD-Agent.Harness.Computer`: canonical roles, states, actions, keys and
modifiers, the native rule tables the resolvers apply, per-OS key codes, the
input/capture route catalog, and a capability matrix.

```sh
dotnet run --project eng/HPD-Agent.ComputerUse.CodeGen -- \
  --output src/HPD-Agent.Harness/HPD-Agent.Harness.Computer/Vocabulary/Generated
```

Add `--verify` to fail when checked-in output is stale. Generation never
accesses the network. `sync-schema.sh <vocabulary folder>` re-pins the specs and
native value snapshots from HPD-Agent-InternalDocs and rewrites
`Schema/SOURCES.lock`; the generator refuses a Schema file whose hash differs.

YAML is read only here, through YamlDotNet's node model rather than its
reflection-based deserializer, so this tool trims and AOT-compiles. The harness
library contains generated C# only (switches and static arrays): no YAML, no
reflection, Native AOT compatible.
