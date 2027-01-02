using System.Text;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;
using HPD.Environment.Contracts;

namespace HPD.Agent.ToolHarness.Browser.Tests;

public class ConnectionTests
{
    /// <summary>Firefox prints the whole profile of its own sandbox when it ends. An agent needs how it ended and the last words.</summary>
    [Fact]
    public void A_long_reason_is_cut_in_the_middle()
    {
        var said = BrowserClient.Lost("Process 'browser' is Failed: exited (code 139): " + new string('x', 5000) + " Segmentation fault: 11").Message;
        said.Should().Contain("code 139").And.EndWith("Segmentation fault: 11").And.Contain(" … ");
        said.Length.Should().BeLessThan(1400);
        BrowserClient.Lost("It was closed.").Message.Should().EndWith("Why: It was closed.");
    }

    private static readonly byte[] None = "{}"u8.ToArray();

    [Fact]
    public async Task Answers_reach_who_asked_whatever_their_order()
    {
        var browser = new FakeBrowser();
        await using var client = new BrowserClient(browser, _ => { });
        var (one, two) = (client.SendAsync("A.one", None), client.SendAsync("A.two", None, "S"));
        SpinWait.SpinUntil(() => browser.Methods.Count() == 2, 5000);
        var ids = browser.Sent.ToDictionary(m => m.GetProperty("method").GetString()!, m => m.GetProperty("id").GetInt64());
        browser.Say($$"""{"id":{{ids["A.two"]}},"result":{"n":2} }""");
        browser.Say($$"""{"id":{{ids["A.one"]}},"result":{"n":1} }""");
        (await one).GetProperty("n").GetInt32().Should().Be(1);
        (await two).GetProperty("n").GetInt32().Should().Be(2);
        browser.Sent.Single(m => m.GetProperty("method").ValueEquals("A.two")).GetProperty("sessionId").GetString().Should().Be("S");
    }

    [Theory]
    [InlineData("""{"id":1,"error":{"code":-32601,"message":"'A.b' wasn't found"}}""", "UnknownCommand", "wasn't found")]
    [InlineData("""{"type":"error","id":1,"error":"no such node","message":"It left."}""", "StaleElement", "It left.")]
    public async Task A_refusal_of_either_protocol_keeps_the_browser_s_words(string said, string refusal, string words)
    {
        var browser = new FakeBrowser();
        await using var client = new BrowserClient(browser, _ => { });
        var asked = client.SendAsync("A.b", None);
        SpinWait.SpinUntil(() => browser.Methods.Any(), 5000);
        browser.Say(said);
        var refused = (await FluentActions.Awaiting(() => asked).Should().ThrowAsync<BrowserException>()).Which;
        refused.Refusal.ToString().Should().Be(refusal);
        refused.Message.Should().Contain(words);
    }

    [Fact]
    public async Task No_answer_in_time_is_uncertain_and_the_connection_goes_on()
    {
        var browser = new FakeBrowser((_, m) => m.GetProperty("method").ValueEquals("A.fast") ? "{}" : null);
        await using var client = new BrowserClient(browser, _ => { });
        (await FluentActions.Awaiting(() => client.SendAsync("A.slow", None, within: TimeSpan.FromMilliseconds(50))).Should().ThrowAsync<BrowserException>()).Which.Refusal.Should().Be(Refusal.DeliveryUncertain);
        browser.Say("""{"id":1,"result":{}}""");      // late: nobody waits
        await client.SendAsync("A.fast", None);
    }

    [Fact]
    public async Task When_the_browser_ends_everybody_is_told_why()
    {
        var browser = new FakeBrowser();
        await using var client = new BrowserClient(browser, _ => { });
        var asked = client.SendAsync("A.b", None);
        SpinWait.SpinUntil(() => browser.Methods.Any(), 5000);
        browser.End("out of memory");
        foreach (var call in new[] { asked, client.SendAsync("A.c", None) })
        {
            var lost = (await FluentActions.Awaiting(() => call).Should().ThrowAsync<BrowserException>()).Which;
            lost.Refusal.Should().Be(Refusal.BrowserLost);
            lost.Message.Should().Contain("out of memory");
        }
    }

    [Fact]
    public async Task Something_that_is_not_JSON_ends_the_connection_and_does_not_hang()
    {
        var browser = new FakeBrowser();
        await using var client = new BrowserClient(browser, _ => { });
        var asked = client.SendAsync("A.b", None);
        browser.Say("no json");
        (await FluentActions.Awaiting(() => asked).Should().ThrowAsync<BrowserException>()).Which.Refusal.Should().Be(Refusal.BrowserLost);
    }

    // ------------------------------------------------------------------ the pipe

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(100_000)]
    public async Task Messages_are_whole_however_the_pipe_cuts_them(int chunk)
    {
        var messages = new[] { "{\"a\":1}", "{\"long\":\"" + new string('x', 200_000) + "\"}", "{\"é\":\"ü\"}" };
        var pipe = new ChunkedStream(Encoding.UTF8.GetBytes(string.Concat(messages.Select(m => m + "\0"))), chunk);
        await using var browser = new PipeBrowser(pipe, null, () => Task.FromResult("the end"));
        var read = new List<string>();
        await foreach (var m in browser.ReadAsync()) read.Add(Encoding.UTF8.GetString(m.Span));
        read.Should().Equal(messages);
        (await browser.Ended).Should().Be("the end");
    }

    [Fact]
    public async Task A_browser_that_stops_at_once_does_not_start_and_says_why()
    {
        await using var browser = new PipeBrowser(new ChunkedStream([], 1), null, () => Task.FromResult("libnss3.so is missing"));
        (await FluentActions.Awaiting(() => browser.GreetAsync(default)).Should().ThrowAsync<AgentEnvironmentException>()).WithMessage("*did not start*libnss3.so is missing*");
    }

    // ------------------------------------------------------------------ the port

    /// <summary>A stream with a WebSocket at the other end, as a browser's port is.</summary>
    private static async Task<(SocketBrowser Browser, System.Net.WebSockets.WebSocket There, string Asked)> ConnectAsync(string before, (int, string)? address)
    {
        using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        listener.Start();
        var client = new System.Net.Sockets.TcpClient();
        var connecting = client.ConnectAsync((System.Net.IPEndPoint)listener.LocalEndpoint);
        var server = (await listener.AcceptTcpClientAsync()).GetStream();
        await connecting;
        await server.WriteAsync(Encoding.ASCII.GetBytes(before));
        var opening = SocketBrowser.OpenAsync(BrowserProtocol.Bidi, client.GetStream(), address, null, () => Task.FromResult("the end"), default);
        var asked = "";
        for (var one = new byte[1]; !asked.EndsWith("\r\n\r\n") && await server.ReadAsync(one) == 1;) asked += (char)one[0];
        // The first message comes with the answer: nothing of it may be lost.
        await server.WriteAsync("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\n\r\n"u8.ToArray());
        var there = System.Net.WebSockets.WebSocket.CreateFromStream(server, new System.Net.WebSockets.WebSocketCreationOptions { IsServer = true });
        return (await opening, there, asked);
    }

    [Theory]
    [InlineData("4711 /devtools/browser/abc\n", "GET /devtools/browser/abc HTTP/1.1", "Host: 127.0.0.1:4711")]
    [InlineData("", "GET /session HTTP/1.1", "Host: 127.0.0.1:9222")]
    public async Task A_browser_at_a_port_is_spoken_to_where_it_said(string before, string line, string host)
    {
        var (browser, there, asked) = await ConnectAsync(before, before == "" ? (9222, "/session") : null);
        await using var _ = browser;
        asked.Should().StartWith(line).And.Contain(host);
        var large = "{\"long\":\"" + new string('x', 300_000) + "\"}";
        foreach (var m in new[] { "{\"a\":1}", large })
            await there.SendAsync(Encoding.UTF8.GetBytes(m), System.Net.WebSockets.WebSocketMessageType.Text, true, default);
        await browser.SendAsync("{\"b\":2}"u8.ToArray());
        var buffer = new byte[100];
        Encoding.UTF8.GetString(buffer, 0, (await there.ReceiveAsync(buffer.AsMemory(), default)).Count).Should().Be("{\"b\":2}");
        await there.CloseOutputAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, null, default);
        var read = new List<string>();
        await foreach (var m in browser.ReadAsync()) read.Add(Encoding.UTF8.GetString(m.Span));
        read.Should().Equal("{\"a\":1}", large);
        (await browser.Ended).Should().Be("the end");
    }

    private sealed class ChunkedStream(byte[] content, int chunk) : MemoryStream
    {
        private int _at;
        public override ValueTask<int> ReadAsync(Memory<byte> into, CancellationToken cancellationToken = default)
        {
            var size = Math.Min(Math.Min(chunk, into.Length), content.Length - _at);
            content.AsSpan(_at, size).CopyTo(into.Span);
            _at += size;
            return new(size);
        }
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default) => default;
    }

    // ------------------------------------------------------------------ the hub

    /// <summary>As much of Chrome as connecting needs. <paramref name="seen"/>: what was sent to a tab before it was prepared is a crash in the real one.</summary>
    private static string? Chrome(FakeBrowser browser, JsonElement m)
    {
        var p = m.GetProperty("params");
        switch (m.GetProperty("method").GetString())
        {
            case "Target.createBrowserContext": return $$"""{"browserContextId":"C{{browser.Methods.Count(x => x == "Target.createBrowserContext")}}"}""";
            case "Target.createTarget":
                var n = browser.Methods.Count(x => x == "Target.createTarget");
                Attach(browser, $"T{n}", $"S{n}", "page", p.GetProperty("browserContextId").GetString()!);
                return $$"""{"targetId":"T{{n}}"}""";
            default: return "{}";
        }
    }

    private static void Attach(FakeBrowser browser, string target, string session, string type, string context, string? from = null) =>
        browser.Say($$$"""{"method":"Target.attachedToTarget",{{{(from is null ? "" : $"\"sessionId\":\"{from}\",")}}}"params":{"sessionId":"{{{session}}}","waitingForDebugger":true,"targetInfo":{"targetId":"{{{target}}}","type":"{{{type}}}","title":"","url":"","attached":true,"canAccessOpener":false,"browserContextId":"{{{context}}}"} } }""");

    private static IEnumerable<string> SentTo(FakeBrowser browser, string session)
    {
        lock (browser.Sent) return browser.Sent.Where(m => m.TryGetProperty("sessionId", out var s) && s.ValueEquals(session)).Select(m => m.GetProperty("method").GetString()!).ToArray();
    }

    [Fact]
    public async Task A_browser_is_connected_once_for_everybody()
    {
        var browser = new FakeBrowser(Chrome);
        var hubs = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => BrowserHub.ForAsync(browser)));
        hubs.Distinct().Should().ContainSingle();
        browser.Methods.Count(m => m == "Target.setDiscoverTargets").Should().Be(1);
    }

    [Fact]
    public async Task A_tab_gets_nothing_before_it_was_prepared()
    {
        var browser = new FakeBrowser(Chrome);
        await using var conversation = await (await BrowserHub.ForAsync(browser)).OpenConversationAsync();
        await conversation.OpenTabAsync("https://example.com/");
        SentTo(browser, "S1").Should().Equal("Page.enable", "Page.setLifecycleEventsEnabled", "Page.setInterceptFileChooserDialog", "Emulation.setFocusEmulationEnabled",
            "Target.setAutoAttach", "Network.enable", "Runtime.runIfWaitingForDebugger", "Emulation.setDeviceMetricsOverride", "Page.navigate");
        browser.Methods.Should().Contain("Browser.setDownloadBehavior", "downloads are off until they are allowed");
    }

    /// <summary>Edge on Windows, now and then: one new tab says nothing while the browser goes on.</summary>
    [Fact]
    public async Task A_new_tab_that_never_answers_is_replaced_before_anything_is_opened_in_it()
    {
        var browser = new FakeBrowser(static (self, m) => m.TryGetProperty("sessionId", out var s) && s.ValueEquals("S1") ? null : Chrome(self, m));
        await using var conversation = await (await BrowserHub.ForAsync(browser)).OpenConversationAsync();
        var tab = await conversation.OpenTabAsync("https://example.com/");
        tab.Id.Should().Be("T2");
        conversation.Tabs.Should().Equal(tab);
        SentTo(browser, "S1").Should().StartWith("Page.enable").And.NotContain("Page.navigate").And.NotContain("Emulation.setDeviceMetricsOverride");
        SentTo(browser, "S2").Should().EndWith("Page.navigate").And.ContainSingle(static m => m == "Page.navigate");
        lock (browser.Sent) browser.Sent.Single(static m => m.GetProperty("method").ValueEquals("Target.closeTarget")).GetProperty("params").GetProperty("targetId").GetString().Should().Be("T1");
    }

    [Fact]
    public async Task A_worker_is_only_let_go_and_a_frame_is_prepared()
    {
        var browser = new FakeBrowser(Chrome);
        await using var conversation = await (await BrowserHub.ForAsync(browser)).OpenConversationAsync();
        var tab = await conversation.OpenTabAsync();
        Attach(browser, "W", "SW", "worker", conversation.Id, tab.Session);
        Attach(browser, "F", "SF", "iframe", conversation.Id, tab.Session);
        SpinWait.SpinUntil(() => SentTo(browser, "SW").Any() && SentTo(browser, "SW").Count() == 2 && SentTo(browser, "SF").Count() == 6, 5000);
        SentTo(browser, "SW").Should().Equal("Network.enable", "Runtime.runIfWaitingForDebugger");
        SentTo(browser, "SF").Should().Contain("Page.enable").And.NotContain("Emulation.setFocusEmulationEnabled").And.EndWith("Runtime.runIfWaitingForDebugger");
        tab.Frames.Should().ContainKey("SF");
    }

    /// <summary>As the real one does when the page opened it with an address: what asks the page is answered once it runs.</summary>
    [Fact]
    public async Task A_tab_that_answers_only_once_it_runs_is_let_run()
    {
        var late = new List<string>();
        var browser = new FakeBrowser((self, m) =>
        {
            if (!m.TryGetProperty("sessionId", out var s) || !s.ValueEquals("SP")) return Chrome(self, m);
            if (!m.GetProperty("method").ValueEquals("Runtime.runIfWaitingForDebugger")) { late.Add(m.GetProperty("id").ToString()); return null; }
            foreach (var id in late) self.Say($$"""{"id":{{id}},"result":{} }""");
            return "{}";
        });
        await using var conversation = await (await BrowserHub.ForAsync(browser)).OpenConversationAsync();
        await conversation.OpenTabAsync();
        Attach(browser, "P", "SP", "page", conversation.Id);
        SpinWait.SpinUntil(() => conversation.Tabs.Count == 2, 5000);
        (await conversation.Tab("P").IsReadyAsync(TimeSpan.FromSeconds(5), default)).Should().BeTrue();
    }

    [Fact]
    public async Task A_conversation_has_its_own_tabs_and_those_its_pages_open()
    {
        var browser = new FakeBrowser(Chrome);
        var hub = await BrowserHub.ForAsync(browser);
        await using var mine = await hub.OpenConversationAsync();
        await using var theirs = await hub.OpenConversationAsync();
        var (a, b) = (await mine.OpenTabAsync(), await theirs.OpenTabAsync());
        Attach(browser, "P", "SP", "page", mine.Id);
        SpinWait.SpinUntil(() => mine.Tabs.Count == 2, 5000);
        mine.Tabs.Select(t => t.Id).Should().BeEquivalentTo(a.Id, "P");
        theirs.Tabs.Should().Equal(b);
        FluentActions.Invoking(() => mine.Tab(b.Id)).Should().Throw<BrowserException>().Which.Refusal.Should().Be(Refusal.TabNotYours);
    }

    [Fact]
    public async Task A_tab_that_crashed_or_closed_says_so()
    {
        var browser = new FakeBrowser(Chrome);
        await using var conversation = await (await BrowserHub.ForAsync(browser)).OpenConversationAsync();
        var (crashed, closed) = (await conversation.OpenTabAsync(), await conversation.OpenTabAsync());
        browser.Say($$"""{"method":"Target.targetCrashed","params":{"targetId":"{{crashed.Id}}","status":"crashed","errorCode":11} }""");
        browser.Say($$"""{"method":"Target.targetDestroyed","params":{"targetId":"{{closed.Id}}"} }""");
        SpinWait.SpinUntil(() => conversation.Tabs.Count == 0, 5000).Should().BeTrue();
        (await FluentActions.Awaiting(() => crashed.UseAsync(default)).Should().ThrowAsync<BrowserException>()).Which.Refusal.Should().Be(Refusal.TabCrashed);
        (await FluentActions.Awaiting(() => closed.UseAsync(default)).Should().ThrowAsync<BrowserException>()).Which.Refusal.Should().Be(Refusal.TabNotYours);
    }

    [Theory]
    [InlineData("file:///etc/passwd")]
    [InlineData("chrome://settings")]
    [InlineData("view-source:https://example.com")]
    [InlineData("javascript:alert(1)")]
    [InlineData("about:config")]
    [InlineData("example.com")]
    public async Task An_address_that_is_not_of_the_web_opens_nothing(string url)
    {
        var browser = new FakeBrowser(Chrome);
        await using var conversation = await (await BrowserHub.ForAsync(browser)).OpenConversationAsync();
        (await FluentActions.Awaiting(() => conversation.OpenTabAsync(url)).Should().ThrowAsync<BrowserException>()).Which.Refusal.Should().Be(Refusal.UrlNotAllowed);
        browser.Methods.Should().NotContain("Target.createTarget");
    }

    [Fact]
    public async Task A_person_s_own_browser_is_refused_before_anything_is_sent()
    {
        var browser = new FakeBrowser(Chrome, owner: BrowserOwner.User);
        await FluentActions.Awaiting(() => BrowserHub.ForAsync(browser)).Should().ThrowAsync<NotSupportedException>();
        browser.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task An_event_the_browser_does_not_know_is_remembered_and_the_others_are_heard()
    {
        var browser = new FakeBrowser((b, m) =>
        {
            if (!m.GetRawText().Contains("navigationAborted")) return "{}";
            b.Say($$"""{"type":"error","id":{{m.GetProperty("id")}},"error":"invalid argument","message":"not a valid event name"}""");
            return null;
        }, BrowserProtocol.Bidi);
        var hub = await BrowserHub.ForAsync(browser);
        hub.Unheard.Keys.Should().Equal("browsingContext.navigationAborted");
        browser.Methods.Count(m => m == "session.subscribe").Should().BeGreaterThan(10);
        browser.Sent.Should().Contain(m => m.GetRawText().Contains("network.fetchError"), "what fails behind a page is followed from the start").And.NotContain(m => m.GetRawText().Contains("getData"));
    }
}
