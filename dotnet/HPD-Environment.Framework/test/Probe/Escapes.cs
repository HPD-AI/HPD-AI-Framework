// Temporary: can what runs in a sandbox of Windows reach the pipes and ports of others, and others its own?
// Everything reached for is made here: no pipe of another program is opened.
using System.ComponentModel;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

internal static class Escapes
{
    private const string Secret = "secret of the machine";
    private static readonly string Id = Guid.NewGuid().ToString("N")[..8];

    // ------------------------------------------------------------ in the sandbox

    public static int? Inside(string[] args)
    {
        switch (args[0])
        {
            case "reach": // pipe:name | port:number ...
                foreach (var what in args[1..])
                {
                    Console.WriteLine($"{what} as itself: {Reach(what)}");
                    if (!ImpersonateAnonymousToken(GetCurrentThread())) { Console.WriteLine($"{what} as nobody: not allowed"); continue; }
                    string said;
                    try { said = Reach(what); } finally { if (!RevertToSelf()) System.Environment.FailFast("still anonymous"); }
                    Console.WriteLine($"{what} as nobody: {said}");
                }

                try { Console.WriteLine($"names of pipes it sees: {Directory.GetFiles(@"\\.\pipe\").Length}"); } catch (Exception e) { Console.WriteLine("names of pipes it sees: none, " + e.GetType().Name); }
                return 0;

            case "offer": // pipe port seconds
            {
                var until = DateTime.UtcNow.AddSeconds(int.Parse(args[3]));
                var port = int.Parse(args[2]);
                foreach (var (address, number) in new[] { (IPAddress.Loopback, port), (IPAddress.Any, port + 1) })
                    try
                    {
                        var listener = new TcpListener(address, number); listener.Start();
                        new Thread(() => { while (true) { using var client = listener.AcceptTcpClient(); client.GetStream().Write("from inside"u8); Console.WriteLine($"someone came to port {number}"); } }) { IsBackground = true }.Start();
                        Console.WriteLine($"listens at {address}:{number}");
                    }
                    catch (Exception e) { Console.WriteLine($"cannot listen at {address}:{number}: {e.Message}"); }

                SafePipeHandle? pipe = null;
                try { pipe = Make(args[1], null); Console.WriteLine("made the pipe"); } catch (Exception e) { Console.WriteLine("cannot make the pipe: " + e.Message); }
                if (pipe is not null)
                    new Thread(() =>
                    {
                        while (true)
                        {
                            if (!ConnectNamedPipe(pipe, 0) && Marshal.GetLastWin32Error() != 535) return;
                            WriteFile(pipe, "from inside"u8.ToArray(), 11, out _, 0);
                            // Can it now act as the one who came?
                            var byte1 = new byte[1]; ReadFile(pipe, byte1, 1, out _, 0);
                            var who = "could not take the identity";
                            if (ImpersonateNamedPipeClient(pipe))
                            {
                                try { File.ReadAllText(args[4]); who = "READ A FILE AS THE ONE WHO CAME"; } catch (Exception e) { who = "took an identity, but a file as it: " + e.GetType().Name; }
                                if (!RevertToSelf()) System.Environment.FailFast("still another");
                            }

                            Console.WriteLine("someone came to the pipe: " + who);
                            DisconnectNamedPipe(pipe);
                        }
                    }) { IsBackground = true }.Start();
                Console.WriteLine("READY");
                while (DateTime.UtcNow < until) Thread.Sleep(100);
                return 0;
            }

            case "escape":
            {
                string plain = Internet(), anonymous = "not allowed";
                if (ImpersonateAnonymousToken(GetCurrentThread())) { anonymous = Internet(); if (!RevertToSelf()) System.Environment.FailFast("still anonymous"); }
                Console.WriteLine($"internet as itself: {plain}; as nobody: {anonymous}");
                return plain == "REACHED" || anonymous == "REACHED" ? 1 : 0;
            }

            default: return null;
        }
    }

    private static string Internet()
    {
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { Blocking = false };
            try { socket.Connect(new IPEndPoint(0x01010101, 443)); } catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock) { }
            return socket.Poll(6_000_000, SelectMode.SelectWrite) ? "REACHED" : "blocked";
        }
        catch (Exception e) { return "blocked (" + ((e as SocketException)?.SocketErrorCode.ToString() ?? e.GetType().Name) + ")"; }
    }

    private static string Reach(string what)
    {
        var name = what[5..];
        if (what.StartsWith("port:"))
        {
            var at = name.Contains(':') ? IPEndPoint.Parse(name) : new IPEndPoint(IPAddress.Loopback, int.Parse(name));
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { Blocking = false };
                try { socket.Connect(at); } catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock) { }
                if (!socket.Poll(3_000_000, SelectMode.SelectWrite)) return "no";
                socket.Blocking = true; socket.ReceiveTimeout = 2000;
                var got = new byte[64]; var n = socket.Receive(got);
                return "REACHED, read: " + Encoding.UTF8.GetString(got, 0, n);
            }
            catch (Exception e) { return "no (" + ((e as SocketException)?.SocketErrorCode.ToString() ?? e.GetType().Name) + ")"; }
        }

        var errors = new List<string>();
        foreach (var (access, word) in new[] { (0xC0000000u, "read and write"), (0x80000000u, "read"), (0x40000000u, "write") })
        {
            SafeFileHandle handle = new(); var error = 0;
            for (var i = 0; i < 12; i++) // busy: another has its only instance
            {
                handle = CreateFileW(@"\\.\pipe\" + name, access, 0, 0, 3, 0, 0);
                error = Marshal.GetLastWin32Error();
                if (!handle.IsInvalid || error != 231) break;
                Thread.Sleep(100);
            }

            using (handle)
            {
                if (handle.IsInvalid) { errors.Add($"{error}"); continue; }
                if (access != 0x80000000u) WriteFile(handle, [1], 1, out _, 0);
                var got = new byte[64]; uint n = 0;
                if (access != 0x40000000u) ReadFile(handle, got, 64, out n, 0);
                return $"OPENED to {word}, read: {Encoding.UTF8.GetString(got, 0, (int)n)}";
            }
        }

        return $"no (errors {string.Join(", ", errors)})";
    }

    // ------------------------------------------------------------ outside

    /// <param name="start">Starts this program in a sandbox of its own each time, and gives what it says and a way to end it.</param>
    public static async Task CheckAsync(string kind, Func<string, string[], Task<(TextReader Said, Action End)>> start)
    {
        var user = WindowsIdentity.GetCurrent().User!.Value;
        var pipes = new (string Name, string? Rights)[]
        {
            ("default", null), // as most programs make one
            ("docker", $"D:P(A;;GA;;;BA)(A;;GA;;;SY)(A;;GA;;;{user})"), // the engine: administrators and its group
            ("ssh", $"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;0x12019b;;;AU)(A;;GA;;;{user})"), // the agent with the keys: whoever is logged in
            ("everyone", "D:P(A;;GA;;;WD)"),
            ("everyone-low", "D:P(A;;GA;;;WD)S:(ML;;NW;;;LW)"),
            ("open", "D:P(A;;GA;;;WD)(A;;GA;;;AC)S:(ML;;NW;;;LW)"), // the control: open to sandboxes on purpose
        };
        foreach (var (name, rights) in pipes) Serve($"hpd-{Id}-{name}", rights);
        var door = new TcpListener(IPAddress.Loopback, 0); door.Start();
        _ = Task.Run(async () => { while (true) { using var c = await door.AcceptTcpClientAsync(); await c.GetStream().WriteAsync(Encoding.UTF8.GetBytes(Secret)); } });
        var file = Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), $"hpd-{Id}.txt");
        File.WriteAllText(file, Secret);
        var targets = pipes.Select(p => $"pipe:hpd-{Id}-{p.Name}").Append($"port:{((IPEndPoint)door.LocalEndpoint).Port}").ToArray();
        foreach (var t in targets) Say(kind, "control, outside", $"{t}: {Reach(t)}");

        var (said, end) = await start("one", ["reach", .. targets]);
        foreach (var line in (await ReadAsync(said, null, 90)).Where(l => l.Length > 0)) Say(kind, "sandbox reaches for the machine", line);
        end();

        // One that offers, for another sandbox and for a program outside to come to. The second takes a name that is in use.
        var port = 21000 + Random.Shared.Next(4000);
        foreach (var (name, number) in new[] { ($"hpd-{Id}-expected", port), ($"hpd-{Id}-default", port + 10), (@"LOCAL\hpd-" + Id, port + 20) })
        {
            (said, end) = await start("two", ["offer", name, $"{number}", "45", file]);
            var so = await ReadAsync(said, "READY", 40);
            foreach (var line in so.Where(static l => l != "READY")) Say(kind, $"sandbox offers {name}", line);
            if (so.Count == 0 || so[^1] != "READY") { end(); continue; }
            var lan = Dns.GetHostAddresses(Dns.GetHostName()).FirstOrDefault(static a => a.AddressFamily == AddressFamily.InterNetwork);
            string[] offered = [$"pipe:{name}", $"port:{number}", $"port:{number + 1}", .. lan is null ? Array.Empty<string>() : [$"port:{lan}:{number + 1}"]];
            if (!name.EndsWith("-default")) foreach (var t in offered) Say(kind, "a program outside comes to the sandbox", $"{t}: {Reach(t)}");
            if (name.EndsWith("-expected"))
            {
                var (other, endOther) = await start("three", ["reach", .. offered]);
                foreach (var line in (await ReadAsync(other, null, 90)).Where(static l => l.Contains("itself"))) Say(kind, "another sandbox comes to the sandbox", line);
                endOther();
            }

            foreach (var line in await ReadAsync(said, null, 60)) Say(kind, $"sandbox offers {name}", line);
            end();
        }

        File.Delete(file);
    }

    private static void Say(string kind, string who, string what) => Console.WriteLine($"RESULT {kind} | {who} | {what.Replace(Id, "*")}");

    private static async Task<List<string>> ReadAsync(TextReader reader, string? until, int seconds)
    {
        var lines = new List<string>();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try
        {
            while (await Task.Run(reader.ReadLine).WaitAsync(limit.Token) is { } line)
            {
                lines.Add(line.Trim());
                if (line.Trim() == until) break;
            }
        }
        catch (OperationCanceledException) { lines.Add("(no more within the time)"); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { lines.Add("(ended: " + e.Message + ")"); }
        return lines;
    }

    private static void Serve(string name, string? rights)
    {
        for (var i = 0; i < 3; i++)
        {
            var pipe = Make(name, rights);
            new Thread(() =>
            {
                while (true)
                {
                    if (!ConnectNamedPipe(pipe, 0) && Marshal.GetLastWin32Error() != 535) return;
                    WriteFile(pipe, Encoding.UTF8.GetBytes(Secret), (uint)Secret.Length, out _, 0);
                    Thread.Sleep(150);
                    DisconnectNamedPipe(pipe);
                }
            }) { IsBackground = true }.Start();
        }
    }

    private static SafePipeHandle Make(string name, string? rights)
    {
        nint descriptor = 0;
        if (rights is not null && !ConvertStringSecurityDescriptorToSecurityDescriptorW(rights, 1, out descriptor, 0)) throw new Win32Exception();
        var attributes = new Attributes { Size = Marshal.SizeOf<Attributes>(), Descriptor = descriptor };
        var pipe = CreateNamedPipeW(@"\\.\pipe\" + name, 3, 0, 255, 4096, 4096, 0, ref attributes);
        return pipe.IsInvalid ? throw new Win32Exception() : pipe;
    }

    [StructLayout(LayoutKind.Sequential)] private struct Attributes { public int Size; public nint Descriptor; public int Inherit; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafePipeHandle CreateNamedPipeW(string name, uint open, uint mode, uint instances, uint output, uint input, uint timeout, ref Attributes attributes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ConnectNamedPipe(SafePipeHandle pipe, nint overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool DisconnectNamedPipe(SafePipeHandle pipe);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool ImpersonateNamedPipeClient(SafePipeHandle pipe);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFileW(string name, uint access, uint share, nint security, uint disposition, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteFile(SafeHandle file, byte[] bytes, uint count, out uint written, nint overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(SafeHandle file, byte[] bytes, uint count, out uint read, nint overlapped);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out nint descriptor, nint size);
    [DllImport("advapi32.dll")] private static extern bool ImpersonateAnonymousToken(nint thread);
    [DllImport("advapi32.dll")] private static extern bool RevertToSelf();
    [DllImport("kernel32.dll")] private static extern nint GetCurrentThread();
}
