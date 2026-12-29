namespace HPD.Environment.Containers.Docker.Tests;

using HPD.Environment.Contracts;
using HPD.Environment.ProviderConformance;
using HPD.Environment.Runtime;

/// <summary>Needs a real engine and HPD_CONTAINER_IMAGE: any image with a POSIX shell.</summary>
public sealed class DockerEnvironmentTests : AgentEnvironmentConformanceTests
{
    private const string Socket = "/var/run/docker.sock";
    private static readonly string? Image = System.Environment.GetEnvironmentVariable("HPD_CONTAINER_IMAGE");

    protected override void RequireProvider()
    {
        Skip.If(string.IsNullOrWhiteSpace(Image), "Set HPD_CONTAINER_IMAGE to an image with a POSIX shell.");
        Skip.IfNot(File.Exists(Socket), "Needs a Docker engine at " + Socket);
    }

    protected override ProvisionedEnvironment Create(string? folder = null, SandboxInternet? internet = null) =>
        Create(Image, folder, internet);

    private static DockerEnvironment Create(string? image, string? folder, SandboxInternet? internet = null) =>
        new(string.IsNullOrWhiteSpace(image) ? "unused" : image, folder)
        {
            Internet = internet ?? SandboxInternet.Blocked,
            Engine = new DockerContainersProviderOptions { EngineSocketPath = Socket },
        };

    [Fact]
    public void AccessByDomain_IsRefusedWhenItIsDeclared()
    {
        Assert.Throws<AgentEnvironmentException>(() => Create(internet: SandboxInternet.Only("example.com")));
        Assert.Throws<AgentEnvironmentException>(() =>
            Create().Sandboxes["web"] = new SandboxDefinition { Internet = SandboxInternet.Only("example.com") });
    }

    [Fact]
    public void ADesktop_LeavesOutAFolderThatIsCopied_AndCannotNameIt()
    {
        var environment = Create();
        environment.Folders["project"] = new FolderDefinition(Project) { Copy = true };
        environment.Folders["docs"] = Docs;
        environment.Desktops["qa"] = new();
        var facts = Assert.Single(environment.Features[EnvironmentFeatureIds.Desktop]!.Parts).Facts;
        Assert.Equal("docs", facts[EnvironmentFeatureFacts.Folders]);
        Assert.Equal("project", facts[EnvironmentFeatureFacts.FoldersLeftOut]);

        var naming = Create();
        naming.Folders["project"] = new FolderDefinition(Project) { Copy = true };
        naming.Desktops["qa"] = new() { Folders = ["project"] };
        Assert.Contains("'project'", Assert.Throws<AgentEnvironmentException>(() => naming.Features).Message);
        Assert.Throws<AgentEnvironmentException>(() => Create().Desktops["qa"] = new() { ReadablePaths = ["/opt/app"] });
    }

    [SkippableFact]
    public async Task ADesktop_RunsItsAppsWithItsFolders()
    {
        RequireProvider();
        string? image = System.Environment.GetEnvironmentVariable("HPD_DESKTOP_IMAGE");
        Skip.If(string.IsNullOrWhiteSpace(image), "Set HPD_DESKTOP_IMAGE to an image built with Desktop/build-image.sh.");
        var environment = Create(image, Docs);
        environment.Desktops["qa"] = new()
        {
            Screen = new(800, 600),
            Apps =
            [
                new("first", ["/bin/sh", "-c", "xprop -root -f HPD_MARK 8s -set HPD_MARK here; exec sleep 600"]) { StartWithDesktop = true },
                new("second", ["/bin/sh", "-c", "xprop -root HPD_MARK; xwininfo -root; cat /workspace/guide.txt; echo $HOME"]),
            ],
        };
        await using var session = await OpenAsync(environment);
        var desktop = await (await session.ForAgentAsync(new() { Desktop = AgentPartChoice.Named("qa") })).Desktop!.OpenAsync();

        await using var second = await desktop.StartAppAsync("second");
        var output = new System.Text.StringBuilder();
        await foreach (var chunk in second.ReadOutputAsync())
            output.Append(System.Text.Encoding.UTF8.GetString(chunk.Bytes.Span));
        Assert.Contains("here", output.ToString());
        Assert.Contains("Width: 800", output.ToString());
        Assert.Contains("docs-content", output.ToString());
        Assert.Contains(desktop.Home!, output.ToString());
        Assert.Equal(["/workspace"], desktop.Folders);
        Assert.True(desktop.ClientsConfined);
        Assert.True(await desktop.IsRunningAsync());
    }

    [SkippableTheory]
    [InlineData("Xvfb", true)]
    [InlineData("dbus-daemon", true)]
    [InlineData("at-spi-bus-laun", true)]
    [InlineData("at-spi2-registr", false)]
    [InlineData("openbox", false)]
    public async Task ADesktopPartThatCrashes_EndsTheDesktop_WhenItsAppsDoNotSurviveIt(string process, bool ends)
    {
        RequireProvider();
        string? image = System.Environment.GetEnvironmentVariable("HPD_DESKTOP_IMAGE");
        Skip.If(string.IsNullOrWhiteSpace(image), "Set HPD_DESKTOP_IMAGE to an image built with Desktop/build-image.sh.");
        var environment = Create(image, folder: null);
        environment.Desktops["qa"] = new()
        {
            Apps =
            [
                new("crash", ["/bin/sh", "-c",
                    $"for p in /proc/[0-9]*; do if [ \"$(cat $p/comm 2>/dev/null)\" = {process} ]; then kill -9 ${{p#/proc/}} && echo killed; fi; done"]),
            ],
        };
        await using var session = await OpenAsync(environment);
        var access = (await session.ForAgentAsync(new() { Desktop = AgentPartChoice.Named("qa") })).Desktop!;
        var desktop = await access.OpenAsync();

        await using (var crash = await desktop.StartAppAsync("crash"))
        {
            var output = new System.Text.StringBuilder();
            await foreach (var chunk in crash.ReadOutputAsync())
                output.Append(System.Text.Encoding.UTF8.GetString(chunk.Bytes.Span));
            Assert.Contains("killed", output.ToString());
        }

        for (var i = 0; i < (ends ? 100 : 20) && await desktop.IsRunningAsync(); i++)
            await Task.Delay(100);
        Assert.Equal(!ends, await desktop.IsRunningAsync());
        if (!ends)
        {
            Assert.Same(desktop, await access.OpenAsync());
            return;
        }

        var lost = await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await access.OpenAsync());
        Assert.Equal(EnvironmentErrorCodes.Lost, lost.Code);
        var next = await (await session.ForAgentAsync(new() { Desktop = AgentPartChoice.Named("qa") })).Desktop!.OpenAsync();
        Assert.NotSame(desktop, next);
        Assert.True(await next.IsRunningAsync());
    }

    [SkippableFact]
    public async Task AProcessWithLimitsOfItsOwn_IsRefusedByTheContainer()
    {
        RequireProvider();
        // Straight to the provider, without the check that an agent's access adds.
        await using var unit = await new ProvisionedPlace(() => new DockerContainersProviderModule(new DockerContainersProviderOptions { EngineSocketPath = Socket, SandboxImage = Image })).OpenAsync(
            new SandboxSessionRequest
            {
                Isolation = ProcessIsolationPolicy.Default with
                {
                    Mode = ProcessIsolationMode.Isolated,
                    Degradation = ProcessIsolationDegradationPolicy.FailClosed with
                    {
                        Mode = ProcessIsolationDegradationMode.AllowProviderDegraded,
                        AllowDegradedFeatures = [StandardSandboxEnvironmentCapabilities.SymlinkHandling.Value],
                    },
                },
                Workspaces = [SandboxWorkspaceRequest.HostDirectory(Project, executionPath: "/workspace")],
            });
        var sandbox = unit.Sandbox;
        ProcessInvocationSpec Asking(ProcessIsolationPolicy isolation) => new()
        {
            Target = sandbox.Target,
            Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", "true"] },
            Isolation = isolation,
        };

        Assert.Equal(0, (await sandbox.Processes.RunAsync(Asking(sandbox.Isolation))).ExitCode);
        foreach (var isolation in new[]
        {
            sandbox.Isolation with { Network = new NetworkEgressPolicy { Mode = NetworkEgressMode.Unrestricted } },
            sandbox.Isolation with
            {
                Filesystem = new FilesystemAccessPolicy
                {
                    Rules = [new PathAccessRule { Kind = PathAccessRuleKind.DenyWrite, Path = new HostPath("/workspace") }],
                },
            },
        })
        {
            await Assert.ThrowsAsync<SandboxRequestException>(async () => await sandbox.Processes.RunAsync(Asking(isolation)));
        }
    }

    [SkippableFact]
    public async Task ACopiedFolder_IsWrittenBack_AndBelongsToOneUnit()
    {
        RequireProvider();
        var environment = Create();
        environment.Folders["project"] = new FolderDefinition(Project) { Copy = true };
        await using (var session = await OpenAsync(environment))
        {
            var access = await session.ForAgentAsync(new AgentEnvironmentSettings());
            var (exit, output) = await RunAsync(access, $"echo made > '{PathOf(access, "project", "made.txt")}'");
            Assert.True(exit == 0, output);
            Assert.False(File.Exists(Path.Combine(Project, "made.txt")));

            var error = await Assert.ThrowsAsync<AgentEnvironmentException>(async () =>
                await session.ForAgentAsync(new AgentEnvironmentSettings { Files = AgentFileAccess.ReadOnly }));
            Assert.Equal(EnvironmentErrorCodes.LimitNotEnforceable, error.Code);
        }

        Assert.Equal("made\n", File.ReadAllText(Path.Combine(Project, "made.txt")));
    }

    [SkippableTheory]
    [InlineData("kill", false)]
    [InlineData("rm -f", false)]
    [InlineData("kill", true)]
    [InlineData("rm -f", true)]
    public async Task AContainerThatIsGone_IsReplaced_AndTheHostKeepsItsFiles(string how, bool copied)
    {
        RequireProvider();
        var environment = Create();
        environment.Folders["project"] = new FolderDefinition(Project) { Copy = copied };
        await using var session = await OpenAsync(environment);
        var settings = new AgentEnvironmentSettings();
        var first = await session.ForAgentAsync(settings);
        Assert.Equal(0, (await RunAsync(first, "echo x > /tmp/inside.txt")).Exit);
        Assert.Equal(first.Commands!.Target, (await session.ForAgentAsync(settings)).Commands!.Target);

        string container = (await RunAsync(first, "cat /etc/hostname")).Output.Trim();
        await DockerContainersCli.RunAsync(
            environment is DockerEnvironment docker ? docker.Engine : throw new InvalidOperationException(),
            Socket, [.. how.Split(' '), container], TimeSpan.FromSeconds(20), CancellationToken.None);
        var second = await session.ForAgentAsync(settings);

        Assert.NotEqual(first.Commands.Target, second.Commands!.Target);
        Assert.Equal(EnvironmentHealthState.Ready, session.Health.State);
        Assert.Equal("project-content", File.ReadAllText(Path.Combine(Project, "code.txt")));
        var (exit, output) = await RunAsync(second, "cat code.txt; test ! -e /tmp/inside.txt");
        Assert.True(exit == 0, output);
        Assert.Contains("project-content", output, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task ACopiedFolderThatCouldNotBeOpened_IsNotHeld()
    {
        RequireProvider();
        string late = Path.Combine(Root, "late");
        var environment = Create(internet: SandboxInternet.All);
        environment.Folders["late"] = new FolderDefinition(late) { Copy = true };
        await using var session = await OpenAsync(environment);
        await Assert.ThrowsAnyAsync<Exception>(async () => await session.ForAgentAsync(new AgentEnvironmentSettings()));
        Directory.CreateDirectory(late);

        var other = await session.ForAgentAsync(new AgentEnvironmentSettings { Internet = AgentInternetAccess.Blocked });

        Assert.Equal(0, (await RunAsync(other, "true")).Exit);
    }
}
