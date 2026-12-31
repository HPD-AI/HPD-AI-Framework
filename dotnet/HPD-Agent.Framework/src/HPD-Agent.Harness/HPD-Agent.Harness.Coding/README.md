# HPD-Agent.ToolHarness.Coding

Coding tools for HPD-Agent: workspace file editing, code and symbol search, command execution, language servers, and debugging.

## Install

```bash
dotnet add package HPD-Agent.ToolHarness.Coding
```

## Use When

Use this package when an agent needs to inspect and edit a code workspace, run commands, query language servers, or debug a program. Configure workspace access and execution isolation for the workloads the agent will run.

## Add the coding harness

```csharp
agentConfig
    .WithToolHarness<CodingToolHarness>(options =>
        options.Configure(new CodingHarnessConfig()));

await using var runtime = await new AgentRuntimeBuilder()
    .WithEnvironment(new LocalEnvironment(workspacePath)) // HPD-Environment.HostProcess
    .AddAgent("assistant", agentConfig)
    .BuildAsync();
```

The harness works in the runtime's environment and needs its files; without commands it only reads and edits.
Use `DockerEnvironment` for containers. Commands do not get the application's environment variables, which may hold keys;
list the ones a build needs: `new LocalEnvironment(workspacePath) { Variables = { "JAVA_HOME" } }`.

`CodingHarnessConfig.Commands` and `CodingHarnessConfig.Glob` are run-overridable.
Environment and language-server settings are construction-only by default.
See [ToolHarness construction](https://github.com/HPD-AI/HPD-AI-Framework/blob/ad6502990d4a04505cf293389651bd926f2dafd5/dotnet/HPD-Agent.Framework/src/HPD-Agent/Tools/TOOL_HARNESS_CONSTRUCTION.md)
for constructor, dependency, ownership, and run-override rules.

`ExecuteCommand` returns a typed `ExecuteCommandResult`. Inline summaries and
previews remain available, while complete stdout, stderr, and interleaved
output are `ContentCapturePart` values marked `[Offload]`. The generic
`Content` tool retrieves these parts; coding tools do not own content-store
retrieval.

## Language servers

The coding harness discovers language servers from a compile-time generated catalog. A server is considered for a file when its declared extension matches and one of its declared root markers exists in the file's workspace ancestry. A declaration without root markers supports loose workspace files. The server starts only when its program is found in the project or on the `PATH`.

Built-in declarations cover 52 servers across .NET, TypeScript and JavaScript, systems languages, Python, JVM languages, web frameworks, data formats, scripting languages, infrastructure tooling, and documentation formats. Alternative semantic servers such as BasedPyright, pylsp, Solargraph, Phpactor, Expert, Erlang LS, and nil are disabled by default.

Which ones are used is in the harness's configuration, and so are the debuggers:

```csharp
.WithToolHarness<CodingToolHarness>(options => options.Configure(new CodingHarnessConfig
{
    LanguageServers = new() { EnabledServers = ["basedpyright"], DisabledServers = ["pyright"] },
    Debuggers = new() { EnabledAdapters = ["codelldb"] },
}))
```

```yaml
toolHarnesses:
  - name: CodingToolHarness
    config:
      languageServers:
        enabledServers: [basedpyright]
        disabledServers: [pyright]
      debuggers:
        enabledAdapters: [codelldb]
```

A name that does not exist is refused, with the names there are.

Simple built-ins use attributed declarations and are validated by the coding source generator:

```csharp
[HpdLanguageServer("rust-analyzer")]
[LanguageServerExtensions(".rs")]
[LanguageServerLanguageIds(".rs", "rust")]
[LanguageServerRootMarkers("Cargo.toml", "rust-analyzer.toml")]
[LanguageServerExecutable("rust-analyzer")]
public sealed class RustAnalyzerLanguageServer;
```

Implement `ILanguageServerProvider` when a server needs custom root discovery, executable resolution, launch configuration, or initialization. TypeScript and Deno are built-in examples of specialized providers.

Language servers and debuggers are looked for where the agent works: first in the project (`node_modules/.bin`, `.venv`, `venv`, `.env`, `vendor/bundle/bin` and `bin`, from the file's folder up to the workspace's), then on the `PATH`. A Python server or debugger works with the project's virtual environment, so it finds the packages installed there. The harness installs nothing. When something is missing, the agent is told what, and a language server that was not found is looked for again after a minute.

With the coding TUI, the `CodingLanguageServers` thread extension keeps the live language-server state, and `LanguageServerStatusPage` (opened by `/lsp`) lists each activated server with its root, status, and failure message. Nothing is shown in the footer. Status snapshots use the normal persisted event pipeline, but historical snapshots are deliberately not projected as live processes after hydration or a backend restart. Persisted diagnostics continue to replay normally.

Real server smoke tests are opt-in. Set `HPD_LSP_SMOKE=1` for TypeScript (and optionally `HPD_LSP_SMOKE_TYPESCRIPT_ROOT`) or `HPD_LSP_SMOKE_CSHARP=1` with `csharp-ls` available on `PATH` for the C# startup, diagnostics-correction, UTF-16 document, and shutdown lifecycle test.

## Documentation and source

- [package guide](https://github.com/HPD-AI/HPD-Agent/blob/ff1e52cffe1ea579cb15387e80278224adce5986/guides/harnesses/coding.md)
- [Documentation website](https://hpd-ai.github.io/HPD-Agent/)
- [Source repository](https://github.com/HPD-AI/HPD-AI-Framework)
