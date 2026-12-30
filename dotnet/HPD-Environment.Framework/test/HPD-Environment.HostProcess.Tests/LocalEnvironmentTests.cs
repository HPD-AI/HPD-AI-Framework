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
            environment.Parts["safe"] = new EchoDefinition { Sandbox = EchoSandbox, UnixSockets = true };
            environment.Parts["all"] = new EchoDefinition { Sandbox = new() { Folders = [], Internet = SandboxInternet.All }, UnixSockets = true };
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
        environment.Parts["echo"] = new EchoDefinition { Sandbox = EchoSandbox, OwnMachNames = [name] };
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
        environment.Parts["named"] = new EchoDefinition { Sandbox = EchoSandbox, OwnMachNames = [$"{mine}.*"] };
        environment.Parts["plain"] = new EchoDefinition { Sandbox = EchoSandbox };
        await using var session = await OpenAsync(environment);
        IEnvironmentPartSandbox named = await OpenEchoAsync(session, "named"), plain = await OpenEchoAsync(session, "plain");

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

    [Fact]
    public void WhatThisMachineCannotDo_IsRefusedWhenItIsDeclared()
    {
        var environment = new LocalEnvironment();

        Assert.Throws<AgentEnvironmentException>(() => environment.Folders["copied"] = new FolderDefinition(Project) { Copy = true });
        Assert.True(environment.Features.Has(EnvironmentFeatureIds.Escape));
    }
}
