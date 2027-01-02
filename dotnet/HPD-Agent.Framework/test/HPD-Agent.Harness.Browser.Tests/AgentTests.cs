using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.Permissions;
using HPD.Agent.Tests.Shared;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using Microsoft.Extensions.AI;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>A whole agent with the harness, its environment's browser, and a model that does what it is told.</summary>
public sealed class AgentTests(ITestOutputHelper output)
{
    /// <summary>A browser the test can use too, as another user of the same one.</summary>
    private sealed record Known(BrowserService Inner) : ServiceDefinition<IBrowser>
    {
        public TaskCompletionSource<IBrowser> Started { get; } = new();
        public override string? Feature => Inner.Feature;
        public override async ValueTask<IBrowser> StartAsync(IServiceStart start, CancellationToken cancellationToken = default)
        {
            var browser = await Inner.StartAsync(start, cancellationToken);
            Started.TrySetResult(browser);
            return browser;
        }
    }

    [SkippableTheory]
    [InlineData("HPD_TEST_CHROME_HEADLESS_SHELL")]
    [InlineData("HPD_TEST_FIREFOX")]
    public async Task An_agent_looks_at_pages(string variable)
    {
        var path = System.Environment.GetEnvironmentVariable(variable);
        Skip.If(string.IsNullOrEmpty(path), $"{variable} names a browser.");
        Skip.If(variable.EndsWith("FIREFOX") && OperatingSystem.IsWindows(), "Firefox does not run in a sandbox of Windows itself.");
        BrowserService service = variable.EndsWith("FIREFOX") ? new FirefoxBrowser { Path = path } : new ChromeBrowser { Path = path };
        var browser = new Known(service) { Sandbox = service.Sandbox };
        var environment = new LocalEnvironment { Internet = SandboxInternet.Blocked };
        environment.Services["browser"] = browser;

        var model = new Script(
            """{"look":{"action":"tree"}}""",
            """{"look":{"action":"tree"}}""",
            """{"look":{"action":"find","on":{"role":"button"},"tab":"t1"}}""",
            """{"look":{"action":"behind"}}""",
            """{"look":{"action":"tree","tab":"t7"}}""",
            """{"look":{"action":"find","on":{"role":"button"},"tab":"t2"}}""");
        model.Before[1] = async () =>
        {
            var hub = await BrowserHub.ForAsync(await browser.Started.Task);
            var conversation = hub.Conversations.Should().ContainSingle().Which;
            conversation.Current = await conversation.OpenTabAsync(PageTests.Address("<title>One</title><h1>Hello</h1><button>Go</button><script>fetch('https://shop.example/orders?key=1').catch(()=>{});new Worker(URL.createObjectURL(new Blob([`fetch('https://shop.example/from-a-worker')`])))</script>"));
            // Its requests have been sent when they are known of.
            var wanted = service is ChromeBrowser ? 2 : 1;
            for (var i = 0; i < 200 && conversation.Current.Traffic.Look().Total < wanted; i++) await Task.Delay(50);
        };
        // A page that asks something stands still. That is said, and not waited for.
        model.Before[3] = async () =>
        {
            var conversation = (await BrowserHub.ForAsync(await browser.Started.Task)).Conversations[0];
            var asks = await conversation.OpenTabAsync(PageTests.Address("<title>Two</title><script>setTimeout(()=>confirm('Leave?'),50)</script>"));
            await asks.Dialog.WaitAsync(TimeSpan.FromSeconds(20));
        };

        var agent = new AgentConfig { Name = "browser", MaxAgenticIterations = 12 }.WithToolHarness<BrowserToolHarness>().WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test");
        await using var runtime = await new AgentRuntimeBuilder(ScriptedProvider.Composition(model)).WithRuntimeId("runtime-1").WithPermissions(AuthorizationMode.Bypass)
            .AddAgent("browser", agent, isDefault: true).WithEnvironment(environment).BuildAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, cancellationToken: timeout.Token);

        foreach (var said in model.Results) output.WriteLine(said);
        model.Results.Should().HaveCount(6);
        JsonElement Answer(int i) => JsonDocument.Parse(model.Results[i]).RootElement;
        Answer(0).GetProperty("error").GetProperty("message").GetString().Should().Be("No page is open.");
        Answer(1).GetProperty("got").GetString().Should().MatchRegex("^b\\d+ heading \"Hello\" = \"1\"\nb\\d+ button \"Go\"$");
        Answer(1).GetProperty("page").GetProperty("title").GetString().Should().Be("One");
        Answer(2).GetProperty("got")[0].GetProperty("on").GetProperty("name").GetString().Should().Be("Go");
        Answer(3).GetProperty("got").EnumerateArray().Select(static n => n.GetProperty("text").GetString()).Should()
            .ContainSingle(static t => t == "GET https://shop.example/orders" || t!.StartsWith("GET https://shop.example/orders: "), "without what is after the question mark; on Windows it is on its way for long");
        if (service is ChromeBrowser) model.Results[3].Should().Contain("GET https://shop.example/from-a-worker");
        Answer(3).GetProperty("tabs").GetArrayLength().Should().Be(1);
        Answer(4).GetProperty("error").GetProperty("message").GetString().Should().Be("There is no tab t7. Open are t1, t2.");
        Answer(5).GetProperty("error").GetProperty("code").GetString().Should().Be("dialog_open");
        Answer(5).GetProperty("error").GetProperty("message").GetString().Should().Contain("Leave?");
    }

    /// <summary>The model is sent what this agent can do, as its settings and the run's say.</summary>
    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task A_model_is_shown_what_its_agent_can_do(bool agentOffers, bool runOffers)
    {
        Skip.If(string.IsNullOrEmpty(System.Environment.GetEnvironmentVariable("HPD_TEST_CHROME_HEADLESS_SHELL")), "Where no browser is, there may be no sandbox either.");
        var model = new Script("""{"steps":[]}""");
        var environment = new LocalEnvironment { Internet = SandboxInternet.Blocked };
        environment.Services["browser"] = new ChromeBrowser { Path = "/nowhere" };
        var agent = new AgentConfig { Name = "browser" }.WithToolHarness<BrowserToolHarness>(o => o.Configure(new BrowserHarnessConfig { OfferHandOver = agentOffers, Secrets = [new("shop", "k", ["shop.example"])] })).WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test");
        await using var runtime = await new AgentRuntimeBuilder(ScriptedProvider.Composition(model)).WithRuntimeId("runtime-1").WithPermissions(AuthorizationMode.Bypass).AddAgent("browser", agent, isDefault: true).WithEnvironment(environment).BuildAsync();
        var run = new AgentRunConfig();
        if (runOffers) run.Harnesses.For<BrowserToolHarness>().Override(new BrowserHarnessConfig { OfferHandOver = true });
        await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, runConfig: run);
        var shown = model.Shown.Last(static s => s.ContainsKey("BrowserAct"))["BrowserAct"];
        output.WriteLine(shown);
        shown.Contains("handOver").Should().Be(agentOffers || runOffers);
        shown.Should().Contain("shop").And.NotContain("\\\"script\\\"").And.NotContain("files");
    }

    /// <summary>It works in two browsers, and each name it is told is of one thing only.</summary>
    [SkippableFact]
    public async Task An_agent_has_two_browsers()
    {
        var (chrome, firefox) = (System.Environment.GetEnvironmentVariable("HPD_TEST_CHROME_HEADLESS_SHELL"), System.Environment.GetEnvironmentVariable("HPD_TEST_FIREFOX"));
        Skip.If(string.IsNullOrEmpty(chrome) || string.IsNullOrEmpty(firefox) || OperatingSystem.IsWindows(), "it takes two browsers");
        static string Page(string title) => PageTests.Address($"<title>{title}</title><button onclick=\"document.title='pressed in {title}'\">Go</button>");
        static string Open(string title, string? browser) => $$"""{"step":"navigate","tab":"new","to":"{{Page(title)}}"{{(browser is null ? "" : $",\"browser\":\"{browser}\"")}}}""";
        var model = new Script(
            $$"""{"steps":[{{Open("One", null)}}]}""",
            $$"""{"steps":[{{Open("Two", "firefox")}}]}""",
            """{"steps":[{"step":"click","on":{"ref":"b1"}}]}""",
            """{"steps":[{"step":"click","on":{"ref":"b2"}}]}""",
            """{"look":{"action":"tree","tab":"t1"}}""",
            """{"steps":[{"step":"click","tab":"t1","on":{"name":"Go"}},{"step":"click","tab":"t2","on":{"name":"Go"}}]}""",
            $$"""{"steps":[{{Open("Three", "opera")}}]}""",
            """{"labels":false}""");
        var environment = new LocalEnvironment { Internet = SandboxInternet.Blocked };
        environment.Services["chrome"] = new ChromeBrowser { Path = chrome };
        environment.Services["firefox"] = new FirefoxBrowser { Path = firefox };
        var agent = new AgentConfig { Name = "browser", MaxAgenticIterations = 20 }.WithToolHarness<BrowserToolHarness>().UseEnvironment(static e => e.Services("chrome", "firefox")).WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test");
        await using var runtime = await new AgentRuntimeBuilder(ScriptedProvider.Composition(model)).WithRuntimeId("runtime-1").WithPermissions(AuthorizationMode.Bypass).AddAgent("browser", agent, isDefault: true).WithEnvironment(environment).BuildAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, cancellationToken: timeout.Token);
        foreach (var said in model.Results) output.WriteLine(said);

        JsonElement Result(int i) => JsonDocument.Parse(model.Results[i]).RootElement;
        static string PageOf(JsonElement e) => $"{e.GetProperty("tab").GetString()} {e.GetProperty("browser").GetString()} {e.GetProperty("title").GetString()}";
        PageOf(Result(0).GetProperty("page")).Should().Be("t1 chrome One");
        PageOf(Result(1).GetProperty("page")).Should().Be("t2 firefox Two");
        PageOf(Result(1).GetProperty("tabs")[0]).Should().Be("t1 chrome One");
        Result(1).GetProperty("view").GetString().Should().Contain("b2 button");
        // By its name alone the thing says which browser it is in.
        PageOf(Result(2).GetProperty("page")).Should().Be("t1 chrome pressed in One");
        PageOf(Result(3).GetProperty("page")).Should().Be("t2 firefox pressed in Two");
        PageOf(Result(4).GetProperty("page")).Should().Be("t1 chrome pressed in One");
        Result(5).GetProperty("error").GetProperty("message").GetString().Should().Contain("works in one browser");
        Result(6).GetProperty("error").GetProperty("hint").GetString().Should().Be("There are \"chrome\", \"firefox\".");
        PageOf(Result(7).GetProperty("page")).Should().Be("t1 chrome pressed in One", "it was the last that was looked at");
    }

    /// <summary>It gives a page a file of its folder, and has what the page gives in its folder afterwards.</summary>
    [SkippableTheory]
    [InlineData("HPD_TEST_CHROME_HEADLESS_SHELL")]
    [InlineData("HPD_TEST_FIREFOX")]
    public async Task An_agent_gives_and_takes_files(string variable)
    {
        var path = System.Environment.GetEnvironmentVariable(variable);
        Skip.If(string.IsNullOrEmpty(path), $"{variable} names a browser.");
        Skip.If(variable.EndsWith("FIREFOX") && OperatingSystem.IsWindows(), "Firefox does not run in a sandbox of Windows itself.");
        var folder = Directory.CreateTempSubdirectory("hpd-files-test-").FullName;
        File.WriteAllText(Path.Combine(folder, "in.txt"), "hello");
        var page = PageTests.Address("<title>Files</title><label>Text <input type=file onchange=\"this.files[0].text().then(t=>{const a=document.createElement('a');a.textContent='Result';a.download='out.txt';a.href='data:text/plain,'+t.toUpperCase();document.body.append(a)})\"></label>");
        var model = new Script(
            $$$"""{"steps":[{"step":"navigate","to":"{{{page}}}"},{"step":"fill","fields":[{"on":{"name":"Text"},"files":["in.txt"]}]},{"step":"wait","on":{"text":"Result"}},{"step":"click","on":{"name":"Result"}}]}""");
        var environment = new LocalEnvironment(folder) { Internet = SandboxInternet.Blocked };
        environment.Services["browser"] = variable.EndsWith("FIREFOX") ? new FirefoxBrowser { Path = path } : new ChromeBrowser { Path = path };
        var agent = new AgentConfig { Name = "browser" }.WithToolHarness<BrowserToolHarness>(static o => o.Configure(new BrowserHarnessConfig { Allow = ["page", "files"], Downloads = "saved/today" }))
            .UseEnvironment(static e => e.Files()).WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test");
        await using (var runtime = await new AgentRuntimeBuilder(ScriptedProvider.Composition(model)).WithRuntimeId("runtime-1").WithPermissions(AuthorizationMode.Bypass).AddAgent("browser", agent, isDefault: true).WithEnvironment(environment).BuildAsync())
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, cancellationToken: timeout.Token);
            output.WriteLine(model.Results[0]);
        }
        File.ReadAllText(Path.Combine(folder, "saved", "today", "out.txt")).Should().Be("HELLO");
        Directory.Delete(folder, true);
    }

    /// <summary>It opens a page, fills in a form and sends it, and is told what came of it.</summary>
    [SkippableTheory]
    [InlineData("HPD_TEST_CHROME_HEADLESS_SHELL")]
    [InlineData("HPD_TEST_FIREFOX")]
    public async Task An_agent_sees_pictures(string variable)
    {
        var path = System.Environment.GetEnvironmentVariable(variable);
        Skip.If(string.IsNullOrEmpty(path), $"{variable} names a browser.");
        Skip.If(variable.EndsWith("FIREFOX") && OperatingSystem.IsWindows(), "Firefox does not run in a sandbox of Windows itself.");
        var page = PageTests.Address("<title>Map</title><canvas id=c width=1200 height=700></canvas><script>const x=c.getContext('2d');x.fillRect(100,100,200,200);c.onclick=()=>x.fillRect(500,100,200,200)</script>");
        var model = new Script(
            $$$"""{"steps":[{"step":"navigate","to":"{{{page}}}"}]}""",
            """{"steps":[{"step":"click","on":{"capture":"cap-1","x":150,"y":150}}]}""",
            """{"labels":false}""",
            """{"steps":[{"step":"script","code":"1"}]}""");
        var environment = new LocalEnvironment { Internet = SandboxInternet.Blocked };
        environment.Services["browser"] = variable.EndsWith("FIREFOX") ? new FirefoxBrowser { Path = path } : new ChromeBrowser { Path = path };
        var agent = new AgentConfig { Name = "browser", MaxAgenticIterations = 12 }.WithToolHarness<BrowserToolHarness>(static o => o.Configure(new BrowserHarnessConfig { Allow = ["page", "capture", "scripts"] })).WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test");
        await using var runtime = await new AgentRuntimeBuilder(ScriptedProvider.Composition(model)).WithRuntimeId("runtime-1").WithPermissions(AuthorizationMode.Bypass).AddAgent("browser", agent, isDefault: true).WithEnvironment(environment).BuildAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, cancellationToken: timeout.Token);
        for (var i = 0; i < model.Results.Count; i++) output.WriteLine($"{model.Images[i]} {model.Results[i]}");
        // A page that is mostly drawn brings its picture by itself, and so does a step that points into one. Nothing new is not sent twice.
        model.Images.Should().Equal("cap-1 image/png", "cap-2 image/png", "", "");
        JsonDocument.Parse(model.Results[0]).RootElement.GetProperty("picture").GetProperty("capture").GetString().Should().Be("cap-1");
        JsonDocument.Parse(model.Results[2]).RootElement.GetProperty("got").GetProperty("capture").GetString().Should().Be("cap-2");
        JsonDocument.Parse(model.Results[3]).RootElement.GetProperty("steps")[0].GetProperty("got").GetInt32().Should().Be(1);
    }

    /// <summary>It opens a page, fills in a form and sends it, and is told what came of it.</summary>
    [SkippableTheory]
    [InlineData("HPD_TEST_CHROME_HEADLESS_SHELL")]
    [InlineData("HPD_TEST_FIREFOX")]
    public async Task An_agent_uses_pages(string variable)
    {
        var path = System.Environment.GetEnvironmentVariable(variable);
        Skip.If(string.IsNullOrEmpty(path), $"{variable} names a browser.");
        Skip.If(variable.EndsWith("FIREFOX") && OperatingSystem.IsWindows(), "Firefox does not run in a sandbox of Windows itself.");
        var environment = new LocalEnvironment { Internet = SandboxInternet.Blocked };
        environment.Services["browser"] = variable.EndsWith("FIREFOX") ? new FirefoxBrowser { Path = path } : new ChromeBrowser { Path = path };
        var page = PageTests.Address("<title>Login</title><form onsubmit=\"document.title='In';this.outerHTML='<h1>Hello '+this.n.value+'</h1>';return false\"><label>Name <input name=n></label><label>Land <select><option>France<option>Ghana</select></label><button>Login</button></form>");
        var model = new Script(
            $$$"""{"steps":[{"step":"navigate","to":"{{{page}}}"},{"step":"fill","fields":[{"on":{"name":"Name"},"value":"Ada"},{"on":{"name":"Land"},"value":"Ghana"}]},{"step":"click","on":{"name":"Login"}}]}""",
            """{"look":{"action":"text"}}""",
            """{"steps":[{"step":"click","on":{"name":"Login"}},{"step":"closeTab"}]}""");
        var agent = new AgentConfig { Name = "browser", MaxAgenticIterations = 12 }.WithToolHarness<BrowserToolHarness>().WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test");
        await using var runtime = await new AgentRuntimeBuilder(ScriptedProvider.Composition(model)).WithRuntimeId("runtime-1").WithPermissions(AuthorizationMode.Bypass)
            .AddAgent("browser", agent, isDefault: true).WithEnvironment(environment).BuildAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, cancellationToken: timeout.Token);
        foreach (var said in model.Results) output.WriteLine(said);
        JsonElement Answer(int i) => JsonDocument.Parse(model.Results[i]).RootElement;
        Answer(0).GetProperty("steps").EnumerateArray().Select(static s => s.GetProperty("effect").GetString()).Should().Equal("confirmed", "confirmed", "confirmed");
        Answer(0).GetProperty("page").GetProperty("title").GetString().Should().Be("In");
        Answer(1).GetProperty("got").GetString().Should().Be("# Hello Ada");
        Answer(2).GetProperty("steps").EnumerateArray().Select(static s => s.GetProperty("effect").GetString()).Should().Equal("refused", "not_run");
    }

    [Fact]
    public void Numbers_that_a_thread_shows_are_not_given_again()
    {
        var call = new FunctionCallContent("1", "BrowserAct", new Dictionary<string, object?> { ["steps"] = JsonDocument.Parse("""[{"on":{"ref":"b41"}}]""").RootElement });
        var result = new FunctionResultContent("1", "{\"view\":\"b7 button\\nb52 link \\\"Vitamin B99, sub120, b12x\\\"\"}");
        BrowserTabs.LastIn([new(ChatRole.Assistant, [call]), new(ChatRole.Tool, [result])]).Should().Be(52);
        BrowserTabs.LastIn([new(ChatRole.User, "b9999999 is nobody's")]).Should().Be(0);
    }

    /// <summary>Makes its calls in order, opening the harness when it is closed, and ends.</summary>
    internal sealed class Script(params string[] calls) : IChatClient
    {
        public List<string> Results { get; } = [];

        /// <summary>The input schema of each tool, as each request had it.</summary>
        public List<Dictionary<string, string>> Shown { get; } = [];

        /// <summary>The picture that came with each result.</summary>
        public List<string> Images { get; } = [];
        public Dictionary<int, Func<Task>> Before { get; } = [];

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Shown.Add((options?.Tools ?? []).OfType<AIFunctionDeclaration>().ToDictionary(static f => f.Name, static f => f.JsonSchema.GetRawText()));
            var results = messages.SelectMany(static m => m.Contents).OfType<FunctionResultContent>().ToDictionary(static r => r.CallId);
            for (var i = Results.Count; results.TryGetValue($"call-{i}", out var result); i++)
            {
                var parts = result.Result as IEnumerable<AIContent> ?? [];
                Results.Add(parts.OfType<TextContent>().FirstOrDefault()?.Text ?? result.Result?.ToString() ?? "");
                Images.Add(string.Join(' ', parts.Where(static p => p is not TextContent).Select(static p => p is DataContent { Data.Length: > 0 } image ? $"{image.Name} {image.MediaType}" : p.GetType().Name)));
            }
            if (Results.Count == calls.Length) { yield return new(ChatRole.Assistant, "done") { FinishReason = ChatFinishReason.Stop }; yield break; }
            var open = options?.Tools?.Any(static t => t.Name == "BrowserObserve") == true;
            if (open && Before.Remove(Results.Count, out var before)) await before();
            yield return new()
            {
                Contents = [open ? new FunctionCallContent($"call-{Results.Count}", calls[Results.Count].StartsWith("{\"steps\"") ? "BrowserAct" : calls[Results.Count].StartsWith("{\"look\"") ? "BrowserObserve" : "BrowserCapture", JsonSerializer.Deserialize<Dictionary<string, object?>>(calls[Results.Count])) : new FunctionCallContent("open", nameof(BrowserToolHarness), new Dictionary<string, object?>())],
                FinishReason = ChatFinishReason.ToolCalls,
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }
}
