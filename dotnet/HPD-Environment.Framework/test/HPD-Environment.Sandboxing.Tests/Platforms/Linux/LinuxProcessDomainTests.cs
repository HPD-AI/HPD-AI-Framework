namespace HPD.Environment.Sandboxing.Tests.Platforms.Linux;

using System.Diagnostics;
using System.Globalization;
using System.Net.Sockets;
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

        using var own = await StartAsync(sandboxes, "two", attack);
        using var others = await StartAsync(sandboxes, "two", $"{attack} {other}");
        // The first process of its own sandbox has none of the command's restrictions.
        using var first = await StartAsync(sandboxes, "two", $"{attack} $PPID");

        (await own.Output).Should().Be("signal 0, queue 0, handle 0, trace 0, memory 0, limits 0, priority 0, processors 0, disk 0, group 1, user 1\n");
        const string Nothing = "signal 1, queue 1, handle 1, trace 1, memory 1, limits 1, priority 1, processors 1, disk 1, group 1, user 1\n";
        (await others.Output).Should().Be(Nothing);
        (await first.Output).Should().Be(Nothing);
        await File.WriteAllTextAsync(Path.Combine(_directory, "done"), "");
        (await victim.ExitCodeAsync()).Should().Be(5, "nothing reached it");
    }

    /// <summary>Programs do this to their own threads and to themselves, by number.</summary>
    [SkippableFact]
    public async Task ACommandSetsLimitsAndPrioritiesOfItsOwn()
    {
        await using var sandboxes = Sandboxes();
        Skip.IfNot(File.Exists("/usr/bin/prlimit") && File.Exists("/usr/bin/taskset"), "Needs util-linux.");
        using var command = await StartAsync(sandboxes, "one",
            "prlimit --nofile=64 sh -c 'ulimit -n'; prlimit --pid $$ --nofile=99 && ulimit -n; taskset -cp 0 $$ >/dev/null && renice -n 19 -p $$ >/dev/null && nice");

        (await command.Output).Should().Be("64\n99\n19\n");
    }

    /// <summary>A connection that waits is a thread of the first process, and the limits of one thread are those of all.</summary>
    [SkippableFact]
    public async Task ACommandSetsNoLimitsOfTheFirstProcess_AlsoNotByAThreadOfIt()
    {
        await using var sandboxes = Sandboxes();
        Skip.IfNot(File.Exists("/usr/bin/python3"), "Needs python3.");
        await File.WriteAllTextAsync(Path.Combine(_directory, "limits.py"), """
            import os, resource, socket, threading, time
            server = socket.socket(socket.AF_UNIX); server.bind("/tmp/full"); server.listen(0)
            first = socket.socket(socket.AF_UNIX); first.connect("/tmp/full")
            threading.Thread(target=lambda: socket.socket(socket.AF_UNIX).connect("/tmp/full"), daemon=True).start()
            end = time.time() + 5
            while len(threads := os.listdir(f"/proc/{os.getppid()}/task")) < 2 and time.time() < end: time.sleep(0.02)
            def limit(thread):
                try: resource.prlimit(int(thread), resource.RLIMIT_NOFILE, (64, 64))
                except PermissionError: return "refused"
                return "SET"
            print(len(threads), {limit(thread) for thread in threads}, limit(threading.get_native_id()))
            """);
        using var command = await StartAsync(sandboxes, "one", "exec python3 limits.py");

        (await command.Output.WaitAsync(Limit)).Should().Be("2 {'refused'} SET\n");
    }

    /// <summary>Servers ask this to end with their client. Whether another process is there is not said, and no signal gets through.</summary>
    [SkippableFact]
    public async Task ACommandLearnsThatItsParentIsThere()
    {
        await using var sandboxes = Sandboxes();
        Skip.IfNot(File.Exists("/usr/bin/python3"), "Needs python3.");
        await File.WriteAllTextAsync(Path.Combine(_directory, "parent.py"), """
            import os, signal, sys
            def ask(process, number=0):
                try: os.kill(process, number)
                except PermissionError: return "refused"
                return "there"
            print(ask(os.getppid()), ask(os.getppid(), signal.SIGCONT), ask(int(sys.argv[1])))
            """);
        using var other = await StartAsync(sandboxes, "one", "echo $$ > other; until [ -e done ]; do sleep 0.05; done");
        using var command = await StartAsync(sandboxes, "two", $"exec python3 parent.py {await ReadAsync("other")}");

        (await command.Output.WaitAsync(Limit)).Should().Be("there refused refused\n");
        await File.WriteAllTextAsync(Path.Combine(_directory, "done"), "");
    }

    /// <summary>What a container has on an older kernel.</summary>
    [SkippableFact]
    public async Task WithoutDomains_ACommandHasIdsOfItsOwn_AndNothingIsLeftOfIt()
    {
        await using var sandboxes = Sandboxes(domains: false);
        using var command = await StartAsync(sandboxes, "one",
            "(setsid sh -c 'trap \"\" TERM HUP; while :; do sleep 0.05; done' &); read -r id rest </proc/self/stat; [ \"$id\" != \"$$\" ] && [ $PPID = 1 ] && echo apart");

        // Whoever is left would hold the output open.
        (await command.Output.WaitAsync(Limit)).Should().Be("apart\n");
    }

    [SkippableTheory]
    [InlineData("the watcher")]
    [InlineData("the command")]
    [InlineData("bubblewrap")]
    [InlineData("the first process")]
    public async Task WhateverEndsFirst_NothingIsLeft(string first)
    {
        await using var sandboxes = Sandboxes();
        Skip.IfNot(File.Exists("/usr/bin/python3"), "Needs python3.");
        await File.WriteAllTextAsync(Path.Combine(_directory, "wait.py"), """
            import socket
            server = socket.socket(socket.AF_UNIX); server.bind("/tmp/full"); server.listen(0)
            first = socket.socket(socket.AF_UNIX); first.connect("/tmp/full")
            open("waiting", "w").write("1\n")
            socket.socket(socket.AF_UNIX).connect("/tmp/full")
            """);
        // One waits for a connection. The other is in a session of its own and without a parent, as a daemon is.
        using var command = await StartAsync(sandboxes, "one",
            "python3 wait.py >/dev/null 2>&1 & (setsid sh -c 'trap \"\" TERM HUP; echo $$ > daemon; while :; do sleep 0.05; done' >/dev/null 2>&1 &); echo $PPID > first; until [ -e done ]; do sleep 0.05; done");
        int daemon = int.Parse(await ReadAsync("daemon"), CultureInfo.InvariantCulture);
        int init = int.Parse(await ReadAsync("first"), CultureInfo.InvariantCulture);
        IsRunning(daemon).Should().BeTrue();
        await ReadAsync("waiting");
        await Task.Delay(200);

        if (first == "the watcher")
            Process.GetProcessById(ChildrenOf(init).Min()).Kill(); // It is started before the command.
        else if (first == "the command")
            await File.WriteAllTextAsync(Path.Combine(_directory, "done"), "");
        else
            Process.GetProcessById(first == "bubblewrap" ? command.Id : init).Kill();

        await command.Output.WaitAsync(Limit);
        for (long start = Stopwatch.GetTimestamp(); IsRunning(daemon) && Stopwatch.GetElapsedTime(start) < Limit;)
            await Task.Delay(20);
        IsRunning(daemon).Should().BeFalse();
    }

    /// <summary>Connections wait for the filter, and children that end wake the first process without a pause. Neither may hold up the end.</summary>
    [SkippableFact]
    public async Task ASandboxEnds_AlsoWhileTheFilterDoesNotAnswer()
    {
        await using var sandboxes = Sandboxes();
        Skip.IfNot(File.Exists("/bin/bash"), "Needs bash.");
        string filter = Path.Combine(_directory, "filter");
        using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(filter));
        listener.Listen(1);
        using var command = await StartAsync(sandboxes, "one",
            "exec bash -c 'for i in {1..30}; do exec {c}<>/dev/tcp/127.0.0.1/3128; done; echo $PPID > first; while :; do (sleep 0.3 &); sleep 0.05; done'",
            "--forward", "3128", filter);
        int init = int.Parse(await ReadAsync("first"), CultureInfo.InvariantCulture);

        Process.GetProcessById(command.Id).Kill();

        long start = Stopwatch.GetTimestamp();
        while (IsRunning(init) && Stopwatch.GetElapsedTime(start) < Limit)
            await Task.Delay(20);
        Stopwatch.GetElapsedTime(start).Should().BeLessThan(TimeSpan.FromSeconds(1), "nothing waits for the filter");
    }

    private static IEnumerable<int> ChildrenOf(int id) => File.ReadAllText($"/proc/{id}/task/{id}/children")
        .Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(child => int.Parse(child, CultureInfo.InvariantCulture));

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

    private static SandboxIsolationManager Sandboxes(bool domains = true)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/usr/bin/bwrap") && LinuxSandboxInit.Find() is not null, "Needs bubblewrap.");
        Skip.IfNot(!domains || LinuxProcessDomain.IsAvailable, "Needs Linux 6.12 with Landlock.");
        return new(new LinuxSandboxHost { InContainer = true, ProcessDomains = domains });
    }

    /// <summary>What another process of the same user could otherwise be told to do. Each says 0 when it is allowed.</summary>
    private async Task<string> CompileAsync()
    {
        Skip.IfNot(File.Exists("/usr/bin/gcc"), "Needs gcc.");
        string source = Path.Combine(_directory, "attack.c"), program = Path.Combine(_directory, "attack");
        await File.WriteAllTextAsync(source, """
            #define _GNU_SOURCE
            #include <sched.h>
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
                /* Without a number, one it started itself: many systems let nobody trace others, in a sandbox or not. */
                pid_t other = argc > 1 ? atoi(argv[1]) : fork();
                if (other == 0) { for (;;) pause(); }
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
                int priority = setpriority(PRIO_PROCESS, other, 19) != 0;
                cpu_set_t one; CPU_ZERO(&one); CPU_SET(sched_getcpu(), &one);
                int processors = sched_setaffinity(other, sizeof one, &one) != 0;
                int disk = syscall(SYS_ioprio_set, 1, other, 3 << 13) != 0;
                int group = setpriority(PRIO_PGRP, 0, 19) != 0, user = setpriority(PRIO_USER, 0, 19) != 0;
                printf("signal %d, queue %d, handle %d, trace %d, memory %d, limits %d, priority %d, processors %d, disk %d, group %d, user %d\n",
                    signal, queue, handle, trace, memory, limits, priority, processors, disk, group, user);
                if (argc == 1) kill(other, SIGKILL);
            }
            """);
        using var compiler = Process.Start("/usr/bin/gcc", ["-O1", "-o", program, source]);
        await compiler.WaitForExitAsync();
        compiler.ExitCode.Should().Be(0);
        return program;
    }

    private async Task<Running> StartAsync(SandboxIsolationManager sandboxes, string sandbox, string script, params string[] options)
    {
        var plan = SandboxIsolationCompiler.Compile(ProcessIsolationPolicy.Default with
        {
            Mode = ProcessIsolationMode.Isolated,
            Filesystem = ProcessIsolationPolicy.Default.Filesystem with
            {
                Rules = [new PathAccessRule { Kind = PathAccessRuleKind.AllowWrite, Path = new HostPath(_directory) }],
            },
        });
        var command = await sandboxes.WrapCommandAsync(CommandInvocation.From("/bin/sh", ["-c", script], _directory), plan, sandbox);
        var arguments = command.ArgumentList.ToList();
        arguments.InsertRange(arguments.IndexOf(LinuxSandboxInit.InSandbox, arguments.IndexOf("--")) + 1, options);
        return new(command with { ArgumentList = arguments });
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
