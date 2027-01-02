using Microsoft.Extensions.AI;
using HPD.Environment.HostProcess;
using HPD.Agent.Tests.Shared;
using HPD.Agent.Permissions;
using System.Runtime.CompilerServices;
using System.Text.Json;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Environment.Contracts;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>A person does on a page what the agent cannot, with pictures of it and their own hand.</summary>
public sealed class HandOverTests(ITestOutputHelper output)
{
    // A puzzle as of a captcha: a knob has to be dragged. Then a code, and a window that signs in and closes itself. Every 50th of a second a clock ticks nowhere.
    private const string Page = """
        <!doctype html><title>Check</title><style>body{margin:0}#k{position:absolute;left:20px;top:20px;width:40px;height:40px;background:#e00}#c{position:absolute;left:20px;top:100px}#w{position:absolute;left:20px;top:160px;width:120px;height:30px}#q{position:absolute;left:20px;top:220px;width:120px;height:30px}</style>
        <div id=k></div><input id=c aria-label=Code autocomplete=one-time-code><button id=w>Sign in</button><button id=q>Sure</button><p id=p style="position:absolute;top:300px"></p>
        <script>
        var log=[],on=0;var L=x=>{log.push(x);p.textContent=log.join(', ')};
        k.onpointerdown=e=>{on=1;k.setPointerCapture(e.pointerId)};k.onpointermove=e=>{if(on)k.style.left=e.clientX-20+'px'};k.onpointerup=e=>{on=0;if(Math.abs(e.clientX-300)<5){k.style.background='#0a0';L('solved')}};
        c.onchange=()=>L('code '+c.value);w.onclick=()=>{const o=open('about:blank');o.document.write('<title>Other</title><body style="background:#00e"><button style="position:absolute;left:20px;top:20px;width:100px;height:30px" onclick="opener.L(\'in\');window.close()">OK</button>')};q.onclick=()=>L(confirm('Really?')?'sure':'not sure');
        </script>
        """;

    private async Task<(BrowserActResult Result, string Said)> ActAsync(BrowserConversation conversation, string steps, ActOptions options)
    {
        var result = await new BrowserActor(conversation, options).RunAsync(ContractTests.Steps(steps), default);
        var said = JsonSerializer.Serialize(result, BrowserJson.Default.BrowserActResult);
        output.WriteLine($"{steps}\n  {said}");
        return (result, said);
    }

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task A_person_does_it_and_gives_it_back(string name)
    {
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        List<BrowserHandOverView> seen = [];
        string? id = null;
        async Task<BrowserHandOverResponseEvent> PersonAsync(BrowserHandOverRequestEvent request, CancellationToken stop)
        {
            (id, request.Why) .Should().Be((null, "Solve the puzzle."));
            id = request.RequestId;
            request.Title.Should().Be("Check");
            var page = BrowserHandOver.Find(id)!;
            using var ends = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var watching = Task.Run(async () => { try { await foreach (var view in page.WatchAsync(ends.Token)) lock (seen) seen.Add(view); } catch (OperationCanceledException) { } }, stop);
            async Task<BrowserHandOverView> SeesAsync(Func<BrowserHandOverView, bool> what, string why)
            {
                for (var until = System.Environment.TickCount64 + 15_000; System.Environment.TickCount64 < until; await Task.Delay(20, stop)) lock (seen) if (seen.LastOrDefault() is { } last && what(last)) return last;
                throw new TimeoutException(why);
            }

            var first = await SeesAsync(static v => v.Jpeg.Length > 0, "the page");
            (first.Width, first.Height).Should().Be((1280, 800));
            PageActor.Size(first.Jpeg.Span).Should().Be((1280, 800));
            // Meanwhile the agent sees nothing of it.
            (await BrowserObserver.RunAsync(conversation, new TreeLook(), stop)).Error!.Code.Should().Be("policy_denied");

            await page.PointerAsync(BrowserPointer.Move, 40, 40);
            await page.PointerAsync(BrowserPointer.Down, 40, 40);
            foreach (var x in new[] { 100, 200, 299 }) await page.PointerAsync(BrowserPointer.Move, x, 42);
            await page.PointerAsync(BrowserPointer.Up, 300, 42);

            await PressAsync(60, 110);
            await page.TypeAsync("48");
            await page.TypeAsync("1516");
            await page.KeyAsync("enter");
            await FluentActions.Awaiting(() => page.KeyAsync("nonsense")).Should().ThrowAsync<ArgumentException>();

            await PressAsync(60, 175);
            await SeesAsync(static v => v.Title == "Other", "the window that came");
            await PressAsync(60, 35);
            await SeesAsync(static v => v.Title == "Check", "the page again");

            await PressAsync(60, 235);
            (await SeesAsync(static v => v.Asks is not null, "the question")).Asks.Should().Be("Really?");
            await page.AnswerAsync(true);
            await SeesAsync(static v => v.Asks is null && v.Jpeg.Length > 0, "the page after the question");
            for (var i = 0; i < 100 && await ActTests.ValueAsync(hub, conversation, conversation.Current!, "log.length") != "4"; i++) await Task.Delay(50, stop);
            await ends.CancelAsync();
            await watching;
            return new(request.RequestId, true, "It is done.");

            async Task PressAsync(double x, double y) { await page.PointerAsync(BrowserPointer.Move, x, y); await page.PointerAsync(BrowserPointer.Down, x, y); await page.PointerAsync(BrowserPointer.Up, x, y); }
        }

        const string Over = """{"step":"handOver","why":"Solve the puzzle."}""";
        await ActAsync(conversation, $$"""{"step":"navigate","to":"{{PageTests.Address(Page)}}"}""", new());
        var (result, said) = await ActAsync(conversation, Over, new() { HandOver = PersonAsync });
        result.Steps[0].Effect.Should().Be("confirmed");
        result.Steps[0].Got!.Value.GetString().Should().Be("It is done.");
        result.Page!.Title.Should().Be("Check");
        (await ActTests.ValueAsync(hub, conversation, conversation.Current!, "log.join()")).Should().Be("solved,code 481516,in,sure");
        // The view has the page as they left it, and not their code.
        said.Should().Contain("solved").And.Contain("(secret of the person)").And.NotContain("481516");
        seen.Should().HaveCountGreaterThan(4);

        // It is over: who still has the page can do nothing with it.
        BrowserHandOver.Find(id!).Should().BeNull();

        BrowserHandOver? kept = null;
        var (cannot, _) = await ActAsync(conversation, Over + """,{"step":"click","on":{"name":"Sure"}}""", new() { HandOver = (r, _) => { kept = BrowserHandOver.Find(r.RequestId); return Task.FromResult(new BrowserHandOverResponseEvent(r.RequestId, false, "I have no phone.")); } });
        (cannot.Steps[0].Effect, cannot.Steps[0].Error!.Code, cannot.Steps[0].Got!.Value.GetString(), cannot.Steps[1].Effect).Should().Be(("unverifiable", "policy_denied", "I have no phone.", "not_run"));
        await FluentActions.Awaiting(() => kept!.TypeAsync("x")).Should().ThrowAsync<InvalidOperationException>();
        await foreach (var late in kept!.WatchAsync()) late.Should().BeNull();

        (await ActAsync(conversation, Over, new())).Result.Steps[0].Error!.Message.Should().Contain("Nobody is here");
        // And the agent goes on.
        (await ActAsync(conversation, """{"step":"fill","fields":[{"on":{"name":"Code"},"value":"77"}]}""", new())).Result.Ok.Should().BeTrue();
    }

    /// <summary>A whole agent asks, the host shows the page and answers; and one whose host cannot is told so at once.</summary>
    [SkippableTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_agent_hands_over(bool offered)
    {
        var path = System.Environment.GetEnvironmentVariable("HPD_TEST_CHROME_HEADLESS_SHELL");
        Skip.If(string.IsNullOrEmpty(path), "HPD_TEST_CHROME_HEADLESS_SHELL names a browser.");
        var model = new AgentTests.Script($$"""{"steps":[{"step":"navigate","to":"{{PageTests.Address("<title>.</title><input autofocus oninput=\"document.title=this.value.length\">")}}"},{"step":"handOver","why":"Write something."}]}""");
        var environment = new LocalEnvironment { Internet = SandboxInternet.Blocked };
        environment.Services["browser"] = new ChromeBrowser { Path = path };
        var agent = new AgentConfig { Name = "browser" }.WithToolHarness<BrowserToolHarness>(o => o.Configure(new BrowserHarnessConfig { OfferHandOver = offered })).WithProvider(ScriptedProvider.Key, "scripted-model", "sk-test");
        await using var runtime = await new AgentRuntimeBuilder(ScriptedProvider.Composition(model)).WithRuntimeId("runtime-1").WithPermissions(AuthorizationMode.Bypass).AddAgent("browser", agent, isDefault: true).WithEnvironment(environment).BuildAsync();
        var asked = 0;
        using var _ = runtime.Subscribe<BrowserHandOverRequestEvent>(async e =>
        {
            asked++;
            var page = BrowserHandOver.Find(e.RequestId)!;
            await foreach (var view in page.WatchAsync()) if (view.Jpeg.Length > 0) break;
            await page.TypeAsync("abc");
            await runtime.RunAsync(new RespondInputEvent { Response = new BrowserHandOverResponseEvent(e.RequestId, true, "Written.") { SessionId = e.SessionId, ThreadId = e.ThreadId, ThreadExecutionId = e.ThreadExecutionId } });
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await runtime.RunAsync("Go.", (await runtime.CreateSessionAsync()).SessionId, cancellationToken: timeout.Token);
        output.WriteLine(model.Results.Single());
        var result = JsonDocument.Parse(model.Results.Single()).RootElement;
        asked.Should().Be(offered ? 1 : 0);
        if (offered) (result.GetProperty("steps")[1].GetProperty("got").GetString(), result.GetProperty("page").GetProperty("title").GetString()).Should().Be(("Written.", "3"));
        else result.GetProperty("steps")[1].GetProperty("error").GetProperty("code").GetString().Should().Be("policy_denied");
    }
}
