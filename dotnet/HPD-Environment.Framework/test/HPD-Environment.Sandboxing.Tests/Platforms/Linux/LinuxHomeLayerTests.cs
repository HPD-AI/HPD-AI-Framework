namespace HPD.Environment.Sandboxing.Tests.Platforms.Linux;

using System.Diagnostics;
using FluentAssertions;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing.Platforms.Linux;

/// <summary>The home folder of a sandbox: on this machine, and as a container has it, with and without process domains.</summary>
public sealed class LinuxHomeLayerTests : IDisposable
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(20);

    // Not in /tmp, which a sandbox has for itself. The name has what separates mount options, where a name may have it.
    private readonly string _home = Directory.CreateDirectory(
        Path.Combine(AppContext.BaseDirectory, (OperatingSystem.IsWindows() ? "home " : "home, with: a\\name ") + Guid.NewGuid().ToString("N"))).FullName;
    private readonly List<string> _units = [];

    public LinuxHomeLayerTests() => File.WriteAllText(Path.Combine(_home, ".settings"), "user's");

    public void Dispose()
    {
        foreach (string unit in _units)
            SandboxPrivateTemp.Delete(unit);
        Directory.Delete(_home, recursive: true);
    }

    public static TheoryData<bool, bool> Places => new() { { false, false }, { true, false }, { true, true } };

    [SkippableTheory]
    [MemberData(nameof(Places))]
    public async Task WhatASandboxWritesAtHome_ItsNextCommandSees_AndNobodyElse(bool container, bool domains)
    {
        await using var sandboxes = Sandboxes(container, domains);
        string one = Unit(), two = Unit();

        (await RunAsync(sandboxes, one, "mkdir -p .cache/deep && echo built > .cache/deep/part && echo mine > .settings && cat .settings")).Should().Be("mine\n");
        (await RunAsync(sandboxes, one, "cat .cache/deep/part .settings")).Should().Be("built\nmine\n");

        (await RunAsync(sandboxes, two, "ls -A; cat .settings")).Should().Be(".settings\nuser's");
        Directory.EnumerateFileSystemEntries(_home).Should().ContainSingle();
        (await File.ReadAllTextAsync(Path.Combine(_home, ".settings"))).Should().Be("user's");
    }

    [SkippableFact]
    public async Task CommandsThatRunAtOnce_ShareTheHomeFolder()
    {
        await using var sandboxes = Sandboxes();
        string unit = Unit();

        var waits = RunAsync(sandboxes, unit, "until [ -e sign ]; do sleep 0.02; done; cat sign");
        await RunAsync(sandboxes, unit, "echo here > .sign && mv .sign sign");

        (await waits).Should().Be("here\n");
    }

    /// <summary>What an agent does in its project must arrive, also when the project is in the home folder.</summary>
    [SkippableTheory]
    [MemberData(nameof(Places))]
    public async Task AFolderTheSandboxWasGiven_IsTheRealOne(bool container, bool domains)
    {
        await using var sandboxes = Sandboxes(container, domains);
        string project = Directory.CreateDirectory(Path.Combine(_home, "code")).FullName, unit = Unit();
        Directory.CreateDirectory(Path.Combine(_home, ".keys"));
        await File.WriteAllTextAsync(Path.Combine(_home, ".keys", "key"), "secret");

        (await RunAsync(sandboxes, unit, "echo edited > code/file; echo cached > .cache; cat .keys/key 2>/dev/null || echo hidden",
            new() { Kind = PathAccessRuleKind.AllowWrite, Path = new HostPath(project) },
            new() { Kind = PathAccessRuleKind.DenyRead, Path = new HostPath(Path.Combine(_home, ".keys")) })).Should().Be("hidden\n");

        (await File.ReadAllTextAsync(Path.Combine(project, "file"))).Should().Be("edited\n");
        File.Exists(Path.Combine(_home, ".cache")).Should().BeFalse();
    }

    [SkippableFact]
    public async Task WithoutALayer_TheHomeFolderIsOnlyRead()
    {
        await using var _ = Sandboxes();
        string bubblewrap = Path.Combine(_home, "bwrap");
        await File.WriteAllTextAsync(bubblewrap, "#!/bin/sh\ncase \" $* \" in *' --hold-home '*) echo refused >&2; exit 1;; esac\nexec /usr/bin/bwrap \"$@\"\n");
        File.SetUnixFileMode(bubblewrap, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await using var sandboxes = new SandboxIsolationManager(new LinuxSandboxHost { Home = _home, Bubblewrap = bubblewrap });

        (await RunAsync(sandboxes, Unit(), "cat .settings; echo mine 2>/dev/null > .settings || echo ' refused'")).Should().Be("user's refused\n");
        (await File.ReadAllTextAsync(Path.Combine(_home, ".settings"))).Should().Be("user's");
    }

    /// <summary>When the holder is gone its number may be another process's.</summary>
    [SkippableFact]
    public async Task ACommandDoesNotStart_WithoutTheLayerItWasPreparedFor()
    {
        await using var sandboxes = Sandboxes();
        string unit = Unit();
        var command = await PrepareAsync(sandboxes, unit, "echo mine > .settings");
        SandboxPrivateTemp.Delete(unit);

        using var process = Start(command);
        (await process.StandardError.ReadToEndAsync().WaitAsync(Limit)).Should().Contain("home folder is gone");
        (await File.ReadAllTextAsync(Path.Combine(_home, ".settings"))).Should().Be("user's");

        var another = command with { ArgumentList = ["--with-home", System.Environment.ProcessId.ToString(), .. command.ArgumentList.Skip(2)] };
        using var mistaken = Start(another);
        (await mistaken.StandardError.ReadToEndAsync().WaitAsync(Limit)).Should().Contain("home folder");
    }

    /// <summary>The process that holds the layer sees all files, also those a sandbox may not.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASandboxDoesNotReachTheHolder(bool domains)
    {
        await using var sandboxes = Sandboxes(container: true, domains);
        var command = await PrepareAsync(sandboxes, Unit(), "true");
        string holder = command.ArgumentList[1];

        (await RunAsync(sandboxes, Unit(), $"[ -d /proc/{holder} ] && echo seen; ls /proc/{holder}/root/ 2>/dev/null; kill -9 {holder} 2>/dev/null; echo done"))
            .Should().Be("seen\ndone\n");
        Process.GetProcessById(int.Parse(holder)).HasExited.Should().BeFalse();
    }

    /// <summary>A program may make folders in which nothing can be deleted, as Go does with downloads.</summary>
    [SkippableFact]
    public async Task NothingIsLeftOfASandbox()
    {
        await using var sandboxes = Sandboxes();
        string unit = Unit();
        string folder = Path.GetDirectoryName((await PrepareAsync(sandboxes, unit, "true")).ArgumentList[3])!;
        await RunAsync(sandboxes, unit, "mkdir -p go/mod && echo x > go/mod/file && chmod 555 go/mod go && ln -s / everything && rm .settings");
        Directory.Exists(folder).Should().BeTrue();

        SandboxPrivateTemp.Delete(unit);

        Directory.Exists(folder).Should().BeFalse();
        File.Exists(Path.Combine(_home, ".settings")).Should().BeTrue();
    }

    [SkippableFact]
    public async Task WhatAnEndedApplicationLeft_IsDeleted_AndWhatAnotherUsesIsNot()
    {
        await using var sandboxes = Sandboxes();
        string abandoned = Directory.CreateDirectory("/var/tmp/hpd-home-test-" + Guid.NewGuid().ToString("N")).FullName;
        string used = Directory.CreateDirectory("/var/tmp/hpd-home-test-" + Guid.NewGuid().ToString("N")).FullName;
        await File.WriteAllTextAsync(Path.Combine(abandoned, "lock"), "");
        using (new FileStream(Path.Combine(used, "lock"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
        {
            await PrepareAsync(sandboxes, Unit(), "true");
            for (var watch = Stopwatch.StartNew(); Directory.Exists(abandoned) && watch.Elapsed < Limit;)
                await Task.Delay(20);
            Directory.Exists(abandoned).Should().BeFalse();
            Directory.Exists(used).Should().BeTrue();
        }
        Directory.Delete(used, recursive: true);
    }

    /// <summary>Programs put the sockets on which their parts meet into the home folder. A container without domains has no such sockets at all.</summary>
    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProgramsMeetOnASocketInTheHomeFolder(bool container)
    {
        await using var sandboxes = Sandboxes(container, domains: container);
        Skip.IfNot(File.Exists("/usr/bin/python3"), "Needs python3.");
        string unit = Unit();
        await File.WriteAllTextAsync(Path.Combine(_home, "meet.py"), """
            import socket
            server = socket.socket(socket.AF_UNIX); server.bind("s"); server.listen(1)
            client = socket.socket(socket.AF_UNIX); client.connect("s")
            server.accept()[0].send(b"met"); print(client.recv(3).decode())
            """);

        (await RunAsync(sandboxes, unit, "python3 meet.py 2>&1 | tail -1")).Should().Be("met\n");
    }

    [SkippableTheory]
    [InlineData("/", null)]
    [InlineData("/tmp", null)]
    [InlineData("/var/tmp/someone", null)]
    [InlineData("/nowhere", null)]
    [InlineData("relative", null)]
    [InlineData(null, null)]
    [InlineData("/usr/", "/usr")]
    public void AHomeFolder_IsOneThatCanHaveALayer(string? home, string? expected)
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "Elsewhere /tmp is a link, or is not there.");
        LinuxHomeLayer.FindHome(home).Should().Be(expected);
    }

    [SkippableFact]
    public void MountsInTheHomeFolder_AreFound_TheOutermostOnes()
    {
        Skip.If(OperatingSystem.IsWindows(), "Linux only.");
        LinuxHomeLayer.MountsIn("/home/a",
        [
            "21 1 0:20 / / rw - ext4 /dev/a rw",
            "22 21 0:21 / /home/a rw - ext4 /dev/b rw",
            "23 22 0:22 / /home/a/my\\040disk/inner rw - ext4 /dev/c rw",
            "24 22 0:23 / /home/a/my\\040disk rw - ext4 /dev/d rw",
            "25 21 0:24 / /home/ab rw - ext4 /dev/e rw",
        ]).Should().Equal("/home/a/my disk");
    }

    private SandboxIsolationManager Sandboxes(bool container = false, bool domains = false)
    {
        Skip.IfNot(OperatingSystem.IsLinux() && File.Exists("/usr/bin/bwrap") && LinuxSandboxInit.Find() is not null, "Needs bubblewrap.");
        Skip.IfNot(!domains || LinuxProcessDomain.IsAvailable, "Needs Linux 6.12 with Landlock.");
        return new(new LinuxSandboxHost { InContainer = container, ProcessDomains = domains, Home = _home });
    }

    private string Unit()
    {
        _units.Add(SandboxPrivateTemp.Create());
        return _units[^1];
    }

    private async Task<PreparedSandboxCommand> PrepareAsync(SandboxIsolationManager sandboxes, string unit, string script, params PathAccessRule[] rules)
    {
        var plan = SandboxIsolationCompiler.Compile(ProcessIsolationPolicy.Default with
        {
            Mode = ProcessIsolationMode.Isolated,
            Filesystem = ProcessIsolationPolicy.Default.Filesystem with { Rules = rules },
        }) with { ProviderExtensions = [SandboxPrivateTemp.Extension(unit)] };
        return await sandboxes.WrapCommandAsync(CommandInvocation.From("/bin/sh", ["-c", script], _home), plan, unit);
    }

    /// <summary>bubblewrap ends with the thread that started it, so this one waits for it.</summary>
    private async Task<string> RunAsync(SandboxIsolationManager sandboxes, string unit, string script, params PathAccessRule[] rules)
    {
        var command = await PrepareAsync(sandboxes, unit, script, rules);
        return await Task.Factory.StartNew(() =>
        {
            using var process = Start(command);
            var errors = process.StandardError.ReadToEndAsync();
            string output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(Limit).Should().BeTrue();
            errors.Result.Should().BeEmpty();
            return output;
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static Process Start(PreparedSandboxCommand command) => Process.Start(
        new ProcessStartInfo(command.FileName, command.ArgumentList) { RedirectStandardOutput = true, RedirectStandardError = true })!;
}
