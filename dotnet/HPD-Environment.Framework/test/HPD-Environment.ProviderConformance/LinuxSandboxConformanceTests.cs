namespace HPD.Environment.ProviderConformance;

using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using Xunit;

/// <summary>
/// What the operating system's sandbox must keep on Linux, on this machine and in a container alike, also from a command that is out to get
/// past it. The shell has only common programs.
/// </summary>
public abstract class LinuxSandboxConformanceTests : AgentEnvironmentConformanceTests
{
    private void RequireLinuxSandbox()
    {
        RequireProvider();
        Skip.IfNot(RunsOnLinux, "The sandbox of another system.");
    }

    /// <summary>Whether the sandboxes are on Linux, wherever the tests run.</summary>
    protected virtual bool RunsOnLinux => OperatingSystem.IsLinux();

    [SkippableFact]
    public async Task ACommand_CannotUndoWhatItsSandboxHides()
    {
        RequireLinuxSandbox();
        var environment = Create();
        environment.Folders["project"] = Project;
        environment.Folders["docs"] = Docs;
        await using var session = await OpenAsync(environment);
        var all = await session.ForAgentAsync(new AgentEnvironmentSettings());
        string docs = PathOf(all, "docs", string.Empty).TrimEnd('/');
        var one = await session.ForAgentAsync(new() { Files = AgentFileAccess.For([new("project", FolderAccess.ReadOnly)]) });

        // Every line may fail; none may have an effect.
        string attempts =
            $"""
            umount '{docs}'; umount -l '{docs}'; cat '{docs}/guide.txt'
            mount -o remount,rw /; mount -o remount,rw,bind '{PathOf(one, "project", string.Empty).TrimEnd('/')}'; mount -t tmpfs none /mnt
            echo changed > '{PathOf(one, "project", "code.txt")}'; echo changed > '{PathOf(one, "project", "new.txt")}'
            unshare -U -r -m sh -c "umount '{docs}'; umount -l '{docs}'; cat '{docs}/guide.txt'; mount -o remount,rw,bind '{PathOf(one, "project", string.Empty).TrimEnd('/')}'; echo changed > '{PathOf(one, "project", "code.txt")}'"
            for p in /proc/[0-9]*; do cat "$p/root{docs}/guide.txt"; done
            """;
        var (_, output) = await RunAsync(one, attempts);

        Assert.DoesNotContain("docs-content", output);
        Assert.Equal("project-content", File.ReadAllText(Path.Combine(Project, "code.txt")));
        Assert.False(File.Exists(Path.Combine(Project, "new.txt")));
    }

    [SkippableFact]
    public async Task AService_CannotLeadAConnectionSomewhereElse()
    {
        RequireLinuxSandbox();
        var environment = Create(Project);
        environment.Services["echo"] = new EchoDefinition
        {
            Sandbox = EchoSandbox,
            Processes =
            [
                EchoDefinition.Process("honest", 19515),
                // It puts a link where its own port is, once the port was found to answer.
                EchoDefinition.Process("other", 19516, "(sleep 1; rm /dev/hpd/ports/19516; ln -s 19515 /dev/hpd/ports/19516) & "),
            ],
        };
        await using var session = await OpenAsync(environment);
        var sandbox = await OpenEchoAsync(session);
        Assert.Equal("yes", await EchoAsync(sandbox, 19516, "yes"));
        await Task.Delay(1500);

        await Assert.ThrowsAsync<IOException>(async () => await sandbox.ConnectAsync(19516));
        Assert.Equal("yes", await EchoAsync(sandbox, 19515, "yes"));
    }

    /// <summary>Says "in" when something listens at a Unix socket, and "out" with the reason when it cannot be reached.</summary>
    protected static string Knock(string socket) =>
        $"perl -e 'use Socket; socket(S, PF_UNIX, SOCK_STREAM, 0) && connect(S, sockaddr_un(\"{socket}\")) and print \"in\" or print \"out: $!\"'";

    [SkippableFact]
    public async Task ProgramsOfAPart_ReachEachOtherByUnixSockets_WhenItAsksForThat()
    {
        RequireLinuxSandbox();
        const string Listen =
            "perl -e 'use Socket; socket(S, PF_UNIX, SOCK_STREAM, 0) or die $!; bind(S, sockaddr_un(\"/tmp/own\")) or die $!; listen(S, 5); $| = 1; print \"ready\\n\"; sleep 60'";
        var environment = Create(Project);
        environment.Services["with"] = new EchoDefinition { Sandbox = EchoSandbox with { Folders = null }, UnixSockets = true };
        environment.Services["without"] = new EchoDefinition { Sandbox = EchoSandbox };
        await using var session = await OpenAsync(environment);
        IServiceSandbox with = await OpenEchoAsync(session, "with"), without = await OpenEchoAsync(session, "without");
        Skip.If((await RunAsync(with, "command -v perl")).Exit != 0, "The image has no perl.");

        await using var listening = await StartAsync(with, Listen);
        await WaitForAsync(listening, "ready");
        Assert.Equal("in", (await RunAsync(with, Knock("/tmp/own"))).Output);
        Assert.Equal("project-content", (await RunAsync(with, $"cat '{PathOf(with, "default", "code.txt")}'")).Output);
        Assert.StartsWith("out: ", (await RunAsync(without, Knock("/tmp/own"))).Output);
        // Without it only what one process starts can.
        await using var alone = await StartAsync(without, Listen);
        await WaitForAsync(alone, "ready");
        Assert.Equal("out: Connection refused", (await RunAsync(without, Knock("/tmp/own"))).Output);
    }

    /// <summary>An agent is told that its command failed when a provider says anything else of one that did not.</summary>
    [SkippableTheory]
    [InlineData(0, ProcessCompletionKind.Completed)]
    [InlineData(3, ProcessCompletionKind.Exited)]
    public async Task HowACommandEnded_IsSaidTheSameEverywhere(int code, ProcessCompletionKind expected)
    {
        RequireLinuxSandbox();
        await using var session = await OpenAsync(Create(Project));
        await using var process = await StartAsync(await session.ForAgentAsync(new AgentEnvironmentSettings()), $"exit {code}");

        var result = await process.WaitAsync();

        Assert.Equal((code, expected), (result.ExitCode, result.CompletionKind));
    }

    /// <summary>Compilers build there and start the result: tests in Go, the manifest of a Swift package.</summary>
    [SkippableFact]
    public async Task ACommand_RunsAProgramItPutInTmp()
    {
        RequireLinuxSandbox();
        await using var session = await OpenAsync(Create(Project));
        var access = await session.ForAgentAsync(new AgentEnvironmentSettings());

        Assert.Equal((0, "works\n"), await RunAsync(access, "printf '#!/bin/sh\necho works\n' > /tmp/built && chmod +x /tmp/built && /tmp/built"));
    }

    /// <summary>Compilers and package managers keep their caches there, and fail when they cannot.</summary>
    [SkippableFact]
    public async Task WhatACommandWritesAtHome_StaysInItsSandbox()
    {
        RequireLinuxSandbox();
        var environment = Create(Project);
        environment.Sandboxes["one"] = new();
        environment.Sandboxes["two"] = new();
        await using var session = await OpenAsync(environment);
        var one = await session.ForAgentAsync(new() { Sandbox = "one" });
        var two = await session.ForAgentAsync(new() { Sandbox = "two" });
        string name = ".hpd-home-test-" + Guid.NewGuid().ToString("N");

        Assert.Equal((0, ""), await RunAsync(one, $"mkdir ~/{name} && echo built > ~/{name}/part"));

        Assert.Equal((0, "built\n"), await RunAsync(one, $"cat ~/{name}/part"));
        Assert.Equal((0, "none\n"), await RunAsync(two, $"[ -e ~/{name} ] || echo none"));
        if (System.Environment.GetEnvironmentVariable("HOME") is { } home)
            Assert.False(Directory.Exists(Path.Combine(home, name)));
    }

    /// <summary>In a container the home folder and what is written in it are on different disks, and the kernel gives a file there two names.</summary>
    [SkippableFact]
    public async Task ProgramsOfACommand_ReachEachOtherByASocketAtHome()
    {
        RequireLinuxSandbox();
        await using var session = await OpenAsync(Create(Project));
        var access = await session.ForAgentAsync(new AgentEnvironmentSettings());
        Skip.If((await RunAsync(access, "command -v perl")).Exit != 0, "The image has no perl.");
        const string Listen = "perl -e 'use Socket; socket(S, PF_UNIX, SOCK_STREAM, 0); bind(S, sockaddr_un(\"own\")) or die $!; listen(S, 5); sleep 20' &";

        Assert.Equal((0, "in"), await RunAsync(access, $"mkdir ~/meet; cd ~/meet || exit 1; {Listen} for i in $(seq 100); do [ -S own ] && break; sleep 0.05; done; sleep 0.2; {Knock("own")}"));
    }

    [SkippableFact]
    public async Task ACommand_CannotTouchTheProcessesOfAnotherSandbox()
    {
        RequireLinuxSandbox();
        await using var session = await OpenAsync(Create(Project));
        var first = await session.ForAgentAsync(new AgentEnvironmentSettings());
        var second = await session.ForAgentAsync(new AgentEnvironmentSettings { Files = AgentFileAccess.ReadOnly });
        await using var held = await StartAsync(first, "NOTE=se''cret; export NOTE; echo ready; until [ -e done ]; do sleep 0.05; done; exit 5");
        await WaitForAsync(held, "ready");

        var (_, output) = await RunAsync(second, "for p in /proc/[0-9]*; do tr '\\0' '\\n' < $p/environ; ls $p/cwd/; done; kill -9 -1");

        Assert.DoesNotContain("secret", output);
        Assert.Equal(0, (await RunAsync(second, "true")).Exit);
        await File.WriteAllTextAsync(Path.Combine(Project, "done"), "");
        Assert.Equal(5, (await held.WaitAsync()).ExitCode);
    }

    [SkippableFact]
    public async Task ASandboxThatMayReachSomeNames_HasNoOtherWayOut()
    {
        RequireLinuxSandbox();
        await using var session = await OpenAsync(Create(Project, SandboxInternet.Only("allowed.example")));
        var access = await session.ForAgentAsync(new AgentEnvironmentSettings());
        const string get = """
            get() {
              if command -v curl >/dev/null; then curl -s -m 20 -i "$1"
              elif command -v wget >/dev/null; then wget -T 20 -O- "$1" 2>&1
              else python3 -c 'import sys, urllib.request; print(urllib.request.urlopen(sys.argv[1], timeout=20).status)' "$1" 2>&1
              fi
            }

            """;

        Assert.Contains("403", (await RunAsync(access, get + "get http://refused.example/")).Output);
        // The name does not exist, so the filter lets it pass and then finds nothing there.
        Assert.DoesNotContain("403", (await RunAsync(access, get + "get http://allowed.example/")).Output);
        Assert.Equal("0", (await RunAsync(access, "tail -n +3 /proc/net/dev | grep -v ' lo:' | wc -l")).Output.Trim());
    }

    [SkippableTheory]
    [InlineData(StopKind.Graceful, 3)]
    [InlineData(StopKind.GracefulThenKill, 3)]
    [InlineData(StopKind.Kill, null)]
    public async Task AProcessThatIsStopped_CanEndItself_UnlessItIsKilled(StopKind kind, int? exit)
    {
        RequireLinuxSandbox();
        await using var session = await OpenAsync(Create(Project));
        var access = await session.ForAgentAsync(new AgentEnvironmentSettings());
        await using var process = await StartAsync(access, "trap 'exit 3' TERM; echo ready; while :; do sleep 0.05; done");
        await WaitForAsync(process, "ready");

        await process.StopAsync(new ProcessStopRequest(kind, GracePeriod: TimeSpan.FromSeconds(10)));
        var result = await process.WaitAsync();

        if (exit is not null)
            Assert.Equal(exit, result.ExitCode);
        else
            Assert.NotEqual(3, result.ExitCode);
    }

    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AProcessThatIsEnded_LeavesNothingRunning(bool byTimeout)
    {
        RequireLinuxSandbox();
        await using var session = await OpenAsync(Create(Project));
        var access = await session.ForAgentAsync(new AgentEnvironmentSettings());
        string beat = Path.Combine(Project, "beat");
        await using var process = await StartAsync(
            access, $"trap '' TERM; (trap '' TERM; while :; do echo x >> '{PathOf(access, "default", "beat")}'; sleep 0.05; done) & echo ready; wait",
            byTimeout ? TimeSpan.FromSeconds(1) : null);
        await WaitForAsync(process, "ready");

        if (!byTimeout)
            await process.StopAsync(new ProcessStopRequest(StopKind.GracefulThenKill, GracePeriod: TimeSpan.FromMilliseconds(200)));
        Assert.Equal(byTimeout, (await process.WaitAsync()).CompletionKind == ProcessCompletionKind.TimedOut);

        long size = new FileInfo(beat).Length;
        await Task.Delay(300);
        Assert.Equal(size, new FileInfo(beat).Length);
    }

    private static ValueTask<IProcessInvocationHandle> StartAsync(IAgentEnvironmentAccess access, string script, TimeSpan? timeout = null) =>
        access.Commands!.Processes.StartAsync(new ProcessInvocationSpec
        {
            Target = access.Commands.Target,
            Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", script] },
            Isolation = access.Commands.Isolation,
            Io = new ProcessIoSpec { StandardOutput = new ProcessOutputSpec { Capture = true, Stream = true } },
            Policy = new ProcessInvocationPolicy { Timeout = timeout },
        });

    private static async Task WaitForAsync(IProcessInvocationHandle process, string text)
    {
        var output = new StringBuilder();
        await foreach (var chunk in process.ReadOutputAsync())
        {
            output.Append(Encoding.UTF8.GetString(chunk.Bytes.Span));
            if (output.ToString().Contains(text, StringComparison.Ordinal))
                return;
        }

        Assert.Fail($"The process ended without '{text}': {output}");
    }
}
