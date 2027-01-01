// Temporary: today's sandbox of Windows, before and after the administrator's step.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;

const string Tools = @"C:\Program Files\probe";
switch (args[0])
{
    case "script":
        Console.Write(WindowsSandboxSetup.Script([@"C:\Program Files\probenode", @"C:\Program Files\pyprobe"]));
        return 0;

    case "tools":
    {
        foreach (var what in WindowsSandboxSetup.Missing()) Console.WriteLine("RESULT " + args[1] + " | missing: " + what);
        var other = new TcpListener(IPAddress.Loopback, 18099); other.Start();
        _ = Task.Run(async () => { while (true) (await other.AcceptTcpClientAsync()).Dispose(); });
        var names = Directory.GetFiles(Tools, "*.cmd").Select(f => Path.GetFileNameWithoutExtension(f)!).Order().ToArray();
        var environment = new LocalEnvironment { Internet = SandboxInternet.Only("registry.npmjs.org", "github.com", "pypi.org", "files.pythonhosted.org", "api.nuget.org", "example.com") };
        foreach (var name in names) environment.Services[name] = Tool(["cmd.exe", "/d", "/c", $@"{Tools}\run.bat", name]);
        await using var session = await ((IAgentEnvironment)environment).OpenAsync(new() { RuntimeId = "probe" });
        var services = (await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = [.. names] })).Services;
        foreach (var some in names.Chunk(4))
            await Task.WhenAll(some.Select(async name =>
            {
                var text = new System.Text.StringBuilder(); var clock = Stopwatch.StartNew(); var end = "";
                try
                {
                    var sandbox = (IServiceSandbox)await services.Single(s => s.Name == name).OpenAsync();
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                    using var reader = new StreamReader(sandbox.OpenPipe("app"));
                    var buffer = new char[4096];
                    for (int n; (n = await reader.ReadAsync(buffer, limit.Token).AsTask().WaitAsync(limit.Token)) > 0;) text.Append(buffer, 0, n);
                }
                catch (OperationCanceledException) { end = " HANGS"; }
                catch (Exception e) { end = " " + e.GetType().Name + ": " + e.Message; }
                var all = text.ToString(); var said = all.Replace("PROBE-OK", "").ReplaceLineEndings(" | ").Trim(' ', '|');
                Console.WriteLine($"RESULT {args[1]} | {name}: {(all.Contains("PROBE-OK") ? "works" : "FAILS")}{end} ({clock.ElapsedMilliseconds} ms) {said[Math.Max(0, said.Length - 330)..]}");
            }));
        System.Environment.Exit(0);
        return 0;
    }

    case "attacks":
    {
        var environment = new LocalEnvironment { Internet = SandboxInternet.Only("example.com") };
        var lines = new Dictionary<string, string[]>();
        // The arguments are known only later, so each service reads them where it is started.
        foreach (var name in new[] { "first", "second" }) environment.Services[name] = new Late { Sandbox = new() { Folders = [], Programs = [] }, Line = () => lines[name] };
        await using var session = await ((IAgentEnvironment)environment).OpenAsync(new() { RuntimeId = "probe" });
        var services = (await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = ["first", "second"] })).Services;
        await Attack.OutsideAsync(args[1], async line =>
        {
            lines[line[1]] = [System.Environment.ProcessPath!, .. line];
            return ((IServiceSandbox)await services.Single(s => s.Name == line[1]).OpenAsync()).OpenPipe("app");
        });
        System.Environment.Exit(0);
        return 0;
    }

    case "attack":
        await Attack.InsideAsync(args[1..]);
        return 0;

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

static Late Tool(string[] line) => new() { Sandbox = new() { Folders = [], Programs = [] }, Line = () => line };

internal sealed record Late : ServiceDefinition<IServiceSandbox>
{
    public required Func<string[]> Line { get; init; }
    public override ValueTask<IServiceSandbox> StartAsync(IServiceStart start, CancellationToken cancellationToken = default) =>
        start.OpenSandboxAsync(new() { Processes = [new() { Name = "app", Pipe = true, TemporaryHome = true, Command = Line(), Restart = SandboxProcessRestart.Never }] }, cancellationToken);
}

internal static class Native
{
    [System.Runtime.InteropServices.DllImport("advapi32.dll")] public static extern bool ImpersonateAnonymousToken(IntPtr thread);
    [System.Runtime.InteropServices.DllImport("advapi32.dll")] public static extern bool RevertToSelf();
    [System.Runtime.InteropServices.DllImport("kernel32.dll")] public static extern IntPtr GetCurrentThread();
}
