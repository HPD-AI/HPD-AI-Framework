using System.Diagnostics;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;
using HPD.Environment.HostProcess;
using HPD.Environment.Contracts;
using HPD.Environment.Runtime;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>What an agent is shown of a page, which has to be the same text in every browser. The browsers' paths are as in <see cref="LiveTests"/>.</summary>
public sealed class PageTests(ITestOutputHelper output)
{
    private const string Shop = """
        <!doctype html><meta charset=utf-8><title>Shop</title><style>body{margin:0}section{height:120px;overflow:hidden}#far{margin-top:3000px}</style>
        <a href="#m" style="position:absolute;top:-50px">Skip to content</a>
        <header><nav aria-label=Main><ul><li><a href=/a>Home</a><li><a href=/b>Orders</a></ul></nav></header>
        <main id=m><h1>Your basket</h1>
        <p>Read our <a href=/t>terms</a>, and <b>then</b> the <a href=/p>privacy notice</a>.</p>
        <table><tr><th>Item<th>Price<tr><td><a href=/x>Lamp</a><td>12.50</table>
        <form aria-label=Address><label>Name <input value="Ada &quot;A&quot; L"></label><label for=pw>Password</label><input type=password id=pw value=hunter2>
        <label><input type=checkbox checked> Gift</label><select aria-label=Country><option>France<option selected>Ghana</select><button disabled>Pay</button></form>
        <div onclick="1" style="cursor:pointer">More</div><div onclick="1"><button>Real</button></div>
        <p hidden>Secret offer</p><p style="opacity:0">Invisible</p><p style="visibility:hidden">Gone<span style="visibility:visible">Back</span></p>
        <canvas width=300 height=60></canvas><div id=host></div><iframe title=Help srcdoc="<h2>Help</h2><button>Call us</button>" height=60></iframe>
        <section id=s><h2>In a box</h2><div style="height:400px"></div><p>Cut off below the box</p></section>
        <h2 id=far>Far below</h2><p>Long text</p></main>
        <script>host.attachShadow({mode:'open'}).innerHTML='<button>In a shadow</button>'</script>
        """;

    private static readonly string Whole = """
        e2 banner
          e3 navigation "Main"
            - [Home e4]
            - [Orders e5]
        e6 main
          e7 heading "Your basket" = "1"
          Read our [terms e8], and then the [privacy notice e9].
          e10 table
            row: Item | Price
            row: [Lamp e11] | 12.50
          e12 form "Address"
            e13 textbox "Name" = "Ada 'A' L"
            e14 textbox "Password" (secret, filled in)
            e15 checkbox "Gift" [checked]
            e16 combobox "Country" = "Ghana" (2 options)
            e17 button "Pay" [disabled]
          e18 button "More" (looks clickable)
          e19 button "Real"
          Back
          e20 image (drawn: only a screenshot shows it)
          e21 button "In a shadow"
          e22 webarea "Help"
            e25 heading "Help" = "2"
            e26 button "Call us"
          e23 heading "In a box" = "2"
          Cut off below the box
          e24 heading "Far below" = "2"
          Long text
        """.ReplaceLineEndings("\n");

    private static async Task<(IEnvironmentSession Session, IBrowser Browser)> OpenAsync(string name, SandboxInternet internet)
    {
        var path = name switch { "shell" => "HPD_TEST_CHROME_HEADLESS_SHELL", "chrome" => "HPD_TEST_CHROME", "edge" => "HPD_TEST_EDGE", _ => "HPD_TEST_FIREFOX" };
        path = System.Environment.GetEnvironmentVariable(path);
        Skip.If(path is null, $"the path of {name} is not set");
        Skip.If(OperatingSystem.IsWindows() && (name == "chrome" || name == "firefox" && System.Environment.GetEnvironmentVariable("HPD_TEST_WINDOWS_CONTAINERS") != "1"), "it does not work in this sandbox of Windows");
        BrowserService browser = name switch { "edge" => new EdgeBrowser { Path = path }, "firefox" => new FirefoxBrowser { Path = path }, _ => new ChromeBrowser { Path = path } };
        var environment = new LocalEnvironment { Internet = internet };
        environment.Services["browser"] = browser;
        var session = await ((IAgentEnvironment)environment).OpenAsync(new() { RuntimeId = "test" });
        return (session, (IBrowser)await Assert.Single((await session.ForAgentAsync(new() { Files = AgentFileAccess.None, Services = ["browser"] })).Services).OpenAsync());
    }

    /// <summary>What a person sees, found another way: each text that is on top at its own place. Gives how many there are, and those the view does not have.</summary>
    private const string Seen = """
        (view => {
          const norm = s => s.toLowerCase().replace(/[^\p{L}\p{N}]+/gu, ' ').trim(), have = norm(view), all = [], roots = [document], missing = new Set();
          for (const r of roots) for (const e of r.querySelectorAll('*')) { all.push(e); if (e.shadowRoot) roots.push(e.shadowRoot); }
          const top = (x, y) => { let t = document.elementFromPoint(x, y); while (t?.shadowRoot) { const i = t.shadowRoot.elementFromPoint(x, y); if (!i || i === t) break; t = i; } return t; };
          let seen = 0;
          for (const e of all) {
            if (/^(script|style|noscript|option|textarea)$/.test(e.localName)) continue;
            for (const n of e.childNodes) {
              if (n.nodeType !== 3 || !norm(n.data)) continue;
              const range = document.createRange(); range.selectNodeContents(n);
              const box = range.getClientRects()[0];
              if (!box || box.width < 4 || box.height < 6) continue;
              const x = box.x + box.width / 2, y = box.y + box.height / 2;
              if (x < 0 || y < 0 || x >= innerWidth || y >= innerHeight) continue;
              const t = top(x, y);
              if (!t || !e.contains(t)) continue;
              seen++;
              if (!have.includes(norm(n.data).split(' ').slice(0, 12).join(' '))) missing.add(n.data.trim().slice(0, 60));
            }
          }
          return JSON.stringify([seen, innerWidth + 'x' + innerHeight, ...missing]);
        })
        """;

    private sealed class Evaluating(BrowserHub hub, BrowserConversation conversation, BrowserTab tab) : BrowserSteps(hub, conversation, tab)
    {
        public override bool Holds(StepCondition condition, StepValues values) =>
            condition is not (StepCondition.FrameInsideTab or StepCondition.FrameInsideTabSilent) && base.Holds(condition, values);
    }

    private static string Address(string html) => "data:text/html;base64," + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(html));

    private static async Task<PageView> UntilAsync(PageReader reader, Func<PageView, bool> right, int max = PageTables.MaxCharacters)
    {
        PageView? last = null;
        for (var clock = Stopwatch.StartNew(); clock.Elapsed < TimeSpan.FromSeconds(10); await Task.Delay(50))
            try { if (right(last = await reader.ReadAsync(max))) return last; }
            catch (BrowserException) { }             // it was replaced while it was read
        return last ?? throw new TimeoutException("The page was never read.");
    }

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("chrome")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task A_page_reads_the_same_in_every_browser(string name)
    {
        var (session, browser) = await OpenAsync(name, SandboxInternet.Only("example.com"));
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();

        var reader = new PageReader(hub, conversation, await conversation.OpenTabAsync(Address(Shop)));
        var view = await UntilAsync(reader, v => !v.Loading && v.Lines.Count >= Whole.Split('\n').Length);
        output.WriteLine(view.Text);
        view.Text.Should().Be(Whole);
        (view.Title, view.Cut, view.Behind, view.Loading).Should().Be(("Shop", false, false, false));
        (await reader.ReadAsync()).Text.Should().Be(Whole, "an element keeps its number, in frames too");

        // Too long: what is in sight, then the outline. What its box cuts off is not in sight, though it would be drawn there.
        var parts = string.Concat(Enumerable.Range(1, 40).Select(static n => $"<h2 style='margin-top:900px'>Part {n}</h2><p>Words of part {n}</p><a href=/{n}>Go</a>"));
        var longer = new PageReader(hub, conversation, await conversation.OpenTabAsync(Address($"<h1>Book</h1><div style='height:100px;overflow:hidden'><p>Shown</p><div style='height:200px'></div><p>Cut off</p></div>{parts}")));
        var cut = await UntilAsync(longer, v => v.Cut, 1500);
        output.WriteLine("\n" + cut.Text);
        cut.Lines[0].Should().EndWith("heading \"Book\" = \"1\"");
        cut.Lines.Skip(1).Take(2).Should().Equal("Shown", "… 1 more line");
        cut.Text.Should().Contain("heading \"Part 1\" = \"2\"\n… 2 more lines, 1 to click or fill in\n").And.NotContain("Words of").And.NotContain("Part 40");
        cut.Text.Length.Should().BeLessThan(2500, "what is counted is beside the limit");

        // A banner over the page, and a dialog that holds it.
        var banner = new PageReader(hub, conversation, await conversation.OpenTabAsync(Address("<h1>News</h1><p>Words</p><div style='height:900px'></div><div style='position:fixed;left:0;right:0;top:0;height:200px;background:#eee'>Cookies? <button>Accept</button></div>")));
        (await UntilAsync(banner, v => v.Lines.Count > 2)).Text.Should().MatchRegex("^in front of the page:\n  Cookies\\? \\[button \"Accept\" e\\d+\\]\ne\\d+ heading \"News\" = \"1\"\nWords$");
        var dialog = new PageReader(hub, conversation, await conversation.OpenTabAsync(Address("<h1>News</h1><dialog id=d aria-label=Sure><p>Delete it?</p><button>Yes</button></dialog><script>d.showModal()</script>")));
        var open = await UntilAsync(dialog, v => v.Behind);
        open.Text.Should().Contain("Delete it?").And.NotContain("News");

        // A frame of another site, which in Chrome is a process of its own.
        var outer = new PageReader(hub, conversation, await conversation.OpenTabAsync(Address("<p>Ours</p><iframe src='https://example.com/' width=600 height=300></iframe>")));
        var other = await UntilAsync(outer, v => v.Text.Contains("for use in"));
        output.WriteLine("\n" + other.Text);
        other.Text.Should().Contain("Ours").And.MatchRegex("webarea.*\n  .*for use in");
    }

    /// <summary>Reads real sites, for a person to look at: HPD_TEST_SITES is a file with lines of an address, and of "allow" and a host they load from; HPD_TEST_SITES_TO a folder for what is read.</summary>
    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("firefox")]
    public async Task Real_sites(string name)
    {
        var (sites, to) = (System.Environment.GetEnvironmentVariable("HPD_TEST_SITES"), System.Environment.GetEnvironmentVariable("HPD_TEST_SITES_TO"));
        Skip.If(sites is null || to is null, "HPD_TEST_SITES and HPD_TEST_SITES_TO are not set");
        var all = await File.ReadAllLinesAsync(sites);
        var (session, browser) = await OpenAsync(name, SandboxInternet.Only([.. all.Where(static l => l.StartsWith("allow ", StringComparison.Ordinal)).Select(static l => l[6..])]));
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        await Parallel.ForEachAsync(all.Where(static l => l.StartsWith("http", StringComparison.Ordinal)), new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (url, stop) =>
        {
            var host = new Uri(url).Host;
            try
            {
                var tab = await conversation.OpenTabAsync(url, stop);
                await Task.Delay(6000, stop);
                var clock = Stopwatch.StartNew();
                var view = await new PageReader(hub, conversation, tab).ReadAsync(cancellationToken: stop);
                output.WriteLine($"{(view.Status == 0 ? view.Url + " " + view.Loading : host),-26} {view.Status} {view.Screens,6} screens {view.Characters,7} -> {view.Text.Length,6} characters, {clock.ElapsedMilliseconds,5} ms{(view.Drawn > 20 ? $", {view.Drawn}% drawn" : "")}");
                var values = new StepValues { ["code"] = $"{Seen}({System.Text.Json.JsonSerializer.Serialize(view.Text)})" };
                await new Evaluating(hub, conversation, tab).RunAsync(BrowserAction.Evaluate, values, stop);
                output.WriteLine($"  {host}: on the screen {values.Last.GetProperty("result").GetProperty("value").GetString()}");
                await File.WriteAllTextAsync(Path.Combine(to, $"{name}-{host}.txt"), view.Text, stop);
            }
            catch (Exception e) when (e is BrowserException or TimeoutException) { output.WriteLine($"{host,-26} {e.Message}"); }
        });
    }
}
