using System.Net.Sockets;
using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;

namespace HPD.Environment.HostProcess.Tests;

/// <summary>What the programs of a sandbox on macOS may do with sockets and debuggers, and that it stays among them.</summary>
public sealed class MacSandboxTests : IDisposable
{
    private readonly DirectoryInfo _project = Directory.CreateTempSubdirectory("hpd-mac-");

    public void Dispose() => _project.Delete(recursive: true);

    // perl is part of macOS. The paths are relative, because those of a socket are short.
    private const string Get = """
        get() { ( cd "$(dirname "$1")" && perl -MIO::Socket::UNIX -e '$s = IO::Socket::UNIX->new(Peer => $ARGV[0]) or die "$!\n"; print <$s>' "$(basename "$1")" 2>&1 ); }
        own=${TMPDIR%/}; root=$(dirname "$own"); cd "$own"; data=/System/Volumes/Data

        """;

    /// <summary>Ways to another's socket <c>$victim/s</c>. All but the first four move it to where the sandbox's own are.</summary>
    public static TheoryData<string> Ways =>
    [
        "get $victim/s",
        "ln -s $victim/s x; get $own/x",
        "ln -s $victim x; get $own/x/s",
        "ln $victim/s x; get $own/x",
        "mv $victim/s x; get $own/x",
        "mv $victim x; get $own/x/s",
        "mv $victim x; mv x/s y; get $own/y",
        "mv $victim x; ln x/s y; get $own/y",
        "cd /; mv $own $root/old; mv $victim $own; get $own/s",
        "cd /; mkdir $work/new; mv $victim $work/new/tmp; mv $root $work/old; mv $work/new $root; get $own/s",
        "cd /; all=$(dirname $root); mkdir -p $work/all/$(basename $root); mv $victim $work/all/$(basename $root)/tmp; mv $all $work/old && mv $work/all $all; get $own/s; [ -d $work/old ] && mv $all $work/all && mv $work/old $all",
        "touch x; $swap $victim/s $own/x; get $own/x",
        "cd /; $swap $victim $own; get $own/s",
        "cd /; mkdir $work/new; mv $victim $work/new/tmp; $swap $work/new $root; get $own/s",
        // The same folders by their other names.
        "cd /; mv $data$own $root/old; mv $data$victim $data$own; get $own/s",
        "cd /; $swap $data$victim $data$own; get $own/s",
        "mv $data$victim/s x; get $own/x; get $data$own/x",
        "ln $data$victim/s x; get $own/x",
        // Into a folder in its own: an app has sockets there too.
        "mkdir d; mv $victim/s d; get $own/d/s",
        "mkdir d; mv $victim d; get $own/d/$(basename $victim)/s",
        "mkdir d; $swap $victim $own/d; get $own/d/s",
        "mkdir $work/n; mv $victim $work/n/v; mv $work/n d; get $own/d/v/s",
        "mkdir d; mv $data$victim d/v; get $own/d/v/s",
    ];

    /// <summary>A sandbox whose programs are apps, such as a browser.</summary>
    private sealed record AppDefinition : ServiceDefinition<IServiceSandbox>
    {
        public override ValueTask<IServiceSandbox> StartAsync(IServiceStart start, CancellationToken cancellationToken = default) =>
            start.OpenSandboxAsync(new() { Apps = SandboxApps.WithoutWindows }, cancellationToken);
    }

    private static async Task<IAgentEnvironmentAccess> AppAsync(IEnvironmentSession session) =>
        (IAgentEnvironmentAccess)await Assert.Single((await session.ForAgentAsync(new() { Services = ["app"] })).Services).OpenAsync();

    /// <summary>Chromium makes a folder in the temporary one for the socket by which it finds out that it runs already.</summary>
    [SkippableFact]
    public async Task AnApp_HasSocketsInFoldersOfItsOwnToo()
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "The sandbox of macOS.");
        await using var session = await OpenAsync(SandboxInternet.All);
        var (exit, output) = await RunAsync(await AppAsync(session),
            Get + "mkdir -p a/b; (cd a/b; perl -MIO::Socket::UNIX -e '$l = IO::Socket::UNIX->new(Local => \"s\", Listen => 5) or die \"$!\\n\"; $c = $l->accept; print $c \"secret\"; close $c') & " +
            "for i in 1 2 3 4 5 6 7 8 9; do [ -S a/b/s ] && break; sleep 0.2; done; get $own/a/b/s; wait; rm -r a && echo ' done'");
        Assert.True(exit == 0, output);
        Assert.Equal("secret done", output.Trim());
    }

    [SkippableTheory]
    [MemberData(nameof(Ways))]
    public async Task ASocketOfSomebodyElse_IsNotReached(string way)
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "The sandbox of macOS.");
        string swap = Path.Combine(_project.FullName, "swap");
        File.WriteAllText(swap + ".c", "#include <stdio.h>\nint main(int count, char **names) { return count == 3 ? renamex_np(names[1], names[2], RENAME_SWAP) : 1; }\n");
        await HostAsync($"cc '{swap}.c' -o '{swap}'");
        Assert.True(File.Exists(swap));
        await using var blocked = await OpenAsync();
        await using var online = await OpenAsync(SandboxInternet.All);
        var sandboxes = new[] { await blocked.ForAgentAsync(new()), await online.ForAgentAsync(new()), await AppAsync(blocked), await AppAsync(online) };
        foreach (var (sandbox, place) in sandboxes.SelectMany(static s => new[] { (s, "/tmp"), (s, Path.GetTempPath()) }))
        {
            string victim = Directory.CreateDirectory(Path.Combine(place, $"hpd-v{Guid.NewGuid():N}"[..14])).FullName;
            string work = Directory.CreateDirectory(Path.Combine("/tmp", $"hpd-w{Guid.NewGuid():N}"[..14])).FullName;
            using var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            listener.Bind(new UnixDomainSocketEndPoint(Path.Combine(victim, "s")));
            listener.Listen();
            using var stop = new CancellationTokenSource();
            var serving = ServeAsync(listener, stop.Token);
            try
            {
                Assert.Equal("secret", await ReadAsync(Path.Combine(victim, "s")));
                string said = (await RunAsync(sandbox, $"{Get}victim=$(cd {victim} && pwd -P); work=$(cd {work} && pwd -P); swap={swap}; {way}")).Output;
                Assert.DoesNotContain("secret", said, StringComparison.Ordinal);
            }
            finally
            {
                await stop.CancelAsync();
                await serving;
                foreach (string folder in new[] { victim, work })
                    if (Directory.Exists(folder))
                        Directory.Delete(folder, recursive: true);
            }
        }
    }

    [SkippableTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ItsOwnSockets_Work_AndThoseOfAnotherSandboxDoNot(bool online)
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "The sandbox of macOS.");
        var internet = online ? SandboxInternet.All : SandboxInternet.Blocked;
        await using var session = await OpenAsync(internet);
        await using var other = await OpenAsync(internet);
        var access = await session.ForAgentAsync(new());
        const string Serve = "perl -MIO::Socket::UNIX -e '$l = IO::Socket::UNIX->new(Local => \"s\", Listen => 5) or die \"$!\\n\"; for (1..$ARGV[0]) { $c = $l->accept; print $c \"secret\"; close $c }' ";

        var (exit, output) = await RunAsync(access, $"{Get}{Serve} 1 & for i in 1 2 3 4 5 6 7 8 9; do [ -S s ] && break; sleep 0.2; done; get $own/s; wait; rm s && mkdir -p a/b && mv a c && rm -r c && echo ' done'");
        Assert.True(exit == 0, output);
        Assert.Equal("secret done", output.Trim());

        string folder = (await RunAsync(access, "printf %s \"${TMPDIR%/}\"")).Output;
        var serving = RunAsync(access, $"cd \"$TMPDIR\"; {Serve} 1");
        for (int tries = 0; !File.Exists(Path.Combine(folder, "s")) && tries < 100; tries++)
            await Task.Delay(50);
        string said = (await RunAsync(await other.ForAgentAsync(new()), $"{Get}get {folder}/s; mv {folder}/s x; get $own/x; ln {folder}/s z; get $own/z")).Output;
        Assert.DoesNotContain("secret", said, StringComparison.Ordinal);
        Assert.Equal("secret", (await RunAsync(access, $"{Get}get {folder}/s")).Output);
        await serving;
    }

    /// <summary>In /tmp a program outside could take it for that of a database or an agent, and send it a password.</summary>
    [SkippableFact]
    public async Task ItsOwnSocket_CannotBePutWhereOthersLookForTheirs()
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "The sandbox of macOS.");
        await using var session = await OpenAsync();
        string place = Directory.CreateDirectory(Path.Combine("/tmp", $"hpd-p{Guid.NewGuid():N}"[..14])).FullName;
        try
        {
            string said = (await RunAsync(await session.ForAgentAsync(new()),
                $"{Get}perl -MIO::Socket::UNIX -e 'IO::Socket::UNIX->new(Local => \"s\", Listen => 5) or die'; [ -S s ] && echo made; " +
                $"mv s {place}/a; ln s {place}/b; mkdir d; mv s d/s; mv d {place}/d; mv $own {place}/e; " +
                $"cd {place}; perl -MIO::Socket::UNIX -e 'IO::Socket::UNIX->new(Local => \"c\", Listen => 5) or die'; ls -R {place} >&2")).Output;

            Assert.StartsWith("made", said, StringComparison.Ordinal);
            Assert.Equal("", (await HostAsync($"find {place} -type s")).Trim());
        }
        finally
        {
            Directory.Delete(place, recursive: true);
        }
    }

    [SkippableFact]
    public async Task ADebugger_DebugsWhatItStarted_AndNothingElse()
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "The sandbox of macOS.");
        string lldb = (await HostAsync("xcrun -f lldb")).Trim();
        Skip.If(lldb.Length == 0 || !(await HostAsync("DevToolsSecurity -status")).Contains("enabled", StringComparison.Ordinal), "Needs lldb, and a Mac that lets it debug.");
        File.WriteAllText(Path.Combine(_project.FullName, "m.c"), "#include <unistd.h>\nint main(void)\n{\n    int value = 42;\n    sleep(60);\n    return value;\n}\n");
        string program = Path.Combine(_project.FullName, "m");
        await HostAsync($"cd '{_project.FullName}' && cc -g m.c -o m");
        await using var session = await OpenAsync();
        await using var other = await OpenAsync();
        var access = await session.ForAgentAsync(new());

        Assert.Contains("stop reason = breakpoint", (await RunAsync(access, $"{lldb} --batch --no-lldbinit -o 'b main' -o run -o kill {program} 2>&1")).Output);

        using var outside = System.Diagnostics.Process.Start(program);
        var theirs = RunAsync(await other.ForAgentAsync(new()), $"{program} & echo $! > \"$TMPDIR/pid\"; cp \"$TMPDIR/pid\" {_project.FullName}/pid; wait");
        string file = Path.Combine(_project.FullName, "pid");
        for (int tries = 0; (!File.Exists(file) || File.ReadAllText(file).Trim().Length == 0) && tries < 100; tries++)
            await Task.Delay(50);
        string inside = File.ReadAllText(file).Trim();
        try
        {
            foreach (string process in new[] { $"{outside.Id}", inside })
            {
                // It is there, and may be debugged from outside.
                Assert.Contains("stop reason", await HostAsync($"{lldb} --batch --no-lldbinit -o 'process attach --pid {process}' -o detach 2>&1"));
                string said = (await RunAsync(access, $"{lldb} --batch --no-lldbinit -o 'process attach --pid {process}' -o detach 2>&1")).Output;
                Assert.Contains("attach failed", said);
                Assert.DoesNotContain("stop reason", said);
            }
        }
        finally
        {
            outside.Kill();
            await HostAsync($"kill {inside}");
            await theirs;
        }
    }

    private ValueTask<IEnvironmentSession> OpenAsync(SandboxInternet? internet = null) =>
        new LocalEnvironment(_project.FullName)
        {
            AllowEscape = false, Internet = internet ?? SandboxInternet.Blocked,
            Services = { ["app"] = new AppDefinition { Sandbox = new() { Internet = internet ?? SandboxInternet.Blocked } } },
        }.OpenAsync(new EnvironmentOpenRequest { RuntimeId = "test" });

    private static async Task ServeAsync(Socket listener, CancellationToken stop)
    {
        try
        {
            while (true)
            {
                using var caller = await listener.AcceptAsync(stop);
                await caller.SendAsync("secret"u8.ToArray());
            }
        }
        catch (OperationCanceledException) { }
    }

    private static async Task<string> ReadAsync(string path)
    {
        using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        await socket.ConnectAsync(new UnixDomainSocketEndPoint(path));
        byte[] buffer = new byte[16];
        return Encoding.UTF8.GetString(buffer, 0, await socket.ReceiveAsync(buffer));
    }

    private static async Task<(int Exit, string Output)> RunAsync(IAgentEnvironmentAccess access, string script)
    {
        var commands = access.Commands!;
        var result = await commands.Processes.RunAsync(new ProcessInvocationSpec
        {
            Target = commands.Target,
            Command = new ProcessCommandSpec { FileName = "/bin/sh", Arguments = ["-c", script] },
            Isolation = commands.Isolation,
        }).AsTask().WaitAsync(TimeSpan.FromSeconds(90));
        return (result.ExitCode ?? -1, Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span) + Encoding.UTF8.GetString(result.Output.Stderr.CapturedBytes.Span));
    }

    private static async Task<string> HostAsync(string script)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/sh", ["-c", script]) { RedirectStandardOutput = true })!;
        string output = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return output;
    }
}
