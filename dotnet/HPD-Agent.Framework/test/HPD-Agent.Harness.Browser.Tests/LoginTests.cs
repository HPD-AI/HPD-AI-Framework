using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.AI;
using HPD.Environment.HostProcess;
using HPD.Agent.Tests.Shared;
using HPD.Agent.Permissions;
using System.Runtime.CompilerServices;
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.Secrets;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Environment.Contracts;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>Who signed in stays signed in, in the next conversation and in another browser.</summary>
[Collection(nameof(Alone))]
public sealed class LoginTests(ITestOutputHelper output)
{
    internal sealed class Store : ISecretStore
    {
        public ConcurrentDictionary<string, string> All { get; } = new(StringComparer.OrdinalIgnoreCase);
        public int Saved;
        public ValueTask<ResolvedSecret?> ResolveAsync(string key, CancellationToken cancellationToken = default) => ValueTask.FromResult<ResolvedSecret?>(All.TryGetValue(key, out var value) ? new() { Value = value, Source = "test" } : null);
        public ValueTask SaveAsync(string key, ReadOnlyMemory<char> value, CancellationToken cancellationToken = default) { Saved++; All[key] = value.ToString(); return ValueTask.CompletedTask; }
        public ValueTask<bool> DeleteAsync(string key, CancellationToken cancellationToken = default) => ValueTask.FromResult(All.TryRemove(key, out _));
        public ValueTask<IReadOnlyList<string>> ListAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult<IReadOnlyList<string>>([.. All.Keys]);
    }

    /// <summary>It knows who comes by a cookie that no script sees, and greets by what the page has stored.</summary>
    private static (string, string) Answer(TestSite.Asked asked)
    {
        const string Greets = "<p id=p></p><script>p.textContent='Stored: '+(localStorage.getItem('name')??'nobody')</script>";
        return asked.At.AbsolutePath switch
        {
            "/in" => ("Set-Cookie: sid=s3cr3t; Path=/; HttpOnly; SameSite=Lax\r\nSet-Cookie: wide=yes; Domain=login.example; Path=/; Max-Age=3600\r\nSet-Cookie: gone=x; Max-Age=0\r\n", $"<title>In</title><script>localStorage.setItem('name','Ada \"é\" 😀')</script>{Greets}"),
            "/out" => ("Set-Cookie: sid=; Path=/; Max-Age=0\r\n", $"<title>Out</title><script>localStorage.clear()</script>{Greets}"),
            "/big" => ("", "<title>Big</title><script>localStorage.setItem('big','x'.repeat(300000))</script>"),
            _ => ("", $"<title>Home</title><h1>{(asked.Cookies.Contains("sid=s3cr3t") ? "Signed in" : "Please sign in")}</h1><p>{(asked.Cookies.Contains("wide=yes") ? "wide" : "")} at {asked.At.Host}</p>{Greets}"),
        };
    }

    private sealed class One(BrowserConversation conversation, BrowserLogin login, ITestOutputHelper output) : IAsyncDisposable
    {
        public static async Task<One> BeginAsync(BrowserHub hub, string name, Store store, ITestOutputHelper output)
        {
            var conversation = await hub.OpenConversationAsync();
            var login = new BrowserLogin(conversation, name, store);
            await login.BeginAsync(default);
            conversation.Tabs.Should().BeEmpty("what it needed for that is gone");
            return new(conversation, login, output);
        }

        public async Task<BrowserActResult> GoAsync(string to)
        {
            var result = await new BrowserActor(conversation, new() { Keep = login.KeepAsync }).RunAsync(ContractTests.Steps($$"""{"step":"navigate","to":"{{to}}"}"""), default);
            output.WriteLine($"{to}: {JsonSerializer.Serialize(result, BrowserJson.Default.BrowserActResult)}");
            result.Ok.Should().BeTrue();
            result.Page!.Tab.Should().Be("t1");
            return result;
        }

        public ValueTask DisposeAsync() => conversation.DisposeAsync();
    }

    private static string[] Browsers => [.. new[] { ("shell", "HPD_TEST_CHROME_HEADLESS_SHELL"), ("edge", "HPD_TEST_EDGE"), ("firefox", "HPD_TEST_FIREFOX") }.Where(static b => System.Environment.GetEnvironmentVariable(b.Item2) is { Length: > 0 }).Select(static b => b.Item1)];

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task A_login_is_kept(string name)
    {
        await using var site = new TestSite(Answer);
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Only("login.example", "*.login.example"));
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        var store = new Store();

        await using (var first = await One.BeginAsync(hub, "ada", store, output))
        {
            (await first.GoAsync("http://login.example/")).View.Should().Contain("Please sign in").And.Contain("nobody");
            store.Saved.Should().Be(0, "nothing is no login");
            await first.GoAsync("http://login.example/in");
            store.Saved.Should().Be(1);
            await first.GoAsync("http://login.example/");
            store.Saved.Should().Be(1, "nothing is different");
        }

        store.All.Keys.Should().Equal("browser-login:ada");
        var kept = JsonNode.Parse(store.All["browser-login:ada"])!;
        output.WriteLine(kept.ToJsonString());
        kept["cookies"]!.AsArray().Select(static c => c!["name"]!.GetValue<string>()).Should().BeEquivalentTo("sid", "wide");

        // The next one is signed in, also in a site below it for the cookie that is for those too, and for no other.
        await using (var second = await One.BeginAsync(hub, "ada", store, output))
        {
            (await second.GoAsync("http://login.example/")).View.Should().Contain("Signed in").And.Contain("wide at").And.Contain("Stored: Ada").And.Contain("😀");
            (await second.GoAsync("http://below.login.example/")).View.Should().Contain("Please sign in").And.Contain("wide at");
        }
        await using (var other = await One.BeginAsync(hub, "bob", store, output)) (await other.GoAsync("http://login.example/")).View.Should().Contain("Please sign in").And.Contain("nobody");

        // Two at once see nothing of each other. The first that changes it keeps it.
        await using (var one = await One.BeginAsync(hub, "ada", store, output))
        await using (var two = await One.BeginAsync(hub, "ada", store, output))
        {
            (await one.GoAsync("http://login.example/out")).View.Should().Contain("nobody");
            (await two.GoAsync("http://login.example/")).View.Should().Contain("Signed in");
            (await two.GoAsync("http://login.example/in")).Notes.Should().BeNull();
        }
        await using (var last = await One.BeginAsync(hub, "ada", store, output))
        {
            (await last.GoAsync("http://login.example/")).View.Should().Contain("Please sign in").And.Contain("nobody");
            (await last.GoAsync("http://login.example/big")).Notes!.Single().Text.Should().Contain("too much");
            (await last.GoAsync("http://login.example/big")).Notes.Should().BeNull("it is said once");
        }

        // What is not ours is left alone, and a site that cannot be reached holds nobody up.
        store.All["browser-login:odd"] = "a password";
        await using (var odd = await One.BeginAsync(hub, "odd", store, output)) await odd.GoAsync("http://login.example/");
        store.All["browser-login:far"] = """{"cookies":[{"name":"old","value":"x","domain":"login.example","path":"/","secure":false,"httpOnly":false,"expires":1000}],"storage":{"https://far.example":{"a":"b"},"http://login.example":{"name":"Eve"}}}""";
        await using var far = await One.BeginAsync(hub, "far", store, output);
        (await far.GoAsync("http://login.example/")).View.Should().Contain("Stored: Eve");
        store.All["browser-login:far"].Should().Contain("https://far.example");
    }

    /// <summary>A browser that is another one next time is no reason to sign in again.</summary>
    [SkippableFact]
    public async Task A_login_goes_from_browser_to_browser()
    {
        Skip.If(Browsers.Length < 2 || OperatingSystem.IsWindows(), "it takes two browsers");
        await using var site = new TestSite(Answer);
        var store = new Store();
        foreach (var (from, to) in new[] { (Browsers[0], Browsers[^1]), (Browsers[^1], Browsers[0]) })
        {
            store.All.Clear();
            foreach (var name in new[] { from, to })
            {
                var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Only("login.example", "*.login.example"));
                await using var _ = session;
                await using var one = await One.BeginAsync(await BrowserHub.ForAsync(browser), "ada", store, output);
                if (name == from) await one.GoAsync("http://login.example/in");
                (await one.GoAsync("http://login.example/")).View.Should().Contain("Signed in", $"{from} to {to}").And.Contain("wide at").And.Contain("Stored: Ada");
            }
        }
    }

    /// <summary>A whole agent signs in with a secret that it never sees, and the same agent is signed in in its next conversation.</summary>
    [SkippableFact]
    public async Task An_agent_signs_in_once()
    {
        Skip.If(Browsers.Length == 0, "no browser is set");
        await using var site = new TestSite(static asked => asked.Method == "POST" && asked.Body != "password=open+sesame" ? ("", "<title>No</title><p>Wrong password</p>") : asked.Method == "POST" ? Answer(asked with { At = new("http://login.example/in") })
            : asked.Cookies.Contains("sid=") ? Answer(asked) : ("", "<title>Login</title><form method=post><label>Password <input type=password name=password></label><button>Go</button></form>"));
        var store = new Store();
        store.All["shop:Password"] = "open sesame";
        var path = System.Environment.GetEnvironmentVariable(Browsers[0] == "shell" ? "HPD_TEST_CHROME_HEADLESS_SHELL" : Browsers[0] == "edge" ? "HPD_TEST_EDGE" : "HPD_TEST_FIREFOX")!;
        var environment = new HPD.Environment.HostProcess.LocalEnvironment { Internet = SandboxInternet.Only("login.example") };
        environment.Services["browser"] = Browsers[0] switch { "shell" => new ChromeBrowser { Path = path }, "edge" => new EdgeBrowser { Path = path }, _ => new FirefoxBrowser { Path = path } };
        var agent = new AgentConfig { Name = "browser" }.WithToolHarness<BrowserToolHarness>(static o => o.Configure(new BrowserHarnessConfig { Login = "ada", Secrets = [new("shop", "shop:Password", ["http://login.example"])] }))
            .WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test");
        async Task<string> RunAsync(string steps)
        {
            var model = new AgentTests.Script(steps);
            await using var runtime = await new AgentRuntimeBuilder(ScriptedProvider.Composition(model)).WithRuntimeId("runtime-1").WithServiceProvider(new ServiceCollection().AddSingleton<ISecretStore>(store).BuildServiceProvider()).AddSecretResolver(store).WithPermissions(AuthorizationMode.Bypass)
                .AddAgent("browser", agent, isDefault: true).WithEnvironment(environment).BuildAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, cancellationToken: timeout.Token);
            output.WriteLine(model.Results.Single());
            return model.Results.Single();
        }

        (await RunAsync("""{"steps":[{"step":"navigate","to":"http://login.example/"},{"step":"fill","fields":[{"on":{"name":"Password"},"secret":"shop"}]},{"step":"click","on":{"name":"Go"}}]}"""))
            .Should().Contain("Stored: Ada").And.NotContain("sesame");
        store.All.Should().ContainKey("browser-login:ada");
        (await RunAsync("""{"steps":[{"step":"navigate","to":"http://login.example/"}]}""")).Should().Contain("Signed in");
    }
}
