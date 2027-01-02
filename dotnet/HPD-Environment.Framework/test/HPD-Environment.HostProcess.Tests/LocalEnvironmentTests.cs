namespace HPD.Environment.HostProcess.Tests;

using HPD.Environment.Contracts;
using HPD.Environment.ProviderConformance;
using HPD.Environment.Runtime;

public sealed class LocalEnvironmentTests : LinuxSandboxConformanceTests
{
    protected override void RequireProvider()
    {
        Skip.If(OperatingSystem.IsWindows(), "The shared tests use a POSIX shell.");
        RequireSandbox();
    }

    protected override void RequireSandbox() =>
        Skip.If(OperatingSystem.IsLinux() && !File.Exists("/usr/bin/bwrap"), "Needs bubblewrap.");

    protected override ProvisionedEnvironment Create(string? folder = null, SandboxInternet? internet = null) =>
        new LocalEnvironment(folder) { Internet = internet ?? SandboxInternet.Blocked, AllowEscape = false };

    [SkippableFact]
    public async Task APartWithUnixSockets_CannotReachThoseOfTheMachine_AndIsRefusedWhereItCould()
    {
        RequireProvider();
        string path = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), $".hpd-{Guid.NewGuid():N}");
        using var machine = new System.Net.Sockets.Socket(
            System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        machine.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
        machine.Listen();
        try
        {
            var environment = Create(Project);
            environment.Services["safe"] = new EchoDefinition { Sandbox = EchoSandbox, UnixSockets = true };
            environment.Services["all"] = new EchoDefinition { Sandbox = new() { Folders = [], Internet = SandboxInternet.All }, UnixSockets = true };
            await using var session = await OpenAsync(environment);

            Assert.Equal(EnvironmentErrorCodes.FeatureMissing,
                (await Assert.ThrowsAsync<AgentEnvironmentException>(() => OpenEchoAsync(session, "all"))).Code);
            if (!OperatingSystem.IsLinux())
            {
                Assert.Equal(EnvironmentErrorCodes.FeatureMissing,
                    (await Assert.ThrowsAsync<AgentEnvironmentException>(() => OpenEchoAsync(session, "safe"))).Code);
                return;
            }

            Assert.Equal("out: No such file or directory", (await RunAsync(await OpenEchoAsync(session, "safe"), Knock(path))).Output);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("JAVA_HOME=/opt/java")]
    [InlineData("JAVA_*")]
    public void AVariableIsGivenByItsName(string name) =>
        Assert.Throws<ArgumentException>(() => new LocalEnvironment(Project) { Variables = { name } });

    [SkippableFact]
    public async Task OnlyTheVariablesItNames_ReachWhatRunsInIt()
    {
        RequireProvider();
        string secret = $"HPD_SECRET_{Guid.NewGuid():N}", named = $"HPD_NAMED_{Guid.NewGuid():N}";
        System.Environment.SetEnvironmentVariable(secret, "key");
        System.Environment.SetEnvironmentVariable(named, "given");
        string show = OperatingSystem.IsWindows() ? $"\"$env:{named} [$env:{secret}]\"" : $"echo \"${named} [${secret}]\"";
        try
        {
            var environment = new LocalEnvironment(Project) { Variables = { named } };
            await using var session = await OpenAsync(environment);
            var commands = (await session.ForAgentAsync(new())).Commands!;

            // Also for a command that was allowed to run without the sandbox.
            foreach (var isolation in new[] { commands.Isolation, commands.Isolation with { Mode = ProcessIsolationMode.Disabled } })
            {
                var result = await commands.Processes.RunAsync(new ProcessInvocationSpec
                {
                    Target = commands.Target,
                    Command = new ProcessCommandSpec
                    {
                        FileName = OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh",
                        Arguments = OperatingSystem.IsWindows() ? ["-NoProfile", "-NonInteractive", "-Command", show] : ["-c", show],
                    },
                    Isolation = isolation,
                });
                Assert.Equal("given []", System.Text.Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span).Trim());
            }
            Assert.Throws<InvalidOperationException>(() => environment.Variables.Add(secret));
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(secret, null);
            System.Environment.SetEnvironmentVariable(named, null);
        }
    }

    [SkippableFact]
    public async Task OnWindows_PowerShellFindsItsOwnCommands_AndStartsInTheFolder()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "PowerShell is for Windows.");
        await using var session = await OpenAsync(Create(Project));
        var commands = (await session.ForAgentAsync(new())).Commands!;
        var result = await commands.Processes.RunAsync(new ProcessInvocationSpec
        {
            Target = commands.Target,
            Command = new ProcessCommandSpec
            {
                FileName = "powershell.exe",
                Arguments = ["-NoProfile", "-NonInteractive", "-Command", "Get-ChildItem -Name; Get-Content code.txt; ConvertTo-Json 5"],
            },
            Isolation = commands.Isolation,
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal(["code.txt", "project-content", "5"], System.Text.Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span)
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
    }

    /// <summary>It would wait for it, or take what the user types into the application.</summary>
    [SkippableFact]
    public async Task ACommandWithoutInput_DoesNotHaveTheApplications()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "It is seen in /proc.");
        RequireProvider();
        await using var session = await OpenAsync(Create(Project));

        var (_, input) = await RunAsync(await session.ForAgentAsync(new AgentEnvironmentSettings()), "readlink /proc/self/fd/0; cat");

        Assert.NotEqual(File.ResolveLinkTarget("/proc/self/fd/0", returnFinalTarget: false)!.Name, Path.GetFileName(input.Trim()));
    }

    [SkippableTheory]
    [InlineData("hpd greet.cmd")]
    [InlineData("hpd-greet.bat")]
    public async Task OnWindows_ABatchFile_RunsInTheSandbox(string name)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Batch files are for Windows.");
        string file = Path.Combine(Project, name);
        File.WriteAllText(file, "@echo off\r\necho [%~1][%~2]\r\n");
        await using var session = await OpenAsync(Create(Project));
        var commands = (await session.ForAgentAsync(new())).Commands!;

        var result = await StartAsync("two words", "three");

        Assert.Equal("[two words][three]", System.Text.Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span).Trim());
        result = await StartAsync("a=b;c", "!PATH!");
        Assert.Equal("[a=b;c][!PATH!]", System.Text.Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span).Trim());
        // cmd.exe would take what follows for a command of its own.
        result = await StartAsync("one&whoami");
        Assert.Equal(ProcessCompletionKind.FailedToStart, result.CompletionKind);
        Assert.Contains("batch file", Assert.Single(result.Diagnostics).Message, StringComparison.Ordinal);

        Task<ProcessInvocationResult> StartAsync(params string[] arguments) => commands.Processes.RunAsync(new ProcessInvocationSpec
        {
            Target = commands.Target,
            Command = new ProcessCommandSpec { FileName = file, Arguments = arguments },
            Isolation = commands.Isolation,
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(60));
    }

    [SkippableFact]
    public async Task OnWindows_ACompanionCanBeABatchFile_AndHasItsOwnVariables()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Batch files are for Windows.");
        string? path = System.Environment.GetEnvironmentVariable("PATH");
        File.WriteAllText(Path.Combine(Project, "hpd-greet.cmd"), "@echo %1 %TOKEN% [%HPD_TEST_KEY%]\r\n");
        System.Environment.SetEnvironmentVariable("PATH", $"{path};{Project}");
        System.Environment.SetEnvironmentVariable("HPD_TEST_KEY", "of-the-application");
        try
        {
            await using var session = await OpenAsync(Create(Project));
            await using var companion = await ((IAgentCompanionHost)session).StartCompanionAsync(new(), new()
            {
                Name = "greeter", Command = ["hpd-greet", "hello"], Environment = new Dictionary<string, string> { ["TOKEN"] = "own" },
            });
            using var output = new StreamReader(companion.Pipe);
            Assert.Equal("hello own []", await output.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)));
        }
        finally
        {
            System.Environment.SetEnvironmentVariable("PATH", path);
            System.Environment.SetEnvironmentVariable("HPD_TEST_KEY", null);
        }
    }

    [SkippableTheory]
    [InlineData("*")]
    [InlineData("org.*")]
    [InlineData("org.example.*")]
    [InlineData("com.apple.windowserver.active")]
    [InlineData("org.example.App\") (global-name-prefix \"")]
    public async Task ANameThatIsNotOnesOwn_IsRefused(string name)
    {
        RequireSandbox();
        var environment = Create(Project);
        environment.Services["echo"] = new EchoDefinition { Sandbox = EchoSandbox, OwnMachNames = [name] };
        await using var session = await OpenAsync(environment);

        Assert.Equal(SandboxErrorCodes.RequestInvalid,
            (await Assert.ThrowsAsync<SandboxRequestException>(() => OpenEchoAsync(session))).Code);
    }

    [SkippableFact]
    public async Task OnMacOS_AProgramCanOfferAService_OnlyUnderTheNamesOfItsPart()
    {
        Skip.IfNot(OperatingSystem.IsMacOS() && File.Exists("/usr/bin/cc"), "The name service of macOS, and a compiler for a program that uses it.");
        string source = Path.Combine(Project, "register.c"), program = Path.Combine(Project, "register");
        // It takes a name and then looks it up, as two programs of one browser do.
        await File.WriteAllTextAsync(source, """
            #include <mach/mach.h>
            #include <servers/bootstrap.h>
            #include <stdio.h>
            int main(int argc, char **argv) {
                mach_port_t offered, found;
                if (bootstrap_check_in(bootstrap_port, argv[1], &offered) != KERN_SUCCESS) { puts("refused"); return 0; }
                puts(bootstrap_look_up(bootstrap_port, argv[1], &found) == KERN_SUCCESS ? "works" : "not found");
                return 0;
            }
            """);
        using (var compiler = System.Diagnostics.Process.Start("/usr/bin/cc", ["-o", program, source]))
        {
            await compiler.WaitForExitAsync();
            Assert.Equal(0, compiler.ExitCode);
        }

        string mine = $"org.example.Test{System.Environment.ProcessId}.Rendezvous";
        var environment = Create(Project);
        environment.Services["named"] = new EchoDefinition { Sandbox = EchoSandbox, OwnMachNames = [$"{mine}.*"] };
        environment.Services["plain"] = new EchoDefinition { Sandbox = EchoSandbox };
        await using var session = await OpenAsync(environment);
        IServiceSandbox named = await OpenEchoAsync(session, "named"), plain = await OpenEchoAsync(session, "plain");

        Assert.Equal("works", (await RunProgramAsync(named, program, [$"{mine}.1"])).Output);
        Assert.Equal("refused", (await RunProgramAsync(named, program, ["org.example.Another.1"])).Output);
        Assert.Equal("refused", (await RunProgramAsync(plain, program, [$"{mine}.2"])).Output);
    }

    private static readonly string Curl = Path.Combine(System.Environment.SystemDirectory, "curl.exe");

    /// <summary>The exit code and the output of a program in a sandbox, without a shell.</summary>
    private static async Task<(int? Exit, string Output)> RunProgramAsync(
        IAgentEnvironmentAccess access, string program, string[] arguments, ProcessIsolationPolicy? isolation = null)
    {
        var commands = access.Commands!;
        var result = await commands.Processes.RunAsync(new ProcessInvocationSpec
        {
            Target = commands.Target,
            Command = new ProcessCommandSpec { FileName = program, Arguments = arguments },
            Policy = new ProcessInvocationPolicy { Timeout = TimeSpan.FromSeconds(60) },
            Isolation = isolation ?? commands.Isolation,
        });
        return (result.ExitCode, System.Text.Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span).Trim());
    }

    [SkippableFact]
    public async Task OnWindows_ASandboxThatMayReachSomeNames_HasNoOtherWayOut_AndSharesItWithNobody()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The way out of an AppContainer.");
        var environment = Create(Project, SandboxInternet.Only("allowed.example"));
        environment.Sandboxes["closed"] = new() { Internet = SandboxInternet.Blocked };
        await using var session = await OpenAsync(environment);
        var open = await session.ForAgentAsync(new AgentEnvironmentSettings());
        var closed = await session.ForAgentAsync(new AgentEnvironmentSettings { Sandbox = "closed" });
        string[] status = ["-s", "-m", "20", "-o", "NUL", "-w", "%{http_code}"];

        Assert.Equal("403", (await RunProgramAsync(open, Curl, [.. status, "http://refused.example/"])).Output);
        // The name does not exist, so the filter lets it pass and then finds nothing there.
        Assert.StartsWith("5", (await RunProgramAsync(open, Curl, [.. status, "http://allowed.example/"])).Output);
        Assert.Equal("000", (await RunProgramAsync(open, Curl, [.. status, "--noproxy", "*", "http://1.1.1.1/"])).Output);

        string wayOut = (await RunProgramAsync(open, "cmd.exe", ["/d", "/c", "echo %HTTP_PROXY%"])).Output;
        Assert.StartsWith("http://127.0.0.1:", wayOut);
        Assert.Equal("%HTTP_PROXY%", (await RunProgramAsync(closed, "cmd.exe", ["/d", "/c", "echo %HTTP_PROXY%"])).Output);
        string[] knock = [.. status, "--proxy", wayOut, "http://refused.example/"];
        Assert.Equal("403", (await RunProgramAsync(open, Curl, knock)).Output);
        Assert.Equal("000", (await RunProgramAsync(closed, Curl, knock)).Output);
    }

    [SkippableFact]
    public async Task OnWindows_AProgramThatAskedForNoInternet_CannotUseTheWayOutOfItsSandbox()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The way out of an AppContainer.");
        await using var session = await OpenAsync(new LocalEnvironment(Project) { Internet = SandboxInternet.Only("allowed.example") });
        var access = await session.ForAgentAsync(new AgentEnvironmentSettings());
        string wayOut = (await RunProgramAsync(access, "cmd.exe", ["/d", "/c", "echo %HTTP_PROXY%"])).Output;
        string[] knock = ["-s", "-m", "20", "-o", "NUL", "-w", "%{http_code}", "--proxy", wayOut, "http://refused.example/"];

        Assert.Equal("403", (await RunProgramAsync(access, Curl, knock)).Output);
        var none = access.Commands!.Isolation with { Network = NetworkEgressPolicy.Blocked };
        Assert.Equal("000", (await RunProgramAsync(access, Curl, knock, none)).Output);
    }

    [SkippableFact]
    public async Task OnWindows_AProgramRunsByName_AndNobodyInASandboxCanChangeIt()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The others have a POSIX shell, and the shared tests.");
        string tools = Directory.CreateDirectory(Path.Combine(Root, "tools")).FullName;
        string bin = Directory.CreateDirectory(Path.Combine(Root, "company", "bin")).FullName;
        string greet = Path.Combine(tools, "greet-1.cmd"), start = Path.Combine(bin, "company-start.cmd"), own = Path.Combine(tools, "own.cmd");
        File.WriteAllText(greet, "@echo hello %1\r\n");
        File.WriteAllText(own, "@echo own-hostname\r\n");
        File.WriteAllText(start, "@type \"%~dp0..\\data.txt\"\r\n");
        File.WriteAllText(Path.Combine(Root, "company", "data.txt"), "company-data");
        var environment = Create(Project);
        environment.Programs["greet"] = greet;
        environment.Programs["hostname"] = own;
        environment.Programs["company"] = new ProgramDefinition(Path.Combine(Root, "company")) { Commands = ["bin/company-start.cmd"] };
        environment.Sandboxes["narrow"] = new() { Programs = ["greet"] };
        await using var session = await OpenAsync(environment);
        var access = await session.ForAgentAsync(new AgentEnvironmentSettings());
        var narrow = await session.ForAgentAsync(new AgentEnvironmentSettings { Sandbox = "narrow" });

        Assert.Equal((0, "hello you"), await ShellAsync(access, "greet you"));
        Assert.Equal((0, "company-data"), await ShellAsync(access, "company-start"));
        // One of the system's own names, which the environment's program goes before.
        Assert.Equal((0, "own-hostname"), await ShellAsync(access, "hostname"));
        Assert.Equal((0, "hello you"), await ShellAsync(narrow, "greet you"));
        Assert.NotEqual(0, (await ShellAsync(narrow, "company-start")).Exit);
        // It finds each where the shell does, and cannot write there.
        File.WriteAllText(Path.Combine(Project, "change.cmd"), "@for %%i in (%1) do @(echo changed> \"%%~$PATH:i\") 2>nul || echo refused\r\n");
        Assert.Equal((0, "refused"), await ShellAsync(access, "change.cmd greet.cmd"));
        Assert.Equal((0, "refused"), await ShellAsync(access, "change.cmd company-start.cmd"));
        Assert.Equal((0, "hello you"), await ShellAsync(access, "greet you"));
        Assert.DoesNotContain("changed", File.ReadAllText(start));
        if (environment.Features[EnvironmentFeatureIds.Programs]!.Parts.Any(static part => part.Name == "rg"))
            Assert.StartsWith("ripgrep ", (await RunProgramAsync(access, "rg", ["--version"])).Output);

        static Task<(int? Exit, string Output)> ShellAsync(IAgentEnvironmentAccess access, string line) =>
            RunProgramAsync(access, "cmd.exe", ["/d", "/c", line]);
    }

    [SkippableFact]
    public void OnWindows_AProgramInAFolderOfTheAgents_IsRefused_BecauseNothingWouldProtectIt()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Elsewhere a rule protects it.");
        string tool = Path.Combine(Project, "tool.cmd");
        File.WriteAllText(tool, "@echo hello\r\n");
        var environment = Create(Project);
        environment.Programs["tool"] = tool;

        Assert.Equal(EnvironmentErrorCodes.LimitNotEnforceable, Assert.Throws<AgentEnvironmentException>(() => _ = environment.Features).Code);
    }

    [Fact]
    public void WhatThisMachineCannotDo_IsRefusedWhenItIsDeclared()
    {
        var environment = new LocalEnvironment();

        Assert.Throws<AgentEnvironmentException>(() => environment.Folders["copied"] = new FolderDefinition(Project) { Copy = true });
        Assert.True(environment.Features.Has(EnvironmentFeatureIds.Escape));
    }
}
