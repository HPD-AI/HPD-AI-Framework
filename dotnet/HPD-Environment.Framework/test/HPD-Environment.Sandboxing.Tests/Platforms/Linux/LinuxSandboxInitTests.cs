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
    public async Task A_command_reaches_no_Unix_socket_outside_and_no_virtual_machine(string size, int socketcall)
    {
        using var outside = Listen("outside");
        string program = await CompileAsync(size, socketcall);

        // The older call hides what kind of socket it is for, so it opens none. Nobody listens for the command (111), or it is refused (13).
        (await RunAsync(ProcessIsolationPolicy.Default.UnixSockets, program)).Should().Be((0, socketcall == 0
            ? "unix 0, outside 111, datagram 13, pair 13, raw pair 13, stream pair 0, internet 0, machine 13\n"
            : "unix 13, outside 13, datagram 13, pair 13, raw pair 13, stream pair 13, internet 13, machine 13\n"));
        (await RunAsync(new UnixSocketAccessPolicy { AllowAll = true }, program)).Should().Be((0, socketcall == 0
            ? "unix 0, outside 0, datagram 0, pair 0, raw pair 0, stream pair 0, internet 0, machine 13\n"
            : "unix 13, outside 13, datagram 13, pair 13, raw pair 13, stream pair 13, internet 13, machine 13\n"));
    }

    /// <summary>With the network of the machine, a socket of the sandbox's own cannot be told from one outside.</summary>
    [SkippableFact]
    public async Task With_all_of_the_internet_a_command_opens_no_Unix_socket()
    {
        using var outside = Listen("outside");
        string program = await CompileAsync("-m64", 0);

        (await RunAsync(Plan(ProcessIsolationPolicy.Default.UnixSockets, null, NetworkEgressMode.Unrestricted), false, program))
            .Output.Should().StartWith("unix 13, outside 9");
    }

    /// <summary>As a language server and what it starts do. The last one goes on while the path leads to the socket outside every other moment.</summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Programs_of_a_command_reach_each_other_by_Unix_sockets(bool domains)
    {
        RequireTools();
        Skip.IfNot(File.Exists("/usr/bin/python3") && (!domains || LinuxProcessDomain.IsAvailable), "Needs python3, and Landlock.");
        using var outside = Listen("outside");
        await File.WriteAllTextAsync(Path.Combine(_directory, "talk.py"), """
            import os, signal, socket, subprocess, sys, threading, time
            UNIX = socket.AF_UNIX
            outside = sys.argv[1]
            def connect(path, kind=socket.SOCK_STREAM):
                client = socket.socket(UNIX, kind)
                client.connect(path)
                return client
            def talk(path, kind=socket.SOCK_STREAM):
                with socket.socket(UNIX, kind) as server:
                    server.bind(path)
                    server.listen(1)
                    client = connect(path, kind)
                    server.accept()[0].send(b"hello")
                    return client.recv(9).decode(), client.getpeername()
            def reason(path):
                try: connect(path)
                except OSError as error: return error.strerror
                return "CONNECTED"
            def reason_of(action):
                try: action()
                except TimeoutError: return "gave up"
                except OSError as error: return error.strerror
                return "CONNECTED"
            os.chdir("/tmp")
            print(talk("/tmp/full"), talk("relative"), talk("\0name")[0], talk("/tmp/packets", socket.SOCK_SEQPACKET)[0])
            print(reason("/tmp/none"), "|", reason("/tmp/full"), "|", reason(outside))
            os.symlink(outside, "/tmp/link")
            print(reason("/tmp/link"))
            # One that waits is not asked for twice when signals come.
            server = socket.socket(UNIX); server.bind("/tmp/busy"); server.listen(0); first = connect("/tmp/busy")
            signal.signal(signal.SIGALRM, lambda *_: None); signal.siginterrupt(signal.SIGALRM, False); signal.setitimer(signal.ITIMER_REAL, 0.02, 0.02)
            threading.Timer(0.3, lambda: [server.accept() for _ in range(2)]).start()
            connect("/tmp/busy"); signal.setitimer(signal.ITIMER_REAL, 0)
            print("waited")
            # One that gives up is let go, and nobody goes on waiting for it.
            def give_up(*_): raise TimeoutError
            fill = connect("/tmp/busy"); signal.signal(signal.SIGALRM, give_up); signal.setitimer(signal.ITIMER_REAL, 0.1)
            print(reason_of(lambda: connect("/tmp/busy")))
            # The first process makes the connections, each in a thread of its own.
            def threads(): return next(line.split()[1] for line in open(f"/proc/{os.getppid()}/status") if line.startswith("Threads:"))
            end = time.time() + 5
            while threads() != "1" and time.time() < end: time.sleep(0.02)
            print(threads())
            # A connection that waits is not given up because of signals, however often they come.
            def many(number):
                path = f"/tmp/many{number}"
                full = socket.socket(UNIX); full.bind(path); full.listen(0)
                signal.signal(signal.SIGALRM, lambda *_: None); signal.siginterrupt(signal.SIGALRM, False)
                failed = 0
                for _ in range(12):
                    first = connect(path)
                    threading.Timer(0.06, lambda: [full.accept() for _ in range(2)]).start()
                    signal.setitimer(signal.ITIMER_REAL, 0.0005, 0.0005)
                    try: connect(path)
                    except OSError: failed += 1
                    signal.setitimer(signal.ITIMER_REAL, 0)
                    time.sleep(0.01)
                return failed
            children = []
            for number in range(8):
                child = os.fork()
                if child == 0: os._exit(many(number))
                children.append(child)
            print(sum(os.waitstatus_to_exitcode(os.waitpid(child, 0)[1]) for child in children), "given up")
            # TCP is as it was.
            tcp = socket.create_server(("127.0.0.1", 0))
            other = socket.create_server(("127.0.0.1", 0)); twice = socket.create_connection(tcp.getsockname())
            print(reason_of(lambda: twice.connect(other.getsockname())))
            print(twice.getpeername() == tcp.getsockname(), reason_of(lambda: socket.create_connection(("127.0.0.1", 9))))
            own = socket.socket(UNIX); own.bind("/tmp/own"); own.listen(50)
            threading.Thread(target=lambda: [own.accept()[0].close() for _ in iter(int, 1)], daemon=True).start()
            def switch():
                while True:
                    for path in (outside, "/tmp/own"):
                        os.symlink(path, "/tmp/next"); os.rename("/tmp/next", "/tmp/switched")
            os.symlink("/tmp/own", "/tmp/switched")
            threading.Thread(target=switch, daemon=True).start()
            seen, end = set(), time.time() + 1.5
            while time.time() < end:
                try: seen.add(connect("/tmp/switched").getpeername())
                except OSError as error: seen.add(error.strerror)
            print(sorted(seen), flush=True)
            os._exit(0)
            """.ReplaceLineEndings("\n"));

        var (code, output) = await RunAsync(Plan(ProcessIsolationPolicy.Default.UnixSockets, null), domains,
            "/usr/bin/python3", Path.Combine(_directory, "talk.py"), Path.Combine(_directory, "outside"), $"{domains}");

        output.Should().Be("""
            ('hello', '/tmp/full') ('hello', 'relative') hello hello
            No such file or directory | Connection refused | Connection refused
            Connection refused
            waited
            gave up
            1
            0 given up
            Transport endpoint is already connected
            True Connection refused
            ['/tmp/own', 'Connection refused']

            """.ReplaceLineEndings("\n"));
        code.Should().Be(0);
        outside.Poll(0, SelectMode.SelectRead).Should().BeFalse("nobody connected");
    }

    /// <summary>
    /// A container on a kernel without domains. The first process cannot find the programs in <c>/proc</c> there, so they get no Unix sockets.
    /// Everything else goes on.
    /// </summary>
    [SkippableFact]
    public async Task In_a_container_without_domains_only_Unix_sockets_are_missing()
    {
        RequireTools();
        Skip.IfNot(File.Exists("/usr/bin/python3"), "Needs python3.");
        await using var manager = new SandboxIsolationManager(new LinuxSandboxHost { InContainer = true, ProcessDomains = false });
        var command = await manager.WrapCommandAsync(CommandInvocation.From("/usr/bin/python3", ["-c", """
            import socket
            server = socket.create_server(("127.0.0.1", 0))
            socket.create_connection(server.getsockname())
            try: socket.socket(socket.AF_UNIX)
            except OSError as error: print("connected,", error.strerror)
            """.ReplaceLineEndings("\n")], "/"), Plan(ProcessIsolationPolicy.Default.UnixSockets, null));

        (await StartAsync(command)).Should().Be((0, "connected, Permission denied\n"));
    }

    /// <summary>The kernel finds it by a number, whoever made it, so neither files nor the network keep it apart.</summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Shared_memory_of_others_is_not_there(bool inContainer)
    {
        RequireTools();
        Skip.IfNot(File.Exists("/usr/bin/python3"), "Needs python3.");
        int key = Random.Shared.Next(1, int.MaxValue);
        string Script(string action) => $"""
            import ctypes
            kernel = ctypes.CDLL(None)
            {action}
            """.ReplaceLineEndings("\n");
        string find = $"kernel.shmget({key}, 4096, 0) >= 0";
        await using var manager = new SandboxIsolationManager(new LinuxSandboxHost { InContainer = inContainer, ProcessDomains = false });
        var command = await manager.WrapCommandAsync(CommandInvocation.From("/usr/bin/python3",
            ["-c", Script($"print({find}, kernel.shmget({key}, 4096, 0o1600) >= 0, {find})")], "/"),
            Plan(ProcessIsolationPolicy.Default.UnixSockets, null));
        using var outside = Process.Start(new ProcessStartInfo("/usr/bin/python3",
            ["-c", Script($"identifier = kernel.shmget({key}, 4096, 0o1666); print({find}, flush=True); input(); kernel.shmctl(identifier, 0, None)")])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true,
        })!;
        try
        {
            (await outside.StandardOutput.ReadLineAsync()).Should().Be("True");
            (await StartAsync(command)).Should().Be((0, "False True True\n"));
        }
        finally
        {
            await outside.StandardInput.WriteLineAsync();
            await outside.WaitForExitAsync();
        }
    }

    private Socket Listen(string name)
    {
        var listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        listener.Bind(new UnixDomainSocketEndPoint(Path.Combine(_directory, name)));
        listener.Listen();
        return listener;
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
        bool arm = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.Arm64;
        Skip.IfNot(File.Exists("/usr/bin/gcc") && !(arm && size == "-m32"), "Needs gcc, and for a 32-bit program one that makes them.");
        string source = Path.Combine(_directory, "sockets.c"), program = Path.Combine(_directory, "sockets");
        await File.WriteAllTextAsync(source, """
            #ifdef __x86_64__
            enum { WRITE = 1, EXIT = 60, SOCKET = 41, PAIR = 53, CONNECT = 42 };
            static long call(long n, long a, long b, long c, long d) {
                long r; register long r10 __asm__("r10") = d;
                __asm__ volatile("syscall" : "=a"(r) : "a"(n), "D"(a), "S"(b), "d"(c), "r"(r10) : "rcx", "r11", "memory"); return r;
            }
            #elif defined(__aarch64__)
            enum { WRITE = 64, EXIT = 93, SOCKET = 198, PAIR = 199, CONNECT = 203 };
            static long call(long n, long a, long b, long c, long d) {
                register long x8 __asm__("x8") = n; register long x0 __asm__("x0") = a; register long x1 __asm__("x1") = b;
                register long x2 __asm__("x2") = c; register long x3 __asm__("x3") = d;
                __asm__ volatile("svc 0" : "+r"(x0) : "r"(x8), "r"(x1), "r"(x2), "r"(x3) : "memory", "cc"); return x0;
            }
            #else
            enum { WRITE = 4, EXIT = 1, SOCKET = 359, PAIR = 360, CONNECT = 362 };
            static long call(long n, long a, long b, long c, long d) {
                long r; __asm__ volatile("int $0x80" : "=a"(r) : "a"(n), "b"(a), "c"(b), "d"(c), "S"(d) : "memory"); return r;
            }
            #endif
            static long use(int pair, long domain, long type) {
                static int ends[2]; long arguments[4] = { domain, type, 0, (long)ends };
                long r = SOCKETCALL ? call(102, pair ? 8 : 1, (long)arguments, 0, 0) : call(pair ? PAIR : SOCKET, domain, type, 0, (long)ends);
                return r < 0 ? -r : 0;
            }
            static long reach(void) {
                static struct { unsigned short family; char path[108]; } address = { 1, OUTSIDE };
                long socket = call(SOCKET, 1, 1, 0, 0), arguments[3] = { socket, (long)&address, sizeof address };
                long r = SOCKETCALL ? call(102, 3, (long)arguments, 0, 0) : call(CONNECT, socket, (long)&address, sizeof address, 0);
                return r < 0 ? -r : 0;
            }
            static void say(const char *text, long number) {
                int length = 0; while (text[length]) length++;
                call(WRITE, 1, (long)text, length, 0);
                char digits[3]; int first = 3;
                do digits[--first] = (char)('0' + number % 10); while (number /= 10);
                call(WRITE, 1, (long)(digits + first), 3 - first, 0);
            }
            void _start(void) {
                say("unix ", use(0, 1, 1)); say(", outside ", reach()); say(", datagram ", use(0, 1, 2));
                say(", pair ", use(1, 1, 2 | 02000000)); say(", raw pair ", use(1, 1, 3)); say(", stream pair ", use(1, 1, 1));
                say(", internet ", use(0, 2, 1)); say(", machine ", use(0, 40, 1));
                call(WRITE, 1, (long)"\n", 1, 0); call(EXIT, 0, 0, 0, 0);
            }
            """);
        var (code, _) = await StartAsync(new PreparedSandboxCommand("gcc",
            [.. arm ? [] : (string[])[size], "-O1", "-fno-stack-protector", "-nostdlib", "-static", $"-DSOCKETCALL={socketcall}", $"-DOUTSIDE=\"{Path.Combine(_directory, "outside")}\"", "-o", program, source]));
        code.Should().Be(0);
        return program;
    }

    private Task<(int Code, string Output)> RunAsync(UnixSocketAccessPolicy sockets, string program, params string[] arguments) =>
        RunAsync(Plan(sockets, null), false, program, arguments);

    /// <summary>With domains it runs as in a container.</summary>
    private static async Task<(int Code, string Output)> RunAsync(SandboxIsolationPlan plan, bool domains, string program, params string[] arguments)
    {
        RequireTools();
        await using var manager = new SandboxIsolationManager(new LinuxSandboxHost { InContainer = domains, ProcessDomains = domains });
        var command = await manager.WrapCommandAsync(CommandInvocation.From(program, arguments, "/"), plan);
        return await StartAsync(command);
    }

    /// <summary>Reads the test's folder, which is in the host's /tmp, except what is hidden in it.</summary>
    private SandboxIsolationPlan Plan(
        UnixSocketAccessPolicy sockets, string? domain, NetworkEgressMode mode = NetworkEgressMode.Blocked) => SandboxIsolationCompiler.Compile(ProcessIsolationPolicy.Default with
    {
        Mode = ProcessIsolationMode.Isolated,
        UnixSockets = sockets,
        Network = domain is null ? ProcessIsolationPolicy.Default.Network with { Mode = mode } : new NetworkEgressPolicy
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
