// What runs inside the sandbox in this trial: a program that connects, one that listens, the way out, and what starts a browser.
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

try
{
    switch (args[0])
    {
        case "connect": // host port -> exit code 0 when connected
            using (var client = new TcpClient())
            using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
            {
                await client.ConnectAsync(args[1], int.Parse(args[2]), limit.Token);
                Console.WriteLine("connected");
                return 0;
            }
        case "listen":
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            Console.WriteLine(((IPEndPoint)listener.LocalEndpoint).Port);
            while (true)
                (await listener.AcceptTcpClientAsync()).Dispose();
        }
        case "get": // url proxyPort
            using (var http = new HttpClient(new SocketsHttpHandler { Proxy = new WebProxy("127.0.0.1", int.Parse(args[2])) }) { Timeout = TimeSpan.FromSeconds(15) })
            {
                var answer = await http.GetAsync(args[1]);
                Console.WriteLine($"{(int)answer.StatusCode} {(await answer.Content.ReadAsStringAsync()).Length} characters");
                return 0;
            }
        case "relay":
            return await Relay.RunAsync();
        case "browser":
            return Browser.Run(args[1], args[2..]);
        default:
            return 64;
    }
}
catch (Exception error)
{
    Console.WriteLine($"{error.GetType().Name}: {error.Message.ReplaceLineEndings(" ")}");
    return 10;
}

/// <summary>The way out: connections made to it inside go out over its own input and output. A frame is id, length, bytes; length 0 ends one.</summary>
static class Relay
{
    public static async Task<int> RunAsync()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var output = Console.OpenStandardOutput();
        await output.WriteAsync(Encoding.ASCII.GetBytes($"{((IPEndPoint)listener.LocalEndpoint).Port}\n"));
        await output.FlushAsync();
        var gate = new SemaphoreSlim(1, 1);
        var open = new System.Collections.Concurrent.ConcurrentDictionary<int, NetworkStream>();
        _ = Task.Run(async () =>
        {
            for (var id = 1; ; id++)
            {
                var client = await listener.AcceptTcpClientAsync();
                client.NoDelay = true;
                var stream = open[id] = client.GetStream();
                _ = CarryAsync(id, stream);
            }
        });
        var input = Console.OpenStandardInput();
        var head = new byte[8];
        while (await input.ReadAtLeastAsync(head, 8, throwOnEndOfStream: false) == 8)
        {
            int id = BitConverter.ToInt32(head), length = BitConverter.ToInt32(head, 4);
            var bytes = new byte[length];
            await input.ReadExactlyAsync(bytes);
            if (length == 0) { if (open.TryRemove(id, out var ended)) ended.Dispose(); }
            else if (open.TryGetValue(id, out var stream)) { try { await stream.WriteAsync(bytes); } catch (IOException) { } }
        }
        return 0;

        async Task CarryAsync(int id, NetworkStream stream)
        {
            var buffer = new byte[32 * 1024];
            try
            {
                for (int read; (read = await stream.ReadAsync(buffer)) > 0;)
                    await SendAsync(id, buffer.AsMemory(0, read));
            }
            catch (Exception e) when (e is IOException or ObjectDisposedException) { }
            await SendAsync(id, default);
        }
        async Task SendAsync(int id, ReadOnlyMemory<byte> bytes)
        {
            await gate.WaitAsync();
            try
            {
                await output.WriteAsync(BitConverter.GetBytes(id));
                await output.WriteAsync(BitConverter.GetBytes(bytes.Length));
                await output.WriteAsync(bytes);
                await output.FlushAsync();
            }
            finally { gate.Release(); }
        }
    }
}

/// <summary>Windows: starts a browser that is controlled over this program's own input and output.</summary>
static unsafe partial class Browser
{
    public static int Run(string executable, string[] arguments)
    {
        nint input = GetStdHandle(-10), output = GetStdHandle(-11), errors = GetStdHandle(-12);
        foreach (var handle in new[] { input, output, errors })
            SetHandleInformation(handle, 1, 1);
        var line = new StringBuilder($"\"{executable}\" --remote-debugging-pipe --remote-debugging-io-pipes={(uint)input},{(uint)output}");
        foreach (var argument in arguments)
            line.Append(argument.Contains(' ') ? $" \"{argument}\"" : $" {argument}");
        var startup = new Startup { Size = sizeof(Startup), Flags = 0x100, StandardError = errors };
        fixed (char* command = (line.ToString() + '\0').ToCharArray())
            if (!CreateProcessW(executable, command, 0, 0, true, 0, 0, null, &startup, out var made))
            {
                Console.Error.WriteLine($"CreateProcess failed: {Marshal.GetLastPInvokeError()}");
                return 11;
            }
            else
            {
                // Only the browser holds the pipe now, so it ends with the browser.
                CloseHandle(input);
                CloseHandle(output);
                WaitForSingleObject(made.Process, uint.MaxValue);
                GetExitCodeProcess(made.Process, out var code);
                Console.Error.WriteLine($"browser exit code 0x{code:X8}");
                return 12;
            }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Startup { public int Size; public nint A, Desktop, Title; public int X, Y, W, H, Cx, Cy, Fill, Flags; public short Show, B; public nint C, StandardInput, StandardOutput, StandardError; }
    [StructLayout(LayoutKind.Sequential)]
    struct Made { public nint Process, Thread; public uint ProcessId, ThreadId; }
    [LibraryImport("kernel32")] private static partial nint GetStdHandle(int which);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool SetHandleInformation(nint handle, uint mask, uint flags);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool CloseHandle(nint handle);
    [LibraryImport("kernel32")] private static partial uint WaitForSingleObject(nint handle, uint milliseconds);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] private static partial bool GetExitCodeProcess(nint handle, out uint code);
    [LibraryImport("kernel32", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)] [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CreateProcessW(string name, char* line, nint a, nint b, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint flags, nint environment, string? folder, Startup* startup, out Made made);
}
