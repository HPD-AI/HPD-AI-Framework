using System.Text.Json;
using System.Text.RegularExpressions;
using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;
using HPD.Environment.Contracts;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>What an agent is shown after something happened on a page, which has to be the same in every browser.</summary>
public sealed class ShowTests(ITestOutputHelper output)
{
    private sealed class Evaluating(BrowserHub hub, BrowserConversation conversation, BrowserTab tab) : BrowserSteps(hub, conversation, tab)
    {
        public override bool Holds(StepCondition condition, StepValues values) =>
            condition is not (StepCondition.FrameInsideTab or StepCondition.FrameInsideTabSilent) && base.Holds(condition, values);

        public Task DoAsync(string code) => RunAsync(BrowserAction.Evaluate, new() { ["code"] = code }, default);
    }

    private static readonly string Links = string.Concat(Enumerable.Range(1, 12).Select(static n => $"<li><a href=/part/{n}>Part number {n}</a>"));

    private static string Shop(string above) => $$"""
        <!doctype html><meta charset=utf-8><title>Shop</title><style>body{margin:0}</style><nav aria-label=Main><ul>{{Links}}</ul></nav><main>{{above}}<h1>Mugs</h1>
        <p id=cart>Your cart is empty</p><ul id=list><li>Blue mug, $12 <button>Add</button><li>Red mug, $14 <button>Add</button><li>Green mug, $9 <button>Add</button></ul>
        <button id=more aria-expanded=false>Sort by</button><div id=menu hidden role=menu><div role=menuitem tabindex=-1>Price</div><div role=menuitem tabindex=-1>Name</div></div>
        <label>Mail <input id=mail></label><p id=error></p><label>Password <input id=pw type=password></label>
        <iframe id=f title=Pay srcdoc="<label>Card <input id=card></label><p id=p>Not paid</p>"></iframe>
        <dialog id=sure aria-label=Sure><p>Empty the cart?</p><button>Yes</button></dialog><div style="height:3000px"></div><p>The end of the shop</p></main>
        """;

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task After_the_first_time_only_what_is_different(string name)
    {
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        var tab = await conversation.OpenTabAsync(PageTests.Address(Shop("")));
        var (reader, page) = (new PageReader(hub, conversation, tab), new Evaluating(hub, conversation, tab));
        var whole = await PageTests.UntilAsync(reader, static v => !v.Loading && v.Text.Contains("Not paid"));
        var (shower, answers) = (new PageShower(reader, tab), 0);

        async Task<string> Show(string? code = null)
        {
            if (code is not null) await page.DoAsync(code);
            var (view, text) = await shower.ShowAsync(null, $"answer {++answers}", static _ => true);
            view.Title.Should().Be("Shop");
            output.WriteLine($"{code}\n{text}\n");
            // Numbers are the same in every browser, and nobody has to count them here.
            return Regex.Replace(text, @"\bb\d+\b", "b#");
        }

        (await Show()).Should().Be("keyboard: nothing has it\n" + Regex.Replace(whole.Text, @"\bb\d+\b", "b#"));
        (await Show()).Should().Be("keyboard: nothing has it\nNothing on the page is different.");
        (await Show("cart.textContent = '1 mug in your cart'")).Should().Be("keyboard: nothing has it\nunder b# heading \"Mugs\":\n  ~ 1 mug in your cart (was: Your cart is empty)");
        (await Show("more.setAttribute('aria-expanded', true); menu.hidden = false; more.focus()")).Should().Be(
            "keyboard: b# button \"Sort by\" [expanded]\nunder b# heading \"Mugs\":\n  ~ b# button \"Sort by\" [focused, expanded] (was: [collapsed])\n  + b# menu\n    + b# menuitem \"Price\"\n    + b# menuitem \"Name\"");
        (await Show("more.setAttribute('aria-expanded', false); menu.hidden = true; list.append(...[...list.children].reverse())")).Should().Contain("  ~ b# button \"Sort by\" [focused, collapsed] (was: [expanded])").And.Contain("- b# menu and the 2 lines in it: b# menuitem").And.Contain("~ moved").And.NotContain("+ ");

        // What is in a field is told, and a secret is not.
        (await Show("mail.value = 'ada'; mail.setAttribute('aria-invalid', true); error.textContent = 'This is no mail address'; mail.focus()")).Should().Be(
            "keyboard: b# textbox \"Mail\" [invalid] = \"ada\"\nunder b# heading \"Mugs\":\n  ~ b# textbox \"Mail\" [focused, invalid] = \"ada\" (was: empty)\n  + This is no mail address");
        (await Show("pw.value = 'hunter2'; pw.focus()")).Should().Be("keyboard: b# textbox \"Password\" (secret, filled in)\nunder b# heading \"Mugs\":\n  ~ b# textbox \"Password\" [focused] (secret, filled in) (was: empty)");
        (await Show("f.contentDocument.getElementById('p').textContent = 'Paid'; f.focus(); f.contentDocument.getElementById('card').focus()")).Should().Be(
            "keyboard: b# textbox \"Card\" = \"\"\nin b# webarea \"Pay\":\n  ~ Paid (was: Not paid)");

        // A dialog, and the page when it is closed.
        (await Show("sure.showModal()")).Should().StartWith("keyboard: b# button \"Yes\"\nA dialog is open, and only what is in it can be used:\nb# dialog \"Sure\" [modal]\n  Empty the cart?");
        (await Show("sure.close(); cart.textContent = 'Your cart is empty'")).Should().Contain("The dialog is closed.\nunder b# heading \"Mugs\":\n  ~ Your cart is empty (was: 1 mug in your cart)");

        // Elements that are made anew say the same, and have other refs.
        (await Show("list.innerHTML = list.innerHTML")).Should().MatchRegex(@"\nOther refs for the same: (b# is now b#(, )?){3}$");

        // The same address, loaded anew: the menu is known.
        await page.RunAsync(BrowserAction.Navigate, new() { ["url"] = PageTests.Address(Shop("")) }, default);
        await PageTests.UntilAsync(reader, static v => !v.Loading && v.Text.Contains("Not paid"));
        (await Show()).Should().MatchRegex("^keyboard: nothing has it\nThe page was loaded anew; \\* is new\\. \\d lines? went. Refs from before are gone:\nb# navigation \"Main\", the same as before \\(12 to click or fill in\\) \\[on b#\\]\nb# main\n  b# heading \"Mugs\"")
            .And.Contain("\n  * b# textbox \"Mail\"");
        await page.RunAsync(BrowserAction.Navigate, new() { ["url"] = PageTests.Address(Shop("<p>Welcome</p>")) }, default);
        await PageTests.UntilAsync(reader, static v => !v.Loading && v.Text.Contains("Not paid") && v.Text.Contains("Welcome"));
        (await Show()).Should().StartWith("keyboard: nothing has it\nb# navigation \"Main\", the same as before (12 to click or fill in) [on b#]\nb# main\n  Welcome\n").And.NotContain("* ");
    }

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("firefox")]
    public async Task Only_what_is_shown_is_remembered(string name)
    {
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        var far = string.Concat(Enumerable.Range(1, 400).Select(static n => $"<p>Paragraph {n} tells of the sea and of the ships on it.</p>"));
        var tab = await conversation.OpenTabAsync(PageTests.Address($"<title>Sea</title><h1>Sea</h1><p id=a>One</p><section aria-label=Ports id=s><p id=b>Few</p><p>Small</p></section>{far}"));
        var (reader, page) = (new PageReader(hub, conversation, tab), new Evaluating(hub, conversation, tab));
        await PageTests.UntilAsync(reader, static v => !v.Loading && v.Title == "Sea");

        async Task<BrowserLookResult> Look(On? on = null)
        {
            var result = await BrowserObserver.RunAsync(conversation, new TreeLook { Changes = true, On = on }, default);
            // Who looks changes nothing. What an answer to a step shows is remembered.
            (await BrowserObserver.RunAsync(conversation, new TreeLook { Changes = true, On = on }, default)).Got!.Value.GetString().Should().Be(result.Got!.Value.GetString());
            (await new PageShower(reader, tab).ShowAsync(on)).Text.Should().Be(result.Got!.Value.GetString());
            output.WriteLine($"{result.Got} {result.Error}\n");
            return result;
        }

        var first = (await Look()).Got!.Value.GetString()!;
        first.Should().Contain("Paragraph 3 ").And.MatchRegex(@"… \d+ more lines \[from \d+\]").And.NotContain("Paragraph 399 ");
        await page.DoAsync("a.textContent = 'Two'; b.textContent = 'Many'");
        await reader.ReadAsync();
        await reader.TreeAsync(null);
        var ports = new On { Role = "region", Name = "Ports" };
        (await Look(ports)).Got!.Value.GetString().Should().MatchRegex("^keyboard: nothing has it\nin b\\d+ region \"Ports\":\n  ~ Many \\(was: Few\\)$");
        (await Look(ports)).Got!.Value.GetString().Should().EndWith("Nothing in it is different.");
        (await Look()).Got!.Value.GetString().Should().EndWith("~ Two (was: One)");

        // Further down the page there is something it was never shown.
        await page.DoAsync("scrollTo(0, 4000)");
        var down = (await Look()).Got!.Value.GetString()!;
        down.Should().MatchRegex(@"\+ Paragraph \d\d\d? tells").And.NotContain("Paragraph 3 ");
        down.Length.Should().BeLessThan(PageTeller.MaxChanges + 100);
        (await Look()).Got!.Value.GetString().Should().EndWith("Nothing on the page is different.");

        // Where a marker says the rest is, it is.
        var at = int.Parse(Regex.Match(first, @"\[from (\d+)\]").Groups[1].Value);
        var rest = await reader.TreeAsync(null, at);
        first.Should().NotContain(rest.Lines[0].Trim()).And.Contain((await reader.TreeAsync(null, at - 1)).Lines[0].Trim());

        var wrong = await BrowserObserver.RunAsync(conversation, new TreeLook { Changes = true, From = 4 }, default);
        wrong.Error!.Code.Should().Be(Refusal.InvalidStep.Token());
    }

    /// <summary>
    /// Does things on real sites, for a person to look at what is told of them. HPD_TEST_STEPS is a file with lines of an address, each followed by lines with a script that does something, and of
    /// "allow" and a host they load from; HPD_TEST_SITES_TO a folder for what is told.
    /// </summary>
    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("firefox")]
    public async Task Real_sites(string name)
    {
        var (steps, to) = (System.Environment.GetEnvironmentVariable("HPD_TEST_STEPS"), System.Environment.GetEnvironmentVariable("HPD_TEST_SITES_TO"));
        Skip.If(steps is null || to is null, "HPD_TEST_STEPS and HPD_TEST_SITES_TO are not set");
        var all = (await File.ReadAllLinesAsync(steps)).Where(static l => l.Length > 0).ToList();
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Only([.. all.Where(static l => l.StartsWith("allow ", StringComparison.Ordinal)).Select(static l => l[6..])]));
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        var (told, answers) = (new StreamWriter(Path.Combine(to, $"{name}-steps.txt")), 0);
        await using var __ = told;
        for (var i = 0; i < all.Count; i++)
        {
            if (!all[i].StartsWith("http", StringComparison.Ordinal)) continue;
            try
            {
                var tab = await conversation.OpenTabAsync(all[i]);
                var (shower, page) = (new PageShower(new(hub, conversation, tab), tab), new Evaluating(hub, conversation, tab));
                await told.WriteLineAsync($"\n==================== {all[i]}");
                for (var first = true; first || i + 1 < all.Count && !all[i + 1].StartsWith("http", StringComparison.Ordinal) && !all[i + 1].StartsWith("allow", StringComparison.Ordinal); first = false)
                {
                    if (!first)
                    {
                        await told.WriteLineAsync($"\n-------------------- {all[++i]}");
                        // A page that goes elsewhere while a script runs does not answer.
                        try { await page.DoAsync(all[i]).WaitAsync(TimeSpan.FromSeconds(8)); } catch (Exception e) when (e is BrowserException or TimeoutException) { }
                    }
                    await Task.Delay(first ? 5000 : 2500);
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var (view, text) = await shower.ShowAsync(null, $"answer {++answers}", static _ => true);
                    await told.WriteLineAsync($"({text.Length} of {view.Characters} characters, {clock.ElapsedMilliseconds} ms, {view.Url})\n{text}");
                }
            }
            catch (BrowserException e) { await told.WriteLineAsync(e.Message); }
        }
    }
}
