# HPD-Agent.Harness.Coding.TUI

[![NuGet](https://img.shields.io/nuget/v/HPD-Agent.Harness.Coding.TUI.svg)](https://www.nuget.org/packages/HPD-Agent.Harness.Coding.TUI)

Coding-focused terminal presentation for HPD Agent. This package adds semantic
transcript rows for coding tool calls, command execution, file edits, diagnostics,
language-server status, debugging, and subagents.

Use it with `HPD-Agent.TUI` and `HPD-Agent.Harness.Coding`. It supplies presentation;
the host still owns the agent, provider, session store, workspace, and terminal.

## Install

```bash
dotnet add package HPD-Agent.Harness.Coding.TUI
```

## Compose the coding agent

```csharp
using HPD.Agent.Sandbox;
using HPD.Agent.TUI;
using HPD.Agent.TUI.Runtime;
using HPD.Agent.ToolHarness.Coding;
using HPD.Agent.ToolHarness.Coding.TUI;
using HPD.Environment.HostProcess;

var scope = new AgentTuiRuntimeScope(agentId, sessionId, threadId);

var definition = new AgentConfig()
    .WithName("Coding agent")
    .WithProvider("openrouter", modelId)
    .WithToolHarness<CodingToolHarness>();

await using var runtime = await new AgentRuntimeBuilder()
    .WithSandbox(new HostProcessProviderModule(), HostProcessSandbox.ForDirectory(workspacePath))
    .WithPermissions()
    .AddAgent(agentId, definition)
    .BuildAsync();

await using var tuiRuntime = new InMemoryAgentTuiRuntime(runtime, scope);
await using var app = HpdAgentTuiApp.Create(
    tuiRuntime,
    new DirectAgentTuiExecutionTarget(scope),
    tui => tui
        .AddAgentTuiDefaults()
        .AddCodingHarnessTui());

await app.RunAsync();
```

`WithPermissions()` on the runtime builder is required when the selected coding capabilities are
permission-governed. `AddAgentTuiDefaults()` supplies the permission dialog;
`AddCodingHarnessTui()` supplies the coding presentation.

Configure `WithSandbox` with the app’s Environment provider and a default workspace or a workspace resolver. To select a registered workspace per input, set `AgentRunConfig.Workspace` to its `AgentWorkspaceReference`. The coding harness uses the workspace and process capabilities resolved by the sandbox.

## What the TUI presents

- Collapsed and expanded coding tool activity.
- Foreground and background command lifecycle, bounded output, and exit state.
- Compact file diffs with add/remove styling.
- Language-server diagnostics, activation state, and the `/lsp` inspection page.
- Debugger lifecycle, breakpoints, stopped state, and the `/debug` inspection page.
- Subagent invocation and navigation presentation.
- Source views with line numbers, stable highlighting, and explicit truncation.

The package accepts `CodingHarnessTuiTheme` when an application needs to replace
the default coding colors. Transcript cells and renderer keys are public so an
application can provide targeted renderer replacements without rebuilding the
whole shell.

## Composition boundaries

`AddCodingHarnessTui()` is the standard entry point. The individual
`AddCoding*Tui()` extension methods are available for selective composition.

The coding TUI does not:

- create provider connections;
- choose or persist a workspace;
- install language servers or debug adapters;
- provide session durability;
- bypass permission or sandbox policy.

See the `HPD-Agent.TUI` package for terminal behavior, transcript history modes,
cancellation, queueing, model selection, and embedding details.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/harnesses/coding-tui.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
