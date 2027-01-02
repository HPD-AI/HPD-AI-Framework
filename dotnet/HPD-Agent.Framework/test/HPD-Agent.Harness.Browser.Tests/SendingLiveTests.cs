using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;
using HPD.Environment.Contracts;
using HPD.Environment.HostProcess;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>Runs by itself: it changes where this process, and with it the filter of the sandboxes, sends what goes to the internet.</summary>
[CollectionDefinition(nameof(Alone), DisableParallelization = true)]
public sealed class Alone;

/// <summary>A shop that writes down what arrives, and real browsers that are held. Their paths are as in <see cref="LiveTests"/>.</summary>
[Collection(nameof(Alone))]
public sealed class SendingLiveTests(ITestOutputHelper output)
{
    /// <summary>
    /// Two sites with names of their own. A browser reaches them as any other, through the filter of its sandbox. That goes on through the proxy the machine is set to use, and here this is the shop itself.
    /// </summary>
    private sealed class Shop : IAsyncDisposable
    {
        public const string Host = "shop.example", Other = "stand.example", Address = $"http://{Host}/";
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly string? _before = System.Environment.GetEnvironmentVariable("HTTP_PROXY");

        public Shop()
        {
            _listener.Start();
            System.Environment.SetEnvironmentVariable("HTTP_PROXY", $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
            _ = ServeAsync();
        }

        public ConcurrentQueue<string> Arrived { get; } = [];

        private const string Page = $$"""
            <!doctype html><title>Shop</title>
            <form id=f method=post action=/form><input name=item value=mug><input name=password type=password value=hunter2></form>
            <form id=p method=post action=/popup target=_blank rel=noopener><input name=item value=mug></form>
            <form id=u method=post action=/upload enctype=multipart/form-data><input name=item value=mug><input type=file name=photo></form>
            <iframe id=fr src="http://{{Other}}/frame"></iframe>
            <script>
            const post=(u,x)=>fetch(u,{method:'POST',body:'item=mug',...x}).then(()=>document.title='sent',()=>document.title='failed');
            const log=what=>navigator.sendBeacon('/log',new Blob([JSON.stringify({event:what,at:Date.now()})],{type:'application/json'}));
            const cases={
              form:()=>f.submit(), popup:()=>p.submit(), fetch:()=>post('/fetch'), beacon:()=>navigator.sendBeacon('/beacon','item=mug'), keepalive:()=>post('/keepalive',{keepalive:true}),
              xhr:()=>{const x=new XMLHttpRequest;x.open('POST','/xhr');x.onload=()=>document.title='sent';x.onerror=()=>document.title='failed';x.send('item=mug')},
              worker:()=>new Worker(URL.createObjectURL(new Blob([`fetch('${location.origin}/worker',{method:'POST',body:'item=mug'})`]))),
              later:()=>setTimeout(()=>post('/later'),3000),
              upload:()=>{const d=new DataTransfer;d.items.add(new File(['hello'],'a.txt',{type:'text/plain'}));u.photo.files=d.files;u.submit()},
              frame:()=>fr.contentWindow.postMessage('send','*'),
              impatient:()=>post('/impatient',{signal:AbortSignal.timeout(1000)}),
              two:()=>{post('/one');post('/two')}, logged:()=>log('pressed'), moved:()=>post('/moved'), tracked:()=>post('http://{{Other}}/hit',{mode:'no-cors'})};
            log('shown');
            </script>
            """;

        private async Task ServeAsync()
        {
            try { while (true) _ = AnswerAsync(await _listener.AcceptTcpClientAsync()); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException) { }
        }

        private async Task AnswerAsync(TcpClient client)
        {
            using var _ = client;
            try
            {
                var stream = client.GetStream();
                var head = new StringBuilder();
                for (var one = new byte[1]; !head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal); head.Append((char)one[0])) if (await stream.ReadAsync(one) == 0) return;
                var lines = head.ToString().Split("\r\n");
                var length = lines.FirstOrDefault(static l => l.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase)) is { } said ? int.Parse(said[15..]) : 0;
                await stream.ReadExactlyAsync(new byte[length]);
                var (method, path) = (lines[0].Split(' ')[0], lines[0].Split(' ')[1]);
                if (path.StartsWith("http", StringComparison.Ordinal)) path = new Uri(path).AbsolutePath;
                if (method is not ("GET" or "OPTIONS")) Arrived.Enqueue(path);
                var (status, more, text) = path switch
                {
                    "/" => ("200 OK", "", Page),
                    "/order" => ("200 OK", "", """
                        <!doctype html><title>Order</title><form method=post action=/pay><label>Mugs <input name=mugs></label><label>Card <input name=password type=password></label><button>Pay</button></form>
                        <button onclick="fetch('/save',{method:'POST',body:'mugs=1'}).then(()=>this.after('Saved'),()=>this.after('Not saved'))">Save</button>
                        <button onclick="this.after('More')">More</button>
                        <button onclick="if(confirm('Sure?'))fetch('/drop',{method:'POST',body:new URLSearchParams({id:7})}).then(()=>this.after('Dropped'),()=>this.after('Kept'))">Drop</button>
                        """),
                    "/frame" => ("200 OK", "", "<script>onmessage=()=>fetch('/from-frame',{method:'POST',body:'item=mug'})</script>"),
                    "/moved" => ("307 Temporary Redirect", "Location: /target\r\n", ""),
                    _ => ("200 OK", "", "<title>Thanks</title>"),
                };
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"HTTP/1.1 {status}\r\n{more}Content-Type: text/html\r\nContent-Length: {Encoding.UTF8.GetByteCount(text)}\r\nConnection: close\r\n\r\n{text}"));
            }
            catch (IOException) { }
        }

        public ValueTask DisposeAsync()
        {
            System.Environment.SetEnvironmentVariable("HTTP_PROXY", _before);
            _listener.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Stage(IEnvironmentSession session, Shop shop, BrowserHub hub) : IAsyncDisposable
    {
        public Shop Shop => shop;
        public BrowserHub Hub => hub;

        public static async Task<Stage> OpenAsync(string name, Shop? shop = null)
        {
            BrowserService browser = name switch
            {
                "shell" => new ChromeBrowser { Path = Variable("HPD_TEST_CHROME_HEADLESS_SHELL") }, "chrome" => new ChromeBrowser { Path = Variable("HPD_TEST_CHROME") },
                _ => new FirefoxBrowser { Path = Variable("HPD_TEST_FIREFOX") },
            };
            Skip.If(browser.Path is null, $"the path of {name} is not set");
            Skip.If(OperatingSystem.IsWindows() && name != "shell", "it does not work in this sandbox of Windows");
            var environment = new LocalEnvironment { Internet = SandboxInternet.Only(Shop.Host, Shop.Other) };
            environment.Services["browser"] = browser;
            var session = await ((IAgentEnvironment)environment).OpenAsync(new() { RuntimeId = "test" });
            var service = Assert.Single((await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = ["browser"] })).Services);
            return new(session, shop ?? new(), await BrowserHub.ForAsync((IBrowser)await service.OpenAsync()));
        }

        private static string? Variable(string name) => System.Environment.GetEnvironmentVariable(name);

        /// <summary>The shop's page, loaded, in a conversation of its own, with its own log entry known.</summary>
        public async Task<(BrowserConversation Conversation, BrowserTab Tab)> ShopAsync()
        {
            var conversation = await hub.OpenConversationAsync();
            var tab = await conversation.OpenTabAsync(Shop.Address);
            await UntilAsync(() => conversation.Sending.Known == 1, "the page's own log entry is known");
            await UntilAsync(async () => await EvaluateAsync(tab, "document.readyState") == "complete", "it is loaded");
            return (conversation, tab);
        }

        public async Task<string?> EvaluateAsync(BrowserTab tab, string code)
        {
            var values = new StepValues();
            var cdp = hub.Client.Protocol == BrowserProtocol.Cdp;
            values.Last = await hub.Client.SendAsync(cdp ? "Runtime.evaluate" : "script.evaluate", Encoding.UTF8.GetBytes(cdp
                ? $$"""{"expression":{{JsonSerializer.Serialize(code)}},"userGesture":true}"""
                : $$"""{"expression":{{JsonSerializer.Serialize(code)}},"target":{"context":"{{tab.Id}}"},"awaitPromise":false,"userActivation":true}"""), tab.Session);
            return values.Last.GetProperty("result").TryGetProperty("value", out var value) ? value.ToString() : null;
        }

        public async ValueTask DisposeAsync()
        {
            await shop.DisposeAsync();
            await session.DisposeAsync();
        }
    }

    private static async Task UntilAsync(Func<Task<bool>> so, string what, int seconds = 10)
    {
        for (var until = System.Environment.TickCount64 + seconds * 1000; System.Environment.TickCount64 < until; await Task.Delay(20)) if (await so()) return;
        Assert.Fail(what);
    }

    private static Task UntilAsync(Func<bool> so, string what, int seconds = 10) => UntilAsync(() => Task.FromResult(so()), what, seconds);

    /// <summary>A person who answers when the test does.</summary>
    private sealed class Person
    {
        public List<(HeldSending Sending, TaskCompletionSource<SendingAnswer> Answer)> Asked { get; } = [];
        public Task<SendingAnswer> AskAsync(HeldSending sending, CancellationToken cancellationToken)
        {
            var answer = new TaskCompletionSource<SendingAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Asked) Asked.Add((sending, answer));
            return answer.Task;
        }
    }

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("chrome")]
    [InlineData("firefox")]
    public async Task However_a_page_sends_it_waits_for_the_answer(string browser)
    {
        await using var stage = await Stage.OpenAsync(browser);
        var ways = new List<(string Case, string Path)> { ("form", "/form"), ("popup", "/popup"), ("fetch", "/fetch"), ("xhr", "/xhr"), ("beacon", "/beacon"), ("keepalive", "/keepalive"), ("worker", "/worker"), ("upload", "/upload"), ("later", "/later"), ("frame", "/from-frame") };
        var wrong = new List<string>();
        foreach (var (way, path) in ways)
            foreach (var yes in new[] { true, false })
                try
                {
                    var (conversation, tab) = await stage.ShopAsync();
                    await using var _ = conversation;
                    var (person, before) = (new Person(), stage.Shop.Arrived.Count(p => p == path));
                    int Arrived() => stage.Shop.Arrived.Count(p => p == path) - before;
                    var hold = await conversation.Sending.HoldAsync(tab, person.AskAsync, default);
                    await stage.EvaluateAsync(tab, $"cases.{way}()");
                    await UntilAsync(() => person.Asked.Count == 1, "it is asked about", way == "later" ? 8 : 5);
                    await Task.Delay(400);
                    Arrived().Should().Be(0, "before the answer");
                    var (sending, answer) = person.Asked[0];
                    sending.Address.Should().EndWith(path);
                    sending.Fields[0].Should().Be(new SentField("item", "mug"));
                    sending.OpensPage.Should().Be(way is "form" or "popup" or "upload");
                    if (way == "form") sending.Fields[1].Value.Should().Be("(secret)");
                    if (way == "upload") sending.Fields[1].Should().Be(new SentField("photo", null, "a.txt", 5));
                    answer.SetResult(new(yes));
                    if (yes) await UntilAsync(() => Arrived() == 1, "after yes");
                    else await Task.Delay(400);
                    await hold.DisposeAsync();
                    await Task.Delay(200);
                    Arrived().Should().Be(yes ? 1 : 0, "in the end");
                    hold.Asked.Should().ContainSingle().Which.End.Should().Be(yes ? SendingEnd.Sent : SendingEnd.Refused);
                    if (!yes && way is "form") (await stage.EvaluateAsync(tab, "document.title")).Should().Be("Shop", "the page stays where it was");
                    output.WriteLine($"{browser} {way} {(yes ? "yes" : "no")}: right");
                }
                catch (Exception e) when (e is not SkipException)
                {
                    wrong.Add($"{way} {(yes ? "yes" : "no")}: {e.Message}");
                    output.WriteLine($"{browser} {wrong[^1]}");
                }
        wrong.Should().BeEmpty();
    }

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("chrome")]
    [InlineData("firefox")]
    public async Task What_can_go_otherwise(string browser)
    {
        await using var stage = await Stage.OpenAsync(browser);
        var arrived = stage.Shop.Arrived;

        // Its own log entry goes, two at once are two questions, and a redirect is a question of its own.
        {
            var (conversation, tab) = await stage.ShopAsync();
            await using var _ = conversation;
            var person = new Person();
            await using var hold = await conversation.Sending.HoldAsync(tab, person.AskAsync, default);
            var logged = arrived.Count(static p => p == "/log");
            await stage.EvaluateAsync(tab, "cases.logged()");
            await UntilAsync(() => arrived.Count(static p => p == "/log") > logged, "the log entry");
            person.Asked.Should().BeEmpty();
            await stage.EvaluateAsync(tab, "cases.tracked()");
            await UntilAsync(() => arrived.Contains("/hit"), "what goes to another site");
            person.Asked.Should().BeEmpty();
            await stage.EvaluateAsync(tab, "cases.two()");
            await UntilAsync(() => person.Asked.Count == 1, "one");
            person.Asked[0].Answer.SetResult(new(true));
            await UntilAsync(() => person.Asked.Count == 2, "two");
            person.Asked[1].Answer.SetResult(new(false));
            await hold.SettledAsync(default);
            await UntilAsync(() => arrived.Count(static p => p is "/one" or "/two") == 1, "one of them");
            await stage.EvaluateAsync(tab, "cases.moved()");
            await UntilAsync(() => person.Asked.Count == 3, "the first address");
            person.Asked[2].Answer.SetResult(new(true));
            await UntilAsync(() => person.Asked.Count == 4, "where it is sent on to");
            arrived.Should().Contain("/moved").And.NotContain("/target");
            person.Asked[3].Answer.SetResult(new(false));
            await hold.SettledAsync(default);
            arrived.Should().NotContain("/target");
            output.WriteLine($"{browser} own log entry, tracker, two at once, redirect: right");
        }

        // A page that gives up.
        {
            var (conversation, tab) = await stage.ShopAsync();
            await using var _ = conversation;
            var person = new Person();
            var hold = await conversation.Sending.HoldAsync(tab, person.AskAsync, default);
            await stage.EvaluateAsync(tab, "cases.impatient()");
            await UntilAsync(async () => await stage.EvaluateAsync(tab, "document.title") == "failed", "it gives up");
            // The page knows it before the browser tells us, and nobody answers in a millisecond.
            await Task.Delay(300);
            person.Asked[0].Answer.SetResult(new(true));
            await hold.DisposeAsync();
            hold.Asked.Should().ContainSingle().Which.End.Should().Be(SendingEnd.GaveUp);
            hold.Waited.Should().BeGreaterThan(TimeSpan.FromMilliseconds(700));
            arrived.Should().NotContain("/impatient");
            await using (await conversation.Sending.HoldAsync(tab, person.AskAsync, default))
            {
                await stage.EvaluateAsync(tab, "cases.impatient()");
                await UntilAsync(() => arrived.Contains("/impatient"), "the yes was for it");
                person.Asked.Should().HaveCount(1);
            }
            output.WriteLine($"{browser} gives up, once more: right");
        }

        // A tab that closes, one that nobody answers for, and that all goes on after it.
        {
            var (conversation, tab) = await stage.ShopAsync();
            await using var _ = conversation;
            var person = new Person();
            var hold = await conversation.Sending.HoldAsync(tab, person.AskAsync, default);
            await stage.EvaluateAsync(tab, "cases.fetch()");
            await UntilAsync(() => person.Asked.Count == 1, "asked");
            await new BrowserSteps(stage.Hub, conversation, tab).RunAsync(BrowserAction.CloseTab, new(), default);
            await hold.SettledAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
            await hold.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            hold.Asked.Should().ContainSingle().Which.End.Should().Be(SendingEnd.Unanswered);

            tab = await conversation.OpenTabAsync(Shop.Address);
            await UntilAsync(async () => await stage.EvaluateAsync(tab, "document.readyState") == "complete", "another tab");
            hold = await conversation.Sending.HoldAsync(tab, person.AskAsync, default);
            await stage.EvaluateAsync(tab, "cases.fetch()");
            await UntilAsync(() => person.Asked.Count == 2, "asked again");
            await hold.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            await UntilAsync(async () => await stage.EvaluateAsync(tab, "document.title") == "failed", "the page is told");
            arrived.Should().NotContain("/fetch");

            await stage.EvaluateAsync(tab, "cases.xhr()");
            await UntilAsync(() => arrived.Contains("/xhr"), "what is sent outside of a hold goes");
            output.WriteLine($"{browser} tab closed, nobody, afterwards: right");
        }

        // What another conversation sends goes on.
        {
            var (held, tab) = await stage.ShopAsync();
            var (other, free) = await stage.ShopAsync();
            await using var _ = held;
            await using var __ = other;
            var person = new Person();
            await using var hold = await held.Sending.HoldAsync(tab, person.AskAsync, default);
            await stage.EvaluateAsync(free, "cases.keepalive()");
            await UntilAsync(() => arrived.Contains("/keepalive"), "the other's");
            person.Asked.Should().BeEmpty();
            output.WriteLine($"{browser} another conversation: right");
        }
    }

    /// <summary>A whole agent: what it presses sends something, and a person decides, or a policy of whoever built it.</summary>
    [SkippableTheory]
    [InlineData("shell", "person")]
    [InlineData("firefox", "person")]
    [InlineData("shell", "policy")]
    [InlineData("shell", "off")]
    public async Task An_agent_asks_before_something_is_sent(string name, string who)
    {
        var path = System.Environment.GetEnvironmentVariable(name == "shell" ? "HPD_TEST_CHROME_HEADLESS_SHELL" : "HPD_TEST_FIREFOX");
        Skip.If(path is null, $"the path of {name} is not set");
        Skip.If(OperatingSystem.IsWindows() && name != "shell", "it does not work in this sandbox of Windows");
        await using var shop = new Shop();
        var environment = new LocalEnvironment { Internet = SandboxInternet.Only(Shop.Host) };
        environment.Services["browser"] = name == "shell" ? new ChromeBrowser { Path = path } : new FirefoxBrowser { Path = path };
        const string Open = """{"step":"navigate","to":"http://shop.example/order"}""";
        static string Press(string what) => $$$"""{"step":"click","on":{"name":"{{{what}}}"}}""";
        var model = new AgentTests.Script(
            $$"""{"steps":[{{Open}},{{Press("More")}},{{Press("Save")}},{{Press("More")}}]}""",
            $$"""{"steps":[{{Press("Save")}},{{Press("More")}}]}""",
            $$"""{"steps":[{"step":"fill","fields":[{"on":{"name":"Mugs"},"value":"3"},{"on":{"name":"Card"},"value":"hunter2"}]},{{Press("Pay")}}]}""",
            $$"""{"steps":[{{Press("Save")}},{{Press("Pay")}}]}""");
        var config = new AgentConfig { Name = "browser", MaxAgenticIterations = 12 }.WithToolHarness<BrowserToolHarness>().WithProvider(HPD.Agent.Tests.Shared.ScriptedProvider.Key, "scripted-model", "sk-test");
        if (who == "policy") config.UsePermissionPolicy<OnlySaving>(BrowserSending.Authority);
        if (who == "off") config.Security = config.Security.WithPermission(new(Authority: BrowserSending.Authority), false);
        await using var runtime = await new AgentRuntimeBuilder(HPD.Agent.Tests.Shared.ScriptedProvider.Composition(model)).WithRuntimeId("runtime-1").WithPermissions()
            .AddAgent("browser", config, isDefault: true).WithEnvironment(environment).BuildAsync();

        // No, not now; then always for saving; no to paying; then yes.
        var answers = new Queue<(string Choice, string? Words)>([("deny_once", "Not now."), ("allow_always", null), ("deny_once", "Too dear."), ("allow_once", null)]);
        List<PermissionRequestEvent> asked = [];
        runtime.Subscribe<PermissionRequestEvent>(e =>
        {
            asked.Add(e);
            var (choice, words) = answers.Dequeue();
            _ = runtime.RunAsync(new RespondInputEvent { Response = new PermissionResponseEvent(e.RequestId, e.SourceName, choice, words) { SessionId = e.SessionId, ThreadId = e.ThreadId, ThreadExecutionId = e.ThreadExecutionId } });
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, cancellationToken: timeout.Token);
        foreach (var said in model.Results) output.WriteLine(said);
        foreach (var e in asked) output.WriteLine($"{e.Reason} [{string.Join(" | ", e.Choices.Select(static c => c.Label))}] {e.Arguments}");

        string[] Effects(int i) => [.. JsonDocument.Parse(model.Results[i]).RootElement.GetProperty("steps").EnumerateArray().Select(static s => s.GetProperty("effect").GetString()!)];
        string Error(int i) => JsonDocument.Parse(model.Results[i]).RootElement.GetProperty("steps").EnumerateArray().Select(static s => s.TryGetProperty("error", out var e) ? e.GetProperty("message").GetString()! : "").First(static e => e.Length > 0);
        switch (who)
        {
            case "person":
                Effects(0).Should().Equal("confirmed", "confirmed", "partial", "not_run");
                Error(0).Should().Be("POST shop.example/save was not sent: Not now.");
                Effects(1).Should().Equal("confirmed", "confirmed");
                Effects(2).Should().Equal("confirmed", "partial");
                Error(2).Should().Be("POST shop.example/pay was not sent: Too dear.");
                Effects(3).Should().Equal("confirmed", "confirmed");
                shop.Arrived.Should().Equal("/save", "/save", "/pay");
                asked.Should().HaveCount(4, "saving was allowed for good");
                asked[2].Reason.Should().Be("The step click on the button \"Pay\" makes the page send 2 fields to shop.example, and open what comes back.");
                asked[2].Arguments!.Value.GetProperty("fields").GetRawText().Should().Be("""[{"name":"mugs","value":"3"},{"name":"password","value":"(secret)"}]""");
                break;
            case "policy":
                asked.Should().BeEmpty();
                Effects(3).Should().Equal("confirmed", "partial");
                Error(3).Should().Be("POST shop.example/pay was not sent: This agent never pays.");
                shop.Arrived.Should().Equal("/save", "/save", "/save");
                break;
            default:
                asked.Should().BeEmpty();
                shop.Arrived.Should().Contain("/pay");
                break;
        }
    }

    /// <summary>What an answer to a question of the page's lets go is asked about as well.</summary>
    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("firefox")]
    public async Task What_comes_of_an_answer_is_asked_about(string name)
    {
        await using var shop = new Shop();
        await using var stage = await Stage.OpenAsync(name, shop);
        await using var conversation = await stage.Hub.OpenConversationAsync();
        List<string> asked = [];
        var options = new ActOptions { Ask = (sending, _) => { asked.Add($"{sending.Step} {sending.Address}"); return Task.FromResult(new SendingAnswer(false, "No.")); } };
        foreach (var steps in new[] { """{"step":"navigate","to":"http://shop.example/order"}""", """{"step":"click","on":{"name":"Drop"}}""", """{"step":"answerDialog","accept":true}""" })
            output.WriteLine(JsonSerializer.Serialize(await new BrowserActor(conversation, options).RunAsync(ContractTests.Steps(steps), default), BrowserJson.Default.BrowserActResult));
        asked.Should().Equal("answerDialog http://shop.example/drop");
        shop.Arrived.Should().BeEmpty();
    }

    /// <summary>As somebody who builds an agent writes it.</summary>
    [HPD.Agent.Permissions.PermissionPolicyDefinition("test.only-saving", SemanticVersion = "1")]
    public sealed class OnlySaving : BrowserSendingPolicy
    {
        protected override ValueTask<HPD.Agent.Permissions.PermissionPolicyResult> EvaluateAsync(BrowserSending sending, HPD.Agent.Permissions.PermissionEvaluationContext context, CancellationToken cancellationToken) =>
            sending.Address.EndsWith("/save") ? ValueTask.FromResult(new HPD.Agent.Permissions.PermissionPolicyResult { Outcome = new HPD.Agent.Permissions.PermissionAllow() })
            : sending.Address.EndsWith("/pay") ? ValueTask.FromResult(new HPD.Agent.Permissions.PermissionPolicyResult { Outcome = new HPD.Agent.Permissions.PermissionDeny("This agent never pays.") })
            : base.EvaluateAsync(sending, context, cancellationToken);
    }
}
