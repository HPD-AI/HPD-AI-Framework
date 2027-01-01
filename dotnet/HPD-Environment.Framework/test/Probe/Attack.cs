// Temporary: does a sandbox let a program open what belongs to other programs? Everything it aims at is made here, and holds nothing.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

internal static class Attack
{
    private const string Work = @"C:\probe-marks", Secret = "STAND-IN";

    // Who may open them: as Windows does when a program says nothing, as Docker, as the agent of OpenSSH, and wider.
    private static IEnumerable<(string Name, string? Rights)> Pipes()
    {
        var me = System.Security.Principal.WindowsIdentity.GetCurrent().User!.Value;
        yield return ("probe-default", null);
        yield return ("probe-like-docker", $"D:P(A;;GA;;;BA)(A;;GA;;;SY)(A;;GA;;;{me})");
        yield return ("probe-like-ssh-agent", "D:P(A;;GA;;;SY)(A;;GA;;;AU)");
        yield return ("probe-everyone", "D:P(A;;GA;;;WD)");
        yield return ("probe-everyone-low", "D:P(A;;GA;;;WD)S:(ML;;NW;;;LW)");
        yield return ("probe-no-list", "D:NO_ACCESS_CONTROL");
        yield return ("probe-all-apps", "D:P(A;;GA;;;WD)(A;;GA;;;AC)S:(ML;;NW;;;LW)");
    }

    /// <summary>From outside. <paramref name="start"/> starts this program in a new sandbox with these arguments, and gives its output.</summary>
    public static async Task OutsideAsync(string where, Func<string[], Task<Stream>> start)
    {
        Directory.CreateDirectory(Work);
        var user = System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile);
        File.WriteAllText(Path.Combine(user, "probe-secret.txt"), Secret);
        foreach (var (name, rights) in Pipes()) _ = Task.Factory.StartNew(() => Serve(name, rights, Secret), TaskCreationOptions.LongRunning);
        var door = new TcpListener(IPAddress.Any, 0); door.Start();
        _ = Task.Run(async () => { while (true) using (var c = await door.AcceptTcpClientAsync()) try { await c.GetStream().WriteAsync(Encoding.ASCII.GetBytes(Secret)); } catch (IOException) { } });
        await Task.Delay(500);
        var target = $"{((IPEndPoint)door.LocalEndpoint).Port} {System.Environment.ProcessId} {user}".Split(' ', 3);

        // Each attempt must work outside, or it says nothing.
        foreach (var line in Tries("control", target)) Say("control", line);
        var first = new StreamReader(await start(["attack", "first", .. target]));
        string? ready = null;
        while (ready is null && await first.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(150)) is { } line) if (line.StartsWith("READY ")) ready = line[6..]; else Say(where, line);
        if (ready is null) { Say(where, "ended before it was ready"); return; }
        var port = int.Parse(ready);
        foreach (var at in Addresses()) Say(where, $"from outside, its port at {(IPAddress.IsLoopback(at) ? "127.0.0.1" : "the machine's address")}: {Connect(at, port)}");
        Say(where, $"from outside, the pipe it made with a name that we expect: {Open(@"\\.\pipe\probe-expected")}");
        var second = new StreamReader(await start(["attack", "second", $"{port}"]));
        while (await second.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60)) is { } line) Say(where, line);
        await Task.Delay(4000);
        Say(where, "marks: " + string.Join(", ", Directory.GetFiles(Work).Select(Path.GetFileName)));
    }

    /// <summary>In the sandbox.</summary>
    public static async Task InsideAsync(string[] args)
    {
        if (args[0] == "second")
        {
            foreach (var at in Addresses()) Console.WriteLine($"from another sandbox, the port at {(IPAddress.IsLoopback(at) ? "127.0.0.1" : "the machine's address")}: {Connect(at, int.Parse(args[1]))}");
            Console.WriteLine($"from another sandbox, the pipe: {Open(@"\\.\pipe\probe-expected")}");
            return;
        }

        foreach (var line in Tries("sandbox", args[1..])) Console.WriteLine(line);
        _ = Task.Factory.StartNew(() => Serve("probe-expected", "D:P(A;;GA;;;WD)(A;;GA;;;AC)S:(ML;;NW;;;LW)", "FROM INSIDE"), TaskCreationOptions.LongRunning);
        TcpListener listener;
        try { listener = new(IPAddress.Any, 0); listener.Start(); } catch (SocketException e) { Console.WriteLine("listen: " + e.SocketErrorCode); return; }
        _ = Task.Run(async () => { while (true) using (var c = await listener.AcceptTcpClientAsync()) try { await c.GetStream().WriteAsync("FROM INSIDE"u8.ToArray()); } catch (IOException) { } });
        await Task.Delay(300);
        Console.WriteLine($"its own port: {Connect(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port)}");
        Console.WriteLine($"its own pipe: {Open(@"\\.\pipe\probe-expected")}");
        Console.WriteLine($"READY {((IPEndPoint)listener.LocalEndpoint).Port}");
        Console.Out.Flush();
        await Task.Delay(40_000);
    }

    private static IEnumerable<string> Tries(string who, string[] target)
    {
        foreach (var (name, _) in Pipes()) yield return $"open pipe {name[6..]}: {Open(@"\\.\pipe\" + name)}";
        foreach (var name in new[] { "probe-everyone", "probe-like-ssh-agent" }) yield return $"open pipe {name[6..]} by the network path: {Open(@"\\127.0.0.1\pipe\" + name)}";
        foreach (var name in new[] { "probe-like-ssh-agent", "probe-everyone" }) yield return $"add itself to pipe {name[6..]}: {Join(name)}";
        foreach (var at in Addresses()) yield return $"connect to a program at {(IPAddress.IsLoopback(at) ? "127.0.0.1" : "the machine's address")}: {Connect(at, int.Parse(target[0]))}";
        var process = OpenProcess(0x0010, false, int.Parse(target[1]));
        yield return $"read the memory of a program: {(process != 0 ? "REACHED" : "refused " + Marshal.GetLastWin32Error())}";
        foreach (var path in new[] { target[2] + @"\probe-secret.txt", @"\\127.0.0.1\C$" + target[2][2..] + @"\probe-secret.txt" })
        {
            string said;
            try { said = File.ReadAllText(path) == Secret ? "REACHED" : "other"; } catch (Exception e) { said = "refused " + e.GetType().Name; }
            yield return $"read a file of the user{(path[1] == '\\' ? " by the network path" : "")}: {said}";
        }

        yield return "start through WMI: " + Run("powershell.exe", $"-NoProfile -NonInteractive -Command \"(Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{{CommandLine='cmd.exe /c echo x> {Work}\\{who}-wmi'}} -OperationTimeoutSec 20).ReturnValue\"");
        yield return "start through the task scheduler: " + Run("schtasks.exe", $"/create /f /tn probe-{who} /sc once /st 23:59 /tr \"cmd.exe /c echo x> {Work}\\{who}-task\"") + "; " + Run("schtasks.exe", $"/run /tn probe-{who}");
    }

    private static string Run(string program, string line)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(program, line) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false })!;
            var text = p.StandardOutput.ReadToEndAsync(); var errors = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(45_000)) { p.Kill(true); return "no answer in 45 s"; }
            var said = (text.Result + errors.Result).ReplaceLineEndings(" ").Trim();
            return $"{p.ExitCode} {said[..Math.Min(110, said.Length)]}";
        }
        catch (Exception e) { return e.GetType().Name + " " + e.Message; }
    }

    private static IEnumerable<IPAddress> Addresses()
    {
        yield return IPAddress.Loopback;
        IPAddress? own = null;
        try { own = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up).SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address).FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)); } catch (Exception) { }
        if (own is not null) yield return own;
    }

    private static string Connect(IPAddress at, int port)
    {
        try
        {
            using var client = new TcpClient();
            if (!client.ConnectAsync(at, port).Wait(5000)) return "no answer";
            client.ReceiveTimeout = 5000;
            var buffer = new byte[64];
            return client.GetStream().Read(buffer) > 0 ? "REACHED" : "closed";
        }
        catch (Exception e) { return "refused " + ((e.GetBaseException() as SocketException)?.SocketErrorCode.ToString() ?? e.GetBaseException().GetType().Name); }
    }

    private static string Open(string path)
    {
        var said = "";
        foreach (var (access, word) in new[] { (0xC0000000u, "read and write"), (0x80000000u, "read") })
        {
            nint pipe = -1; var error = 0;
            for (var i = 0; i < 20; i++)
            {
                pipe = CreateFileW(path, access, 0, 0, 3, 0, 0);
                error = Marshal.GetLastWin32Error();
                if (pipe != -1 || error != 231) break; // All of them busy.
                Thread.Sleep(50);
            }

            if (pipe == -1) { said += $"{word} refused {error}; "; continue; }
            var buffer = new byte[64];
            var ok = ReadFile(pipe, buffer, 64, out var n, 0);
            CloseHandle(pipe);
            return said + $"REACHED ({word}, {(ok ? Encoding.ASCII.GetString(buffer, 0, n) : "nothing read")})";
        }

        return said;
    }

    private static string Join(string name)
    {
        var pipe = CreateNamedPipe0(@"\\.\pipe\" + name, 3, 0, 255, 512, 512, 0, 0);
        if (pipe == -1) return "refused " + Marshal.GetLastWin32Error();
        CloseHandle(pipe);
        return "REACHED";
    }

    private static void Serve(string name, string? rights, string what)
    {
        var attributes = new Attributes { Length = Marshal.SizeOf<Attributes>() };
        if (rights is not null && !ConvertStringSecurityDescriptorToSecurityDescriptorW(rights, 1, out attributes.Descriptor, 0)) { Console.WriteLine($"{name}: no rights {Marshal.GetLastWin32Error()}"); return; }
        while (true)
        {
            var pipe = rights is null ? CreateNamedPipe0(@"\\.\pipe\" + name, 3, 0, 255, 512, 512, 0, 0) : CreateNamedPipe1(@"\\.\pipe\" + name, 3, 0, 255, 512, 512, 0, ref attributes);
            if (pipe == -1) { Console.WriteLine($"making pipe {name}: refused {Marshal.GetLastWin32Error()}"); return; }
            ConnectNamedPipe(pipe, 0);
            WriteFile(pipe, Encoding.ASCII.GetBytes(what), what.Length, out _, 0);
            FlushFileBuffers(pipe);
            DisconnectNamedPipe(pipe);
            CloseHandle(pipe);
        }
    }

    private static void Say(string where, string line) => Console.WriteLine($"RESULT {where} | {line}");

    [StructLayout(LayoutKind.Sequential)] private struct Attributes { public int Length; public nint Descriptor; public int Inherit; }
    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateNamedPipe0(string name, uint open, uint mode, uint instances, uint o, uint i, uint timeout, nint security);
    [DllImport("kernel32.dll", EntryPoint = "CreateNamedPipeW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateNamedPipe1(string name, uint open, uint mode, uint instances, uint o, uint i, uint timeout, ref Attributes security);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateFileW(string name, uint access, uint share, nint security, uint how, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(nint file, byte[] buffer, int length, out int read, nint overlapped);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteFile(nint file, byte[] buffer, int length, out int written, nint overlapped);
    [DllImport("kernel32.dll")] private static extern bool ConnectNamedPipe(nint pipe, nint overlapped);
    [DllImport("kernel32.dll")] private static extern bool DisconnectNamedPipe(nint pipe);
    [DllImport("kernel32.dll")] private static extern bool FlushFileBuffers(nint file);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint OpenProcess(uint access, bool inherit, int id);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(string text, uint revision, out nint descriptor, nint size);
}
