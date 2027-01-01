// Temporary: the same tools and attempts in the AppContainer that an administrator has prepared.
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;

if (Escapes.Inside(args) is { } code) return code;
const string Tools = @"C:\Program Files\probe";
if (args[0] == "escapes")
{
    await Escapes.CheckAsync("AppContainer", async (name, line) =>
    {
        var (session, service) = await OpenAsync([(name, [System.Environment.ProcessPath!, .. line])]);
        var sandbox = (IServiceSandbox)await service[0].OpenAsync();
        return (new StreamReader(sandbox.OpenPipe("app")), () => session.DisposeAsync().AsTask().Wait(20000));
    });
    return 0;
}

// What the tool "direct" must not reach.
foreach (var port in new[] { 18080, 18099 })
{
    var door = new TcpListener(IPAddress.Loopback, port); door.Start();
    _ = Task.Run(async () => { while (true) (await door.AcceptTcpClientAsync()).Dispose(); });
}

var names = Directory.GetFiles(Tools, "*.cmd").Select(f => Path.GetFileNameWithoutExtension(f)!).Order().ToArray();
var (all, services) = await OpenAsync([.. names.Select(n => (n, new[] { "cmd.exe", "/d", "/c", $@"{Tools}\run.bat", n }))]);
await using (all)
    foreach (var pair in names.Chunk(2))
        await Task.WhenAll(pair.Select(async name =>
        {
            var text = new StringBuilder(); var clock = Stopwatch.StartNew(); var end = "";
            try
            {
                var sandbox = (IServiceSandbox)await services.Single(s => s.Name == name).OpenAsync();
                using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(40));
                var reader = new StreamReader(sandbox.OpenPipe("app"));
                var buffer = new char[4096];
                for (int n; (n = await Task.Run(() => reader.Read(buffer, 0, buffer.Length)).WaitAsync(limit.Token)) > 0;) text.Append(buffer, 0, n);
            }
            catch (OperationCanceledException) { end = " HANGS"; }
            catch (Exception e) { end = " " + e.GetType().Name + ": " + e.Message; }
            var said = text.ToString().Replace("PROBE-OK", "").ReplaceLineEndings(" | ").Trim(' ', '|');
            Console.WriteLine($"RESULT prepared {name}: {(text.ToString().Contains("PROBE-OK") ? "works" : "FAILS")}{end} ({clock.ElapsedMilliseconds} ms) {said[Math.Max(0, said.Length - 420)..]}");
        }));
System.Environment.Exit(0);
return 0;

static async Task<(IEnvironmentSession, IReadOnlyList<IAgentService>)> OpenAsync((string Name, string[] Command)[] tools)
{
    var environment = new LocalEnvironment { Internet = SandboxInternet.Only("registry.npmjs.org", "github.com", "pypi.org", "files.pythonhosted.org", "api.nuget.org", "example.com") };
    foreach (var (name, command) in tools) environment.Services[name] = new Tool { Sandbox = new() { Folders = [], Programs = [] }, Command = command };
    var session = await ((IAgentEnvironment)environment).OpenAsync(new() { RuntimeId = "probe" });
    return (session, (await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = [.. tools.Select(t => t.Name)] })).Services);
}

internal sealed record Tool : ServiceDefinition<IServiceSandbox>
{
    public required string[] Command { get; init; }
    public override ValueTask<IServiceSandbox> StartAsync(IServiceStart start, CancellationToken cancellationToken = default) =>
        start.OpenSandboxAsync(new() { Processes = [new() { Name = "app", Pipe = true, Command = Command, TemporaryHome = true, Restart = SandboxProcessRestart.Never }] }, cancellationToken);
}
