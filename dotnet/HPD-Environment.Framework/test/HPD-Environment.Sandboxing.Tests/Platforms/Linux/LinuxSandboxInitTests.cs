namespace HPD.Environment.Sandboxing.Tests.Platforms.Linux;

using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using FluentAssertions;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using HPD.Environment.Sandboxing.Platforms.Linux;

/// <summary>What a command in a Linux sandbox can and cannot do, asked of real programs.</summary>
public sealed class LinuxSandboxInitTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("hpd-init-test-").FullName;

    public void Dispose() => Directory.Delete(_directory, recursive: true);

    /// <summary>Programs of either size: the 32-bit ones have other call numbers, and an older call for all sockets at once.</summary>
    [SkippableTheory]
    [InlineData("-m64", 0)]
    [InlineData("-m32", 0)]
    [InlineData("-m32", 1)]
    public async Task A_command_opens_no_Unix_or_virtual_machine_socket(string size, int socketcall)
    {
        string program = await CompileAsync(size, socketcall);

        // The older call hides what kind of socket it is for, so it opens none.
        string others = socketcall == 0 ? "stream pair 0, internet 0, machine 13" : "stream pair 13, internet 13, machine 13";
        (await RunAsync(ProcessIsolationPolicy.Default.UnixSockets, program)).Should().Be((0, $"unix 13, datagram pair 13, {others}\n"));
        (await RunAsync(new UnixSocketAccessPolicy { AllowAll = true }, program))
            .Should().Be((0, (socketcall == 0 ? "unix 0, datagram pair 0" : "unix 13, datagram pair 13") + $", {others}\n"));
    }

    [SkippableFact]
    public async Task A_command_starts_children_and_its_exit_code_comes_back()
    {
        var (code, output) = await RunAsync(ProcessIsolationPolicy.Default.UnixSockets, "/bin/sh", "-c", "sh -c 'exit 3'; echo $?; (sleep 60 &) ; exit 7");

        output.Should().Be("3\n");
        code.Should().Be(7, "what the command leaves behind ends with it");
    }

    [SkippableFact]
    public async Task A_command_cannot_look_into_process_1_nor_uncover_a_hidden_folder()
    {
        string hidden = Path.Combine(_directory, "hidden");
        Directory.CreateDirectory(hidden);
        await File.WriteAllTextAsync(Path.Combine(hidden, "secret"), "secret");

        var (_, output) = await RunAsync(ProcessIsolationPolicy.Default.UnixSockets, "/bin/sh", "-c",
            $"head -c1 /proc/1/environ >/dev/null 2>&1 && echo traced; umount {hidden} 2>/dev/null; cat {hidden}/secret 2>/dev/null; grep NoNewPrivs /proc/self/status");

        output.Should().Be("NoNewPrivs:\t1\n");
    }

    /// <summary>Many connections at once, in both directions, larger than any buffer on the way.</summary>
    [SkippableFact]
    public async Task Connections_to_the_filter_carry_every_byte()
    {
        RequireTools();
        Skip.IfNot(File.Exists("/usr/bin/curl"), "Needs curl.");
        byte[] content = RandomNumberGenerator.GetBytes(20_000_000);
        await File.WriteAllBytesAsync(Path.Combine(_directory, "upload"), content);
        using var origin = new HttpListener();
        int port = FreePort();
        origin.Prefixes.Add($"http://127.0.0.1:{port}/");
        origin.Start();
        _ = EchoAsync(origin);
        await using var manager = new SandboxIsolationManager();
        string expected = Convert.ToHexString(SHA256.HashData(content)).ToLowerInvariant();

        var command = await manager.WrapCommandAsync(
            CommandInvocation.From("/bin/sh", ["-c",
                $"for i in 1 2 3 4 5 6; do (curl -sS --noproxy '' --data-binary @{_directory}/upload http://127.0.0.1:{port}/ | sha256sum | cut -d' ' -f1) & done; wait"], "/"),
            Plan(ProcessIsolationPolicy.Default.UnixSockets, "127.0.0.1"), null);
        var (_, output) = await StartAsync(command);

        output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().Equal(Enumerable.Repeat(expected, 6));
    }

    private static async Task EchoAsync(HttpListener origin)
    {
        while (origin.IsListening)
        {
            HttpListenerContext context;
            try { context = await origin.GetContextAsync(); }
            catch (Exception error) when (error is HttpListenerException or ObjectDisposedException) { return; }
            _ = Task.Run(async () =>
            {
                using var body = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(body);
                context.Response.ContentLength64 = body.Length;
                body.Position = 0;
                await body.CopyToAsync(context.Response.OutputStream);
                context.Response.Close();
            });
        }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static void RequireTools() => Skip.IfNot(
        OperatingSystem.IsLinux() && File.Exists("/usr/bin/bwrap") && LinuxSandboxInit.Find() is not null, "Needs bubblewrap.");

    /// <summary>A program without a C library, because the 32-bit one is rarely installed.</summary>
    private async Task<string> CompileAsync(string size, int socketcall)
    {
        RequireTools();
        Skip.IfNot(System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64 && File.Exists("/usr/bin/gcc"), "Needs gcc on x64.");
        string source = Path.Combine(_directory, "sockets.c"), program = Path.Combine(_directory, "sockets");
        await File.WriteAllTextAsync(source, """
            #ifdef __x86_64__
            enum { WRITE = 1, EXIT = 60, SOCKET = 41, PAIR = 53 };
            static long call(long n, long a, long b, long c, long d) {
                long r; register long r10 __asm__("r10") = d;
                __asm__ volatile("syscall" : "=a"(r) : "a"(n), "D"(a), "S"(b), "d"(c), "r"(r10) : "rcx", "r11", "memory"); return r;
            }
            #else
            enum { WRITE = 4, EXIT = 1, SOCKET = 359, PAIR = 360 };
            static long call(long n, long a, long b, long c, long d) {
                long r; __asm__ volatile("int $0x80" : "=a"(r) : "a"(n), "b"(a), "c"(b), "d"(c), "S"(d) : "memory"); return r;
            }
            #endif
            static long use(int pair, long domain, long type) {
                static int ends[2]; long arguments[4] = { domain, type, 0, (long)ends };
                long r = SOCKETCALL ? call(102, pair ? 8 : 1, (long)arguments, 0, 0) : call(pair ? PAIR : SOCKET, domain, type, 0, (long)ends);
                return r < 0 ? -r : 0;
            }
            static void say(const char *text, long number) {
                int length = 0; while (text[length]) length++;
                call(WRITE, 1, (long)text, length, 0);
                char digits[2] = { (char)('0' + number / 10), (char)('0' + number % 10) };
                call(WRITE, 1, (long)(number > 9 ? digits : digits + 1), number > 9 ? 2 : 1, 0);
            }
            void _start(void) {
                say("unix ", use(0, 1, 1)); say(", datagram pair ", use(1, 1, 2 | 02000000)); say(", stream pair ", use(1, 1, 1));
                say(", internet ", use(0, 2, 1)); say(", machine ", use(0, 40, 1));
                call(WRITE, 1, (long)"\n", 1, 0); call(EXIT, 0, 0, 0, 0);
            }
            """);
        var (code, _) = await StartAsync(new PreparedSandboxCommand("gcc",
            [size, "-O1", "-fno-stack-protector", "-nostdlib", "-static", $"-DSOCKETCALL={socketcall}", "-o", program, source]));
        code.Should().Be(0);
        return program;
    }

    private async Task<(int Code, string Output)> RunAsync(UnixSocketAccessPolicy sockets, string program, params string[] arguments)
    {
        RequireTools();
        await using var manager = new SandboxIsolationManager();
        var command = await manager.WrapCommandAsync(CommandInvocation.From(program, arguments, "/"), Plan(sockets, null));
        return await StartAsync(command);
    }

    /// <summary>Reads the test's folder, which is in the host's /tmp, except what is hidden in it.</summary>
    private SandboxIsolationPlan Plan(UnixSocketAccessPolicy sockets, string? domain) => SandboxIsolationCompiler.Compile(ProcessIsolationPolicy.Default with
    {
        Mode = ProcessIsolationMode.Isolated,
        UnixSockets = sockets,
        Network = domain is null ? ProcessIsolationPolicy.Default.Network : new NetworkEgressPolicy
        {
            Mode = NetworkEgressMode.Filtered,
            AllowedDomains = [new DomainRule { Pattern = domain }],
            RequireProxyMediation = true,
        },
        Filesystem = ProcessIsolationPolicy.Default.Filesystem with
        {
            Rules =
            [
                new PathAccessRule { Kind = PathAccessRuleKind.AllowWrite, Path = new HostPath(_directory) },
                new PathAccessRule { Kind = PathAccessRuleKind.DenyRead, Path = new HostPath(Path.Combine(_directory, "hidden")) },
            ],
        },
    });

    /// <summary>Waits on the thread that started the command, because the sandbox ends with that thread.</summary>
    private static Task<(int Code, string Output)> StartAsync(PreparedSandboxCommand command) => Task.Factory.StartNew(() =>
    {
        using var process = Process.Start(new ProcessStartInfo(command.FileName, command.ArgumentList)
        {
            RedirectStandardOutput = true, WorkingDirectory = "/",
        })!;
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output);
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
