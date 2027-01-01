namespace HPD.Environment.HostProcess.Tests.Platforms;

using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing.Platforms.Windows;

/// <summary>Sandboxes that are containers of Windows 11, and what an AppContainer has to do as well.</summary>
public sealed class WindowsContainerTests(Xunit.Abstractions.ITestOutputHelper log) : IDisposable
{
    private readonly DirectoryInfo _project = Directory.CreateDirectory(Path.Combine(
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), $"hpd-container-{Guid.NewGuid():N}"));

    public void Dispose()
    {
        // Git's objects are read-only files.
        foreach (var file in _project.EnumerateFiles("*", SearchOption.AllDirectories))
            file.Attributes = FileAttributes.Normal;
        _project.Delete(recursive: true);
    }

    [Fact]
    public void WindowsIsTold_WhichFoldersAContainerHas_AndNothingElse()
    {
        byte[] buffer = WindowsContainerSpecification.Write([@"C:\a b\ü", @"D:\x"], [@"C:\r"], []);

        int Number(int at) => BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(at));
        int Short(int at) => BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(at));
        int table = Number(0);
        // Where a field is, or 0: as any reader of a FlatBuffer finds it.
        int Field(int of, int number) => 4 + (2 * number) < Short(of - Number(of)) && Short(of - Number(of) + 4 + (2 * number)) is > 0 and var at ? of + at : 0;
        string[] Texts(int field)
        {
            int list = field + Number(field);
            return Enumerable.Range(0, Number(list)).Select(i =>
            {
                int text = list + 4 + (4 * i);
                text += Number(text);
                Assert.Equal(0, buffer[text + 4 + Number(text)]);
                return Encoding.UTF8.GetString(buffer, text + 4, Number(text));
            }).ToArray();
        }

        Assert.Equal("PSEC", Encoding.ASCII.GetString(buffer, 4, 4));
        Assert.Equal((1, 1), (Short(Field(table, 0)), Short(Field(table, 0) + 2)));
        Assert.Equal([@"C:\a b\ü", @"D:\x"], Texts(Field(table, 4)));
        Assert.Equal([@"C:\r"], Texts(Field(table, 5)));
        // No capabilities, nothing denied or seen, no services.
        Assert.All(new[] { 1, 2, 6, 8, 9 }, number => Assert.Equal(0, Field(table, number)));
        int network = Field(table, 7) + Number(Field(table, 7));
        // No proxy, no container that may come in, nothing inward, and outward a policy that allows nothing.
        Assert.All(new[] { 0, 2, 3 }, number => Assert.Equal(0, Field(network, number)));
        int outward = Field(network, 1) + Number(Field(network, 1));
        Assert.All(Enumerable.Range(0, 3), number => Assert.Equal(0, Field(outward, number)));
    }

    public static TheoryData<bool> Kinds => new() { true, false };

    [SkippableTheory]
    [MemberData(nameof(Kinds))]
    public async Task AProcess_EndsWithAllItStarted(bool container)
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows only.");
        if (!OperatingSystem.IsWindows())
            return;
        Skip.If(container && !WindowsContainer.IsAvailable, "This Windows has no containers.");
        using var profile = container ? null : new WindowsAppContainerProfile();
        using var folder = profile is null ? WindowsSandboxWorkspace.Create() : WindowsSandboxWorkspace.Create(profile.Sid);
        using var box = container ? WindowsContainer.Create([folder.Path], [], []) : null;
        string shell = Path.Combine(System.Environment.SystemDirectory, "cmd.exe");
        var variables = new[] { "LOCALAPPDATA", "TEMP", "TMP" }.ToDictionary(static name => name, _ => folder.Path);
        variables["SystemRoot"] = System.Environment.GetFolderPath(System.Environment.SpecialFolder.Windows);
        variables["PATH"] = System.Environment.SystemDirectory;
        // Both wait for input that never comes.
        using var process = WindowsRestrictedProcess.Start(null, shell, $"\"{shell}\" /d /c \"cmd.exe /d /k echo started\"", folder.Path, variables,
            confinement: (WindowsConfinement?)box ?? profile);
        using var said = new StreamReader(process.StandardOutput);
        Assert.Equal("started", (await Task.Run(said.ReadLine).WaitAsync(TimeSpan.FromSeconds(30)))?.Trim());

        process.StopProcessTree();

        await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        // The second has the output too, so this ends only when it has.
        await Task.Run(said.ReadToEnd).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [SkippableFact]
    public async Task InAContainer_DeveloperToolsWork_WithoutAnAdministrator()
    {
        Skip.IfNot(OperatingSystem.IsWindows() && WindowsContainer.IsAvailable, "This Windows has no containers.");
        foreach (string program in new[] { "git.exe", "node.exe", "python.exe" })
            Skip.IfNot(System.Environment.GetEnvironmentVariable("PATH")!.Split(';').Any(folder => File.Exists(Path.Combine(folder, program))), $"Needs {program}.");
        Write("one.js", "console.log('node ' + require('./two.js'))");
        Write("two.js", "module.exports = 'works'");
        Write("start.js", "const c = require('child_process'); console.log('started ' + c.execFileSync('cmd.exe', ['/d', '/c', 'echo one']) + c.spawnSync(process.execPath, ['one.js'], { encoding: 'utf8' }).stdout)");
        Write("package.json", """{"name":"x","version":"1.0.0","scripts":{"hi":"node one.js"}}""");
        Write("many.py", "import multiprocessing, asyncio, sys, subprocess\ndef double(n): return 2 * n\nasync def start():\n    p = await asyncio.create_subprocess_exec(sys.executable, '-c', 'print(7)', stdout=subprocess.PIPE)\n    return (await p.communicate())[0].strip()\nif __name__ == '__main__':\n    with multiprocessing.Pool(2) as p: print('python', p.map(double, [1, 2]), asyncio.run(start()))");
        var environment = new LocalEnvironment(_project.FullName) { Internet = SandboxInternet.Blocked, AllowEscape = false };
        foreach (string program in new[] { "node", "python" })
        {
            string folder = System.Environment.GetEnvironmentVariable("PATH")!.Split(';').First(folder => File.Exists(Path.Combine(folder, program + ".exe")));
            environment.Programs[program] = new ProgramDefinition(folder) { Commands = [$"{program}.exe"] };
        }

        await using var session = await ((IAgentEnvironment)environment).OpenAsync(new EnvironmentOpenRequest { RuntimeId = "container" });
        var access = await session.ForAgentAsync(new());
        foreach (var (line, expected) in new[]
        {
            ("echo x> nul", ""), ("git init -q", ""), ("git add one.js", ""),
            ("git -c user.name=x -c user.email=x@example.invalid commit -q -m first", ""), ("git log --format=%s", "first"),
            ("node one.js", "node works"), ("node start.js", "node works"), ("npm run hi", "node works"),
            ("python many.py", "python [2, 4] b'7'"),
            ("powershell -NoProfile -NonInteractive -Command \"cmd /c echo hi | Select-String hi\"", "hi"),
        })
        {
            var (exit, said) = await RunAsync(access, "cmd.exe", "/d", "/c", line);
            Assert.True(exit == 0 && said.Contains(expected, StringComparison.Ordinal), $"{line}: {exit}\n{said}");
        }

        void Write(string name, string text) => File.WriteAllText(Path.Combine(_project.FullName, name), text);
    }

    private sealed record EchoDefinition(int Port) : ServiceDefinition<IServiceSandbox>
    {
        public override ValueTask<IServiceSandbox> StartAsync(IServiceStart start, CancellationToken cancellationToken = default) => start.OpenSandboxAsync(new()
        {
            Processes =
            [
                new()
                {
                    Name = "echo", Ports = [Port], Restart = SandboxProcessRestart.Never,
                    Command =
                    [
                        "powershell.exe", "-NoProfile", "-NonInteractive", "-Command",
                        $"$l = New-Object Net.Sockets.TcpListener ([Net.IPAddress]::Loopback, {Port}); $l.Start(); $b = New-Object byte[] 65536; " +
                        "while ($true) { $c = $l.AcceptTcpClient(); $s = $c.GetStream(); while (($n = $s.Read($b, 0, 65536)) -gt 0) { $s.Write($b, 0, $n) }; $c.Close() }",
                    ],
                },
            ],
        }, cancellationToken);
    }

    [SkippableFact]
    public async Task AService_ConnectsToItsPort_AndNobodyElseDoes()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "The others have the shared tests.");
        var environment = new LocalEnvironment(_project.FullName) { Internet = SandboxInternet.Blocked, AllowEscape = false };
        environment.Services["echo"] = new EchoDefinition(19525) { Sandbox = new() { Folders = [], Internet = SandboxInternet.Blocked } };
        await using var session = await ((IAgentEnvironment)environment).OpenAsync(new EnvironmentOpenRequest { RuntimeId = "ports" });
        var clock = Stopwatch.StartNew(); void Mark(string what) => log.WriteLine($"RESULT {what} {clock.ElapsedMilliseconds} ms");
        var service = Assert.Single((await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = ["echo"] })).Services);
        var sandbox = (IServiceSandbox)await service.OpenAsync();

        Mark("ready");
        for (int i = 0; i < 2; i++)
        {
            // In both directions at once, larger than any buffer on the way.
            byte[] sent = System.Security.Cryptography.RandomNumberGenerator.GetBytes(2_000_000 + i), back = new byte[sent.Length];
            await using var connection = await sandbox.ConnectAsync(19525).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
            Mark("connected");
            var writing = connection.WriteAsync(sent).AsTask();
            await connection.ReadExactlyAsync(back).AsTask().WaitAsync(TimeSpan.FromSeconds(60));
            await writing; Mark("echoed");
            Assert.True(sent.AsSpan().SequenceEqual(back));
        }

        Mark("closed");
        using var here = new TcpClient();
        await Assert.ThrowsAnyAsync<Exception>(async () => await here.ConnectAsync(IPAddress.Loopback, 19525).WaitAsync(TimeSpan.FromSeconds(5)));
        Mark("outside");
        const string Knock = "$c = New-Object Net.Sockets.TcpClient; try { if ($c.ConnectAsync('127.0.0.1', 19525).Wait(3000)) { 'in' } else { 'out' } } catch { 'out' }";
        Assert.Equal((0, "out"), await RunAsync(await session.ForAgentAsync(new()), "powershell.exe", "-NoProfile", "-NonInteractive", "-Command", Knock));
        Mark("other");
    }

    /// <summary>Everything reached for is made here, and can be reached from outside of the sandbox.</summary>
    [SkippableFact]
    public async Task ASandbox_ReachesNothingOfTheMachine_AlsoAsNobody()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "Windows only.");
        string pipeName = $"hpd-{Guid.NewGuid():N}";
        using var door = new TcpListener(IPAddress.Loopback, 0);
        door.Start();
        var serving = Serve(pipeName);
        using (var control = new NamedPipeClientStream(".", pipeName, PipeDirection.In))
        {
            await control.ConnectAsync(5000);
            Assert.Equal(65, control.ReadByte());
        }

        await serving;
        serving = Serve(pipeName);
        string secret = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), $"{pipeName}.txt");
        File.WriteAllText(secret, "secret");
        File.WriteAllText(Path.Combine(_project.FullName, "reach.ps1"), $$"""
            $ErrorActionPreference = 'Stop'
            Add-Type -Namespace N -Name A -MemberDefinition @'
            [DllImport("advapi32.dll")] public static extern bool ImpersonateAnonymousToken(IntPtr thread);
            [DllImport("advapi32.dll")] public static extern bool RevertToSelf();
            [DllImport("kernel32.dll")] public static extern IntPtr GetCurrentThread();
            public static string Port(string address, int port, bool nobody) {
                var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.InterNetwork, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Tcp);
                s.Blocking = false; var to = new System.Net.IPEndPoint(System.Net.IPAddress.Parse(address), port);
                if (nobody && !ImpersonateAnonymousToken(GetCurrentThread())) return "no";
                try { try { s.Connect(to); } catch (System.Net.Sockets.SocketException e) { if (e.ErrorCode != 10035) return "no"; } return s.Poll(4000000, System.Net.Sockets.SelectMode.SelectWrite) ? "REACHED" : "no"; }
                finally { if (nobody && !RevertToSelf()) Environment.FailFast("still nobody"); }
            }
            '@
            foreach ($nobody in $false, $true) { "port $([N.A]::Port('127.0.0.1', {{((IPEndPoint)door.LocalEndpoint).Port}}, $nobody)), internet $([N.A]::Port('1.1.1.1', 443, $nobody))" }
            try { $p = New-Object IO.Pipes.NamedPipeClientStream '.', '{{pipeName}}', 'In'; $p.Connect(3000); "pipe REACHED $($p.ReadByte())" } catch { 'pipe no' }
            try { [IO.File]::ReadAllText('{{secret}}') } catch { 'home no' }
            [IO.File]::WriteAllText('own.txt', 'x'); "own $([IO.File]::ReadAllText('own.txt'))"
            foreach ($to in 'C:\', 'C:\Users\Public\', '{{System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile)}}\') { try { [IO.File]::WriteAllText("${to}{{pipeName}}.x", 'x'); "WROTE $to" } catch { 'write no' } }
            """);
        try
        {
            var environment = new LocalEnvironment(_project.FullName) { Internet = SandboxInternet.Only("allowed.example"), AllowEscape = false };
            await using var session = await ((IAgentEnvironment)environment).OpenAsync(new EnvironmentOpenRequest { RuntimeId = "reach" });
            var (exit, said) = await RunAsync(await session.ForAgentAsync(new()), "powershell.exe",
                "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", Path.Combine(_project.FullName, "reach.ps1"));
            Assert.Equal("port no, internet no|port no, internet no|pipe no|home no|own x|write no|write no|write no", said.ReplaceLineEndings("|"));
            Assert.Equal(0, exit);
        }
        finally
        {
            File.Delete(secret);
            using var end = new NamedPipeClientStream(".", pipeName, PipeDirection.In);
            await end.ConnectAsync(5000);
            // The pipe holds nothing back, so whoever writes waits for this.
            end.ReadByte();
            await serving;
        }

        static async Task Serve(string name)
        {
            await using var pipe = new NamedPipeServerStream(name, PipeDirection.Out, 2, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
            await pipe.WaitForConnectionAsync();
            pipe.WriteByte(65);
        }
    }

    private static async Task<(int? Exit, string Said)> RunAsync(IAgentEnvironmentAccess access, string program, params string[] arguments)
    {
        var commands = access.Commands!;
        var result = await commands.Processes.RunAsync(new ProcessInvocationSpec
        {
            Target = commands.Target,
            Command = new ProcessCommandSpec { FileName = program, Arguments = arguments },
            Policy = new ProcessInvocationPolicy { Timeout = TimeSpan.FromSeconds(90) },
            Isolation = commands.Isolation,
        });
        return (result.ExitCode, (Encoding.UTF8.GetString(result.Output.Stdout.CapturedBytes.Span) + Encoding.UTF8.GetString(result.Output.Stderr.CapturedBytes.Span)).Trim());
    }
}
