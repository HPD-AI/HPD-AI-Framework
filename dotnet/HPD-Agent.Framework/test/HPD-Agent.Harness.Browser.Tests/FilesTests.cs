using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>Files that are given to pages, and those that pages give.</summary>
[Collection(nameof(Alone))]
public sealed class FilesTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("report.pdf", "report.pdf")]
    [InlineData("../../etc/passwd", "passwd")]
    [InlineData("C:\\Windows\\win.ini", "win.ini")]
    [InlineData(".bashrc", "bashrc")]
    [InlineData("...", "download")]
    [InlineData("", "download")]
    [InlineData("a\u202Efdp.exe", "a_fdp.exe")]
    [InlineData("nul.txt", "_nul.txt")]
    [InlineData("a:b*c?.txt ", "a_b_c_.txt")]
    public void A_site_gives_a_name_and_no_path(string given, string name) => AgentFolders.Name(given).Should().Be(name);

    [Fact]
    public void A_long_name_keeps_its_end() => AgentFolders.Name(new string('x', 400) + ".pdf").Should().HaveLength(120).And.EndWith("x.pdf");

    private const string Log = "<script>var log=[];var L=x=>log.push(x),show=async f=>L([...f].map(x=>x.name+':'+x.size).join('+')+' '+(f[0]?await f[0].text():''))</script>";

    /// <param name="Says">The effect with the code of its error.</param>
    /// <param name="Log">What the page has seen.</param>
    private sealed record Case(string Name, string Html, string Steps, string Says, string? Log = null, string? Notes = null);

    private static string Give(string on, string files = "\"notes.txt\"") => $$"""{"step":"fill","fields":[{"on":{{on}},"files":[{{files}}]}]}""";

    private static readonly Case[] Cases =
    [
        new("a field", "<label>Report <input type=file onchange='show(this.files)'></label>", Give("""{"name":"Report"}"""), "confirmed", "notes.txt:5 hello"),
        new("a field with a heading of its name", "<h2>Report</h2><input type=file aria-label=Report onchange='show(this.files)'>", Give("""{"name":"Report"}"""), "confirmed", "notes.txt:5 hello"),
        new("a field behind a label", "<style>input{display:none}</style><label for=f style='border:1px solid;padding:8px'>Add a report</label><input id=f type=file onchange='show(this.files)'>", Give("""{"text":"Add a report"}"""), "confirmed", "notes.txt:5 hello"),
        new("a button that opens the chooser", "<button onclick='f.click()'>Upload</button><input id=f type=file hidden onchange='show(this.files);document.body.append(this.files[0].name)'>", Give("""{"name":"Upload"}"""), "confirmed", "notes.txt:5 hello"),
        new("a chooser that is nowhere on the page", "<button onclick=\"const f=document.createElement('input');f.type='file';f.onchange=()=>{show(f.files);document.body.append('Got it')};f.click()\">Upload</button>", Give("""{"name":"Upload"}"""), "confirmed", "notes.txt:5 hello"),
        new("a button that asks for nothing", "<button onclick='L(1)'>Upload</button>", Give("""{"name":"Upload"}"""), "unverifiable not_editable", "1"),
        new("two files", "<input type=file multiple aria-label=Files onchange='show(this.files)'>", Give("""{"name":"Files"}""", "\"notes.txt\",\"sub/more.txt\""), "confirmed", "notes.txt:5+more.txt:4 hello"),
        new("two of one name", "<input type=file multiple aria-label=Files onchange='show(this.files)'>", Give("""{"name":"Files"}""", "\"notes.txt\",\"sub/notes.txt\""), "confirmed", "notes.txt:5+notes.txt:6 hello"),
        new("one that is made empty again at once", "<input type=file aria-label=Photo onchange=\"show(this.files).then(()=>{this.value='';document.body.append('Sent')})\">", Give("""{"name":"Photo"}"""), "confirmed", "notes.txt:5 hello"),
        new("one that is switched off", "<input type=file aria-label=Report disabled onchange='show(this.files)'>", Give("""{"name":"Report"}"""), "refused element_disabled", ""),
        new("no such file", "<input type=file aria-label=Report onchange='show(this.files)'>", Give("""{"name":"Report"}""", "\"nothing.txt\""), "refused file_not_allowed", ""),
        new("a path out of the folder", "<input type=file aria-label=Report onchange='show(this.files)'>", Give("""{"name":"Report"}""", "\"../secret.txt\""), "refused file_not_allowed", ""),
        new("a path of the system", "<input type=file aria-label=Report onchange='show(this.files)'>", Give("""{"name":"Report"}""", "\"/etc/passwd\""), "refused file_not_allowed", ""),
        new("in a frame", "<iframe title=Inner srcdoc=\"<input type=file aria-label=Report onchange='parent.show(this.files)'>\"></iframe>", Give("""{"name":"Report"}"""), "confirmed", "notes.txt:5 hello"),
        new("with other fields", "<input aria-label=Name><input type=file aria-label=Report onchange='show(this.files)'>", """{"step":"fill","fields":[{"on":{"name":"Name"},"value":"Ada"},{"on":{"name":"Report"},"files":["notes.txt"]}]}""", "confirmed", "notes.txt:5 hello"),
        new("a download", "<a download='list.csv' href='data:text/csv,a;b'>Get it</a>", """{"step":"click","on":{"name":"Get it"}}""", "confirmed", null, "saved in your folder as downloads/list.csv (3 bytes)."),
        new("the same once more", "<a download='twice.csv' href='data:text/csv,a;b;c'>Get it</a>", """{"step":"click","on":{"name":"Get it"}},{"step":"click","on":{"name":"Get it"}}""", "confirmed|confirmed", null, "twice.csv (5 bytes)"),
        new("one that the page makes", "<button onclick=\"const a=document.createElement('a');a.href=window.URL.createObjectURL(new Blob(['x'.repeat(2000)]));a.download='made.txt';a.click()\">Export</button>", """{"step":"click","on":{"name":"Export"}}""", "confirmed", null, "made.txt (2 KB)"),
        new("one whose name is a path", "<a download='../../../up.txt' href='data:text/plain,x'>Get it</a>", """{"step":"click","on":{"name":"Get it"}}""", "confirmed", null, "up.txt (1 byte)"),
    ];

    private async Task<(IEnvironmentSession Session, IBrowser Browser, AgentFolders Folders, string Folder)> OpenAsync(string name, SandboxInternet internet)
    {
        var path = System.Environment.GetEnvironmentVariable(name switch { "shell" => "HPD_TEST_CHROME_HEADLESS_SHELL", "edge" => "HPD_TEST_EDGE", _ => "HPD_TEST_FIREFOX" });
        Skip.If(path is null, $"the path of {name} is not set");
        Skip.If(OperatingSystem.IsWindows() && name == "firefox" && System.Environment.GetEnvironmentVariable("HPD_TEST_WINDOWS_CONTAINERS") != "1", "it does not work in this sandbox of Windows");
        var folder = Directory.CreateTempSubdirectory("hpd-files-test-").FullName;
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        File.WriteAllText(Path.Combine(folder, "notes.txt"), "hello");
        File.WriteAllText(Path.Combine(folder, "sub", "more.txt"), "more");
        File.WriteAllText(Path.Combine(folder, "sub", "notes.txt"), "others");
        var environment = new LocalEnvironment(folder) { Internet = internet };
        environment.Services["browser"] = name switch { "edge" => new EdgeBrowser { Path = path }, "firefox" => new FirefoxBrowser { Path = path }, _ => new ChromeBrowser { Path = path } };
        var session = await ((IAgentEnvironment)environment).OpenAsync(new() { RuntimeId = "test" });
        var agent = await session.ForAgentAsync(new() { Files = AgentFileAccess.ReadWrite, Services = ["browser"] });
        return (session, (IBrowser)await Assert.Single(agent.Services).OpenAsync(), new(agent.Files!, "downloads"), folder);
    }

    /// <summary>A page reads a file in its own time.</summary>
    private static async Task<string> LoggedAsync(Func<Task<string?>> log, string wanted)
    {
        var said = "";
        for (var until = System.Environment.TickCount64 + 3000; System.Environment.TickCount64 < until; await Task.Delay(50)) if ((said = await log() ?? "") == wanted && wanted.Length > 0) break;
        return said;
    }

    private static ActOptions Options(AgentFolders folders) => new() { Folders = folders, Allowed = static c => c is Vocabulary.AccessClass.Page or Vocabulary.AccessClass.Files };

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task Files_of_pages(string name)
    {
        var (session, browser, folders, folder) = await OpenAsync(name, SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        var wrong = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var only = System.Environment.GetEnvironmentVariable("HPD_TEST_ONLY");
        await Parallel.ForEachAsync(Cases.Where(c => only is null || c.Name.Contains(only)), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (c, stop) =>
        {
            await using var conversation = await hub.OpenConversationAsync(stop);
            await conversation.Downloads.AllowAsync(stop);
            var tab = conversation.Current = await conversation.OpenTabAsync(PageTests.Address("<!doctype html><meta charset=utf-8><title>.</title>" + Log + c.Html), stop);
            await PageTests.UntilAsync(new PageReader(hub, conversation, tab), static v => !v.Loading && v.Title == "." && v.Lines.Count > 0);
            var result = await new BrowserActor(conversation, Options(folders)).RunAsync(ContractTests.Steps(c.Steps), stop);
            var said = JsonSerializer.Serialize(result, new JsonSerializerOptions(BrowserJson.Default.Options) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
            var effects = string.Join('|', result.Steps.Select(static s => s.Effect + (s.Error is { } e ? " " + e.Code : "")));
            var log = c.Log is null ? null : await LoggedAsync(() => ActTests.ValueAsync(hub, conversation, tab, "log.join()"), c.Log);
            output.WriteLine($"{c.Name}: {effects} [{log}] {string.Join(' ', result.Notes?.Select(static n => n.Text) ?? [])}");
            if (effects != c.Says || log != c.Log || c.Notes is { } notes && !said.Contains(notes)) wrong.Enqueue($"\n== {c.Name}: {effects}, log [{log}]\n   wanted {c.Says} {c.Notes} [{c.Log}]\n   {said}");
        });
        string.Concat(wrong).Should().BeEmpty();
        if (only is null)
        {
            File.ReadAllText(Path.Combine(folder, "downloads", "list.csv")).Should().StartWith("a;b");
            Directory.GetFiles(Path.Combine(folder, "downloads")).Should().HaveCount(5);
        }
        Directory.Delete(folder, true);
    }

    /// <summary>What a site sends as a file, slowly, in place of a page, and not at all; and where files are not allowed.</summary>
    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task Files_of_a_site(string name)
    {
        await using var site = new Site();
        var (session, browser, folders, folder) = await OpenAsync(name, SandboxInternet.Only("files.example"));
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        async Task<BrowserActResult> ActAsync(BrowserConversation conversation, string steps, ActOptions options)
        {
            var result = await new BrowserActor(conversation, options).RunAsync(ContractTests.Steps(steps), default);
            output.WriteLine($"{steps}\n  {JsonSerializer.Serialize(result, BrowserJson.Default.BrowserActResult)}");
            return result;
        }
        await using (var conversation = await hub.OpenConversationAsync())
        {
            await conversation.Downloads.AllowAsync(default);
            var went = await ActAsync(conversation, """{"step":"navigate","to":"http://files.example/"},{"step":"click","on":{"name":"Slow"}}""", Options(folders));
            went.Steps.Select(static s => s.Effect).Should().Equal("confirmed", "confirmed");
            went.Notes!.Select(static n => n.Text).Should().Contain(t => t.Contains("downloads/slow.bin (40 KB)"));
            new FileInfo(Path.Combine(folder, "downloads", "slow.bin")).Length.Should().Be(40_000);
            // An address that is a file: the page stays where it was.
            var file = await ActAsync(conversation, """{"step":"navigate","to":"http://files.example/file"}""", Options(folders));
            file.Steps[0].Effect.Should().Be("confirmed");
            file.Notes!.Select(static n => n.Text).Should().Contain(t => t.Contains("downloads/file.zip"));
            (await ActAsync(conversation, """{"step":"navigate","to":"http://files.example/"},{"step":"click","on":{"name":"Broken"}}""", Options(folders))).Notes!.Select(static n => n.Text).Should().Contain(t => t.Contains("broken off"));
        }
        await using (var conversation = await hub.OpenConversationAsync())
        {
            var denied = await ActAsync(conversation, """{"step":"navigate","to":"http://files.example/"},{"step":"click","on":{"name":"Slow"}}""", new());
            denied.Notes!.Select(static n => n.Text).Should().Contain(t => t.Contains("not allowed here"));
            (await ActAsync(conversation, Give("""{"name":"Report"}"""), new())).Steps[0].Error!.Code.Should().Be("policy_denied");
        }
        Directory.GetFiles(Path.Combine(folder, "downloads")).Should().HaveCount(2);
        Directory.Delete(folder, true);
    }

    private sealed class Site : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string? _before = System.Environment.GetEnvironmentVariable("HTTP_PROXY");

        public Site()
        {
            _listener.Start();
            System.Environment.SetEnvironmentVariable("HTTP_PROXY", $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
            _ = ServeAsync();
        }

        private async Task ServeAsync()
        {
            try { while (true) _ = AnswerAsync(await _listener.AcceptTcpClientAsync()); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        }

        private static async Task AnswerAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                var head = new StringBuilder();
                for (var one = new byte[1]; !head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal); head.Append((char)one[0])) if (await stream.ReadAsync(one) == 0) return;
                var path = new Uri(head.ToString().Split(' ')[1]).AbsolutePath;
                async Task Say(string what) => await stream.WriteAsync(Encoding.UTF8.GetBytes(what));
                switch (path)
                {
                    case "/": await Say("HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nConnection: close\r\n\r\n<title>Files</title><a href=/slow>Slow</a> <a href=/broken>Broken</a> <label>Report <input type=file></label>"); break;
                    case "/file": await Say("HTTP/1.1 200 OK\r\nContent-Type: application/zip\r\nContent-Disposition: attachment; filename=\"file.zip\"\r\nContent-Length: 3\r\nConnection: close\r\n\r\nabc"); break;
                    case "/slow" or "/broken":
                        await Say($"HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"{path[1..]}.bin\"\r\nContent-Length: 40000\r\nConnection: close\r\n\r\n");
                        for (var i = 0; i < 4; i++) { await stream.WriteAsync(new byte[10_000]); await Task.Delay(400); if (path == "/broken") { client.Client.LingerState = new(true, 0); return; } }
                        break;
                    default: await Say("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"); break;
                }
            }
            catch (IOException) { }
        }

        public ValueTask DisposeAsync()
        {
            System.Environment.SetEnvironmentVariable("HTTP_PROXY", _before);
            _listener.Stop();
            return ValueTask.CompletedTask;
        }
    }
}
