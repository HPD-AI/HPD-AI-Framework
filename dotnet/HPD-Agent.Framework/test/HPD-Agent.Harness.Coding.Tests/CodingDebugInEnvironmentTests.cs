using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using HPD.Agent.Permissions;
using HPD.Agent.Tests.Shared;
using HPD.Agent.ToolHarness.Coding.Tests;
using HPD.Environment.Containers.Docker;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Harness.Coding.Tests;

/// <summary>
/// Real debuggers in a sandbox of the environment: one stops a program at a line, reads its variables and lets it go on. A debugger controls
/// another process, which is what a sandbox may forbid.
/// </summary>
[Collection(DebugRealAdapterCollection.Name)]
public sealed class CodingDebugInEnvironmentTests : IDisposable
{
    private readonly DirectoryInfo _project = Directory.CreateTempSubdirectory("hpd-debug-");

    public void Dispose() => _project.Delete(recursive: true);

    [DebuggerFact("gdb", "gcc")]
    public async Task Gdb_DebugsAProgramItStarts()
    {
        Write("main.c", "#include <stdio.h>\nint main(void) {\n    int value = 40;\n    value += 2;\n    printf(\"%d\\n\", value);\n    return 0;\n}\n");
        Run("gcc", "-g", "-O0", "-o", "main", "main.c");

        await DebugAsync("gdb", new { targetKind = "executable", path = "main" }, "main.c", 5);
    }

    [DebuggerFact("gdb", "gcc")]
    public async Task Gdb_HasTheLimitsOfItsAgent_AlsoOneWithInternet()
    {
        Write("main.c", "#include <stdio.h>\nint main(void) {\n    int value = 40;\n    value += 2;\n    printf(\"%d\\n\", value);\n    return 0;\n}\n");
        Run("gcc", "-g", "-O0", "-o", "main", "main.c");

        await DebugAsync("gdb", new { targetKind = "executable", path = "main" }, "main.c", 5,
            new LocalEnvironment(_project.FullName) { Internet = SandboxInternet.Only("example.com"), AllowEscape = false });
    }

    /// <summary>The debugger attaches to the process that runs the test, which it only sees when both are in one sandbox.</summary>
    [RealAdapterFact("HPD_NETCOREDBG", "HPD_DOTNET")]
    public async Task NetCoreDbg_DebugsATest()
    {
        var fixture = new DirectoryInfo(AppContext.BaseDirectory);
        const string name = "HPD-Agent.Harness.Coding.RealAdapterFixture";
        while (!Directory.Exists(Path.Combine(fixture.FullName, name))) fixture = fixture.Parent!;
        Write("Tests.csproj", File.ReadAllText(Path.Combine(fixture.FullName, name, name + ".csproj"))
            .Replace("<TargetFrameworks>net11.0;net10.0</TargetFrameworks>", "<TargetFramework>net10.0</TargetFramework>", StringComparison.Ordinal));
        Write("SumTests.cs", "public class SumTests\n{\n    [Fact]\n    public void Adds()\n    {\n        var value = 40;\n        value += 2;\n        Assert.Equal(42, value);\n    }\n}\n");
        Run(System.Environment.GetEnvironmentVariable("HPD_DOTNET")!, "build", "--nologo", "-v", "quiet");
        Directory.CreateDirectory(Path.Combine(_project.FullName, "node_modules/.bin"));
        File.CreateSymbolicLink(Path.Combine(_project.FullName, "node_modules/.bin/netcoredbg"), System.Environment.GetEnvironmentVariable("HPD_NETCOREDBG")!);

        await DebugAsync("netcoredbg", new { targetKind = "test", path = "Tests.csproj", projectPath = "Tests.csproj" }, "SumTests.cs", 8,
            new LocalEnvironment(_project.FullName) { AllowEscape = false });
    }

    [RealAdapterFact("HPD_DEBUGPY_PYTHON")]
    public async Task Debugpy_OfTheProjectsVirtualEnvironment_DebugsAProgramWithItsPackages()
    {
        var python = System.Environment.GetEnvironmentVariable("HPD_DEBUGPY_PYTHON")!;
        Run(python, "-m", "venv", "--without-pip", ".venv");
        Run(python, "-c", "import debugpy, os, shutil, glob; " +
            "packages = (glob.glob('.venv/lib/python*/site-packages') + glob.glob('.venv/Lib/site-packages'))[0]; " +
            "shutil.copytree(os.path.dirname(debugpy.__file__), os.path.join(packages, 'debugpy')); " +
            "open(os.path.join(packages, 'only_here.py'), 'w').write('two = 2')");
        Write("main.py", "import only_here\nvalue = 40\nvalue += only_here.two\nprint(value)\n");

        await DebugAsync("debugpy", new { targetKind = "sourceFile", path = "main.py" }, "main.py", 4);
    }

    [ContainerFact("gcc")]
    public async Task Gdb_InAContainer_DebugsAProgram_OrIsRefusedInWordsOnAnOlderLinux()
    {
        Write("main.c", "#include <stdio.h>\nint main(void) {\n    int value = 40;\n    value += 2;\n    printf(\"%d\\n\", value);\n    return 0;\n}\n");
        Run("gcc", "-g", "-O0", "-o", "main", "main.c");
        object target = new { targetKind = "executable", path = "main" };

        if (System.Environment.OSVersion.Version >= new Version(6, 12))
            await DebugAsync("gdb", target, "main.c", 5, Container());
        else
            Assert.Contains("needs Linux 6.12 or later",
                Assert.Single((await RunAsync("gdb", target, "main.c", 5, Container())).Results), StringComparison.Ordinal);
    }

    [ContainerFact]
    public async Task Debugpy_OfTheContainer_DebugsAProgramWithTheProjectsPackages()
    {
        // The project's own Python does not have the package debugpy; the container's does.
        Write(".venv/pyvenv.cfg", "home = /usr/local/bin\ninclude-system-site-packages = false\n");
        Write(".venv/lib/python3.12/site-packages/only_here.py", "two = 2\n");
        Directory.CreateDirectory(Path.Combine(_project.FullName, ".venv/bin"));
        File.CreateSymbolicLink(Path.Combine(_project.FullName, ".venv/bin/python"), "/usr/local/bin/python3.12");
        Write("main.py", "import only_here\nvalue = 40\nvalue += only_here.two\nprint(value)\n");

        await DebugAsync("debugpy", new { targetKind = "sourceFile", path = "main.py" }, "main.py", 4, Container());
    }

    private DockerEnvironment Container() => new(ContainerFactAttribute.Image!, _project.FullName);

    private async Task DebugAsync(string adapter, object target, string source, int line, ProvisionedEnvironment? environment = null)
    {
        var model = await RunAsync(adapter, target, source, line, environment);

        var all = string.Join("\n\n", model.Results);
        Assert.True(model.Stop is not null && model.Stop.Contains("value=42", StringComparison.Ordinal), all);
        Assert.True(model.Finished, all);
    }

    private async Task<Debugging> RunAsync(string adapter, object target, string source, int line, ProvisionedEnvironment? environment)
    {
        var model = new Debugging(new
        {
            action = "launch", target, adapterId = adapter, initialConfiguration = new { sourceBreakpoints = new[] { new { path = source, line } } }
        });
        await using var runtime = await new AgentRuntimeBuilder(ScriptedProvider.Composition(model))
            .WithEventComposition(CodingEventTestCodec.Composition)
            .WithPermissions(AuthorizationMode.Bypass)
            .WithEnvironment(environment ?? new LocalEnvironment(_project.FullName))
            .AddAgent("coder", new AgentConfig { Name = "coder", MaxAgenticIterations = 60 }.WithToolHarness<CodingToolHarness>()
                .WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test"))
            .BuildAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));

        await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, cancellationToken: timeout.Token);
        return model;
    }

    private void Write(string name, string text)
    {
        var path = Path.Combine(_project.FullName, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void Run(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { WorkingDirectory = _project.FullName, RedirectStandardError = true })!;
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, error);
    }

    /// <summary>A model that starts a debugger, waits until it stops, looks, continues, and waits until the program has ended.</summary>
    private sealed class Debugging(object launch) : IChatClient
    {
        private int _calls;
        private string? _tree;
        private bool _continued;

        internal List<string> Results { get; } = [];
        internal string? Stop { get; private set; }
        internal bool Finished { get; private set; }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages,
            ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var last = messages.Last().Contents.OfType<FunctionResultContent>().LastOrDefault();
            if (last is { CallId: var id } && id.StartsWith("debug", StringComparison.Ordinal))
                Results.Add(last.Result?.ToString() ?? "");
            if (options?.Tools?.Any(static tool => tool.Name == "Debug") != true)
            {
                yield return Update($"open-{_calls++}", nameof(CodingToolHarness), new { });
                yield break;
            }

            if (await NextAsync(cancellationToken) is { } request)
                yield return Update($"debug-{_calls++}", "Debug", new { request });
            else
                yield return new() { Contents = [new TextContent("done")], FinishReason = ChatFinishReason.Stop };
        }

        private async Task<object?> NextAsync(CancellationToken cancellationToken)
        {
            if (Results.Count == 0) return launch;
            var result = Results[^1];
            if (_tree is null)
            {
                _tree = Regex.Match(result, "debug_tree_id=\"([^\"]+)\"") is { Success: true } tree ? tree.Groups[1].Value : null;
                return _tree is null ? null : new { action = "inspectStop", debugTreeId = _tree };
            }

            if (_continued)
            {
                Finished = Regex.IsMatch(result, "terminated|exited|terminal", RegexOptions.IgnoreCase);
                if (Finished || Results.Count > 40) return null;
                await Task.Delay(250, cancellationToken);
                return new { action = "getStatus", debugTreeId = _tree };
            }

            if (result.Contains("success=\"true\"", StringComparison.Ordinal))
            {
                Stop = result;
                _continued = true;
                return new { action = "continue", debugTreeId = _tree, threadId = int.Parse(Regex.Match(result, "thread_id=\"(\\d+)\"").Groups[1].Value) };
            }

            if (Results.Count > 40) return null;
            await Task.Delay(250, cancellationToken);
            return new { action = "inspectStop", debugTreeId = _tree };
        }

        private static ChatResponseUpdate Update(string id, string name, object args) => new()
        {
            Contents = [new FunctionCallContent(id, name, JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args)))],
            FinishReason = ChatFinishReason.ToolCalls
        };

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    /// <summary>Needs a Docker engine and HPD_DEBUG_IMAGE: an image with gdb, and with Python 3.12 that has debugpy.</summary>
    private sealed class ContainerFactAttribute : DebuggerFactAttribute
    {
        internal static string? Image => System.Environment.GetEnvironmentVariable("HPD_DEBUG_IMAGE");

        public ContainerFactAttribute(params string[] programs) : base(programs)
        {
            if (string.IsNullOrWhiteSpace(Image) || !File.Exists("/var/run/docker.sock")) Skip = "Needs a Docker engine and HPD_DEBUG_IMAGE.";
            if (programs.Contains("gcc") && !OperatingSystem.IsLinux()) Skip = "The compiler of this machine makes no programs for a container.";
        }
    }

    private class DebuggerFactAttribute : FactAttribute
    {
        public DebuggerFactAttribute(params string[] programs)
        {
            var path = (System.Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator);
            var missing = programs.Where(program => !path.Any(folder => File.Exists(Path.Combine(folder, program)))).ToArray();
            if (missing.Length > 0) Skip = "Not on this machine: " + string.Join(", ", missing);
        }
    }
}
