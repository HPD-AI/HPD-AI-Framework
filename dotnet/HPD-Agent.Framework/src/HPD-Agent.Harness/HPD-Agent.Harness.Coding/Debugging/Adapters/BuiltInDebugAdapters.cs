using HPD.Agent.ToolHarness.Coding.Debugging.Attributes;

namespace HPD.Agent.ToolHarness.Coding.Debugging.Adapters;

[HpdDebugAdapter("debugpy")]
[DebugAdapterLanguages("python")]
[DebugAdapterFileExtensions(".py", ".pyw")]
[DebugAdapterRootMarkers("pyproject.toml", "setup.py", "requirements.txt", "Pipfile", ".venv")]
[DebugAdapterTargetKinds(DebugTargetKind.SourceFile | DebugTargetKind.ProjectDirectory | DebugTargetKind.Process)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.SourceFile)]
[DebugAdapterCommandHint("python3")]
[DebugAdapterCommandHint("python")]
[DebugAdapterArgumentHints("-I", "-m", "debugpy.adapter")]
[DebugAdapterProbe("-I", "-c", "import debugpy; import debugpy.adapter; print(debugpy.__version__)")]
[DebugAdapterNeeds(DebugAdapterNeeds.LocalPorts)]
[DebugAdapterFactory(typeof(DebugPyAdapterFactory))]
public sealed class DebugPyAdapterDeclaration;

[HpdDebugAdapter("netcoredbg")]
[DebugAdapterLanguages("csharp", "fsharp", "visualbasic")]
[DebugAdapterFileExtensions(".cs", ".csx", ".fs", ".fsx", ".vb")]
[DebugAdapterRootMarkers("*.sln", "*.slnx", "*.csproj", "*.fsproj", "global.json")]
[DebugAdapterTargetKinds(DebugTargetKind.Executable | DebugTargetKind.ProjectDirectory | DebugTargetKind.Process)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.ExecutableFile)]
[DebugAdapterCommandHint("netcoredbg")]
[DebugAdapterArgumentHints("--interpreter=vscode")]
[DebugAdapterNeeds(DebugAdapterNeeds.ProcessNumbers | DebugAdapterNeeds.NamedPipes)]
public sealed class NetCoreDbgAdapterDeclaration;

[HpdDebugAdapter("gdb")]
[DebugAdapterLanguages("c", "cpp", "rust", "fortran")]
[DebugAdapterFileExtensions(".c", ".cc", ".cpp", ".cxx", ".h", ".hpp", ".rs", ".f", ".f90")]
[DebugAdapterRootMarkers("compile_commands.json", "CMakeLists.txt", "Makefile", "Cargo.toml")]
[DebugAdapterTargetKinds(DebugTargetKind.Executable | DebugTargetKind.Process)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.ExecutableFile)]
[DebugAdapterCommandHint("gdb")]
[DebugAdapterArgumentHints("-i", "dap")]
[DebugAdapterNeeds(DebugAdapterNeeds.ProcessNumbers)]
// Its Python speaks the protocol.
[DebugAdapterProbe("--batch", "-nx", "-iex", "python import gdb; gdb.execute('quit 0')")]
[DebugAdapterFactory(typeof(GdbAdapterFactory))]
public sealed class GdbAdapterDeclaration;

[HpdDebugAdapter("lldb-dap")]
[DebugAdapterLanguages("c", "cpp", "objective-c", "objective-cpp", "rust", "swift", "zig")]
[DebugAdapterFileExtensions(".c", ".cc", ".cpp", ".cxx", ".m", ".mm", ".rs", ".swift", ".zig")]
[DebugAdapterRootMarkers("compile_commands.json", "CMakeLists.txt", "Makefile", "Package.swift", "Cargo.toml", "build.zig")]
[DebugAdapterTargetKinds(DebugTargetKind.Executable | DebugTargetKind.Process)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.ExecutableFile)]
[DebugAdapterCommandHint("lldb-dap")]
[DebugAdapterNeeds(DebugAdapterNeeds.ProcessNumbers)]
// Not every version knows --version: some wait for a client then.
[DebugAdapterProbe("--help")]
public sealed class LldbDapAdapterDeclaration;

[HpdDebugAdapter("codelldb")]
[DebugAdapterLanguages("c", "cpp", "objective-c", "objective-cpp", "rust", "swift", "zig")]
[DebugAdapterFileExtensions(".c", ".cc", ".cpp", ".cxx", ".m", ".mm", ".rs", ".swift", ".zig")]
[DebugAdapterRootMarkers("compile_commands.json", "CMakeLists.txt", "Makefile", "Cargo.toml", "build.zig")]
[DebugAdapterTargetKinds(DebugTargetKind.Executable | DebugTargetKind.Process)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.ExecutableFile)]
[DebugAdapterCommandHint("codelldb")]
[DebugAdapterFactory(typeof(CodeLldbAdapterFactory))]
[DebugAdapterDisabledByDefault]
[DebugAdapterNeeds(DebugAdapterNeeds.ProcessNumbers)]
[DebugAdapterProbe("--help")]
public sealed class CodeLldbAdapterDeclaration;

[HpdDebugAdapter("delve")]
[DebugAdapterLanguages("go")]
[DebugAdapterFileExtensions(".go")]
[DebugAdapterRootMarkers("go.work", "go.mod", "go.sum")]
[DebugAdapterTargetKinds(DebugTargetKind.SourceFile | DebugTargetKind.ProjectDirectory | DebugTargetKind.Executable | DebugTargetKind.Process)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.SourceFile | DebugAdapterProgramKind.ProjectDirectory | DebugAdapterProgramKind.ExecutableFile)]
[DebugAdapterCommandHint("dlv")]
[DebugAdapterArgumentHints("dap")]
[DebugAdapterPort(DebugPortRelay.Shell, "--listen=127.0.0.1:0")]
[DebugAdapterFactory(typeof(DelveAdapterFactory))]
[DebugAdapterNeeds(DebugAdapterNeeds.ProcessNumbers)]
[DebugAdapterProbe("version")]
public sealed class DelveAdapterDeclaration;

[HpdDebugAdapter("javascript")]
[DebugAdapterLanguages("javascript", "typescript")]
[DebugAdapterFileExtensions(".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx", ".mts", ".cts")]
[DebugAdapterRootMarkers("package.json", "tsconfig.json", "jsconfig.json", "deno.json", "deno.jsonc")]
[DebugAdapterTargetKinds(DebugTargetKind.SourceFile | DebugTargetKind.ProjectDirectory | DebugTargetKind.Process)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.SourceFile)]
[DebugAdapterCommandHint("js-debug-adapter")]
[DebugAdapterExperimental]
[DebugAdapterPort(DebugPortRelay.JavaScript, "0", "127.0.0.1")]
[DebugAdapterNeeds(DebugAdapterNeeds.UnixSockets)]
[DebugAdapterProbe("--help")]
public sealed class JavaScriptDebugAdapterDeclaration;

[HpdDebugAdapter("rdbg")]
[DebugAdapterLanguages("ruby")]
[DebugAdapterFileExtensions(".rb", ".rake", ".gemspec")]
[DebugAdapterRootMarkers("Gemfile", "Rakefile", ".ruby-version")]
[DebugAdapterTargetKinds(DebugTargetKind.SourceFile | DebugTargetKind.ProjectDirectory | DebugTargetKind.Process)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.SourceFile)]
[DebugAdapterCommandHint("rdbg")]
[DebugAdapterArgumentHints("--open")]
[DebugAdapterPort(DebugPortRelay.Ruby, "--port", "0")]
[DebugAdapterFactory(typeof(RubyDebugAdapterFactory))]
public sealed class RubyDebugAdapterDeclaration;
