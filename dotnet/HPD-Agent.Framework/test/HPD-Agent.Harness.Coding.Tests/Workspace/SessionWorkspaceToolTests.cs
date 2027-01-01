namespace HPD.Agent.ToolHarness.Coding.Tests.Workspace;

using HPD.Agent;
using HPD.Agent.Middleware;
using HPD.Environment.HostProcess;
using HPD.Agent.Serialization;
using HPD.Agent.ToolHarness.Coding;
using HPD.Environment.Contracts;
using HPD.Events.Core;
using Microsoft.Extensions.AI;

public sealed class SessionWorkspaceToolTests
{
    [Fact]
    public async Task Windows_coding_tools_share_the_AppContainer_workspace()
    {
        if (!OperatingSystem.IsWindows())
            return;

        var project = Directory.CreateTempSubdirectory("hpd-coding-windows-");
        try
        {
            string input = Path.Combine(project.FullName, "project.txt");
            await File.WriteAllTextAsync(input, "original");
            await using var opened = await OpenAsync(project.FullName);
            var (workspace, execution) = Bindings(await opened.ForAgentAsync(new AgentEnvironmentSettings()));
            var resolver = new HPDOS.ToolHarnesses.Middleware.EnvironmentLanguageServerToolResolver(
                execution, workspace);
            string probe = Path.Combine(project.CreateSubdirectory("bin").FullName, "hpd-language-server-probe.exe");
            File.Copy(Path.Combine(System.Environment.SystemDirectory, "cmd.exe"), probe);
            (await resolver.FindExecutableAsync(Path.GetFileName(probe), project.FullName)).Should().Be(probe);
            (await resolver.FindExecutableAsync("hpd-missing-language-server.exe", project.FullName)).Should().BeNull();
            var context = Context(workspace, execution);
            var tools = CodingHarnessTestFactory.Create();

            var write = await tools.ExecuteCommand(
                new RunCommandOperation("Set-Content -LiteralPath project.txt -Value HPD_LIVE",
                    WorkingDirectory: "@default"), context);
            write.ExitCode.Should().Be(0, "{0}", write);
            (await tools.ReadFile("@default/project.txt", context)).ToString().Should().Contain("HPD_LIVE");
            (await tools.ExecuteCommand(new RunCommandOperation("Get-Content -LiteralPath project.txt",
                WorkingDirectory: "@default"), context)).ToString().Should().Contain("HPD_LIVE");
            (await File.ReadAllTextAsync(input)).Trim().Should().Be("HPD_LIVE");
            var systemCommand = await tools.ExecuteCommand(new RunCommandOperation(
                "cmd /d /c echo HPD_CMD",
                WorkingDirectory: "@default"), context);
            systemCommand.ExitCode.Should().Be(0, "{0}", systemCommand);
            systemCommand.ToString().Should().Contain("HPD_CMD");
        }
        finally
        {
            project.Delete(recursive: true);
        }
    }

    [RequiresBubblewrapFact]
    public async Task File_and_search_tools_use_the_session_workspace_binding()
    {
        if (OperatingSystem.IsWindows())
            return;
        string root = Path.Combine(
            Path.GetTempPath(),
            "hpd-coding-workspace-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var opened = await OpenAsync(root);
            var (workspace, execution) = Bindings(await opened.ForAgentAsync(new AgentEnvironmentSettings()));
            FunctionExecutionContext context = Context(workspace, execution);
            CodingToolHarness tools =
                CodingHarnessTestFactory.Create();

            string write = (await tools.WriteFile(
                "@default/src/hello.txt",
                "hello workspace\n",
                context)).ToString()!;
            write.Should().Contain(
                "path=\"src/hello.txt\"");
            (await File.ReadAllTextAsync(
                Path.Combine(root, "src", "hello.txt")))
                .Should().Be("hello workspace\n");

            string read = (await tools.ReadFile(
                "@default/src/hello.txt",
                context)).ToString()!;
            read.Should().Contain(
                "path=\"src/hello.txt\"");
            read.Should().Contain("1\thello workspace");

            string list = await tools.ListDirectory(
                "@default/src",
                context: context);
            list.Should().Contain("hello.txt");

            string glob = await tools.GlobSearch(
                "**/*.txt",
                "@default",
                context: context);
            glob.Should().Contain("src/hello.txt");

            string grep = await tools.Grep(
                "workspace",
                "@default",
                outputMode: GrepOutputMode.Content,
                context: context);
            grep.Should().Contain(
                "src/hello.txt");
            grep.Should().Contain("hello workspace");

            string created = await tools.EditFile(
                "@default/src/created.txt",
                [
                    new FileEditReplacement(
                        string.Empty,
                        "created by EditFile\n"),
                ],
                context);
            created.Should().NotContain("<error");
            (await File.ReadAllTextAsync(
                Path.Combine(root, "src", "created.txt")))
                .Should().Be("created by EditFile\n");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [RequiresBubblewrapFact]
    public async Task ExecuteCommand_uses_the_same_session_workspace_and_process_binding()
    {
        if (OperatingSystem.IsWindows())
            return;
        string root = Path.Combine(
            Path.GetTempPath(),
            "hpd-coding-command-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(
            Path.Combine(root, "command.txt"),
            "command-content\n");
        try
        {
            await using var opened = await OpenAsync(root);
            var (workspace, execution) = Bindings(await opened.ForAgentAsync(new AgentEnvironmentSettings()));
            FunctionExecutionContext context = Context(workspace, execution);
            CodingToolHarness tools =
                CodingHarnessTestFactory.Create();

            object result = await tools.ExecuteCommand(
                new RunCommandOperation(
                    "cat command.txt",
                    WorkingDirectory:
                        "@default"),
                context);
            result.ToString().Should().Contain(
                "command-content");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [RequiresBubblewrapFact]
    public async Task Programs_are_found_in_the_project_first_also_through_links()
    {
        if (OperatingSystem.IsWindows())
            return;
        string root = Directory.CreateTempSubdirectory("hpd-coding-programs-").FullName;
        try
        {
            string part = Path.Combine(root, "packages", "part's own");
            Link(Path.Combine(part, "node_modules/.bin/hpd-tool"), "../../tool.js");
            await File.WriteAllTextAsync(Path.Combine(part, "tool.js"), "#!/bin/sh\n");
            File.SetUnixFileMode(Path.Combine(part, "tool.js"), UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Link(Path.Combine(root, ".venv/bin/hpd-tool"), "/bin/sh");
            Link(Path.Combine(root, ".venv/bin/ls"), "/bin/sh");
            Link(Path.Combine(root, "bin/hpd-broken"), "/nowhere");
            await File.WriteAllTextAsync(Path.Combine(root, ".venv/pyvenv.cfg"), "home = /usr/bin\n");
            await using var opened = await OpenAsync(root);
            var (workspace, execution) = Bindings(await opened.ForAgentAsync(new AgentEnvironmentSettings()));
            string folder = workspace.WorkingDirectory is { } directory ? workspace.Paths.ToExecutionPath(directory).Value : root;
            string start = folder + "/packages/part's own";

            (await EnvironmentPrograms.FindAsync(execution, workspace, ["hpd-tool"], start, onPath: true, default))
                .Should().Equal(start + "/node_modules/.bin/hpd-tool", folder + "/.venv/bin/hpd-tool");
            (await EnvironmentPrograms.FindAsync(execution, workspace, ["ls"], start, onPath: true, default))
                .Should().HaveCount(2).And.HaveElementAt(0, folder + "/.venv/bin/ls");
            (await EnvironmentPrograms.FindAsync(execution, workspace, ["sh"], start, onPath: false, default)).Should().BeEmpty();
            (await EnvironmentPrograms.FindAsync(execution, workspace, ["hpd-broken", "hpd-missing"], start, onPath: true, default))
                .Should().BeEmpty();
            (await EnvironmentPrograms.FindPythonEnvironmentAsync(execution, workspace, start, default))
                .Should().Be((folder + "/.venv", folder + "/.venv/bin/python"));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }

        static void Link(string path, string target)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.CreateSymbolicLink(path, target);
        }
    }

    [Fact]
    public async Task OnWindows_programs_are_found_on_the_path_also_with_a_space_in_their_name()
    {
        if (!OperatingSystem.IsWindows())
            return;
        string root = Directory.CreateTempSubdirectory("hpd-coding-programs-").FullName;
        string? path = System.Environment.GetEnvironmentVariable("PATH");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "hpd tool.cmd"), "@echo off\r\n");
            System.Environment.SetEnvironmentVariable("PATH", $"{path};{root}");
            await using var opened = await OpenAsync(root);
            var (workspace, execution) = Bindings(await opened.ForAgentAsync(new AgentEnvironmentSettings()));
            string folder = workspace.WorkingDirectory is { } directory ? workspace.Paths.ToExecutionPath(directory).Value : root;

            (await EnvironmentPrograms.FindAsync(execution, workspace, ["hpd tool", "ping"], folder, onPath: true, default))
                .Select(Path.GetFileName).Should().Equal(["hpd tool.cmd", "PING.EXE"], StringComparer.OrdinalIgnoreCase.Equals);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("PATH", path);
            Directory.Delete(root, recursive: true);
        }
    }

    private static ValueTask<IEnvironmentSession> OpenAsync(string folder) =>
        new LocalEnvironment(folder).OpenAsync(new EnvironmentOpenRequest { RuntimeId = "test" });

    private static (RuntimeWorkspaceBinding, RuntimeProcessExecutionBinding) Bindings(IAgentEnvironmentAccess access) => (
        new RuntimeWorkspaceBinding
        {
            Files = access.Files!.Store,
            Paths = access.Files.Paths,
            WorkingDirectory = access.Files.WorkingDirectory,
            Roots = access.Files.Folders,
            Content = access.Files.Content,
        },
        new RuntimeProcessExecutionBinding
        {
            EnvironmentId = "test",
            EnvironmentRevision = 1,
            Platform = access.Commands!.Platform,
            EnforcementLocation = access.Commands.EnforcementLocation,
            ProcessProvider = access.Commands.Processes,
            ExecutionTarget = access.Commands.Target,
            WorkspaceContent = access.Files.Content,
            Isolation = access.Commands.Isolation,
        });

    private static FunctionExecutionContext Context(
        RuntimeWorkspaceBinding workspace, RuntimeProcessExecutionBinding execution)
    {
        var config = new AgentRunConfig
        {
            Context = new AgentContextSettings
            {
                Properties = System.Collections.Immutable.ImmutableDictionary<string, object>.Empty,
            },
        };
        var state = AgentLoopState.InitialSafe(
            [],
            "test-run",
            "test-agent");
        var agentContext = new AgentContext(
            "test-agent",
            state,
            new EventCoordinator(),
            new Session("test-session"),
            new HPD.Agent.Thread("test-session"),
            CancellationToken.None,
            config: new AgentConfig(),
            runtimeOptions: new AgentRuntimeOptions
            {
                EventComposition = AgentEventComposition.Create(
                [
                    CoreAgentEventModule.Fragment,
                    HPD_Agent_Harness_CodingGeneratedAgentEventModule.Fragment,
                ])
            });
        var before = agentContext.AsBeforeFunction(
            null,
            "test-call",
            new Dictionary<string, object?>(),
            config,
            "CodingToolHarness");
        var context = FunctionExecutionContext.CreateChild(
            before,
            new FunctionRequest
            {
                Function = AIFunctionFactory.Create(
                    () => "test",
                    "test"),
                CallId = before.CallId,
                Arguments =
                    new Dictionary<string, object?>(),
                State = state,
                RunConfig = config,
                EventCoordinator =
                    agentContext.EventCoordinator,
            });
        context.RuntimeCapabilities.Set(workspace);
        context.RuntimeCapabilities.Set(execution);
        return context;
    }
}
