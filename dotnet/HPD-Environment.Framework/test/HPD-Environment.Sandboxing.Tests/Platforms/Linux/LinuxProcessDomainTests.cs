namespace HPD.Environment.Sandboxing.Tests.Platforms.Linux;

using System.Diagnostics;
using System.Globalization;
using FluentAssertions;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing.Platforms.Linux;

/// <summary>Sandboxes as a container has them, which share its process ids. They need no container to be tried.</summary>
public sealed class LinuxProcessDomainTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    private readonly string _directory = Directory.CreateTempSubdirectory("hpd-domain-test-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    [SkippableFact]
    public async Task ACommandFindsItselfInProc()
    {
        await using var sandboxes = Sandboxes();
        using var command = await StartAsync(sandboxes, "one", "read -r id rest </proc/self/stat; [ \"$id\" = \"$$\" ] && echo same");

        (await command.Output).Should().Be("same\n");
    }

    [SkippableFact]
    public async Task ACommandTracesItsOwnProcessesAndNoOthers()
    {
        await using var sandboxes = Sandboxes();
        string attack = await CompileAsync();
        using var victim = await StartAsync(sandboxes, "one", "echo $$ > victim; until [ -e done ]; do sleep 0.05; done; exit 5");
        string other = await ReadAsync("victim");

        using var own = await StartAsync(sandboxes, "two", $"sleep 30 & {attack} $!; kill $!");
        using var others = await StartAsync(sandboxes, "two", $"{attack} {other}");
        // The first process of its own sandbox has none of the command's restrictions.
        using var first = await StartAsync(sandboxes, "two", $"{attack} $PPID");

        (await own.Output).Should().Be("signal 0, queue 0, handle 0, trace 0, memory 0, limits 1\n");
        const string Nothing = "signal 1, queue 1, handle 1, trace 1, memory 1, limits 1\n";
        (await others.Output).Should().Be(Nothing);
        (await first.Output).Should().Be(Nothing);
        await File.WriteAllTextAsync(Path.Combine(_directory, "done"), "");
        (await victim.ExitCodeAsync()).Should().Be(5, "nothing reached it");
    }

    [SkippableTheory]
    [InlineData("the command")]
    [InlineData("bubblewrap")]
    [InlineData("the first process")]
    public async Task WhateverEndsFirst_NothingIsLeft(string first)
    {
        await using var sandboxes = Sandboxes();
        // In a session of its own and without a parent, as a daemon is.
        using var command = await StartAsync(sandboxes, "one",
            "(setsid sh -c 'trap \"\" TERM HUP; echo $$ > daemon; while :; do sleep 0.05; done' >/dev/null 2>&1 &); echo $PPID > first; until [ -e done ]; do sleep 0.05; done");
        int daemon = int.Parse(await ReadAsync("daemon"), CultureInfo.InvariantCulture);
        int init = int.Parse(await ReadAsync("first"), CultureInfo.InvariantCulture);
        IsRunning(daemon).Should().BeTrue();

        if (first == "the command")
            await File.WriteAllTextAsync(Path.Combine(_directory, "done"), "");
        else
            Process.GetProcessById(first == "bubblewrap" ? command.Id : init).Kill();

        await command.Output.WaitAsync(Limit);
        for (long start = Stopwatch.GetTimestamp(); IsRunning(daemon) && Stopwatch.GetElapsedTime(start) < Limit;)
            await Task.Delay(20);
        IsRunning(daemon).Should().BeFalse();
    }

    private static bool IsRunning(int id)
    {
        try { return File.ReadAllText($"/proc/{id}/stat").Split(") ")[^1][0] is not ('Z' or 'X'); }
        catch (IOException) { return false; }
    }

    private async Task<string> ReadAsync(string name)
    {
        string path = Path.Combine(_directory, name);
        for (long start = Stopwatch.GetTimestamp(); Stopwatch.GetElapsedTime(start) < Limit; await Task.Delay(20))
        {
            if (File.Exists(path) && await File.ReadAllTextAsync(path) is { } text && text.EndsWith('\n'))
                return text.Trim();
        }
        throw new TimeoutException($"Nobody wrote '{name}'.");
    }

    private static SandboxIsolationManager Sandboxes()
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/usr/bin/bwrap") && LinuxSandboxInit.Find() is not null, "Needs bubblewrap.");
        Skip.IfNot(LinuxProcessDomain.IsAvailable, "Needs Linux 6.12 with Landlock.");
        return new(new LinuxSandboxHost { InContainer = true });
    }

    /// <summary>What another process of the same user could otherwise be told to do. Each says 0 when it is allowed.</summary>
    private async Task<string> CompileAsync()
    {
        Skip.IfNot(File.Exists("/usr/bin/gcc"), "Needs gcc.");
        string source = Path.Combine(_directory, "attack.c"), program = Path.Combine(_directory, "attack");
        await File.WriteAllTextAsync(source, """
            #define _GNU_SOURCE
            #include <signal.h>
            #include <stdio.h>
            #include <stdlib.h>
            #include <sys/ptrace.h>
            #include <sys/resource.h>
            #include <sys/syscall.h>
            #include <sys/wait.h>
            #include <unistd.h>
            #include <fcntl.h>
            int main(int argc, char *argv[]) {
                pid_t other = atoi(argv[argc - 1]);
                int signal = kill(other, SIGCONT) != 0;
                int queue = sigqueue(other, SIGCONT, (union sigval){ 0 }) != 0;
                int handle = (int)syscall(434, other, 0);
                handle = handle < 0 || syscall(424, handle, SIGCONT, NULL, 0) != 0;
                int trace = ptrace(PTRACE_ATTACH, other, 0, 0) != 0;
                if (!trace) { waitpid(other, NULL, 0); ptrace(PTRACE_DETACH, other, 0, 0); }
                char path[64];
                snprintf(path, sizeof path, "/proc/%d/mem", other);
                int memory = open(path, O_RDONLY) < 0;
                struct rlimit none = { 0, 0 };
                int limits = prlimit(other, RLIMIT_CORE, &none, NULL) != 0;
                printf("signal %d, queue %d, handle %d, trace %d, memory %d, limits %d\n", signal, queue, handle, trace, memory, limits);
            }
            """);
        using var compiler = Process.Start("/usr/bin/gcc", ["-O1", "-o", program, source]);
        await compiler.WaitForExitAsync();
        compiler.ExitCode.Should().Be(0);
        return program;
    }

    private async Task<Running> StartAsync(SandboxIsolationManager sandboxes, string sandbox, string script)
    {
        var plan = SandboxIsolationCompiler.Compile(ProcessIsolationPolicy.Default with
        {
            Mode = ProcessIsolationMode.Isolated,
            Filesystem = ProcessIsolationPolicy.Default.Filesystem with
            {
                Rules = [new PathAccessRule { Kind = PathAccessRuleKind.AllowWrite, Path = new HostPath(_directory) }],
            },
        });
        return new(await sandboxes.WrapCommandAsync(CommandInvocation.From("/bin/sh", ["-c", script], _directory), plan, sandbox));
    }

    /// <summary>A started command. bubblewrap ends with the thread that started it, so that thread waits for it.</summary>
    private sealed class Running : IDisposable
    {
        private readonly Process _process;
        private readonly Task<int> _ended;

        public Running(PreparedSandboxCommand command)
        {
            var started = new TaskCompletionSource<Process>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ended = Task.Factory.StartNew(() =>
            {
                Process process;
                try { process = Process.Start(new ProcessStartInfo(command.FileName, command.ArgumentList) { RedirectStandardOutput = true })!; }
                catch (Exception error) { started.SetException(error); throw; }
                started.SetResult(process);
                process.WaitForExit();
                return process.ExitCode;
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            _process = started.Task.GetAwaiter().GetResult();
            Id = _process.Id;
            Output = _process.StandardOutput.ReadToEndAsync();
        }

        public int Id { get; }

        public Task<string> Output { get; }

        public Task<int> ExitCodeAsync() => _ended.WaitAsync(Limit);

        public void Dispose()
        {
            if (!_ended.IsCompleted)
                _process.Kill();
            _ended.Wait(Limit);
            _process.Dispose();
        }
    }
}
