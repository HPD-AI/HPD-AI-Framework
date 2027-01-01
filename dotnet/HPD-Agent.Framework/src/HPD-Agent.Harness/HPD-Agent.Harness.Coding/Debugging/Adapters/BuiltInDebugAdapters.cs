using HPD.Agent.ToolHarness.Coding.Debugging.Attributes;

namespace HPD.Agent.ToolHarness.Coding.Debugging.Adapters;

[HpdDebugAdapter("debugpy")]
[DebugAdapterLanguages("python")]
[DebugAdapterFileExtensions(".py", ".pyw")]
[DebugAdapterRootMarkers("pyproject.toml", "setup.py", "requirements.txt", "Pipfile", ".venv")]
[DebugAdapterTargetKinds(DebugTargetKind.SourceFile | DebugTargetKind.ProjectDirectory | DebugTargetKind.Process | DebugTargetKind.RegisteredRemoteEndpoint)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.SourceFile)]
[DebugAdapterCommandHint("python3")]
[DebugAdapterCommandHint("python")]
[DebugAdapterArgumentHints("-I", "-m", "debugpy.adapter")]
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
[DebugAdapterFactory(typeof(NetCoreDbgAdapterFactory))]
public sealed class NetCoreDbgAdapterDeclaration;

[HpdDebugAdapter("gdb")]
[DebugAdapterLanguages("c", "cpp", "rust", "fortran")]
[DebugAdapterFileExtensions(".c", ".cc", ".cpp", ".cxx", ".h", ".hpp", ".rs", ".f", ".f90")]
[DebugAdapterRootMarkers("compile_commands.json", "CMakeLists.txt", "Makefile", "Cargo.toml")]
[DebugAdapterTargetKinds(DebugTargetKind.Executable | DebugTargetKind.Process | DebugTargetKind.RegisteredRemoteEndpoint)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.ExecutableFile)]
[DebugAdapterCommandHint("gdb")]
[DebugAdapterArgumentHints("-i", "dap")]
[DebugAdapterFactory(typeof(GdbAdapterFactory))]
public sealed class GdbAdapterDeclaration;

[HpdDebugAdapter("lldb-dap")]
[DebugAdapterLanguages("c", "cpp", "objective-c", "objective-cpp", "rust", "swift", "zig")]
[DebugAdapterFileExtensions(".c", ".cc", ".cpp", ".cxx", ".m", ".mm", ".rs", ".swift", ".zig")]
[DebugAdapterRootMarkers("compile_commands.json", "CMakeLists.txt", "Makefile", "Package.swift", "Cargo.toml", "build.zig")]
[DebugAdapterTargetKinds(DebugTargetKind.Executable | DebugTargetKind.Process)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.ExecutableFile)]
[DebugAdapterCommandHint("lldb-dap")]
[DebugAdapterFactory(typeof(LldbDapAdapterFactory))]
public sealed class LldbDapAdapterDeclaration;

[HpdDebugAdapter("codelldb")]
[DebugAdapterLanguages("c", "cpp", "objective-c", "objective-cpp", "rust", "swift", "zig")]
[DebugAdapterFileExtensions(".c", ".cc", ".cpp", ".cxx", ".m", ".mm", ".rs", ".swift", ".zig")]
[DebugAdapterRootMarkers("compile_commands.json", "CMakeLists.txt", "Makefile", "Cargo.toml", "build.zig")]
[DebugAdapterTargetKinds(DebugTargetKind.Executable | DebugTargetKind.Process | DebugTargetKind.RegisteredRemoteEndpoint)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.ExecutableFile)]
[DebugAdapterCommandHint("codelldb")]
[DebugAdapterArgumentHints("--port", "0")]
[DebugAdapterDisabledByDefault]
[DebugAdapterFactory(typeof(CodeLldbAdapterFactory))]
public sealed class CodeLldbAdapterDeclaration;

[HpdDebugAdapter("delve")]
[DebugAdapterLanguages("go")]
[DebugAdapterFileExtensions(".go")]
[DebugAdapterRootMarkers("go.work", "go.mod", "go.sum")]
[DebugAdapterTargetKinds(DebugTargetKind.SourceFile | DebugTargetKind.ProjectDirectory | DebugTargetKind.Executable | DebugTargetKind.Process | DebugTargetKind.RegisteredRemoteEndpoint)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.SourceFile | DebugAdapterProgramKind.ProjectDirectory | DebugAdapterProgramKind.ExecutableFile)]
[DebugAdapterCommandHint("dlv")]
[DebugAdapterArgumentHints("dap")]
[DebugAdapterFactory(typeof(DelveAdapterFactory))]
public sealed class DelveAdapterDeclaration;

[HpdDebugAdapter("javascript")]
[DebugAdapterLanguages("javascript", "typescript")]
[DebugAdapterFileExtensions(".js", ".jsx", ".mjs", ".cjs", ".ts", ".tsx", ".mts", ".cts")]
[DebugAdapterRootMarkers("package.json", "tsconfig.json", "jsconfig.json", "deno.json", "deno.jsonc")]
[DebugAdapterTargetKinds(DebugTargetKind.SourceFile | DebugTargetKind.ProjectDirectory | DebugTargetKind.Process | DebugTargetKind.RegisteredRemoteEndpoint)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.SourceFile)]
[DebugAdapterCommandHint("js-debug-adapter")]
[DebugAdapterExperimental]
[DebugAdapterFactory(typeof(JavaScriptDebugAdapterFactory))]
public sealed class JavaScriptDebugAdapterDeclaration;

[HpdDebugAdapter("rdbg")]
[DebugAdapterLanguages("ruby")]
[DebugAdapterFileExtensions(".rb", ".rake", ".gemspec")]
[DebugAdapterRootMarkers("Gemfile", "Rakefile", ".ruby-version")]
[DebugAdapterTargetKinds(DebugTargetKind.SourceFile | DebugTargetKind.ProjectDirectory | DebugTargetKind.Process | DebugTargetKind.RegisteredRemoteEndpoint)]
[DebugAdapterProgramKinds(DebugAdapterProgramKind.SourceFile)]
[DebugAdapterCommandHint("rdbg")]
[DebugAdapterArgumentHints("--open", "--command", "--")]
public sealed class RubyDebugAdapterDeclaration;
