// Temporary: Microsoft's MXC from C#, with no network of its own. What goes in and out passes through the container's own input and output.
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.Mxc.Sdk.V1;

const int ProxyOutside = 18080;
var me = System.Environment.ProcessPath!;
if (args[0] != "escape" && Escapes.Inside(args) is { } done) return done;
if (args[0] == "escapes")
{
    await Escapes.CheckAsync("MXC", async (name, line) =>
    {
        var process = await MxcContainer.SpawnAsync(Request($"\"{me}\" " + string.Join(' ', line), "parents", Directory.CreateDirectory(@"C:\Users\runneradmin\probe-work\" + name + Guid.NewGuid().ToString("N")[..6]).FullName));
        return (new StreamReader(process.StandardOutput!), () => { process.Kill(); process.Dispose(); });
    });
    System.Environment.Exit(0);
}
switch (args[0])
{
    case "info":
    {
        Console.WriteLine("RESULT support " + JsonSerializer.Serialize(MxcContainer.Probe(Request("cmd.exe /c exit 0", "drive", Directory.CreateDirectory(@"C:\probe-work\info").FullName))));
        for (var i = 0; i < 6; i++)
        {
            var clock = Stopwatch.StartNew();
            var result = await MxcContainer.RunAsync(Request("cmd.exe /d /c echo hi", "drive", @"C:\probe-work\info"));
            Console.WriteLine($"RESULT start {i}: {clock.ElapsedMilliseconds} ms, {result.ExitCode}, {result.Stdout?.Trim()}");
        }
        return 0;
    }

    case "mxc": // filesystem folder port program arguments...
    {
        string folder = args[2]; var port = int.Parse(args[3]);
        var line = $"\"{me}\" inside " + string.Join(' ', args[4..].Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        MxcProcess process;
        try { process = await MxcContainer.SpawnAsync(Request(line, args[1], folder)); }
        catch (Exception e) { Console.WriteLine("mxc: " + e.Message); return 99; }
        using (process)
        {
            _ = process.StandardError?.CopyToAsync(Console.OpenStandardError());
            var mux = new Mux(process.StandardOutput!, process.StandardInput!, 2, static to => to == 1 ? ProxyOutside : throw new InvalidOperationException("it may ask for the filter only"));
            if (port != 0) mux.Listen(port, port + 1000);
            var code = await mux.RunAsync();
            process.Kill();
            return code;
        }
    }

    case "inside": // program arguments...: in the container
    {
        var mux = new Mux(Console.OpenStandardInput(), Console.OpenStandardOutput(), 1, static to => to);
        var way = mux.Listen(0, 1);
        foreach (var name in new[] { "HTTP_PROXY", "HTTPS_PROXY" }) System.Environment.SetEnvironmentVariable(name, $"http://127.0.0.1:{way}");
        for (var i = 2; i < args.Length; i++) args[i] = args[i].Replace("28080", way.ToString());
        foreach (var file in Directory.Exists("p") ? Directory.GetFiles("p", "user.js") : []) File.WriteAllText(file, File.ReadAllText(file).Replace("28080", way.ToString()));
        var line = string.Join(' ', args[2..].Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
        using var child = Process.Start(new ProcessStartInfo(args[1], line) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        child.StandardInput.Close();
        _ = mux.RunAsync();
        await Task.WhenAll(mux.SayAsync(child.StandardOutput.BaseStream), mux.SayAsync(child.StandardError.BaseStream));
        await child.WaitForExitAsync();
        await mux.SendAsync(-1, BitConverter.GetBytes(child.ExitCode));
        return child.ExitCode;
    }

    case "escape":
    {
        static string Try()
        {
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { Blocking = false };
                try { socket.Connect(new IPEndPoint(0x01010101, 443)); } catch (SocketException e) when (e.SocketErrorCode == SocketError.WouldBlock) { }
                return socket.Poll(6_000_000, SelectMode.SelectWrite) ? "REACHED" : "blocked";
            }
            catch (Exception e) { return "blocked (" + ((e as SocketException)?.SocketErrorCode.ToString() ?? e.GetType().Name) + ")"; }
        }

        var plain = Try();
        var given = Native.ImpersonateAnonymousToken(Native.GetCurrentThread());
        var anonymous = given ? Try() : "not allowed";
        if (given && !Native.RevertToSelf()) System.Environment.FailFast("still anonymous");
        Console.WriteLine($"internet as itself: {plain}; as nobody: {anonymous}");
        return plain == "REACHED" || anonymous == "REACHED" ? 1 : 0;
    }

    default: return 2;
}

static ContainerRequest Request(string command, string files, string folder)
{
    var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    foreach (var name in new[] { "SystemRoot", "windir", "SystemDrive", "ComSpec", "PATHEXT", "PATH", "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles", "OS", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE" })
        if (System.Environment.GetEnvironmentVariable(name) is { } value) values[name] = value;
    foreach (var below in new[] { "Local", "LocalLow", "Roaming" }) Directory.CreateDirectory(Path.Combine(folder, "AppData", below));
    foreach (var name in new[] { "TEMP", "TMP", "USERPROFILE", "HOME" }) values[name] = folder;
    values["LOCALAPPDATA"] = Path.Combine(folder, "AppData", "Local"); values["APPDATA"] = Path.Combine(folder, "AppData", "Roaming");
    if (System.Environment.GetEnvironmentVariable("PROBE_HOME") == "real")
        foreach (var name in new[] { "USERPROFILE", "LOCALAPPDATA", "APPDATA", "HOMEDRIVE", "HOMEPATH", "USERNAME", "USERDOMAIN", "PUBLIC" }) values[name] = System.Environment.GetEnvironmentVariable(name)!;
    values["DOTNET_EnableDiagnostics"] = "0";
    if (System.Environment.GetEnvironmentVariable("PROBE_MODULES") is not null)
        values["PSModulePath"] = values["SystemRoot"] + @"\System32\WindowsPowerShell\v1.0\Modules;" + values["ProgramFiles"] + @"\WindowsPowerShell\Modules";
    var policy = new FilesystemPolicy { ReadwritePaths = { folder } };
    if (files == "drive") { policy.ReadonlyPaths.Add(@"C:\"); policy.DeniedPaths.Add(@"C:\Users"); }
    var inner = new Containment.ProcessContainer();
    if (files == "parents")
    {
        inner.Filesystem = new();
        for (var above = Path.GetDirectoryName(folder); above is not null; above = Path.GetDirectoryName(above)) inner.Filesystem.EnumeratePaths.Add(above);
    }
    if (System.Environment.GetEnvironmentVariable("PROBE_UI") == "open") inner.Ui = new() { Isolation = ProcessContainerUiIsolation.Desktop };
    return new(command)
    {
        Containment = System.Environment.GetEnvironmentVariable("PROBE_CAPTURE") is null ? inner : new Containment.ProcessContainer { CaptureDenials = new() { Mode = CaptureDenialsMode.Block, OutputPath = folder + "-refused.json" } },
        Filesystem = policy, WorkingDirectory = folder, Environment = values,
        Network = new() { Egress = new() { Default = NetworkAction.Deny }, Ingress = new() { Default = NetworkAction.Deny, HostLoopback = NetworkAction.Deny } },
        Ui = new() { Disable = false, Clipboard = ClipboardPolicy.None, AllowInputInjection = false },
    };
}

/// <summary>Connections and output over one pair of streams: number, length, bytes. The first bytes of a new number say where to.</summary>
internal sealed class Mux(Stream input, Stream output, int first, Func<int, int> where)
{
    private readonly ConcurrentDictionary<int, NetworkStream> _open = new();
    private readonly SemaphoreSlim _sending = new(1, 1);
    private int _next = first;

    public int Listen(int port, int to)
    {
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                var stream = (await listener.AcceptTcpClientAsync()).GetStream();
                var id = _next; _next += 2;
                _open[id] = stream;
                await SendAsync(id, BitConverter.GetBytes(to));
                _ = CarryAsync(id, stream);
            }
        });
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    public async Task SayAsync(Stream from)
    {
        var buffer = new byte[16384];
        for (int n; (n = await from.ReadAsync(buffer)) > 0;) await SendAsync(0, buffer.AsMemory(0, n));
    }

    public async Task SendAsync(int id, ReadOnlyMemory<byte> bytes)
    {
        await _sending.WaitAsync();
        try
        {
            await output.WriteAsync(BitConverter.GetBytes(id).Concat(BitConverter.GetBytes(bytes.Length)).ToArray());
            await output.WriteAsync(bytes);
            await output.FlushAsync();
        }
        finally { _sending.Release(); }
    }

    private async Task CarryAsync(int id, NetworkStream stream)
    {
        var buffer = new byte[65536];
        try { for (int n; (n = await stream.ReadAsync(buffer)) > 0;) await SendAsync(id, buffer.AsMemory(0, n)); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        try { await SendAsync(id, default); } catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    }

    public async Task<int> RunAsync()
    {
        var head = new byte[8];
        using var console = Console.OpenStandardOutput();
        while (true)
        {
            try { await input.ReadExactlyAsync(head); } catch (Exception e) when (e is IOException or ObjectDisposedException) { return 98; }
            int id = BitConverter.ToInt32(head), length = BitConverter.ToInt32(head, 4);
            var bytes = new byte[length];
            await input.ReadExactlyAsync(bytes);
            if (id == -1) return BitConverter.ToInt32(bytes);
            if (id == 0) { await console.WriteAsync(bytes); await console.FlushAsync(); continue; }
            if (_open.TryGetValue(id, out var stream))
            {
                try { if (length == 0) stream.Socket.Shutdown(SocketShutdown.Send); else await stream.WriteAsync(bytes); }
                catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
                continue;
            }

            if (length != 4) continue;
            try
            {
                var client = new TcpClient();
                await client.ConnectAsync(IPAddress.Loopback, where(BitConverter.ToInt32(bytes)));
                _open[id] = client.GetStream();
                _ = CarryAsync(id, client.GetStream());
            }
            catch (Exception e) when (e is SocketException or InvalidOperationException) { await SendAsync(id, default); }
        }
    }
}

internal static class Native
{
    [System.Runtime.InteropServices.DllImport("advapi32.dll")] public static extern bool ImpersonateAnonymousToken(IntPtr thread);
    [System.Runtime.InteropServices.DllImport("advapi32.dll")] public static extern bool RevertToSelf();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern IntPtr GetCurrentThread();
}
