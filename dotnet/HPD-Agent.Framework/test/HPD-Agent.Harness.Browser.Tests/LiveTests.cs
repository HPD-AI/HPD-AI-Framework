using System.Diagnostics;
using System.Text;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;
using HPD.Environment.Contracts;
using HPD.Environment.Containers.Docker;
using HPD.Environment.HostProcess;
using HPD.Environment.Runtime;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>
/// The same in every browser, as an agent would have it: a service of a <see cref="LocalEnvironment"/>, headless and with a window. Their paths are
/// in HPD_TEST_CHROME_HEADLESS_SHELL, HPD_TEST_CHROME, HPD_TEST_EDGE and HPD_TEST_FIREFOX; HPD_TEST_BROWSER_IMAGE is a container image with Chromium,
/// Firefox and Xvfb. Without them the tests are skipped.
/// </summary>
public sealed class LiveTests(ITestOutputHelper output)
{
    private const string Page = "data:text/html,<title>Trial</title><button id=b onclick=\"this.textContent='Pressed '%2Bevent.isTrusted%2Bevent.detail\">Go</button>";
    private static string? Chrome => Variable("HPD_TEST_CHROME");
    private static string? Shell => Variable("HPD_TEST_CHROME_HEADLESS_SHELL");
    private static string? Variable(string name) => System.Environment.GetEnvironmentVariable(name);

    /// <summary>Whether the machine is a Windows with containers, as the tests are told with HPD_TEST_WINDOWS_CONTAINERS.</summary>
    private static bool WindowsHasContainers => Variable("HPD_TEST_WINDOWS_CONTAINERS") == "1";

    /// <summary>Whichever Chrome there is that starts here, for what both can do.</summary>
    private static string? Any => Shell ?? Chrome;

    private static BrowserService Named(string name, bool window)
    {
        BrowserService browser = name switch
        {
            "shell" => new ChromeBrowser { Path = Shell }, "chrome" => new ChromeBrowser { Path = Chrome, Window = window },
            "edge" => new EdgeBrowser { Path = Variable("HPD_TEST_EDGE"), Window = window }, _ => new FirefoxBrowser { Path = Variable("HPD_TEST_FIREFOX"), Window = window },
        };
        Skip.If(browser.Path is null, $"the path of {name} is not set");
        Skip.If(window && OperatingSystem.IsLinux() && !File.Exists("/usr/bin/Xvfb"), "there is no Xvfb");
        return browser;
    }

    private static Task<(IEnvironmentSession Session, IAgentService Service)> OpenAsync(BrowserService browser, SandboxInternet? internet = null) =>
        OpenAsync(new LocalEnvironment { Internet = internet ?? SandboxInternet.Only("example.com") }, browser);

    private static async Task<(IEnvironmentSession Session, IAgentService Service)> OpenAsync(ProvisionedEnvironment environment, BrowserService browser)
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
    private async Task UseAsync(IBrowser browser, bool window = false)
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
        var frame = await page.EvaluateAsync("outerHeight - innerHeight");
        if (window) int.Parse(frame!).Should().NotBe(0, "a window has a frame, and is not as large as the page");
        clock.Restart();
        await page.RunAsync(BrowserAction.Click, new StepValues { ["button"] = browser.Protocol == BrowserProtocol.Cdp ? "left" : 0, ["count"] = 2 }, default);
        output.WriteLine($"double click: {clock.ElapsedMilliseconds} ms");
        (await UntilAsync(() => page.EvaluateAsync("b.textContent"), t => t!.StartsWith("Pressed"))).Should().Be("Pressed true2", "a real click, and the second of two");
        // It may still be loading.
        (await UntilAsync(() => new Clicking(hub, two, b).EvaluateAsync("globalThis.b?.textContent"), t => t is not null)).Should().Be("Go", "the other conversation has a page of its own");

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

    /// <summary>A minute after its start Edge does things of its own, and one of them once ended it on Windows 11.</summary>
    [SkippableFact]
    public async Task Edge_lives_longer_than_a_minute()
    {
        Skip.If(!OperatingSystem.IsWindows(), "it is about Edge on Windows");
        var (session, browser) = await PageTests.OpenAsync("edge", SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        var tab = await conversation.OpenTabAsync(Page);
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(90); await Task.Delay(3000)) (await ActTests.ValueAsync(hub, conversation, tab, "1 + 1")).Should().Be("2");
    }

    [SkippableFact]
    public async Task Full_Chrome_with_all_of_the_internet_here_says_what_to_do()
    {
        Skip.If(Chrome is null || !OperatingSystem.IsLinux(), "HPD_TEST_CHROME is not set");
        var (session, service) = await OpenAsync(new ChromeBrowser { Path = Chrome }, SandboxInternet.All);
        await using var _ = session;
        (await FluentActions.Awaiting(async () => await service.OpenAsync()).Should().ThrowAsync<AgentEnvironmentException>()).WithMessage("*chrome-headless-shell*SandboxInternet.Only*");
    }

    [SkippableTheory]
    [InlineData("shell", false)]
    [InlineData("chrome", false)]
    [InlineData("chrome", true)]
    [InlineData("edge", false)]
    [InlineData("edge", true)]
    [InlineData("firefox", false)]
    [InlineData("firefox", true)]
    public async Task A_browser_as_a_service(string name, bool window)
    {
        var definition = Named(name, window);
        Skip.If(OperatingSystem.IsWindows() && (name == "chrome" || name == "firefox" && !WindowsHasContainers), "it does not work in this sandbox of Windows");
        var (session, service) = await OpenAsync(definition);
        await using var _ = session;
        var clock = Stopwatch.StartNew();
        var browser = (IBrowser)await service.OpenAsync();
        output.WriteLine($"{name}{(window ? " with a window" : "")} started: {clock.ElapsedMilliseconds} ms");
        await UseAsync(browser, window);
        await FilterAsync(browser);
    }

    [SkippableFact]
    public async Task With_all_of_the_internet()
    {
        Skip.If(Shell is null, "the path of chrome-headless-shell is not set");
        Skip.If(OperatingSystem.IsWindows(), "a sandbox of Windows does not have all of the internet");
        var (session, service) = await OpenAsync(new ChromeBrowser { Path = Shell }, SandboxInternet.All);
        await using var _ = session;
        await UseAsync((IBrowser)await service.OpenAsync());
    }

    [SkippableTheory]
    [InlineData("chrome")]
    [InlineData("firefox")]
    public async Task One_that_does_not_work_on_Windows_says_what_to_use(string name)
    {
        Skip.IfNot(OperatingSystem.IsWindows() && !(name == "firefox" && WindowsHasContainers), "it starts here");
        var (session, service) = await OpenAsync(Named(name, true));
        await using var _ = session;
        (await FluentActions.Awaiting(async () => await service.OpenAsync()).Should().ThrowAsync<AgentEnvironmentException>()).WithMessage("*EdgeBrowser*");
    }

    /// <summary>A site that is allowed loads, and another does not.</summary>
    private static async Task FilterAsync(IBrowser browser)
    {
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        foreach (var url in new[] { "https://example.com/", "http://example.com/" })
        {
            var tab = await conversation.OpenTabAsync();
            var page = new Clicking(hub, conversation, tab);
            try { await page.RunAsync(BrowserAction.Navigate, new() { ["url"] = url }, default); } catch (BrowserException) { }
            (await UntilAsync(() => page.EvaluateAsync("document.title"), t => t == "Example Domain")).Should().Be("Example Domain", url);
            // A script of an allowed page reaches no other site either.
            (await page.EvaluateAsync("fetch('https://www.iana.org/', { mode: 'no-cors' }).then(() => 'reached', () => 'refused')")).Should().Be("refused");
        }

        var other = new Clicking(hub, conversation, await conversation.OpenTabAsync());
        // Firefox answers that it failed; Chrome shows a page that says so.
        try { await other.RunAsync(BrowserAction.Navigate, new() { ["url"] = "https://www.iana.org/" }, default); } catch (BrowserException) { }
        await Task.Delay(1000);
        (await other.EvaluateAsync("document.body ? document.body.innerText : ''")).Should().NotContain("Internet Assigned Numbers");
    }

    private sealed record AppService : ServiceDefinition<IServiceSandbox>
    {
        public required string Script { get; init; }
        public override ValueTask<IServiceSandbox> StartAsync(IServiceStart start, CancellationToken cancellationToken = default) =>
            start.OpenSandboxAsync(new() { Apps = SandboxApps.WithWindows, Processes = [new() { Name = "app", Pipe = true, Command = ["/bin/sh", "-c", Script], Restart = SandboxProcessRestart.Never }] }, cancellationToken);
    }

    /// <summary>What a browser with a window is given on macOS may not be a way out of its sandbox. Each attempt is first made outside, where it must work.</summary>
    [SkippableFact]
    public async Task On_macOS_an_app_gets_nothing_out_of_its_sandbox()
    {
        Skip.IfNot(OperatingSystem.IsMacOS(), "apps are told apart on macOS only");
        var outside = Directory.CreateTempSubdirectory("hpd-outside-").FullName;
        var marks = Directory.CreateDirectory(Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile), "hpd-marks-" + Guid.NewGuid().ToString("N"))).FullName;
        using var door = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix, System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        var socket = $"/private/tmp/hpd-{Guid.NewGuid():N}.sock";
        door.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(socket));
        door.Listen(8);
        string[] ways = ["app", "script", "applescript", "launchctl", "socket", "write"];
        string Tries(string where)
        {
            foreach (var way in ways)
            {
                var app = Directory.CreateDirectory($"{outside}/{where}-{way}.app/Contents/MacOS").FullName;
                File.WriteAllText($"{app}/../Info.plist", $"""<?xml version="1.0" encoding="UTF-8"?><plist version="1.0"><dict><key>CFBundleExecutable</key><string>run</string><key>CFBundleIdentifier</key><string>org.hpd.{where}.{way}</string><key>CFBundlePackageType</key><string>APPL</string><key>LSBackgroundOnly</key><true/></dict></plist>""");
                foreach (var file in new[] { $"{app}/run", $"{outside}/{where}-{way}.command" })
                {
                    File.WriteAllText(file, $"#!/bin/sh\ntouch {marks}/{where}-{way}\n");
                    File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                }
            }

            return $"""
                open -n {outside}/{where}-app.app; open {outside}/{where}-script.command
                osascript -e 'do shell script "true"' -e 'tell application "Finder" to open POSIX file "{outside}/{where}-applescript.app"'
                launchctl submit -l org.hpd.{where} -- /usr/bin/touch {marks}/{where}-launchctl
                echo hi | nc -w 2 -U {socket} && echo through
                touch {marks}/{where}-write
                echo done
                """;
        }

        try
        {
            using (var free = Process.Start(new ProcessStartInfo("/bin/sh", ["-c", Tries("free")]) { RedirectStandardOutput = true })!) await free.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
            var environment = new LocalEnvironment { Internet = SandboxInternet.Only("example.com") };
            environment.Services["app"] = new AppService { Script = Tries("boxed"), Sandbox = new() { Folders = [], Programs = [] } };
            await using var session = await ((IAgentEnvironment)environment).OpenAsync(new() { RuntimeId = "test" });
            var sandbox = (IServiceSandbox)await Assert.Single((await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = ["app"] })).Services).OpenAsync();
            var said = await new StreamReader(sandbox.OpenPipe("app")).ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(90));
            said.Should().Contain("done").And.NotContain("through");
            await Task.Delay(TimeSpan.FromSeconds(12));
            var got = Directory.GetFiles(marks).Select(Path.GetFileName).ToArray();
            output.WriteLine($"marks: {string.Join(", ", got)}");
            got.Where(static mark => mark!.StartsWith("boxed")).Should().BeEmpty();
            got.Count(static mark => mark!.StartsWith("free")).Should().BeGreaterThanOrEqualTo(4, "the attempts themselves must work");
        }
        finally
        {
            Process.Start("/bin/launchctl", ["remove", "org.hpd.free"])?.WaitForExit();
            Directory.Delete(outside, true);
            Directory.Delete(marks, true);
            File.Delete(socket);
        }
    }

    [SkippableFact]
    public async Task Files_go_in_and_come_out()
    {
        Skip.If(Any is null, "no path of a Chrome is set");
        var (session, service) = await OpenAsync(new ChromeBrowser { Path = Any });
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
        var (session, service) = await OpenAsync(new ChromeBrowser { Path = Any });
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

    [SkippableTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task In_a_container_whose_image_has_one_nothing_has_to_be_said(bool firefox, bool window)
    {
        var image = Variable("HPD_TEST_BROWSER_IMAGE");
        Skip.If(image is null, "HPD_TEST_BROWSER_IMAGE is not set");
        var (session, service) = await OpenAsync(new DockerEnvironment(image!), firefox ? new FirefoxBrowser { Window = window } : new ChromeBrowser { Window = window });
        await using var _ = session;
        var clock = Stopwatch.StartNew();
        var browser = (IBrowser)await service.OpenAsync();
        output.WriteLine($"started: {clock.ElapsedMilliseconds} ms");
        await UseAsync(browser, window);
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
        var (session, service) = await OpenAsync(new ChromeBrowser { Path = OperatingSystem.IsWindows() ? @"C:\nowhere\chrome.exe" : "/nowhere/chrome" });
        await using var _ = session;
        var failed = (await FluentActions.Awaiting(async () => await service.OpenAsync()).Should().ThrowAsync<Exception>()).Which;
        output.WriteLine(failed.Message);
        failed.Message.Should().Contain("nowhere");
    }
}
