# HPD computer harness vocabulary generator

Converts the pinned computer harness vocabularies into checked-in C# for
`HPD-Agent.Harness.Computer`: canonical roles, states, actions, keys and
modifiers, the native rule tables the resolvers apply, per-OS key codes, the
input/capture route catalog, and a capability matrix.

What each generated file holds, and who applies it:

| File | From the spec | Applied by |
| --- | --- | --- |
| `AccessibilityVocabulary.g.cs` | roles, states, actions | everything |
| `NativeRoleRules.g.cs`, `NativeStateRules.g.cs` | per-OS role and state rules (a state may have several role-limited rows) | `RoleResolver`, `StateResolver` |
| `NativeActionRoutes.g.cs` | per-OS route ladders; a step may name a child (`child_role`, `child_subrole`) and role limits (`only_role`, `only_native_role`) | each backend's step runner |
| `ActionReadback.g.cs` | `actions.*.readback` proofs | `Readback` (shared verifier) |
| `PropertyVocabulary.g.cs`, `NativePropertySources.g.cs` | `properties` types and ordered per-OS sources (gates, keys, decoders) | `PropertyResolver` |
| `TableVocabulary.g.cs` | `tables.operations`: what each returns and its ordered per-OS steps (`per`, `at`, `then`, `then_at`) | `TableReader`, each backend's `ReadTableAsync` |
| `TextVocabulary.g.cs` | `text.operations`: results, write proofs, ordered per-OS steps | `TextOperations`, each backend's `TextAsync` |
| `VirtualizationRules.g.cs` | `virtualization`: per-OS detect conditions and the `max_probe` bound | `Virtualization.Detect`, each backend's tree walk, `TreeQuery` |
| `NativeReferences.g.cs` | every UIA property and pattern the rules and sources name | the UIA backend's cache request |
| `EventVocabulary.g.cs` | `events.kinds` and `events.settle` | `ChangeFeed`, each backend's listener |
| `AtspiNumbers.g.cs`, `UiaEnums.g.cs` | pinned native value snapshots | the AT-SPI and UIA backends |
| `PhysicalVocabulary.g.cs`, `NativeKeyCodes.g.cs`, `InputRoutes.g.cs` | the physical spec (incl. Windows extended keys) | `InputPlanner`, the X11, SendInput and CGEvent input backends |

The generator refuses what the backends could not apply: unknown proof kinds,
states, property types, gates, decoders, enum values missing from the metadata.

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
