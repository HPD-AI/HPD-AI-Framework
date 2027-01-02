namespace HPD.Environment.Containers.Docker.Tests;

using System.Runtime.InteropServices;
using HPD.Environment.Contracts;
using HPD.Environment.ProviderConformance;
using HPD.Environment.Runtime;

/// <summary>Needs a real engine and HPD_CONTAINER_IMAGE: any image with a POSIX shell.</summary>
public sealed class DockerEnvironmentTests : LinuxSandboxConformanceTests
{
    /// <summary>On Windows <c>HPD_CONTAINER_ENGINE_SOCKET</c> names the engine's pipe.</summary>
    private static readonly string Socket = System.Environment.GetEnvironmentVariable("HPD_CONTAINER_ENGINE_SOCKET") is { Length: > 0 } named ? named : "/var/run/docker.sock";
    private static readonly string? Image = System.Environment.GetEnvironmentVariable("HPD_CONTAINER_IMAGE");

    protected override bool RunsOnLinux => true;

    protected override bool OffersPorts => true;

    protected override bool CommandsRunOnWindows => false;

    protected override void RequireProvider()
    {
        Skip.If(string.IsNullOrWhiteSpace(Image), "Set HPD_CONTAINER_IMAGE to an image with a POSIX shell.");
        Skip.IfNot(EngineSocket.Exists(Socket), "Needs a Docker engine at " + Socket);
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
    public async Task WithoutAnEngine_TheRefusalSaysSoOnce()
    {
        string none = Path.Combine(Docs, "none.sock"), cli = Path.Combine(Docs, "guide.txt");
        await using var session = await OpenAsync(new DockerEnvironment("unused") { Engine = new() { DockerCliPath = cli, EngineSocketPath = none } });

        var refused = await Assert.ThrowsAnyAsync<Exception>(async () => await RunAsync(await session.ForAgentAsync(new()), "true"));

        Assert.Equal(2, refused.Message.Split(none).Length);
    }

    /// <summary>A made-up command line answers as Podman's engine does. Everything up to the network works with it.</summary>
    [SkippableFact]
    public async Task WithPodman_ASandboxWithInternet_IsRefusedInWords()
    {
        Skip.If(OperatingSystem.IsWindows(), "The made-up command line is a shell script.");
        string cli = Path.Combine(Docs, "docker"), socket = Path.Combine(Docs, "engine.sock");
        await File.WriteAllTextAsync(socket, "");
        await File.WriteAllTextAsync(cli, """
            #!/bin/sh
            case "$*" in
              *" info "*) echo 'linux ["name=seccomp"]';;
              *" image inspect "*) echo ARCHITECTURE;;
              *" version "*) echo 'Podman Engine Conmon OCI Runtime (crun) Engine ';;
              *" create "*) echo made-up;;
              *" network "*) echo '"" is not supported: invalid network mode' >&2; exit 1;;
            esac
            """.ReplaceLineEndings("\n")
            .Replace("ARCHITECTURE", RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "amd64", StringComparison.Ordinal));
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(cli, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var session = await OpenAsync(new DockerEnvironment("any")
        {
            Internet = SandboxInternet.All, Engine = new() { DockerCliPath = cli, EngineSocketPath = socket },
        });

        var refused = await Assert.ThrowsAnyAsync<Exception>(async () => await RunAsync(await session.ForAgentAsync(new()), "true"));

        Assert.Contains("Podman cannot give a running container a network", refused.Message);
    }

    [SkippableFact]
    public async Task TheEngine_IsFoundWithoutNamingItsSocket()
    {
        RequireProvider();
        await using var session = await OpenAsync(new DockerEnvironment(Image!));

        Assert.Equal((0, "found\n"), await RunAsync(await session.ForAgentAsync(new()), "echo found"));
    }

    [Fact]
    public void WhatADesktopHereCannotHave_IsRefusedWhenItIsDeclared() =>
        Assert.Throws<AgentEnvironmentException>(() => Create().Desktops["qa"] = new() { ReadablePaths = ["/opt/app"] });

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
        var desktop = await (await session.ForAgentAsync(new() { Desktop = AgentDesktopChoice.Named("qa") })).Desktop!.OpenAsync();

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
                // Only what starts with the desktop sees its processes.
                new("killer", ["/bin/sh", "-c", "until [ -e /tmp/crash ]; do sleep 0.1; done; " +
                    // /proc is the container's; the last of these ids is the one in here.
                    $"for p in /proc/[0-9]*; do if [ \"$(cat $p/comm 2>/dev/null)\" = {process} ]; then kill -9 $(sed -n 's/^NSpid:.*[[:space:]]//p' $p/status) && touch /tmp/killed; fi; done"]) { StartWithDesktop = true },
                new("crash", ["/bin/sh", "-c", "touch /tmp/crash; for i in $(seq 100); do if [ -e /tmp/killed ]; then echo killed; exit; fi; sleep 0.1; done"]),
            ],
        };
        await using var session = await OpenAsync(environment);
        var access = (await session.ForAgentAsync(new() { Desktop = AgentDesktopChoice.Named("qa") })).Desktop!;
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
        var next = await (await session.ForAgentAsync(new() { Desktop = AgentDesktopChoice.Named("qa") })).Desktop!.OpenAsync();
        Assert.NotSame(desktop, next);
        Assert.True(await next.IsRunningAsync());
    }

    /// <summary>The provider without the checks that an agent's access adds.</summary>
    private ProvisionedPlace Place() => new(() => new DockerContainersProviderModule(
        new DockerContainersProviderOptions { EngineSocketPath = Socket, SandboxImage = Image }, null, null,
        new SharedSandboxContainerDefinition { Folders = [new(Project, "/workspace", ReadOnly: false, Copied: false)] }));

    private SandboxSessionRequest Asking() => new()
    {
        Isolation = ProcessIsolationPolicy.Default with { Mode = ProcessIsolationMode.Isolated },
        Folders = [SandboxFolderRequest.HostDirectory(Project, executionPath: "/workspace")],
    };

    [SkippableFact]
    public async Task AFolder_IsCopiedIntoOneEnvironmentAtATime()
    {
        RequireProvider();
        ProvisionedEnvironment Copying()
        {
            var environment = Create(folder: null);
            environment.Folders["project"] = new FolderDefinition(Project) { Copy = true };
            return environment;
        }

        await using (var first = await OpenAsync(Copying()))
        {
            var (exit, output) = await RunAsync(await first.ForAgentAsync(new()), "echo first > /workspaces/project/a.txt");
            Assert.True(exit == 0, output);
            await using var second = await OpenAsync(Copying());
            var refused = await Assert.ThrowsAsync<AgentEnvironmentException>(async () => await second.ForAgentAsync(new()));
            Assert.Equal(EnvironmentErrorCodes.FolderInUse, refused.Code);
        }

        await using var next = await OpenAsync(Copying());
        Assert.Equal((0, "first\n"), await RunAsync(await next.ForAgentAsync(new()), "cat /workspaces/project/a.txt"));
    }

    [SkippableFact]
    public async Task Desktops_ShareTheContainer_AndDoNotSeeEachOther()
    {
        RequireProvider();
        string? image = System.Environment.GetEnvironmentVariable("HPD_DESKTOP_IMAGE");
        Skip.If(string.IsNullOrWhiteSpace(image), "Set HPD_DESKTOP_IMAGE to an image built with Desktop/build-image.sh.");
        var environment = Create(image, folder: null, SandboxInternet.All);
        environment.Folders["project"] = new FolderDefinition(Project) { Copy = true };
        foreach (string name in (string[])["one", "two"])
        {
            environment.Desktops[name] = new()
            {
                Apps =
                [
                    new("mark", ["/bin/sh", "-c", $"xprop -root -f HPD_MARK 8s -set HPD_MARK {name}; echo {name} >> /workspaces/project/marks.txt"]),
                    new("look", ["/bin/sh", "-c", "xprop -root HPD_MARK; cat /etc/hostname"]),
                ],
            };
        }

        await using var session = await OpenAsync(environment);
        var one = await (await session.ForAgentAsync(new() { Desktop = AgentDesktopChoice.Named("one") })).Desktop!.OpenAsync();
        var two = await (await session.ForAgentAsync(new() { Desktop = AgentDesktopChoice.Named("two") })).Desktop!.OpenAsync();
        await OutputAsync(one, "mark");
        await OutputAsync(two, "mark");

        var (first, second) = (await OutputAsync(one, "look"), await OutputAsync(two, "look"));
        Assert.Contains("\"one\"", first);
        Assert.Contains("\"two\"", second);
        Assert.Equal(first.TrimEnd().Split('\n')[^1], second.TrimEnd().Split('\n')[^1]);
        var sandbox = await session.ForAgentAsync(new());
        var (exit, output) = await RunAsync(sandbox, "cat /workspaces/project/marks.txt; test ! -e /tmp/.X11-unix");
        Assert.True(exit == 0, output);
        Assert.Equal("one\ntwo\n", output);

        static async Task<string> OutputAsync(IOpenDesktop desktop, string app)
        {
            await using var process = await desktop.StartAppAsync(app);
            var output = new System.Text.StringBuilder();
            await foreach (var chunk in process.ReadOutputAsync())
                output.Append(System.Text.Encoding.UTF8.GetString(chunk.Bytes.Span));
            return output.ToString();
        }
    }

    [SkippableFact]
    public async Task AProcessThatIsNeverReady_FailsTheSandbox_AndLeavesNothingBehind()
    {
        RequireProvider();
        string file = Path.Combine(Project, "ended.txt");
        var place = Place();
        var error = await Assert.ThrowsAsync<SandboxRequestException>(async () => await place.OpenAsync(Asking() with
        {
            Processes =
            [
                new SandboxProcessRequest { Name = "first", Command = ["/bin/sh", "-c", "trap 'echo first >> /workspace/ended.txt; exit' TERM; while :; do sleep 0.1; done"] },
                new SandboxProcessRequest
                {
                    Name = "second", Command = ["/bin/sleep", "600"], ReadinessCommand = ["/bin/false"], ReadinessTimeout = TimeSpan.FromSeconds(1),
                },
            ],
        }));

        Assert.Equal(SandboxErrorCodes.ProcessNotReady, error.Code);
        Assert.Equal("first\n", File.ReadAllText(file));
    }

    [SkippableFact]
    public async Task AProcess_AnswersWhileItRuns()
    {
        RequireProvider();
        await using var unit = await Place().OpenAsync(Asking());
        var sandbox = unit.Sandbox;
        await using var process = await sandbox.Processes.StartAsync(new ProcessInvocationSpec
        {
            Target = sandbox.Target,
            Role = ProcessRole.Sidecar,
            Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", "while read line; do echo \"got:$line\"; done"] },
            Io = new ProcessIoSpec
            {
                StandardInput = new ProcessInputSpec { Kind = ProcessInputKind.Stream },
                StandardOutput = new ProcessOutputSpec { Capture = false, Stream = true },
                StandardError = new ProcessOutputSpec { Capture = false, Stream = true },
            },
            Policy = new ProcessInvocationPolicy { AllowBackground = true, StopOnRunCancellation = false },
            Isolation = sandbox.Isolation,
            ObservationRetention = ObservationRetentionPolicy.None,
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var output = process.ReadOutputAsync(timeout.Token).GetAsyncEnumerator(timeout.Token);
        foreach (string word in (string[])["one", "two"])
        {
            await process.WriteStdinAsync(System.Text.Encoding.UTF8.GetBytes(word + "\n"), timeout.Token);
            var seen = new System.Text.StringBuilder();
            while (!seen.ToString().Contains("got:" + word))
            {
                Assert.True(await output.MoveNextAsync());
                seen.Append(System.Text.Encoding.UTF8.GetString(output.Current.Bytes.Span));
            }
        }

        await process.CloseStdinAsync();
        Assert.Equal(0, (await process.WaitAsync(timeout.Token)).ExitCode);
    }

    [SkippableFact]
    public async Task AProcessThatAsksForOtherLimitsThanItsSandboxHas_IsRefused()
    {
        RequireProvider();
        await using var unit = await Place().OpenAsync(Asking());
        var sandbox = unit.Sandbox;
        ProcessInvocationSpec Process(ProcessIsolationPolicy isolation) => new()
        {
            Target = sandbox.Target,
            Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", "true"] },
            Isolation = isolation,
        };

        Assert.Equal(0, (await sandbox.Processes.RunAsync(Process(sandbox.Isolation))).ExitCode);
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
            await Assert.ThrowsAsync<SandboxRequestException>(async () => await sandbox.Processes.RunAsync(Process(isolation)));
        }
    }

    [SkippableFact]
    public async Task Sandboxes_ShareOneContainer()
    {
        RequireProvider();
        await using var session = await OpenAsync(Create(Project));
        var writer = await session.ForAgentAsync(new AgentEnvironmentSettings());
        var reader = await session.ForAgentAsync(new AgentEnvironmentSettings { Files = AgentFileAccess.ReadOnly });

        Assert.NotEqual(writer.Commands!.Target, reader.Commands!.Target);
        Assert.Equal((await RunAsync(writer, "cat /etc/hostname")).Output, (await RunAsync(reader, "cat /etc/hostname")).Output);
    }

    /// <summary>A path of Windows has a drive, and its text files other line ends.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AFolderWithASpaceInItsPath_HasTheSameBytesOnBothSides(bool copied)
    {
        RequireProvider();
        string folder = Directory.CreateDirectory(Path.Combine(Docs, "my project")).FullName;
        byte[] mixed = "one\r\ntwo\n"u8.ToArray();
        await File.WriteAllBytesAsync(Path.Combine(folder, "mixed.txt"), mixed);
        var environment = Create();
        environment.Folders["work"] = new(folder) { Copy = copied };
        await using (var session = await OpenAsync(environment))
        {
            var agent = await session.ForAgentAsync(new());
            // On Linux what the container makes is its own user's, and the test has to remove it.
            Assert.Equal((0, "9\n"), await RunAsync(agent, "cd /workspaces/work && wc -c < mixed.txt | tr -d ' ' && cp mixed.txt back.txt && mkdir -p deep/er && printf 'x' > deep/er/f && chmod -R a+rwX deep"));
        }

        Assert.Equal(mixed, await File.ReadAllBytesAsync(Path.Combine(folder, "mixed.txt")));
        Assert.Equal(mixed, await File.ReadAllBytesAsync(Path.Combine(folder, "back.txt")));
        Assert.Equal("x", await File.ReadAllTextAsync(Path.Combine(folder, "deep", "er", "f")));
    }

    [SkippableFact]
    public async Task ACopiedFolder_IsSharedByTheSandboxes_AndWrittenBackAtTheEnd()
    {
        RequireProvider();
        Directory.CreateDirectory(Path.Combine(Project, "kept"));
        string locked = Path.Combine(Project, "kept", "locked.txt");
        File.WriteAllText(locked, "same");
        File.SetAttributes(locked, FileAttributes.ReadOnly);
        var environment = Create();
        environment.Folders["project"] = new FolderDefinition(Project) { Copy = true };
        await using (var session = await OpenAsync(environment))
        {
            var writer = await session.ForAgentAsync(new AgentEnvironmentSettings());
            var reader = await session.ForAgentAsync(new AgentEnvironmentSettings { Files = AgentFileAccess.ReadOnly });
            var (exit, output) = await RunAsync(writer, $"cd '{PathOf(writer, "project", "")}' && echo made > made.txt && echo x > run.sh && chmod 750 run.sh && mkfifo pipe");
            Assert.True(exit == 0, output);

            Assert.Equal("made\n", (await RunAsync(reader, $"cat '{PathOf(reader, "project", "made.txt")}'")).Output);
            Assert.NotEqual(0, (await RunAsync(reader, $"echo more >> '{PathOf(reader, "project", "made.txt")}'")).Exit);
            Assert.Equal("made\n", (await reader.Files!.Store.ReadTextAsync(new EnvironmentPath(new EnvironmentFolderId("project"), "made.txt"), new EnvironmentTextReadOptions())).Content);
            Assert.False(File.Exists(Path.Combine(Project, "made.txt")));

            var error = await Assert.ThrowsAsync<AggregateException>(async () => await session.DisposeAsync());
            Assert.Contains("pipe (not a file)", error.ToString());
        }

        Assert.Equal("made\n", File.ReadAllText(Path.Combine(Project, "made.txt")));
        Assert.Equal("same", File.ReadAllText(locked));
        Assert.True(File.GetAttributes(locked).HasFlag(FileAttributes.ReadOnly));
        // Windows deletes no file that is read-only.
        File.SetAttributes(locked, FileAttributes.Normal);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute | UnixFileMode.GroupRead | UnixFileMode.GroupExecute,
                File.GetUnixFileMode(Path.Combine(Project, "run.sh")));
    }

    [SkippableFact]
    public async Task ARootImage_CanWriteFilesOfAnotherUser()
    {
        RequireProvider();
        Skip.IfNot(System.Environment.IsPrivilegedProcess && OperatingSystem.IsLinux(), "Only root can give a file away.");
        string file = Path.Combine(Project, "code.txt");
        using (var chown = System.Diagnostics.Process.Start("chown", ["4321:4321", file]))
            await chown.WaitForExitAsync();
        File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        await using var session = await OpenAsync(Create(Project));

        var (exit, output) = await RunAsync(await session.ForAgentAsync(new AgentEnvironmentSettings()), "echo changed > code.txt && stat -c %u code.txt");

        Assert.True(exit == 0, output);
        Assert.Equal("4321", output.Trim());
        Assert.Equal("changed\n", File.ReadAllText(file));
    }

    /// <summary>On an ordinary engine the container's root is the machine's, and what it made in a project only root could delete.</summary>
    [SkippableFact]
    public async Task WhatACommandMakes_BelongsToTheOwnerOfTheProject()
    {
        RequireProvider();
        Skip.IfNot(System.Environment.IsPrivilegedProcess && OperatingSystem.IsLinux(), "Only root can give a folder away.");
        string closed = Directory.CreateDirectory(Path.Combine(Project, "of-root")).FullName;
        File.WriteAllText(Path.Combine(closed, "note.txt"), "seen");
        File.SetUnixFileMode(closed, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string other = Path.Combine(Project, "of-another.txt");
        File.WriteAllText(other, "");
        await HostAsync($"chown 1234:2345 '{Project}' '{Project}/code.txt' && chown 4321:4321 '{other}' && chmod 600 '{other}'");
        await using (var session = await OpenAsync(Create(Project)))
        {
            var agent = await session.ForAgentAsync(new AgentEnvironmentSettings());
            var (exit, output) = await RunAsync(agent,
                "set -e; id -u; id -g; mkdir -p deep/er; echo x > deep/er/made.txt; echo more >> code.txt; echo more >> of-another.txt; cat of-root/note.txt; echo; " +
                "stat -c %u:%g . deep/er/made.txt of-root of-another.txt; ls /root > /dev/null; echo x > ~/mine; cat ~/mine; echo x > /tmp/t; chown 77 deep/er");
            Assert.True(exit == 0, output);
            Assert.Equal("0 0 seen 0:0 0:0 1234:2345 4321:4321 x", string.Join(' ', output.Split('\n', StringSplitOptions.RemoveEmptyEntries)));
            // The next command has the home folder of the one before it, and its rights.
            (exit, output) = await RunAsync(agent, "cat ~/mine && echo again >> ~/mine && echo y >> deep/er/made.txt");
            Assert.True(exit == 0, output);
        }

        Assert.Equal("1234:2345 77:2345 1234:2345 1234:2345 0:0 4321:4321",
            await HostAsync($"cd '{Project}' && stat -c %u:%g deep deep/er deep/er/made.txt code.txt of-root of-another.txt | tr '\\n' ' '"));

        static async Task<string> HostAsync(string line)
        {
            using var shell = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh", ["-c", line]) { RedirectStandardOutput = true })!;
            string said = (await shell.StandardOutput.ReadToEndAsync()).Trim();
            await shell.WaitForExitAsync();
            Assert.Equal(0, shell.ExitCode);
            return said;
        }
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

        var otherSettings = new AgentEnvironmentSettings { Files = AgentFileAccess.ReadOnly };
        var other = await session.ForAgentAsync(otherSettings);

        string container = (await RunAsync(first, "cat /etc/hostname")).Output.Trim();
        await DockerContainersCli.RunAsync(
            environment is DockerEnvironment docker ? docker.Engine : throw new InvalidOperationException(),
            Socket, [.. how.Split(' '), container], TimeSpan.FromSeconds(20), CancellationToken.None);
        var second = await session.ForAgentAsync(settings);

        Assert.NotEqual(first.Commands.Target, second.Commands!.Target);
        // It took every sandbox with it.
        Assert.NotEqual(other.Commands!.Target, (await session.ForAgentAsync(otherSettings)).Commands!.Target);
        Assert.Equal(EnvironmentHealthState.Ready, session.Health.State);
        Assert.Equal("project-content", File.ReadAllText(Path.Combine(Project, "code.txt")));
        var (exit, output) = await RunAsync(second, "cat code.txt; test ! -e /tmp/inside.txt");
        Assert.True(exit == 0, output);
        Assert.Contains("project-content", output, StringComparison.Ordinal);
    }

    [SkippableFact]
    public async Task AContainerThatCouldNotStart_IsTriedAgain()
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

    [SkippableFact]
    public async Task TheContainer_HasANetwork_OnlyOnceASandboxMayUseIt()
    {
        RequireProvider();
        await using var session = await OpenAsync(Create(Project));
        var blocked = await session.ForAgentAsync(new AgentEnvironmentSettings());
        string container = (await RunAsync(blocked, "cat /etc/hostname")).Output.Trim();
        Assert.DoesNotContain("eth0", await InContainerAsync("/proc/net/route"));

        await ((IEnvironmentManager)session).CreateAsync("online", new SandboxDefinition { Internet = SandboxInternet.All });
        var online = await session.ForAgentAsync(new AgentEnvironmentSettings { Sandbox = "online" });

        Assert.Contains("eth0", (await RunAsync(online, "cat /proc/net/route")).Output);
        Assert.Contains("nameserver", (await RunAsync(online, "cat /etc/resolv.conf")).Output);
        Assert.DoesNotContain("eth0", (await RunAsync(blocked, "cat /proc/net/route")).Output);
        // It is the same container, so what ran in it went on.
        Assert.Equal(blocked.Commands!.Target, (await session.ForAgentAsync(new AgentEnvironmentSettings())).Commands!.Target);
        Assert.Equal(container, (await RunAsync(online, "cat /etc/hostname")).Output.Trim());

        ValueTask<string> InContainerAsync(string file) => DockerContainersCli.RunAsync(
            new DockerContainersProviderOptions(), Socket, ["exec", container, "cat", file], TimeSpan.FromSeconds(20), CancellationToken.None);
    }
}
