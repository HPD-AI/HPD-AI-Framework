# HPD-Agent.Harness.Coding.TUI

[![NuGet](https://img.shields.io/nuget/v/HPD-Agent.Harness.Coding.TUI.svg)](https://www.nuget.org/packages/HPD-Agent.Harness.Coding.TUI)

Coding-focused terminal presentation for HPD Agent. This package adds thread extensions
that turn coding tool calls, command execution, file edits, diagnostics, language-server
status, debugging, and subagents into transcript rows and state, and the cells and pages
that show them.

Use it with `HPD-Agent.TUI` and `HPD-Agent.Harness.Coding`. It supplies presentation;
the host still owns the agent, provider, session store, workspace, and terminal.

## Install

```bash
dotnet add package HPD-Agent.Harness.Coding.TUI
```

## Compose the coding TUI

Each coding feature is a thread extension. Pass the ones you want to the thread, show their rows in the transcript,
and add the pages you want. Nothing is wired for you.

```csharp
using HPD.Agent.Harness.Coding.TUI;
using HPD.Agent.Harness.Coding.TUI.Threads;
using HPD.Agent.TUI;
using HPD.Agent.TUI.Threads;
using HPD.TUI.Transcript;

var exploration = new CodingExploration();
var commands = new CodingCommands();
var files = new CodingFileChanges();
var debugger = new CodingDebugger();
var servers = new CodingLanguageServers();
var subAgents = new CodingSubAgents();
var harness = new CodingHarnessTools();

var thread = await AgentThread.OpenAsync(services, app.AsThreadDispatcher(), target, new AgentThreadOptions
{
    Hierarchy = AgentEventHierarchy.ThreadAndDescendants,
    Extensions = [exploration, commands, files, debugger, servers, subAgents, harness]
});

var theme = CodingHarnessTuiTheme.Default;
thread.MapTranscript(transcript, new AgentTranscriptOptions().AddCodingItems());
var renderers = new TranscriptRenderers().AddAgentCells().AddCodingCells(theme);

pages.Add(new DebugStatusPage(thread.Projection, debugger, theme));
pages.Add(new LanguageServerStatusPage(thread.Projection, servers, theme));
pages.Add(new CodingCommandsPage(thread.Projection, commands, theme));
pages.Add(new CodingBackgroundCommandsPage(thread.Projection, commands, theme));
app.Commands.Register(DebugStatusPage.Command(navigation));
app.Commands.Register(LanguageServerStatusPage.Command(navigation));
```

## Features

| Extension | Rows | State and pages |
| --- | --- | --- |
| `CodingExploration` | One row per assistant message folding its ReadFile, Grep, GlobSearch and ListDirectory calls (at most 64). | `CodingExplorationState` |
| `CodingCommands` | One row per command: lifecycle, bounded output (400 lines, 64 KB), exit state. Background stop and output results update the earlier row. | `CodingCommandsState`; `CodingCommandsPage`, `CodingBackgroundCommandsPage` |
| `CodingFileChanges` | One row per edit or write with its diff; diagnostics attach to the latest change of their file. | `CodingFileChangesState` |
| `CodingLanguageServers` | None. | `CodingLanguageServersState`; `LanguageServerStatusPage` and `/lsp` |
| `CodingDebugger` | Debug calls while they run, session start and completion, stops, and breakpoints as they resolve and are hit. | `CodingDebuggerState`; `DebugStatusPage` and `/debug` |
| `CodingSubAgents` | One row per delegation. | `CodingSubAgentsState` |
| `CodingHarnessTools` | One row per thread while the coding tools expand. | `CodingHarnessToolsState` |

Each extension claims the tool calls it shows, so their default tool rows are hidden. Rows are keyed by id, so a
reconnect that reads the journal again updates rows instead of adding them.

The row payloads in `HPD.Agent.Harness.Coding.TUI.Threads` are plain records with no terminal types, so other front
ends can read the same state. The cells, renderers, views, pages and `CodingHarnessTuiTheme` are in
`HPD.Agent.Harness.Coding.TUI`. To replace one cell's drawing, add a renderer for its cell type after
`AddCodingCells`. Source excerpts (diffs, breakpoints and stops) use HPD-TUI's `AnnotatedSourceView` with
`CodingHarnessTuiTheme.SourceTheme`.

The coding TUI does not:

- create provider connections;
- choose or persist a workspace;
- install language servers or debug adapters;
- provide session durability;
- bypass permission or sandbox policy.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/harnesses/coding-tui.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
