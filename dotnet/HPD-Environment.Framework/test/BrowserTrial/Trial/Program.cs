// Usage: trial <inside program> <mapperTab.js> <browser>...
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HPD.Environment.Contracts;
using HPD.Environment.Sandboxing.Network;
using HPD.Environment.Sandboxing.Platforms.MacOS;
using HPD.Environment.Sandboxing.Platforms.Windows;
using HPD.Environment.Sandboxing.Security;
using WebDriverBiDi;
using WebDriverBiDi.BrowsingContext;
using WebDriverBiDi.Protocol;
using WebDriverBiDi.Script;
using WebDriverBiDi.Session;

string inside = Path.GetFullPath(args[0]), translator = File.ReadAllText(args[1]);
string[] browsers = args[2..].Where(File.Exists).ToArray();
var failed = 0;
var whole = Stopwatch.StartNew();
void Say(string text) => Console.WriteLine($"[{whole.Elapsed.TotalSeconds,5:0.0}] {text}");

await using var filter = new HttpProxyServer(["example.com", "*.example.com"], []);
var filterPort = await filter.StartAsync();

if (OperatingSystem.IsWindows())
{
    using var own = new Box(inside);
    using var other = new Box(inside);

    Say("== 1. Programs of one box, over its own network");
    using (var listener = own.Start("listen"))
    {
        var line = await listener.Line();
        var port = int.TryParse(line, out var given) ? given : 1;
        if (port == 1) Say($"   could not listen:  {line}");
        var same = await own.Ask("connect", "127.0.0.1", $"{port}");
        Say($"   same box:          {same}   (wanted: connected)");
        Say($"   another box:       {await other.Ask("connect", "127.0.0.1", $"{port}")}   (wanted: refused)");
        Say($"   this machine:      {await Host(port)}   (wanted: refused)");
        if (same != "connected")
        {
            // Only to know what our options are: Windows' own exemption, which needs an administrator.
            using (var allow = Child.Of("CheckNetIsolation.exe", ["LoopbackExempt", "-a", $"-p={own.Profile.Sid}"]))
                Say($"   exempting it:      {await new StreamReader(allow.Output).ReadToEndAsync()}");
            Say($"   same box, exempt:  {await own.Ask("connect", "127.0.0.1", $"{port}")}");
        }
    }

    Say("== 2. Straight to the internet (wanted: refused)");
    Say($"   by address:        {await own.Ask("connect", "1.1.1.1", "443")}");
    Say($"   by name:           {await own.Ask("connect", "example.com", "443")}");
    Say($"   our filter's port: {await own.Ask("connect", "127.0.0.1", $"{filterPort}")}");

    Say("== 3. The way out");
    using var relay = own.Start("relay");
    var way = await WayOut(relay, filterPort);
    Say($"   allowed, http:     {await own.Ask("get", "http://example.com/", $"{way}")}");
    Say($"   allowed, https:    {await own.Ask("get", "https://example.com/", $"{way}")}");
    Say($"   not allowed:       {await own.Ask("get", "http://www.iana.org/", $"{way}")}");
    Say($"   from another box:  {await other.Ask("connect", "127.0.0.1", $"{way}")}   (wanted: refused)");

    Say("== 4. Browsers");
    (string Name, bool Boxed, string[] Flags)[] ways =
    [
        ("no box (control)", false, []),
        ("in the box, its own sandbox on", true, []),
        ("in the box, its own sandbox off", true, ["--no-sandbox"]),
        ("in the box, sandbox off, graphics in one process", true, ["--no-sandbox", "--in-process-gpu"]),
        ("no box, no crash reporter", false, ["--disable-crashpad-for-testing"]),
        ("in the box, sandbox off, no crash reporter", true, ["--no-sandbox", "--disable-crashpad-for-testing"]),
        ("in the box, its own sandbox on, no crash reporter", true, ["--disable-crashpad-for-testing"]),
    ];
    foreach (var browser in browsers)
        foreach (var (name, boxed, flags) in ways)
        {
            using var folder = new Box(inside, boxed ? own.Profile : null);
            // Unboxed, a folder of ours is closed to the browser's own lower rights.
            var profile = boxed ? Path.Combine(folder.Folder, "profile") : Directory.CreateTempSubdirectory("hpd-trial-").FullName;
            string[] all = ["browser", browser, .. Flags(profile, boxed ? way : filterPort), "--do-not-de-elevate", .. flags];
            await Try($"{Path.GetFileName(browser)}, {name}", () => folder.Start(all));
        }
}
else
{
    var tag = $"hpd-trial-{Guid.NewGuid():N}";
    var work = Directory.CreateTempSubdirectory("hpd-trial-").FullName;
    string Profile(Action<SeatbeltProfileBuilder>? more, string extra = "")
    {
        var builder = new SeatbeltProfileBuilder(tag).AllowWrite(SandboxDefaults.DefaultWritePaths).AllowWrite(work)
            .DenyRead(SandboxDefaults.SensitiveDirectories).WithNetwork(true, filterPort);
        more?.Invoke(builder);
        return builder.Build() + extra;
    }
    // Only names that belong to the browser, for its own parts to find each other.
    const string own = """

        (allow mach-register mach-lookup
          (global-name-regex #"^(com\.google\.[Cc]hrome|org\.chromium|com\.microsoft\.edgemac)[A-Za-z0-9.]*\.(MachPortRendezvousServer)"))
        """;
    (string Name, string? Rules, string[] Flags)[] ways = OperatingSystem.IsMacOS()
        ?
        [
            ("no box (control)", null, []),
            ("our box as it is", Profile(null), ["--no-sandbox"]),
            ("our box, plus the browser's own names", Profile(null, own), ["--no-sandbox"]),
            ("our box, plus the browser's own names, its own sandbox on", Profile(null, own), []),
            ("our box, plus everything a windowed app may use", Profile(b => b.AllowGuiSession()), ["--no-sandbox"]),
        ]
        : [("no box (control)", null, ["--no-sandbox"])];
    if (!OperatingSystem.IsMacOS())
    {
        using var relay = Child.Of(inside, ["relay"]);
        var way = await WayOut(relay, filterPort);
        using var get = Child.Of(inside, ["get", "http://example.com/", $"{way}"]);
        Say($"   way out: {await get.Line()}");
        using var no = Child.Of(inside, ["get", "http://www.iana.org/", $"{way}"]);
        Say($"   not allowed: {await no.Line()}");
    }
    foreach (var browser in browsers)
    {
        var small = false;
        foreach (var (name, rules, flags) in ways)
            small |= await Once(browser, name, rules, flags) is { Worked: true } && rules is not null && !name.Contains("windowed");
        if (!OperatingSystem.IsMacOS() || small)
            continue;
        // Learn the smallest set: allow by name only what was refused, and try again.
        var learned = new SortedSet<string>(StringComparer.Ordinal);
        for (var round = 1; round <= 6; round++)
        {
            var (worked, refused) = await Once(browser, $"our box, learning, round {round}", Profile(null, own + string.Join('\n', learned)), ["--no-sandbox"]);
            if (worked || !refused.Select(Rule).OfType<string>().Aggregate(false, (added, rule) => learned.Add(rule) || added))
                break;
        }
        foreach (var rule in learned)
            Say($"      rule {rule}");
    }

    async Task<(bool Worked, string[] Refused)> Once(string browser, string name, string? rules, string[] flags)
    {
        string[] line = [browser, .. Flags(Path.Combine(work, Guid.NewGuid().ToString("N")), filterPort), "--remote-debugging-pipe", .. flags];
        string[] shell = ["-c", "exec \"$0\" \"$@\" 3<&0 4>&1 >/dev/null </dev/null", .. line];
        var from = DateTime.Now;
        var worked = await Try($"{Path.GetFileName(browser)}, {name}", () => rules is null
            ? Child.Of("/bin/sh", shell) : Child.Of("/usr/bin/sandbox-exec", ["-p", rules, "/bin/sh", .. shell]));
        return (worked, rules is null ? [] : await Denied(from));
    }

    static string? Rule(string refused)
    {
        var parts = refused.Split(' ', 2);
        if (parts.Length < 2) return null;
        var what = parts[1].Trim();
        return parts[0] switch
        {
            "mach-lookup" => $"(allow mach-lookup (global-name \"{what}\"))",
            "mach-register" => $"(allow mach-register (global-name-prefix \"{what.TrimEnd('N')}\"))",
            "sysctl-read" => $"(allow sysctl-read (sysctl-name \"{what}\"))",
            "iokit-open" or "iokit-open-user-client" => $"(allow iokit-open (iokit-user-client-class \"{what}\"))",
            "iokit-open-service" => $"(allow iokit-open (iokit-registry-entry-class \"{what}\"))",
            "file-ioctl" => $"(allow file-ioctl (literal \"{what}\"))",
            _ => null,
        };
    }

    // What the operating system refused, which is what a rule would have to allow.
    async Task<string[]> Denied(DateTime from)
    {
        await Task.Delay(1500);
        using var log = Child.Of("/usr/bin/log", ["show", "--style", "compact", "--start", from.ToString("yyyy-MM-dd HH:mm:ss"), "--predicate", $"eventMessage CONTAINS '{tag}'"]);
        var text = await new StreamReader(log.Output).ReadToEndAsync();
        var refused = text.Split('\n').Select(line => System.Text.RegularExpressions.Regex.Match(line, @"deny\(\d+\) (.*)$").Groups[1].Value.Trim())
            .Where(line => line.Length > 0).Select(line => System.Text.RegularExpressions.Regex.Replace(line, @"\d{3,}", "N")).GroupBy(line => line).OrderByDescending(group => group.Count()).ToArray();
        foreach (var group in refused.Take(25))
            Say($"      refused {group.Count(),3}x {group.Key}");
        return refused.Select(group => group.Key).ToArray();
    }
}

Say($"== Done, {failed} browser starts did not work");
return 0;

static string[] Flags(string profile, int proxy) =>
[
    "--headless=new", $"--user-data-dir={profile}", $"--proxy-server=127.0.0.1:{proxy}", "--no-first-run", "--no-default-browser-check",
    "--disable-gpu", "--disable-breakpad", "--disable-component-update", "--disable-background-networking", "--use-mock-keychain", "--enable-logging=stderr", "about:blank",
];

async Task<bool> Try(string name, Func<Child> start)
{
    var clock = Stopwatch.StartNew();
    Child? child = null;
    try
    {
        child = start();
        child.Gather();
        var pipe = new ChromePipe(child.Input, child.Output);
        pipe.Start();
        var version = (await pipe.Send("Browser.getVersion")).GetProperty("product").GetString();
        var first = clock.ElapsedMilliseconds;
        await pipe.StartTranslator(translator);
        await using var driver = new BiDiDriver(TimeSpan.FromSeconds(20), new Transport(new PipeConnectionToSandbox(pipe)));
        await driver.StartAsync("pipe");
        await driver.Session.NewSessionAsync(new NewCommandParameters());
        var ready = clock.ElapsedMilliseconds;
        var tab = (await driver.BrowsingContext.GetTreeAsync(new GetTreeCommandParameters())).ContextTree[0].BrowsingContextId;
        async Task<string> Eval(string script) =>
            await driver.Script.EvaluateAsync(new EvaluateCommandParameters(script, new ContextTarget(tab), true)) is EvaluateResultSuccess ok
                ? JsonSerializer.Serialize(ok.Result.GetType().GetProperty("Value")?.GetValue(ok.Result)) : "script failed";
        async Task<string> Open(string url)
        {
            try
            {
                await driver.BrowsingContext.NavigateAsync(new NavigateCommandParameters(tab, url) { Wait = ReadinessState.Complete });
                return await Eval("document.title");
            }
            catch (Exception e) { return e.Message.ReplaceLineEndings(" "); }
        }
        await Open("data:text/html,<title>hi</title><h1>Inside</h1>");
        var page = await Eval("document.querySelector('h1').textContent");
        var times = new List<double>();
        for (var i = 0; i < 200; i++) { var at = Stopwatch.GetTimestamp(); await Eval("1"); times.Add(Stopwatch.GetElapsedTime(at).TotalMilliseconds); }
        times.Sort();
        var shot = await driver.BrowsingContext.CaptureScreenshotAsync(new CaptureScreenshotCommandParameters(tab));
        Say($"   WORKS  {name}: {version}, first answer {first} ms, ready {ready} ms, page {page}, picture {shot.Data.Length}, command {times[100]:0.0} ms (slow {times[190]:0.0})");
        Say($"          http allowed: {await Open("http://example.com/")} | https allowed: {await Open("https://example.com/")} | not allowed: {await Open("https://www.iana.org/")}");
        return true;
    }
    catch (Exception error)
    {
        failed++;
        Say($"   FAILED {name} after {clock.ElapsedMilliseconds} ms: {error.GetType().Name}: {error.Message.ReplaceLineEndings(" ")}");
        await Task.Delay(300);
        foreach (var line in (child?.Said ?? "").Split('\n').Where(line => line.Trim().Length > 0).Distinct().Take(14))
            Say($"          {(line.Length > 260 ? line[..260] : line).TrimEnd()}");
        return false;
    }
    finally { child?.Dispose(); }
}

static async Task<string> Host(int port)
{
    try
    {
        using var client = new TcpClient();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        await client.ConnectAsync("127.0.0.1", port, limit.Token);
        return "connected";
    }
    catch (Exception e) { return e.GetType().Name; }
}

// The outside end: every connection made inside goes to our website filter.
static async Task<int> WayOut(Child relay, int filter)
{
    var line = await relay.Line();
    if (!int.TryParse(line, out var port)) { Console.WriteLine($"the way out did not start: {line}"); return 1; }
    relay.Gather();
    var gate = new SemaphoreSlim(1, 1);
    var open = new ConcurrentDictionary<int, NetworkStream>();
    _ = Task.Run(async () =>
    {
        var head = new byte[8];
        while (await relay.Output.ReadAtLeastAsync(head, 8, throwOnEndOfStream: false) == 8)
        {
            int id = BitConverter.ToInt32(head), length = BitConverter.ToInt32(head, 4);
            var bytes = new byte[length];
            await relay.Output.ReadExactlyAsync(bytes);
            if (length == 0) { if (open.TryRemove(id, out var ended)) ended.Dispose(); continue; }
            if (!open.TryGetValue(id, out var stream))
            {
                var client = new TcpClient { NoDelay = true };
                await client.ConnectAsync("127.0.0.1", filter);
                stream = open[id] = client.GetStream();
                _ = Back(id, stream);
            }
            try { await stream.WriteAsync(bytes); } catch (IOException) { }
        }
    });
    return port;

    async Task Back(int id, NetworkStream stream)
    {
        var buffer = new byte[32 * 1024];
        try { for (int read; (read = await stream.ReadAsync(buffer)) > 0;) await Send(id, buffer.AsMemory(0, read)); }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        await Send(id, default);
    }
    async Task Send(int id, ReadOnlyMemory<byte> bytes)
    {
        await gate.WaitAsync();
        try
        {
            await relay.Input.WriteAsync(BitConverter.GetBytes(id));
            await relay.Input.WriteAsync(BitConverter.GetBytes(bytes.Length));
            await relay.Input.WriteAsync(bytes);
            await relay.Input.FlushAsync();
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
        finally { gate.Release(); }
    }
}

sealed class Child(Stream input, Stream output, Stream? errors, Action end) : IDisposable
{
    private readonly StringBuilder _said = new();
    public Stream Input => input;
    public Stream Output => output;
    public string Said { get { lock (_said) return _said.ToString(); } }

    public static Child Of(string program, string[] arguments)
    {
        var start = new ProcessStartInfo(program) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        var process = Process.Start(start)!;
        return new(process.StandardInput.BaseStream, process.StandardOutput.BaseStream, process.StandardError.BaseStream, () => { try { process.Kill(true); } catch (InvalidOperationException) { } process.Dispose(); });
    }

    public void Gather() => _ = Task.Run(async () =>
    {
        var buffer = new byte[4096];
        try
        {
            for (int read; errors is not null && (read = await errors.ReadAsync(buffer)) > 0;)
                lock (_said) if (_said.Length < 60_000) _said.Append(Encoding.UTF8.GetString(buffer, 0, read));
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException) { }
    });

    // One byte at a time: what follows the line belongs to whoever reads next.
    public async Task<string> Line()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var line = new List<byte>();
        var one = new byte[1];
        try { while (await output.ReadAsync(one, limit.Token) == 1 && one[0] != '\n') line.Add(one[0]); }
        catch (OperationCanceledException) { return "no answer in 25 s"; }
        return line.Count == 0 ? "ended without a word" : Encoding.UTF8.GetString([.. line]).TrimEnd('\r');
    }

    public void Dispose() => end();
}

/// <summary>One Windows sandbox, as the environment makes it: an AppContainer without rights and a folder of its own. Without a profile given to a boxless one, the same launch, unconfined.</summary>
sealed class Box : IDisposable
{
    private readonly WindowsSandboxWorkspace _workspace;
    private readonly bool _owns, _boxed;
    private readonly string _inside;
    public WindowsAppContainerProfile Profile { get; }
    public string Folder => _workspace.Path;

    public Box(string inside) : this(inside, new WindowsAppContainerProfile(), true, true) { }
    public Box(string inside, WindowsAppContainerProfile? shared) : this(inside, shared ?? new WindowsAppContainerProfile(), shared is null, shared is not null) { }
    private Box(string inside, WindowsAppContainerProfile profile, bool owns, bool boxed)
    {
        (Profile, _owns, _boxed) = (profile, owns, boxed);
        _workspace = WindowsSandboxWorkspace.Create(profile.Sid);
        _inside = Path.Combine(_workspace.Path, "inside.exe");
        File.Copy(inside, _inside);
    }

    public Child Start(params string[] arguments)
    {
        var environment = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["SystemRoot"] = Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            ["LOCALAPPDATA"] = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ["PATH"] = Environment.SystemDirectory, ["TEMP"] = Folder, ["TMP"] = Folder,
        };
        var line = string.Join(' ', arguments.Prepend(_inside).Select(argument => argument.Contains(' ') ? $"\"{argument}\"" : argument));
        var process = WindowsRestrictedProcess.Start(null, _inside, line, Folder, environment,
            appContainer: _boxed ? Profile : null, sharedDesktop: _boxed ? null : "WinSta0\\Default");
        return new(process.StandardInput, process.StandardOutput, process.StandardError, process.Dispose);
    }

    public async Task<string> Ask(params string[] arguments) { using var child = Start(arguments); return await child.Line(); }

    public void Dispose()
    {
        // A browser that has just ended may still hold a file.
        for (var i = 0; i < 10; i++)
        {
            try { _workspace.Dispose(); break; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Thread.Sleep(200); }
        }
        if (_owns) Profile.Dispose();
    }
}
