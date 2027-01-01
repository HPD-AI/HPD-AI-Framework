using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;
using HPD.Environment.Contracts;
using HPD.Environment.Containers.Docker;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>
/// The same in a real browser. Chrome runs as an agent would have it, as a service of a <see cref="LocalEnvironment"/>; its paths are in
/// HPD_TEST_CHROME and HPD_TEST_CHROME_HEADLESS_SHELL. Firefox has no service yet and is started here; its path is in HPD_TEST_FIREFOX.
/// HPD_TEST_BROWSER_IMAGE is a container image with a Chrome. Without them the tests are skipped.
/// </summary>
public sealed class LiveTests(ITestOutputHelper output)
{
    private const string Page = "data:text/html,<title>Trial</title><button id=b onclick=\"this.textContent='Pressed '%2Bevent.isTrusted%2Bevent.detail\">Go</button>";
    private static string? Chrome => System.Environment.GetEnvironmentVariable("HPD_TEST_CHROME");
    private static string? Shell => System.Environment.GetEnvironmentVariable("HPD_TEST_CHROME_HEADLESS_SHELL");

    /// <summary>Whichever Chrome there is, for what both can do.</summary>
    private static string? Any => Chrome ?? Shell;

    private static Task<(IEnvironmentSession Session, IAgentService Service)> OpenAsync(ChromeBrowser browser, SandboxInternet? internet = null) =>
        OpenAsync(new LocalEnvironment { Internet = internet ?? SandboxInternet.Only("example.com") }, browser);

    private static async Task<(IEnvironmentSession Session, IAgentService Service)> OpenAsync(ProvisionedEnvironment environment, ChromeBrowser browser)
    {
        environment.Services["browser"] = browser;
        var session = await ((IAgentEnvironment)environment).OpenAsync(new() { RuntimeId = "test" });
        return (session, Assert.Single((await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = ["browser"] })).Services));
    }

    /// <summary>An action's steps with the one page function a click needs.</summary>
    private sealed class Clicking(BrowserHub hub, BrowserConversation conversation, BrowserTab tab) : BrowserSteps(hub, conversation, tab)
    {
        public async Task<string?> EvaluateAsync(string code)
        {
            var values = new StepValues { ["code"] = code };
            await RunAsync(BrowserAction.Evaluate, values, default);
            return values.Last.GetProperty("result").TryGetProperty("value", out var value) ? value.ToString() : null;
        }

        public override bool Holds(StepCondition condition, StepValues values) =>
            condition is not (StepCondition.FrameInsideTab or StepCondition.FrameInsideTabSilent) && base.Holds(condition, values);

        public override IEnumerable<StepValues> Rounds(StepRepeat repeat, StepValues values) =>
            repeat == StepRepeat.Clicks ? Enumerable.Range(1, (int)values["count"]!).Select(n => new StepValues { ["n"] = n }) : base.Rounds(repeat, values);

        public override async Task RunAsync(PageFunction function, StepValues values, CancellationToken cancellationToken)
        {
            function.Should().Be(PageFunction.ReadyPoint);
            var at = (await EvaluateAsync("(() => { const r = b.getBoundingClientRect(); return (r.x + r.width / 2) + ' ' + (r.y + r.height / 2); })()"))!.Split(' ');
            (values["x"], values["y"]) = (double.Parse(at[0], System.Globalization.CultureInfo.InvariantCulture), double.Parse(at[1], System.Globalization.CultureInfo.InvariantCulture));
        }

        public override Task RunAsync(HarnessWork work, StepValues values, CancellationToken cancellationToken) =>
            work is HarnessWork.TopPoint or HarnessWork.Chord or HarnessWork.Release ? Task.CompletedTask : base.RunAsync(work, values, cancellationToken);
    }

    private static async Task<string?> UntilAsync(Func<Task<string?>> what, Func<string?, bool> right)
    {
        string? last = null;
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(10); await Task.Delay(30))
            if (right(last = await what())) break;
        return last;
    }

    /// <summary>The same for both protocols: two conversations, a page, and a click by the vocabulary's own steps.</summary>
    private async Task UseAsync(IBrowser browser)
    {
        var clock = Stopwatch.StartNew();
        var hub = await BrowserHub.ForAsync(browser);
        await using var one = await hub.OpenConversationAsync();
        await using var two = await hub.OpenConversationAsync();
        var (a, b) = (await one.OpenTabAsync(Page), await two.OpenTabAsync(Page));
        output.WriteLine($"connected, two conversations, two pages: {clock.ElapsedMilliseconds} ms; not reported: {string.Join(", ", hub.Unheard.Keys)}");
        one.Tabs.Should().Equal(a);
        two.Tabs.Should().Equal(b);

        var page = new Clicking(hub, one, a);
        (await UntilAsync(() => page.EvaluateAsync("document.title"), t => t == "Trial")).Should().Be("Trial");
        clock.Restart();
        await page.RunAsync(BrowserAction.Click, new StepValues { ["button"] = browser.Protocol == BrowserProtocol.Cdp ? "left" : 0, ["count"] = 2 }, default);
        output.WriteLine($"double click: {clock.ElapsedMilliseconds} ms");
        (await UntilAsync(() => page.EvaluateAsync("b.textContent"), t => t!.StartsWith("Pressed"))).Should().Be("Pressed true2", "a real click, and the second of two");
        (await new Clicking(hub, two, b).EvaluateAsync("b.textContent")).Should().Be("Go", "the other conversation has a page of its own");

        // A tab its page opens is the conversation's, and can be used.
        await page.EvaluateAsync("void window.open('about:blank')");
        await UntilAsync(() => Task.FromResult<string?>(one.Tabs.Count.ToString()), n => n == "2");
        var popup = one.Tabs.Single(t => t != a);
        (await new Clicking(hub, one, popup).EvaluateAsync("location.href")).Should().Be("about:blank");
        await new Clicking(hub, one, popup).RunAsync(BrowserAction.CloseTab, new(), default);
        await UntilAsync(() => Task.FromResult<string?>(one.Tabs.Count.ToString()), n => n == "1");
        one.Tabs.Should().Equal(a);

        (await FluentActions.Awaiting(() => hub.Client.SendAsync(browser.Protocol == BrowserProtocol.Cdp ? "Page.nothing" : "browsingContext.nothing", "{}"u8.ToArray(), a.Session))
            .Should().ThrowAsync<BrowserException>()).Which.Refusal.Should().Be(Refusal.UnknownCommand);
        await Task.WhenAll(Enumerable.Range(0, 200).Select(i => page.EvaluateAsync($"{i} * 2")));
    }

    [SkippableFact]
    public async Task Full_Chrome_with_all_of_the_internet_here_says_what_to_do()
    {
        Skip.If(Chrome is null || !OperatingSystem.IsLinux(), "HPD_TEST_CHROME is not set");
        var (session, service) = await OpenAsync(new() { Path = Chrome }, SandboxInternet.All);
        await using var _ = session;
        (await FluentActions.Awaiting(async () => await service.OpenAsync()).Should().ThrowAsync<AgentEnvironmentException>()).WithMessage("*chrome-headless-shell*SandboxInternet.Only*");
    }

    [SkippableTheory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task Chrome_as_a_service(bool shell, bool limited)
    {
        var path = shell ? Shell : Chrome;
        Skip.If(path is null, "its path is not set");
        Skip.If(OperatingSystem.IsWindows() && !limited, "a sandbox of Windows does not have all of the internet");
        var (session, service) = await OpenAsync(new() { Path = path }, limited ? null : SandboxInternet.All);
        await using var _ = session;
        var clock = Stopwatch.StartNew();
        var browser = (IBrowser)await service.OpenAsync();
        output.WriteLine($"started: {clock.ElapsedMilliseconds} ms");
        await UseAsync(browser);
    }

    [SkippableFact]
    public async Task A_site_that_is_allowed_loads_and_another_does_not()
    {
        Skip.If(Any is null, "no path of a Chrome is set");
        // On Windows it is found where it is installed.
        var (session, service) = await OpenAsync(new() { Path = OperatingSystem.IsWindows() ? null : Any });
        await using var _ = session;
        var hub = await BrowserHub.ForAsync((IBrowser)await service.OpenAsync());
        await using var conversation = await hub.OpenConversationAsync();
        foreach (var url in new[] { "https://example.com/", "http://example.com/" })
        {
            var page = new Clicking(hub, conversation, await conversation.OpenTabAsync(url));
            (await UntilAsync(() => page.EvaluateAsync("document.title"), t => t == "Example Domain")).Should().Be("Example Domain", url);
        }

        var other = new Clicking(hub, conversation, await conversation.OpenTabAsync("https://www.iana.org/"));
        (await UntilAsync(() => other.EvaluateAsync("document.readyState + ' ' + location.href"), at => at == "complete chrome-error://chromewebdata/")).Should().Be("complete chrome-error://chromewebdata/");
        // A script of an allowed page reaches no other site either.
        var from = new Clicking(hub, conversation, conversation.Tabs[0]);
        (await from.EvaluateAsync("fetch('https://www.iana.org/', { mode: 'no-cors' }).then(() => 'reached', () => 'refused')")).Should().Be("refused");
    }

    [SkippableFact]
    public async Task Files_go_in_and_come_out()
    {
        Skip.If(Any is null, "no path of a Chrome is set");
        var (session, service) = await OpenAsync(new() { Path = Any });
        await using var _ = session;
        var browser = (IBrowser)await service.OpenAsync();
        var files = browser.Files!;
        var folder = await files.CreateFolderAsync();
        var content = new byte[3_000_000];
        new Random(1).NextBytes(content);
        var name = OperatingSystem.IsWindows() ? "/it's a file $(x) %TEMP%.bin" : "/it's a \"file\" $(x).bin";
        await files.WriteAsync(folder + name, new MemoryStream(content));
        using var back = new MemoryStream();
        await files.ReadAsync(folder + name, back);
        back.ToArray().Should().Equal(content);
        await FluentActions.Awaiting(async () => await files.ReadAsync(folder + "/none", back)).Should().ThrowAsync<FileNotFoundException>();
        foreach (var outside in new[] { "/etc/passwd", folder + "/../x", folder + "/..", "/etc/../" + folder + "/a/b", folder }.Concat(OperatingSystem.IsWindows() ? [folder + "/..\\x", folder + "/a:b"] : []))
            await FluentActions.Awaiting(async () => await files.ReadAsync(outside, back)).Should().ThrowAsync<ArgumentException>(outside);

        // The browser sees the same file: a page's file field takes it.
        await files.WriteAsync(folder + "/note.txt", new MemoryStream("hello"u8.ToArray()));
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        var tab = await conversation.OpenTabAsync("data:text/html,<input id=f type=file>");
        var page = new Clicking(hub, conversation, tab);
        await UntilAsync(() => page.EvaluateAsync("String(!!window.f)"), t => t == "true");
        var field = await hub.Client.SendAsync("Runtime.evaluate", """{"expression":"f"}"""u8.ToArray(), tab.Session);
        await hub.Client.SendAsync("DOM.setFileInputFiles", StepTemplate.Fill("""{"files":"$files","objectId":"$element"}""",
            new StepValues { ["files"] = new[] { folder + "/note.txt" }, ["element"] = field.GetProperty("result").GetProperty("objectId").GetString() }), tab.Session);
        (await page.EvaluateAsync("f.files[0].text()")).Should().Be("hello");
        await files.DeleteFolderAsync(folder);
        await FluentActions.Awaiting(async () => await files.ReadAsync(folder + "/note.txt", back)).Should().ThrowAsync<ArgumentException>();
    }

    [SkippableFact]
    public async Task A_Chrome_that_dies_is_told_and_the_next_run_gets_a_new_one()
    {
        Skip.If(Any is null, "no path of a Chrome is set");
        var (session, service) = await OpenAsync(new() { Path = Any });
        await using var _ = session;
        var browser = (IBrowser)await service.OpenAsync();
        var hub = await BrowserHub.ForAsync(browser);
        var conversation = await hub.OpenConversationAsync();
        (await service.IsRunningAsync()).Should().BeTrue();
        try { await hub.Client.SendAsync("Browser.crash", "{}"u8.ToArray()); } catch (BrowserException e) { e.Refusal.Should().Be(Refusal.BrowserLost); output.WriteLine(e.Message); }
        (await browser.Ended.WaitAsync(TimeSpan.FromSeconds(10))).Should().NotBeNullOrWhiteSpace();
        (await service.IsRunningAsync()).Should().BeFalse();
        (await FluentActions.Awaiting(() => conversation.OpenTabAsync()).Should().ThrowAsync<BrowserException>()).Which.Refusal.Should().Be(Refusal.BrowserLost);
        await conversation.DisposeAsync();

        var next = (IBrowser)await Assert.Single((await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = ["browser"] })).Services).OpenAsync();
        next.Should().NotBeSameAs(browser);
        await using var again = await (await BrowserHub.ForAsync(next)).OpenConversationAsync();
        await again.OpenTabAsync(Page);
    }

    [SkippableFact]
    public async Task In_a_container_whose_image_has_one_nothing_has_to_be_said()
    {
        var image = System.Environment.GetEnvironmentVariable("HPD_TEST_BROWSER_IMAGE");
        Skip.If(image is null, "HPD_TEST_BROWSER_IMAGE is not set");
        var (session, service) = await OpenAsync(new DockerEnvironment(image!), new ChromeBrowser());
        await using var _ = session;
        var clock = Stopwatch.StartNew();
        var browser = (IBrowser)await service.OpenAsync();
        output.WriteLine($"started: {clock.ElapsedMilliseconds} ms");
        await UseAsync(browser);
        var folder = await browser.Files!.CreateFolderAsync();
        await browser.Files.WriteAsync(folder + "/a b.txt", new MemoryStream("hello"u8.ToArray()));
        using var back = new MemoryStream();
        await browser.Files.ReadAsync(folder + "/a b.txt", back);
        Encoding.UTF8.GetString(back.ToArray()).Should().Be("hello");
    }

    [SkippableFact]
    public async Task A_missing_browser_is_named()
    {
        Skip.If(OperatingSystem.IsMacOS(), "what it says does not come back there");
        var (session, service) = await OpenAsync(new() { Path = OperatingSystem.IsWindows() ? @"C:\nowhere\chrome.exe" : "/nowhere/chrome" });
        await using var _ = session;
        var failed = (await FluentActions.Awaiting(async () => await service.OpenAsync()).Should().ThrowAsync<Exception>()).Which;
        output.WriteLine(failed.Message);
        failed.Message.Should().Contain("nowhere");
    }

    [SkippableFact]
    public async Task Firefox_through_the_same_interface()
    {
        var firefox = System.Environment.GetEnvironmentVariable("HPD_TEST_FIREFOX");
        Skip.If(firefox is null, "HPD_TEST_FIREFOX is not set");
        var profile = Directory.CreateTempSubdirectory("hpd-firefox-");
        var start = new ProcessStartInfo(firefox!, ["--headless", "--remote-debugging-port=0", "--profile", profile.FullName, "--no-remote"]) { RedirectStandardError = true };
        start.Environment["HOME"] = profile.FullName;
        using var process = Process.Start(start)!;
        try
        {
            string? address = null;
            while (address is null && await process.StandardError.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30)) is { } line)
                address = Regex.Match(line, @"ws://\S+") is { Success: true } m ? m.Value.TrimEnd('/') + "/session" : null;
            _ = process.StandardError.ReadToEndAsync();
            await using var browser = new SocketBrowser();
            await browser.ConnectAsync(new(address!));
            await UseAsync(browser);
        }
        finally
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            try { profile.Delete(true); } catch (IOException) { }
        }
    }

    /// <summary>A developer's own browser, by address: all it takes.</summary>
    private sealed class SocketBrowser : IBrowser
    {
        private readonly ClientWebSocket _socket = new();
        private readonly TaskCompletionSource<string> _ended = new();
        public BrowserProtocol Protocol => BrowserProtocol.Bidi;
        public BrowserOwner Owner => BrowserOwner.Agents;
        public IBrowserFiles? Files => null;
        public Task<string> Ended => _ended.Task;
        public Task ConnectAsync(Uri address) => _socket.ConnectAsync(address, default);
        public ValueTask SendAsync(ReadOnlyMemory<byte> message, CancellationToken cancellationToken = default) => _socket.SendAsync(message, WebSocketMessageType.Text, true, cancellationToken);

        public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var buffer = new byte[1 << 16];
            while (true)
            {
                using var message = new MemoryStream();
                ValueWebSocketReceiveResult part;
                do
                {
                    try { part = await _socket.ReceiveAsync(buffer.AsMemory(), cancellationToken); }
                    catch (WebSocketException e) { _ended.TrySetResult(e.Message); yield break; }
                    message.Write(buffer, 0, part.Count);
                } while (!part.EndOfMessage);
                if (part.MessageType == WebSocketMessageType.Close) { _ended.TrySetResult("it hung up."); yield break; }
                yield return message.ToArray();
            }
        }

        public ValueTask DisposeAsync() { _socket.Dispose(); _ended.TrySetResult("it was closed."); return default; }
    }
}
