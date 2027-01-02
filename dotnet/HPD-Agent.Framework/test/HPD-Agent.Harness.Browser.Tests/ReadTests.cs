using HPD.Agent.ToolHarness.Browser.Connection;
using HPD.Agent.ToolHarness.Browser.Page;
using HPD.Agent.ToolHarness.Browser.Vocabulary;
using HPD.Environment.Contracts;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>Finding and reading parts of a page, which has to give the same in every browser.</summary>
public sealed class ReadTests(ITestOutputHelper output)
{
    private static string Card(string name, string button) => $"<div class=card><h3>{name}</h3><p>Nice one</p>{button}</div>";

    private static readonly string Shop = $"""
        <!doctype html><meta charset=utf-8><title>Shop</title><nav aria-label=Main><a href="https://example.com/home">Home</a></nav><main>
        <h1>Mugs</h1>{Card("Blue mug", "<button>Add</button>")}{Card("Red mug", "")}{Card("Green mug", "<button>Add</button>")}
        <h2>People</h2><table><tr><td>Ada<td><button>Delete</button><tr><td>Bob<td><button>Delete</button></table>
        <label>Size <select><option>S<option selected>M<option disabled>L</select></label><p>It costs $12.50 and $3, not £4.</p>
        <iframe title=Pay srcdoc="<h2>Pay here</h2><label>Card <input required placeholder='1234' maxlength=16></label><button>Pay now</button>"></iframe></main>
        """;

    private async Task<T> RefusedAsync<T>(Func<Task<T>> act, Refusal refusal, Action<BrowserException> and)
    {
        var said = (await FluentActions.Awaiting(act).Should().ThrowAsync<BrowserException>()).Which;
        output.WriteLine($"{said.Refusal}: {said.Message} {said.Hint} {string.Join(" | ", said.Things?.Select(static o => o.ToString()) ?? [])}");
        said.Refusal.Should().Be(refusal);
        and(said);
        return default!;
    }

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("edge")]
    [InlineData("firefox")]
    public async Task Things_are_found_by_their_words(string name)
    {
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        var reader = new PageReader(hub, conversation, await conversation.OpenTabAsync(PageTests.Address(Shop)));
        var view = await PageTests.UntilAsync(reader, static v => v.Text.Contains("Pay now"));
        output.WriteLine(view.Text);
        string RefIn(string words) => System.Text.RegularExpressions.Regex.Match(view.Lines.First(l => l.Contains(words)), @"\bb\d+\b").Value;

        // One of several, by what is beside it. A card without the button has none: the one of its neighbour is not meant.
        var add = await reader.WhichAsync(new() { Name = "Add", In = new() { Text = "Green mug" } });
        add.On.Should().BeEquivalentTo(new On { Ref = add.Ref, Role = "button", Name = "Add" });
        add.Under.Should().Be("Green mug");
        await RefusedAsync(() => reader.WhichAsync(new() { Name = "Add", In = new() { Text = "Red mug" } }), Refusal.NotFound, static e => e.Message.Should().Be("The page shows no thing 'Add' in what holds a thing with the words 'Red mug'."));
        (await reader.WhichAsync(new() { Role = "button", Name = "Delete", In = new() { Text = "Ada" } })).Text.Should().Be("Ada Delete");

        // Several are refused and named, and what names one can be given back.
        On second = null!;
        await RefusedAsync(() => reader.WhichAsync(new() { Name = "delete" }), Refusal.AmbiguousTarget, e => { e.Things.Should().HaveCount(2); second = e.Things![1]; });
        second.In!.Text.Should().Contain("Bob");
        (await reader.WhichAsync(second)).Ref.Should().Be(second.Ref);
        (await reader.WhichAsync(new() { Name = "Delete", Nth = 1 })).Ref.Should().Be(second.Ref);

        // In a frame as anywhere.
        var pay = await reader.WhichAsync(new() { Name = "Pay now" });
        pay.Ref.Should().Be(RefIn("button \"Pay now\""));
        pay.Under.Should().Be("Pay here");
        (await reader.WhichAsync(new() { Ref = pay.Ref })).Place.Frame.Should().Be(pay.Place.Frame);

        // A ref and words: both have to fit.
        await RefusedAsync(() => reader.WhichAsync(new() { Ref = pay.Ref, Name = "Cancel" }), Refusal.StaleElement, e => e.Things.Should().ContainSingle().Which.Name.Should().Be("Pay now"));
        await RefusedAsync(() => reader.WhichAsync(new() { Ref = "b9999" }), Refusal.StaleElement, static e => e.Message.Should().StartWith("b9999 is not on the page"));

        // For who looks: all of them, frames too.
        var (found, total, unread) = await reader.FindAsync(new() { Role = "button" }, null, 3, false);
        (found.Count, total, unread.Count).Should().Be((3, 5, 0));
        var (prices, many, _) = await reader.FindAsync(null, @"\$\d+(\.\d\d)?", 10, false);
        output.WriteLine(prices[0].ToString());
        (prices.Count, many).Should().Be((1, 1), "both are in one paragraph");
        prices[0].Text.Should().Contain("$12.50 and $3");
        (await reader.FindAsync(new() { Role = "link" }, null, 10, true)).Found.Should().ContainSingle().Which.Address.Should().Be("https://example.com/home");
        (await reader.FindAsync(new() { Text = "nowhere" }, null, 10, true)).Should().BeEquivalentTo((Array.Empty<PageFind>(), 0, Array.Empty<string>()));
        (await reader.FindAsync(null, "(a+)+$", 10, false)).Total.Should().BeGreaterThan(0, "no pattern takes forever here");

        // What repeats, from anything in it.
        var cards = await reader.RowsAsync(new() { Text = "Red mug" }, null, 0, 50, false);
        cards.Rows.All.Select(static r => r.Cells[0]).Should().Equal("Blue mug | Nice one | Add", "Red mug | Nice one", "Green mug | Nice one | Add");
        (await reader.RowsAsync(new() { Role = "table" }, null, 1, 50, false)).Rows.All.Should().ContainSingle().Which.Cells.Should().Equal("Bob", "Delete");
        await RefusedAsync(() => reader.RowsAsync(new() { Name = "Card" }, null, 0, 50, false), Refusal.NotFound, static _ => { });

        // A part in full, and of one thing everything.
        var table = await reader.TreeAsync(new() { Ref = RefIn(" table") });
        table.Lines.Should().HaveCount(3);
        (await reader.TreeAsync(new() { Role = "combobox" })).Text.Should().Contain("options: S | M | L (disabled)").And.Contain("value: M").And.Contain("place: ").And.Contain("source: <select>");
        (await reader.TreeAsync(new() { Name = "Card" })).Text.Should().Contain("takes: placeholder 1234, maxlength 16, required").And.Contain("refused: ");
        (await reader.TreeAsync(new() { Role = "webarea", Name = "Pay" })).Text.Should().Contain("heading \"Pay here\"").And.NotContain("Mugs");
        var outline = await reader.TreeAsync(null, depth: 1);
        output.WriteLine("\n" + outline.Text);
        outline.Text.Should().Contain("heading \"Mugs\"").And.Contain("heading \"Pay here\"").And.NotContain("Nice one");
        var used = await reader.TreeAsync(null, interactive: true);
        used.Text.Should().Contain("Pay now").And.Contain("heading \"Green mug\"").And.NotContain("It costs");

        // From a line on, until the end.
        var (lines, from) = (new List<string>(), (int?)0);
        for (var i = 0; from is { } start && i < 20; i++)
        {
            var part = await reader.TreeAsync(null, start, max: 400);
            lines.AddRange(part.Lines);
            from = part.Next;
        }
        from.Should().BeNull();
        lines.Count(static l => l.Contains("Nice one")).Should().Be(3);
        lines.Should().OnlyHaveUniqueItems(static l => l.Contains('e') && l.Contains("button") ? l : Guid.NewGuid().ToString(), "nothing is shown twice");
    }

    [SkippableTheory]
    [InlineData("shell")]
    [InlineData("firefox")]
    public async Task A_text_is_read_without_what_is_around_it(string name)
    {
        var (session, browser) = await PageTests.OpenAsync(name, SandboxInternet.Blocked);
        await using var _ = session;
        var hub = await BrowserHub.ForAsync(browser);
        await using var conversation = await hub.OpenConversationAsync();
        var words = string.Concat(Enumerable.Range(1, 90).Select(static n => $"<p>Paragraph {n} tells of the sea, and of the ships on it, which is a long story and well worth reading to its end.</p>"));
        var page = $"<title>Sea</title><nav><a href=/a>Home</a> <a href=/b>Shop</a></nav><article><h1>The sea</h1>{words}<h2>Ships</h2><ul><li>Old<li>New</ul><h2>Ports</h2><p>Few.</p></article><footer><a href=/c>Imprint</a></footer>";
        var reader = new PageReader(hub, conversation, await conversation.OpenTabAsync(PageTests.Address(page)));
        await PageTests.UntilAsync(reader, static v => !v.Loading && v.Title == "Sea");

        var (all, total, next) = await reader.TextAsync(null, 0);
        all.Should().StartWith("# The sea\n\nParagraph 1 tells").And.NotContain("Shop");
        next.Should().NotBeNull();
        for (var i = 0; next is { } from && i < 5; i++)
        {
            var part = await reader.TextAsync(null, from);
            all += part.Text;
            next = part.Next;
        }
        all.Length.Should().Be(total);
        all.Should().EndWith("Few.").And.NotContain("Imprint");
        (await reader.TextAsync(new() { Role = "heading", Name = "Ships" }, 0)).Text.Should().Be("## Ships\n\n- Old\n- New");

        // For a moment a page that is being made has nothing in it at all.
        var bare = new PageReader(hub, conversation, await conversation.OpenTabAsync(PageTests.Address("<title>Bare</title><p>Gone</p><script>document.documentElement.remove()</script>")));
        (await PageTests.UntilAsync(bare, static v => !v.Loading && v.Lines.Count == 0)).Lines.Should().BeEmpty();
        (await bare.TreeAsync(null)).Lines.Should().BeEmpty();
        (await bare.TextAsync(null, 0)).Should().Be(("", 0, null));
        (await bare.FindAsync(new() { Text = "Gone" }, null, 5, false)).Total.Should().Be(0);

        // A page that is only a frame around it.
        var framed = new PageReader(hub, conversation, await conversation.OpenTabAsync(PageTests.Address($"<title>Mail</title><p>Inbox</p><iframe srcdoc=\"{words}\"></iframe>")));
        await PageTests.UntilAsync(framed, static v => v.Text.Contains("Paragraph 1"));
        (await framed.TextAsync(null, 0)).Text.Should().StartWith("Paragraph 1 tells");
    }
}
