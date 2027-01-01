# HPD browser harness vocabulary generator

Converts the pinned browser vocabulary and the definitions of CDP (Chrome, Edge) and WebDriver BiDi (Firefox) into checked-in C# for
`HPD-Agent.Harness.Browser`. The counterpart of `HPD-Agent.ComputerUse.CodeGen`, whose roles, states, proofs and refusals it takes from
there, so that an agent with both harnesses reads one language.

| File | From | Holds |
| --- | --- | --- |
| `BrowserWords.g.cs` | vocabulary, computer vocabulary | every word as an enum, its token, refusal texts, what the browser's errors mean, timing |
| `BrowserActions.g.cs` | `actions`, `session`, `page_script`, `checks` | each action's access class, checks, proof, and steps in both protocols |
| `BrowserEvents.g.cs` | `events`, `waits` | the protocols' events for each kind, and back; waits |
| `BrowserKeys.g.cs` | `keys`, WebDriver's key tables | named keys, modifiers, and the key that prints each character |
| `PageTables.g.cs` | `reading`, ARIA's roles | the tables the page script reads with, as JSON |
| `CdpCommands.g.cs`, `BidiCommands.g.cs` | `raw`, both protocols | every command with its parameters, types and access class, in one schema language (see `CommandTables`) |

The generator refuses a word the vocabulary does not have, a command without an access class, and a Schema file whose hash differs from
`Schema/SOURCES.lock`.

```sh
dotnet run --project eng/HPD-Agent.Browser.CodeGen -- \
  --output src/HPD-Agent.Harness/HPD-Agent.Harness.Browser/Vocabulary/Generated
```

Add `--verify` to fail when checked-in output is stale. Generation never accesses the network. `sync-schema.sh <vocabulary folder>`
validates the specs in HPD-Agent-InternalDocs, pins them again and rewrites `Schema/SOURCES.lock`.

`Schema/cdp` is ChromeDevTools/devtools-protocol (its licence is beside it). `Schema/bidi` is extracted from the specifications of the W3C
and its community groups; `goog.cddl` has its licence in its header. `SOURCES.lock` names each commit.
