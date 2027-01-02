using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Vocabulary;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>What stops, what goes, and that nothing stays stopped, in an order a real browser would not always take. What real ones do is in <see cref="SendingLiveTests"/>.</summary>
public sealed class SendingGateTests
{
    private const string Shop = "https://shop.example/";

    /// <summary>A conversation with a tab in a browser of either kind, and what the person is asked.</summary>
    private sealed class Stage(FakeBrowser browser, BrowserConversation conversation, BrowserTab tab) : IAsyncDisposable
    {
        public FakeBrowser Browser => browser;
        public BrowserConversation Conversation => conversation;
        public BrowserTab Tab => tab;
        public bool Cdp => browser.Protocol == BrowserProtocol.Cdp;
        public ConcurrentQueue<(HeldSending Sending, TaskCompletionSource<SendingAnswer> Answer, CancellationToken Token)> Asked { get; } = [];
        public ConcurrentDictionary<string, string> Bodies { get; } = new();
        private int _last;

        public static async Task<Stage> OpenAsync(BrowserProtocol protocol, Func<JsonElement, bool>? silent = null)
        {
            Stage? stage = null;
            var browser = new FakeBrowser((self, m) =>
            {
                if (silent?.Invoke(m) == true) return null;
                var p = m.GetProperty("params");
                switch (m.GetProperty("method").GetString())
                {
                    case "Target.createBrowserContext": return """{"browserContextId":"C1"}""";
                    case "Target.createTarget":
                        Attach(self, "T1", "S1", "page", null);
                        return """{"targetId":"T1"}""";
                    case "browser.createUserContext": return """{"userContext":"C1"}""";
                    case "browsingContext.create":
                        self.Say("""{"type":"event","method":"browsingContext.contextCreated","params":{"context":"T1","parent":null,"userContext":"C1","url":"about:blank"} }""");
                        return """{"context":"T1"}""";
                    case "network.addDataCollector": return """{"collector":"K"}""";
                    case "network.addIntercept": return """{"intercept":"I"}""";
                    case "network.getData": return $$"""{"bytes":{"type":"string","value":{{JsonSerializer.Serialize(stage!.Bodies[p.GetProperty("request").GetString()!])}}} }""";
                    case "Network.getRequestPostData": return $$"""{"postData":{{JsonSerializer.Serialize(stage!.Bodies[p.GetProperty("requestId").GetString()!])}},"base64Encoded":false}""";
                    default: return "{}";
                }
            }, protocol);
            var conversation = await (await BrowserHub.ForAsync(browser)).OpenConversationAsync();
            stage = new(browser, conversation, await conversation.OpenTabAsync());
            stage.At("T1", Shop);
            return stage;
        }

        public static void Attach(FakeBrowser browser, string target, string session, string type, string? from) =>
            browser.Say($$$"""{"method":"Target.attachedToTarget",{{{(from is null ? "" : $"\"sessionId\":\"{from}\",")}}}"params":{"sessionId":"{{{session}}}","waitingForDebugger":true,"targetInfo":{"targetId":"{{{target}}}","type":"{{{type}}}","title":"","url":"","attached":true,"canAccessOpener":false,"browserContextId":"C1"} } }""");

        public void At(string frame, string address, string session = "S1") => browser.Say(Cdp
            ? $$"""{"method":"Page.frameNavigated","sessionId":"{{session}}","params":{"type":"Navigation","frame":{"id":"{{frame}}","url":"{{address}}"} } }"""
            : $$"""{"type":"event","method":"browsingContext.navigationCommitted","params":{"context":"{{frame}}","navigation":"N","url":"{{address}}"} }""");

        /// <summary>The page sends something. While it is held it stops, as in the browser.</summary>
        public string Send(string method = "POST", string address = Shop + "orders", string body = "item=mug", bool held = true, string frame = "T1", string session = "S1", bool opens = false)
        {
            var id = $"R{++_last}";
            Bodies[id] = body;
            if (Cdp)
            {
                var request = $$"""{"url":"{{address}}","method":"{{method}}","headers":{},"hasPostData":{{(body.Length > 0 ? "true" : "false")}}}""";
                browser.Say($$"""{"method":"Network.requestWillBeSent","sessionId":"{{session}}","params":{"requestId":"{{id}}","request":{{request}},"type":"{{(opens ? "Document" : "Fetch")}}","frameId":"{{frame}}"} }""");
                if (held) browser.Say($$"""{"method":"Fetch.requestPaused","sessionId":"{{session}}","params":{"requestId":"stopped-{{id}}","networkId":"{{id}}","request":{{request}},"resourceType":"{{(opens ? "Document" : "XHR")}}","frameId":"{{frame}}"} }""");
            }
            else browser.Say($$"""{"type":"event","method":"network.beforeRequestSent","params":{"context":"{{frame}}","isBlocked":{{(held ? "true" : "false")}},"navigation":{{(opens ? "\"N\"" : "null")}},"redirectCount":0,"request":{"request":"{{id}}","url":"{{address}}","method":"{{method}}","headers":[],"bodySize":{{body.Length}}} } }""");
            return id;
        }

        public void GivesUp(string id) => browser.Say(Cdp
            ? $$"""{"method":"Network.loadingFailed","sessionId":"S1","params":{"requestId":"{{id}}","errorText":"net::ERR_ABORTED","canceled":true} }"""
            : $$"""{"type":"event","method":"network.fetchError","params":{"context":"T1","isBlocked":false,"request":{"request":"{{id}}","url":"{{Shop}}","method":"POST"},"errorText":"NS_BINDING_ABORTED"} }""");

        public Task<SendingHold> HoldAsync(CancellationToken cancellationToken = default, Func<SentField, bool>? secret = null) => conversation.Sending.HoldAsync(tab, (sending, token) =>
        {
            var answer = new TaskCompletionSource<SendingAnswer>(TaskCreationOptions.RunContinuationsAsynchronously);
            Asked.Enqueue((sending, answer, token));
            return answer.Task;
        }, cancellationToken, secret);

        public async Task<(HeldSending Sending, TaskCompletionSource<SendingAnswer> Answer, CancellationToken Token)> QuestionAsync(int number = 1)
        {
            await UntilAsync(() => Asked.Count >= number, $"question {number}");
            return Asked.ElementAt(number - 1);
        }

        private string[] Ended(string cdp, string bidi)
        {
            lock (browser.Sent) return [.. browser.Sent.Where(m => m.GetProperty("method").ValueEquals(Cdp ? cdp : bidi)).Select(m => m.GetProperty("params").GetProperty(Cdp ? "requestId" : "request").GetString()!.Replace("stopped-", ""))];
        }

        public string[] Went => Ended("Fetch.continueRequest", "network.continueRequest");
        public string[] Refused => Ended("Fetch.failRequest", "network.failRequest");

        /// <summary>A page that sends this by itself, when nobody does anything.</summary>
        public async Task OwnAsync(string address = Shop + "log", string body = "a=1", string method = "POST")
        {
            var known = conversation.Sending.Known;
            Send(method, address, body, held: false);
            await UntilAsync(() => conversation.Sending.Known > known, "it is known");
        }

        public async ValueTask DisposeAsync()
        {
            await conversation.DisposeAsync();
            await browser.DisposeAsync();
        }
    }

    private static async Task UntilAsync(Func<bool> so, string what)
    {
        for (var i = 0; i < 500 && !so(); i++) await Task.Delay(10);
        so().Should().BeTrue(what);
    }

    private static readonly SendingAnswer Yes = new(true), No = new(false, "Not today.");

    public static TheoryData<BrowserProtocol> Both => [BrowserProtocol.Cdp, BrowserProtocol.Bidi];

    [Theory, MemberData(nameof(Both))]
    public async Task What_is_new_stops_until_the_answer(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        var hold = await stage.HoldAsync();
        var (read, bought) = (stage.Send("GET", body: ""), stage.Send());
        var (sending, answer, _) = await stage.QuestionAsync();
        sending.Should().BeEquivalentTo(new { Method = "POST", Site = "shop.example", Address = Shop + "orders", FieldCount = 1, OpensPage = false, Frame = "T1", FrameAddress = Shop });
        sending.Fields.Should().Equal(new SentField("item", "mug"));
        await UntilAsync(() => stage.Went.Length == 1, "reading goes its way");
        stage.Went.Should().Equal(read);
        hold.Asking.Should().BeTrue();
        await Task.Delay(50);
        hold.Waited.Should().BeGreaterThan(TimeSpan.FromMilliseconds(40));
        answer.SetResult(Yes);
        await hold.SettledAsync(default);
        stage.Went.Should().Equal(read, bought);
        var waited = hold.Waited;
        await hold.DisposeAsync();
        hold.Waited.Should().Be(waited, "only asking counts");
        hold.Asked.Should().ContainSingle().Which.End.Should().Be(SendingEnd.Sent);
        stage.Browser.Methods.Last().Should().Be(protocol == BrowserProtocol.Cdp ? "Fetch.disable" : "network.removeIntercept");

        // And then it is over.
        stage.Conversation.Sending.Hold.Should().BeNull();
        await (await stage.HoldAsync()).DisposeAsync();
    }

    [Theory, MemberData(nameof(Both))]
    public async Task After_a_no_nothing_of_it_goes_and_the_words_are_kept(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        var hold = await stage.HoldAsync();
        var first = stage.Send();
        (await stage.QuestionAsync()).Answer.SetResult(No);
        await hold.SettledAsync(default);
        // The page tries again by itself.
        var second = stage.Send();
        await UntilAsync(() => stage.Refused.Length == 2, "both refused");
        stage.Refused.Should().Equal(first, second);
        await hold.DisposeAsync();
        stage.Asked.Should().HaveCount(1);
        stage.Went.Should().BeEmpty();
        hold.Asked.Should().ContainSingle().Which.Should().BeEquivalentTo(new { End = SendingEnd.Refused, Words = "Not today." });
    }

    [Theory, MemberData(nameof(Both))]
    public async Task What_the_page_sends_by_itself_goes(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        await stage.OwnAsync(Shop + "log?n=1", """{"event":"shown","at":1}""");
        await using var hold = await stage.HoldAsync();
        var own = stage.Send(address: Shop + "log?n=2", body: """{"at":2,"event":"pressed"}""");
        await UntilAsync(() => stage.Went.Contains(own), "the same names, other values");
        // Another field is another thing, and so is another method.
        stage.Send(address: Shop + "log?n=3", body: """{"at":2,"event":"pressed","card":"1"}""");
        (await stage.QuestionAsync()).Answer.SetResult(No);
        stage.Send("PUT", Shop + "log?n=1", """{"event":"shown","at":1}""");
        (await stage.QuestionAsync(2)).Answer.SetResult(No);
    }

    [Theory, MemberData(nameof(Both))]
    public async Task One_address_for_everything_is_told_apart_by_what_is_to_be_done(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        await stage.OwnAsync(Shop + "graphql", """{"operationName":"Basket","query":"query Basket { basket { id } }","variables":{"id":1}}""");
        await using var hold = await stage.HoldAsync();
        var own = stage.Send(address: Shop + "graphql", body: """{"operationName":"Basket","query":"query Basket { basket { id } }","variables":{"id":2}}""");
        await UntilAsync(() => stage.Went.Contains(own), "the same question");
        stage.Send(address: Shop + "graphql", body: """{"operationName":"Order","query":"mutation Order { order { id } }","variables":{"id":2}}""");
        var (sending, answer, _) = await stage.QuestionAsync();
        sending.Operation.Should().Contain("operationName=Order");
        answer.SetResult(No);
    }

    [Theory, MemberData(nameof(Both))]
    public async Task What_comes_of_a_step_late_or_was_refused_is_not_taken_for_the_page_s_own(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        await using (await stage.HoldAsync())
        {
            stage.Send();
            (await stage.QuestionAsync()).Answer.SetResult(No);
            await UntilAsync(() => stage.Refused.Length == 1, "refused");
        }

        stage.Send(held: false);
        stage.Send(address: Shop + "late", held: false);
        await Task.Delay(SendingGate.Aftermath + TimeSpan.FromMilliseconds(200));
        stage.Send(held: false);
        await stage.OwnAsync();
        stage.Conversation.Sending.Known.Should().Be(1, "only what came when all was quiet, and was never asked about");
    }

    [Theory, MemberData(nameof(Both))]
    public async Task To_other_sites_only_what_opens_a_page_or_comes_from_what_was_filled_in(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        await using var hold = await stage.HoldAsync();
        var tracker = stage.Send(address: "https://track.example.org/hit");
        await UntilAsync(() => stage.Went.Contains(tracker), "a tracker");
        stage.Send(address: "https://api.shop.example/orders");
        (await stage.QuestionAsync()).Answer.SetResult(No);
        stage.Send(address: "https://pay.example.net/start", opens: true);
        (await stage.QuestionAsync(2)).Sending.OpensPage.Should().BeTrue();
        stage.Asked.Last().Answer.SetResult(No);
        stage.Conversation.Sending.FilledIn("T1");
        stage.Send(address: "https://track.example.org/other");
        (await stage.QuestionAsync(3)).Answer.SetResult(No);
        // With another document nothing is filled in any more.
        stage.At("T1", Shop + "thanks");
        var next = stage.Send(address: "https://track.example.org/third");
        await UntilAsync(() => stage.Went.Contains(next), "a tracker again");
    }

    [Theory, MemberData(nameof(Both))]
    public async Task Two_at_once_are_asked_about_one_after_the_other_and_the_same_one_once(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        await using var hold = await stage.HoldAsync();
        var (one, same, other) = (stage.Send(), stage.Send(body: "item=cup"), stage.Send(address: Shop + "mail"));
        var first = await stage.QuestionAsync();
        await Task.Delay(100);
        stage.Asked.Should().HaveCount(1);
        first.Answer.SetResult(Yes);
        var second = await stage.QuestionAsync(2);
        second.Answer.SetResult(No);
        await hold.SettledAsync(default);
        var yes = first.Sending.Address == Shop + "orders";
        (yes ? stage.Went : stage.Refused).Should().BeEquivalentTo(one, same);
        (yes ? stage.Refused : stage.Went).Should().Equal(other);
    }

    [Theory, MemberData(nameof(Both))]
    public async Task A_page_that_gave_up_is_told_and_the_same_goes_through_once(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        var hold = await stage.HoldAsync();
        stage.GivesUp(stage.Send());
        stage.Send("GET", body: "");
        await UntilAsync(() => stage.Went.Length == 1, "the browser has told it");
        (await stage.QuestionAsync()).Answer.SetResult(Yes);
        await hold.DisposeAsync();
        hold.Asked.Should().ContainSingle().Which.End.Should().Be(SendingEnd.GaveUp);
        stage.Went.Should().HaveCount(1);

        await using var again = await stage.HoldAsync();
        var second = stage.Send();
        await UntilAsync(() => stage.Went.Contains(second), "the yes was for it");
        stage.Send();
        (await stage.QuestionAsync(2)).Answer.SetResult(No);
    }

    [Theory, MemberData(nameof(Both))]
    public async Task A_page_that_gave_up_and_tried_again_gets_one_through_and_no_more_later(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        await using (var hold = await stage.HoldAsync())
        {
            stage.GivesUp(stage.Send());
            var second = stage.Send();
            await stage.QuestionAsync();
            await Task.Delay(50);
            stage.Asked.Single().Answer.SetResult(Yes);
            await hold.SettledAsync(default);
            stage.Went.Should().Equal(second);
            hold.Asked.Should().ContainSingle().Which.End.Should().Be(SendingEnd.Sent);
        }

        await using var later = await stage.HoldAsync();
        stage.Send();
        (await stage.QuestionAsync(2)).Answer.SetResult(No);
    }

    [Theory, MemberData(nameof(Both))]
    public async Task The_end_refuses_what_is_open_before_it_ends_the_hold(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        var hold = await stage.HoldAsync();
        var open = stage.Send();
        var (_, _, token) = await stage.QuestionAsync();
        await hold.DisposeAsync();
        token.IsCancellationRequested.Should().BeTrue("the question is taken back");
        stage.Refused.Should().Equal(open);
        stage.Browser.Methods.TakeLast(2).Should().Equal(protocol == BrowserProtocol.Cdp ? ["Fetch.failRequest", "Fetch.disable"] : ["network.failRequest", "network.removeIntercept"]);
        hold.Asked.Should().ContainSingle().Which.End.Should().Be(SendingEnd.Unanswered);
    }

    [Theory, MemberData(nameof(Both))]
    public async Task Cancelling_refuses_what_is_open_and_what_comes(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        using var cancel = new CancellationTokenSource();
        await using var hold = await stage.HoldAsync(cancel.Token);
        var open = stage.Send();
        await stage.QuestionAsync();
        await cancel.CancelAsync();
        await hold.SettledAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        var next = stage.Send(address: Shop + "other");
        await UntilAsync(() => stage.Refused.Contains(next), "what comes");
        stage.Refused.Should().Equal(open, next);
    }

    [Theory, MemberData(nameof(Both))]
    public async Task A_tab_that_closes_takes_its_question_with_it(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        var hold = await stage.HoldAsync();
        stage.Send();
        var (_, _, token) = await stage.QuestionAsync();
        stage.Browser.Say(protocol == BrowserProtocol.Cdp ? """{"method":"Target.targetDestroyed","params":{"targetId":"T1"} }""" : """{"type":"event","method":"browsingContext.contextDestroyed","params":{"context":"T1","parent":null,"url":""} }""");
        await hold.SettledAsync(default).WaitAsync(TimeSpan.FromSeconds(5));
        token.IsCancellationRequested.Should().BeTrue();
        await hold.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        hold.Asked.Should().ContainSingle().Which.End.Should().Be(SendingEnd.Unanswered);
        stage.Went.Should().BeEmpty();
    }

    /// <summary>Chrome lets go of what is held in a tab that it is told to close.</summary>
    [Theory, MemberData(nameof(Both))]
    public async Task Before_a_tab_or_all_of_it_is_closed_what_is_held_is_refused(BrowserProtocol protocol)
    {
        foreach (var all in new[] { false, true })
        {
            await using var stage = await Stage.OpenAsync(protocol);
            var hold = await stage.HoldAsync();
            var open = stage.Send();
            await stage.QuestionAsync();
            if (all) await stage.Conversation.DisposeAsync();
            else await new BrowserSteps(stage.Conversation.Hub, stage.Conversation, stage.Tab).RunAsync(BrowserAction.CloseTab, new(), default);
            stage.Refused.Should().Equal(open);
            string refuse = stage.Cdp ? "Fetch.failRequest" : "network.failRequest", close = (stage.Cdp, all) switch { (true, false) => "Target.closeTarget", (true, true) => "Target.disposeBrowserContext", (false, false) => "browsingContext.close", _ => "browser.removeUserContext" };
            stage.Browser.Methods.Where(m => m == refuse || m == close).Should().Equal(refuse, close);
            await hold.DisposeAsync();
            hold.Asked.Should().ContainSingle().Which.End.Should().Be(SendingEnd.Unanswered);
        }
    }

    [Theory, MemberData(nameof(Both))]
    public async Task A_browser_that_ends_leaves_nobody_waiting(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        var hold = await stage.HoldAsync();
        stage.Send();
        var (_, _, token) = await stage.QuestionAsync();
        stage.Browser.End("out of memory");
        await hold.SettledAsync(default).WaitAsync(TimeSpan.FromSeconds(10));
        token.IsCancellationRequested.Should().BeTrue();
        await hold.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
        hold.Asked.Should().ContainSingle().Which.End.Should().Be(SendingEnd.Unanswered);
    }

    [Theory, MemberData(nameof(Both))]
    public async Task A_question_that_fails_is_a_no(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        await using var hold = await stage.HoldAsync();
        var sent = stage.Send();
        (await stage.QuestionAsync()).Answer.SetException(new InvalidOperationException("no line"));
        await hold.SettledAsync(default);
        stage.Refused.Should().Equal(sent);
        hold.Asked.Single().Error.Should().BeOfType<InvalidOperationException>();
    }

    [Fact]
    public async Task Frames_and_tabs_that_come_are_held_before_they_run_and_all_are_let_go_of_at_the_end()
    {
        await using var stage = await Stage.OpenAsync(BrowserProtocol.Cdp);
        Stage.Attach(stage.Browser, "F0", "SF0", "iframe", "S1");
        await UntilAsync(() => To("SF0").Contains("Runtime.runIfWaitingForDebugger"), "a frame that was there");
        var hold = await stage.HoldAsync();
        To("SF0").Should().EndWith("Fetch.enable");
        Stage.Attach(stage.Browser, "F1", "SF1", "iframe", "S1");
        Stage.Attach(stage.Browser, "P", "SP", "page", null);
        Stage.Attach(stage.Browser, "W", "SW", "worker", "S1");
        await UntilAsync(() => new[] { "SF1", "SP", "SW" }.All(s => To(s).Contains("Runtime.runIfWaitingForDebugger")), "they run");
        To("SF1")[0].Should().Be("Fetch.enable");
        To("SP")[0].Should().Be("Fetch.enable");
        To("SW").Should().NotContain("Fetch.enable", "a worker has none");
        stage.Send(session: "SP", frame: "P", opens: true);
        (await stage.QuestionAsync()).Answer.SetResult(No);
        await hold.DisposeAsync();
        foreach (var session in new[] { "S1", "SF0", "SF1", "SP" }) To(session).Should().EndWith("Fetch.disable");
        Stage.Attach(stage.Browser, "P2", "SP2", "page", null);
        await UntilAsync(() => To("SP2").Contains("Runtime.runIfWaitingForDebugger"), "one that comes later");
        To("SP2").Should().NotContain("Fetch.enable");

        string[] To(string session)
        {
            lock (stage.Browser.Sent) return [.. stage.Browser.Sent.Where(m => m.TryGetProperty("sessionId", out var s) && s.ValueEquals(session)).Select(static m => m.GetProperty("method").GetString()!)];
        }
    }

    [Fact]
    public async Task What_others_send_goes_on_while_Firefox_is_held_for_one()
    {
        await using var stage = await Stage.OpenAsync(BrowserProtocol.Bidi);
        await using var hold = await stage.HoldAsync();
        var nobody = stage.Send(frame: "X9");
        await UntilAsync(() => stage.Went.Contains(nobody), "a tab of somebody else");
        stage.Asked.Should().BeEmpty();
    }

    [Theory, MemberData(nameof(Both))]
    public async Task One_hold_at_a_time(BrowserProtocol protocol)
    {
        await using var stage = await Stage.OpenAsync(protocol);
        await using var hold = await stage.HoldAsync();
        await FluentActions.Awaiting(() => stage.HoldAsync()).Should().ThrowAsync<InvalidOperationException>();
        stage.Conversation.Sending.Hold.Should().BeSameAs(hold);
    }

    // ------------------------------------------------------------------ what is sent

    private static SentRequest Request(string body, string type, string address = Shop + "orders?key=s3cret", params (string, string)[] headers) => new()
    {
        Id = "1", NetworkId = "1", Method = "POST", Address = new(address), Body = Encoding.UTF8.GetBytes(body), Headers = [new("Content-Type", type), .. headers.Select(static h => KeyValuePair.Create(h.Item1, h.Item2))],
    };

    [Theory]
    [InlineData("application/x-www-form-urlencoded", "item=Blue+mug&note=a%26b&password=hunter2&empty=", "item=Blue mug|note=a&b|password=(secret)|empty=")]
    [InlineData("text/plain;charset=UTF-8", "item=mug", "item=mug")]
    [InlineData("application/json", """{"items":[{"id":7,"gift":true},{"id":8}],"card":{"cvv":"123"},"note":null,"none":[]}""", "items[0].id=7|items[0].gift=true|items[1].id=8|card.cvv=(secret)|note=null|none=[]")]
    [InlineData("multipart/form-data; boundary=XX", "--XX\r\nContent-Disposition: form-data; name=\"item\"\r\n\r\nmug\r\n--XX\r\nContent-Disposition: form-data; name=\"photo\"; filename=\"a.txt\"\r\nContent-Type: text/plain\r\n\r\nhello\r\n--XX--\r\n", "item=mug|photo=a.txt:5")]
    public void Fields_are_read(string type, string body, string expected)
    {
        var shown = Request(body, type).Shown(null, null);
        shown.Address.Should().Be(Shop + "orders");
        string.Join('|', shown.Fields.Select(static f => $"{f.Name}={f.Value ?? $"{f.File}:{f.Size}"}")).Should().Be(expected);
        shown.FieldCount.Should().Be(shown.Fields.Count);
    }

    [Fact]
    public void What_cannot_be_read_is_like_nothing_else_and_secrets_are_the_caller_s_too()
    {
        var unreadable = Request("\u0001 hello there", "application/octet-stream");
        unreadable.Shape.Should().BeNull();
        unreadable.Shown(null, null).FieldCount.Should().BeNull();
        new SentRequest { Id = "1", NetworkId = "1", Method = "POST", Address = new(Shop), Headers = [] }.Shape.Should().BeNull("it could not be had");
        Request("phone=1&name=Ada", "").Shown(static f => f.Value == "1", null).Fields.Should().Equal(new SentField("phone", SentRequest.Secret), new SentField("name", "Ada"));
        Request("note=" + new string('x', 5000), "").Shown(null, null).Fields[0].Value!.Length.Should().BeLessThan(300);
    }

    [Fact]
    public void Two_are_the_same_by_their_names_and_by_what_is_to_be_done()
    {
        var shape = Request("a=1&b=2", "").Shape;
        Request("b=5&a=9", "", Shop + "orders?key=other").Shape.Should().Be(shape);
        Request("a=1", "").Shape.Should().NotBe(shape);
        // A log entry with an address of its own is as the last one; a thing that is changed or deleted is not.
        string[] logs = [Shop + "log/cb137613-5a4f-4880-966c-0330d8271e18", Shop + "log/35a1fbb5-07af-49bb-b519-b02150213866"];
        Request("a=1", "", logs[0]).Shape.Should().Be(Request("a=1", "", logs[1]).Shape).And.NotBe(Request("a=1", "", Shop + "log/12").Shape);
        SentRequest.Like("DELETE", logs[0]).Should().Be(logs[0]);
        SentRequest.Like("POST", logs[0] + "/pay").Should().Be(Shop + "log/(id)/pay");
        Request("a=1&b=2", "", Shop + "orders?key=1&buy=1").Shape.Should().NotBe(shape);
        Request("a=1&b=2", "", Shop + "orders/2?key=1").Shape.Should().NotBe(shape);
        Request("a=1&b=2", "", headers: ("Next-Action", "7f3a")).Shape.Should().NotBe(shape);
        Request("""{"l":[{"x":1}]}""", "").Shape.Should().Be(Request("""{"l":[{"x":1},{"x":2}]}""", "").Shape, "a longer list of the same");
        Request("_method=delete&id=1", "").Shape.Should().NotBe(Request("_method=put&id=1", "").Shape);
        Request("query=mug", "").Shape.Should().Be(Request("query=cup", "").Shape, "words that are looked for are no operation");
    }

    [Theory]
    [InlineData("https://shop.example/", "shop.example")]
    [InlineData("https://a.b.shop.example:8443/", "shop.example")]
    [InlineData("http://localhost/", "localhost")]
    [InlineData("http://10.0.0.7/", "10.0.0.7")]
    public void A_site_is_the_last_two_parts(string address, string site) => SendingGate.Site(new(address)).Should().Be(site);
}
