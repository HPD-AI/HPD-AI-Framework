using System.Text.RegularExpressions;
using HPD.Agent.ToolHarness.Browser.Page;
using Xunit.Abstractions;

namespace HPD.Agent.ToolHarness.Browser.Tests;

/// <summary>What an agent is told of a page that it knows. Without a browser: a page is written here as an agent sees it, and what is out of sight begins with a °.</summary>
public sealed partial class PageMemoryTests(ITestOutputHelper output)
{
    [GeneratedRegex(@"(?<=^|\[|\[[^\]]* )b\d+\b")]
    private static partial Regex Refs();

    private static PageReading Page(string text, string document = "one", string url = "https://shop.example/a", string? keyboard = null, bool behind = false)
    {
        var lines = text.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries).Select((written, i) =>
        {
            var sight = !written.Contains('°');
            written = written.Replace("°", "");
            var words = written.TrimStart();
            var line = PageLine.Of(Regex.Replace(Refs().Replace(words, "\u0001$0\u0002"), "^(- |\\d+\\. )", "\u0001$1\u0002"), (written.Length - words.Length) / 2);
            var heading = line.Role == "heading" ? int.Parse(line.Text[^2..^1]) : 0;
            var area = line.Role is "navigation" or "main" or "form" or "banner" or "contentinfo" or "dialog";
            return line with { At = i, Sight = sight, Heading = heading, Area = area, Owner = area || heading > 0 || words.StartsWith("in front of"), Controls = Regex.Count(words, @"\[\w|button|textbox") };
        }).ToList();
        return new(document, url, "", 200, false, lines, keyboard, behind, 0, 1, 1, lines.Count, []);
    }

    private string Tell(PageMemory memory, PageReading page, SiteFrames? sites = null, string? part = null, string? answer = null, Func<string, bool>? stands = null)
    {
        var text = PageTeller.Tell(memory, page, sites, part, answer, stands);
        output.WriteLine(text + "\n");
        text.Should().StartWith("keyboard: ");
        return text[(text.IndexOf('\n') + 1)..];
    }

    private string Change(string was, string now)
    {
        var memory = new PageMemory();
        Tell(memory, Page(was)).Should().Be(was.ReplaceLineEndings("\n").Replace("°", ""));
        return Tell(memory, Page(now));
    }

    private const string Basket = """
        b1 navigation "Main"
          - [Home b2]
          - [Orders b3]
        b4 main
          b5 heading "Your basket" = "1"
          row: Item | Price
          row: [Lamp b6] | 12.50
          row: [Mug b7] | 3.00
          Total: 15.50
          b8 textbox "Mail" [required]
          b9 button "Pay"
          b10 heading "Help" = "2"
          Call us. We are here all day, and glad to hear from you.
        """;

    [Fact]
    public void Nothing() => Change(Basket, Basket).Should().Be("Nothing on the page is different.");

    [Theory]
    [InlineData("a counter", "Total: 15.50", "Total: 27.50", "under b5 heading \"Your basket\":\n  ~ Total: 27.50 (was: 15.50)")]
    [InlineData("a menu that opens", "b9 button \"Pay\"", "b9 button \"Pay\" [expanded]\n  b20 menu\n    b21 menuitem \"Card\"\n    b22 menuitem \"Cash\"",
        "under b5 heading \"Your basket\":\n  ~ b9 button \"Pay\" [expanded]\n  + b20 menu\n    + b21 menuitem \"Card\"\n    + b22 menuitem \"Cash\"")]
    [InlineData("an error beside a field", "b8 textbox \"Mail\" [required]", "b8 textbox \"Mail\" [required, invalid] = \"ada\"\n  Please write a mail address",
        "under b5 heading \"Your basket\":\n  ~ b8 textbox \"Mail\" [required, invalid] = \"ada\" (was: [required])\n  + Please write a mail address")]
    [InlineData("a row removed", "  row: [Mug b7] | 3.00\n", "", "under b5 heading \"Your basket\":\n  - row: [Mug b7] | 3.00")]
    [InlineData("a button that says something else", "b9 button \"Pay\"", "b9 button \"Paid\" [disabled]", "under b5 heading \"Your basket\":\n  ~ b9 button \"Paid\" [disabled] (was: \"Pay\")")]
    [InlineData("a state that is gone", "b8 textbox \"Mail\" [required]", "b8 textbox \"Mail\"", "under b5 heading \"Your basket\":\n  ~ b8 textbox \"Mail\" (no longer: [required])")]
    [InlineData("another element that says the same", "b9 button", "b33 button", "Other refs for the same: b9 is now b33")]
    [InlineData("a heading with a number", "Your basket", "Your basket (2)", "in b4 main:\n  ~ b5 heading \"Your basket (2)\" = \"1\" (was: \"Your basket\")")]
    [InlineData("a heading that comes with what is under it", "  b10 heading", "  b30 heading \"News\" = \"2\"\n  None today\n  b10 heading", "under b5 heading \"Your basket\":\n  + b30 heading \"News\" = \"2\"\n  + None today")]
    public void A_little(string what, string was, string now, string told)
    {
        _ = what;
        var before = Basket.ReplaceLineEndings("\n");
        before.Should().Contain(was);
        Change(before, before.Replace(was, now.ReplaceLineEndings("\n"))).Should().Be(told.ReplaceLineEndings("\n"));
    }

    private static string Cards(IEnumerable<int> which) => "b1 heading \"Mugs\" = \"1\"\n" + string.Join('\n', which.Select(static n => $"Mug number {n} | ${n * 7 % 50}\nb{n + 100} button \"Add\""));

    [Fact]
    public void A_row_in_a_long_list_is_the_one_that_came()
    {
        // Nothing but the place tells one "Add" from another.
        var was = Cards(Enumerable.Range(1, 200));
        Change(was, was.Replace("Mug number 90 |", "Tea pot | $9\nb900 button \"Add\"\nMug number 90 |")).Should().Be("under b1 heading \"Mugs\":\n  + Tea pot | $9\n  + b900 button \"Add\"");
        // The same with new elements for all: nobody sees that, but the refs are others.
        var anew = Regex.Replace(was, @"\bb(\d{3})\b", static m => $"b{int.Parse(m.Groups[1].Value) + 1000}").Replace("Mug number 90 |", "Tea pot | $9\nb900 button \"Add\"\nMug number 90 |");
        Change(was, anew).Should().Be("under b1 heading \"Mugs\":\n  + Tea pot | $9\n  + b900 button \"Add\"\nOther refs for the same: b101 to b300 are now b1101 to b1300");
    }

    [Fact]
    public void Another_order_is_not_new()
    {
        static string Rows(IEnumerable<int> which) => "b1 heading \"Mugs\" = \"1\"\n" + string.Join('\n', which.Select(static n => $"row: Mug {n} | [Add b{n + 100}]"));
        var told = Change(Rows(Enumerable.Range(1, 40)), Rows(Enumerable.Range(1, 40).Reverse()));
        told.Should().Be("under b1 heading \"Mugs\":\n  ~ 39 lines stand in another order, now first: row: Mug 40 | [Add b140] / row: Mug 39 | [Add b139] / row: Mug 38 | [Add b138] [from 1]");
    }

    [Fact]
    public void The_same_words_elsewhere_are_told()
    {
        // Under one heading, and no part of it has a ref: a comparison of words alone finds nothing here.
        var told = Change("b1 textbox \"Name\"\nRequired\nb2 textbox \"Mail\"\nb3 textbox \"City\"\nWe write to you at once.", "b1 textbox \"Name\"\nb2 textbox \"Mail\"\nRequired\nb3 textbox \"City\"\nWe write to you at once.");
        told.Should().Be("~ moved, now after b2 textbox \"Mail\": Required");
        Change("b1 heading \"Ada\" = \"2\"\n1\nb2 heading \"Bob\" = \"2\"\n2\nb3 heading \"Cleo\" = \"2\"\nNo points", "b1 heading \"Ada\" = \"2\"\n2\nb2 heading \"Bob\" = \"2\"\n3\nb3 heading \"Cleo\" = \"2\"\nNo points")
            .Should().Be("under b1 heading \"Ada\":\n  ~ 2 (was: 1)\nunder b2 heading \"Bob\":\n  ~ 3 (was: 2)");
    }

    [Fact]
    public void Two_buttons_that_change_places_in_words()
    {
        const string page = "Ada is here since May\nb1 button \"Follow\"\nBob is here since June\nb2 button \"Following\"\nAnd others";
        Change(page, page.Replace("\"Follow\"", "\"X\"").Replace("\"Following\"", "\"Follow\"").Replace("\"X\"", "\"Following\"")).Should().Be("~ b1 button \"Following\" (was: \"Follow\")\n~ b2 button \"Follow\" (was: \"Following\")");
    }

    [Fact]
    public void One_of_several_that_are_called_alike_says_which()
    {
        const string page = "b1 button \"Blue mug\"\n$12\nb2 button \"Add\"\nb3 button \"Red mug\"\n$12\nb4 button \"Add\"\nb5 checkbox \"Done\"\n  Milk\nb6 checkbox \"Done\"\n  Bread";
        Change(page, page.Replace("b4 button \"Add\"", "b9 button \"Remove\"").Replace("b6 checkbox \"Done\"", "b6 checkbox \"Done\" [checked]"))
            .Should().Be("~ b9 button \"Remove\" (was: \"Add\") (after: b3 button \"Red mug\")\n~ b6 checkbox \"Done\" [checked] (with: Bread)");
        Change(page, page.Replace("\nb5 checkbox \"Done\"\n  Milk", "")).Should().Be("- b5 checkbox \"Done\" and in it: Milk");
    }

    [Fact]
    public void A_clock_is_one_line()
    {
        var memory = new PageMemory();
        Tell(memory, Page(Basket + "\n12:59:59"));
        for (var i = 0; i < 3; i++) Tell(memory, Page(Basket + $"\n13:00:0{i}")).Should().Be($"~ 13:00:0{i} (was: {(i == 0 ? "12:59:59" : $"13:00:0{i - 1}")})");
    }

    [Fact]
    public void A_dialog_and_the_page_when_it_is_closed()
    {
        var memory = new PageMemory();
        Tell(memory, Page(Basket));
        const string dialog = "b40 dialog \"Delete?\" [modal]\n  Ada is gone then.\n  b41 button \"Yes\"";
        Tell(memory, Page(dialog, behind: true)).Should().Be("A dialog is open, and only what is in it can be used:\n" + dialog.ReplaceLineEndings("\n"));
        Tell(memory, Page(dialog, behind: true)).Should().Be("Nothing on the page is different.");
        Tell(memory, Page(Basket.Replace("15.50", "12.50"))).Should().Be("The dialog is closed.\nunder b5 heading \"Your basket\":\n  ~ Total: 12.50 (was: 15.50)");
        // A page that is known only by its dialog is new.
        var other = new PageMemory();
        Tell(other, Page(dialog, behind: true));
        Tell(other, Page(Basket)).Should().Be(Basket.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void What_lies_over_the_page_is_one_thing_that_goes()
    {
        var cookies = "in front of the page:\n  We use cookies.\n  b50 button \"Accept\"\n  b51 button \"Reject\"\n" + Basket.ReplaceLineEndings("\n");
        Change(cookies, Basket).Should().Be("- in front of the page: and the 3 lines in it: We use cookies.");
        // A menu of the page that opens over it was there before.
        var open = "in front of the page:\n  b1 navigation \"Main\"\n    - [Home b2]\n    - [Orders b3]\n    - [Help b99]\n" + Basket.ReplaceLineEndings("\n")[(Basket.ReplaceLineEndings("\n").IndexOf("b4 main"))..];
        Change(Basket, open).Should().Be("~ in front of the page now: b1 navigation \"Main\"\nin b1 navigation \"Main\":\n  + [Help b99]");
        Change(open, Basket).Should().Be("~ no longer in front of the page: b1 navigation \"Main\"\nin b1 navigation \"Main\":\n  - [Help b99]");
        Change(Basket, cookies).Should().Be("+ in front of the page:\n  + We use cookies.\n  + b50 button \"Accept\"\n  + b51 button \"Reject\"");
    }

    [Fact]
    public void A_tab_panel_that_is_exchanged()
    {
        static string Panel(string words, int from) => Basket.ReplaceLineEndings("\n") + "\nb60 heading \"Lamp\" = \"2\"\n" + string.Join('\n', Enumerable.Range(0, 7).Select(i => $"{words} {(char)('a' + i)}{from + i}"));
        var told = Change(Panel("Seen by", 1), Panel("Sold to people in", 30));
        told.Should().StartWith("under b60 heading \"Lamp\":\n").And.Contain("+ Sold to people in a30").And.Contain("+ Sold to people in g36").And.Contain("- Seen by a1").And.Contain("- 4 more lines").And.NotContain("basket");
    }

    [Fact]
    public void When_much_is_different_all_is_shown()
    {
        static string Words(int from, int count) => string.Join('\n', Enumerable.Range(from, count).Select(static n => $"Item {n} costs {n * 3} and is made of {(char)('a' + n % 26)}{n}"));
        var memory = new PageMemory();
        Tell(memory, Page(Words(0, 40)));
        var half = Tell(memory, Page(Words(15, 40).Replace("Item 2", "Thing of 2")));
        half.Should().StartWith("Much of the page is different, so here is all of it; * is new.").And.Contain("\n* Item 54 costs").And.Contain("\nItem 31 costs");
        Tell(memory, Page("b9 heading \"Else\" = \"1\"\n" + Words(900, 40))).Should().StartWith("Nearly all of the page is different:\nb9 heading").And.NotContain("* ");

        // Another document: all of it, and with * at the same address.
        Tell(memory, Page(Words(0, 40), "two", "https://shop.example/b")).Should().StartWith("Item 0 costs");
        Tell(memory, Page("Wrong password\n" + Words(0, 40), "three", "https://shop.example/b#x")).Should().StartWith("The page was loaded anew; * is new. Refs from before are gone:\n* Wrong password\nItem 0");
        Tell(memory, Page("Wrong password\n" + Words(0, 40), "four", "https://shop.example/b")).Should().StartWith("The page was loaded anew and says the same.");
    }

    [Fact]
    public void A_page_that_loads_more_is_not_shown_again()
    {
        static string Posts(int count) => "b1 heading \"Posts\" = \"1\"\n" + string.Join('\n', Enumerable.Range(0, count).Select(static n => $"Post {n} says {new string((char)('a' + n % 26), 60)} {n}\nb{n + 10} button \"Reply\""));
        var memory = new PageMemory();
        Tell(memory, Page(Posts(40)));
        var told = Tell(memory, Page(Posts(110)));
        told.Length.Should().BeLessThanOrEqualTo(PageTeller.MaxChanges);
        told.Should().Contain("+ Post 40 says").And.Contain("+ Post 109 says").And.NotContain("Post 39 says").And.MatchRegex(@"… \d+ more lines, \d+ to click or fill in \[from \d+\]");
        var from = int.Parse(Regex.Match(told, @"from (\d+)").Groups[1].Value);
        Page(Posts(110)).Lines[from].Text.Should().NotBe(Page(Posts(110)).Lines[from - 1].Text);
        told.Should().NotContain(Page(Posts(110)).Lines[from].Text + "\n").And.Contain(Page(Posts(110)).Lines[from - 1].Text, "it goes on where the text stops");
        // What was only counted was not seen, and is news when it comes into sight.
        Tell(memory, Page(Posts(110))).Should().Contain(Page(Posts(110)).Lines[from].Text);
    }

    [Fact]
    public void What_comes_into_sight_for_the_first_time_is_news()
    {
        string Long(int top) => "b1 heading \"Book\" = \"1\"\n" + string.Join('\n', Enumerable.Range(0, 300).Select(n => $"{(n >= top && n < top + 20 ? "" : "°")}Line {n} {new string('x', 60)}"));
        var memory = new PageMemory();
        Tell(memory, Page(Long(0))).Should().Contain("Line 19 ").And.NotContain("Line 20 ").And.Contain("… 280 more lines [from 21]");
        var told = Tell(memory, Page(Long(15)));
        told.Should().Contain("+ Line 20 ").And.Contain("+ Line 34 ").And.NotContain("Line 19 ").And.NotContain("Line 35 ");
        Tell(memory, Page(Long(0))).Should().Be("Nothing on the page is different.", "it has seen that");
        // What it never saw has not gone for it.
        Tell(memory, Page(string.Join('\n', Long(0).Split('\n').SkipLast(100)))).Should().Be("Nothing on the page is different.");
    }

    [Fact]
    public void Of_a_screen_that_is_too_full_the_end_is_kept_too()
    {
        var page = Page("b1 heading \"Sheet\" = \"1\"\n" + string.Join('\n', Enumerable.Range(0, 400).Select(static n => $"Cell {n} {new string('x', 60)}")) + "\nb2 button \"Send\"");
        var text = Tell(new(), page);
        text.Length.Should().BeLessThan(12_200);
        text.Should().Contain("Cell 0 ").And.Contain("Cell 399 ").And.EndWith("b2 button \"Send\"").And.MatchRegex(@"\n… \d+ more lines \[from \d+\]\n");
    }

    [Fact]
    public void A_long_line_says_what_is_different_in_it()
    {
        var words = string.Join(' ', Enumerable.Range(0, 300).Select(static n => $"word{n}"));
        var told = Change(Basket + "\n" + words, Basket + "\n" + words.Replace("word150 ", "other "));
        told.Length.Should().BeLessThan(300);
        told.Should().Contain(" other ").And.Contain("word0 ").And.Contain("[from 13]").And.EndWith("(was: word150)");
    }

    [Fact]
    public void A_site_shows_its_menu_once()
    {
        var menu = "b1 navigation \"Main\"\n" + string.Join('\n', Enumerable.Range(1, 30).Select(static n => $"  - [Part {n} b{n + 1}]"));
        string Anew(string text, int by) => Regex.Replace(text, @"\bb(\d+)\b", m => $"b{int.Parse(m.Groups[1].Value) + by}");
        var (memory, sites, standing) = (new PageMemory(), new SiteFrames(), true);
        string Show(string text, int n, string url) => Tell(memory, Page(text, $"d{n}", url), sites, null, $"answer {n}", _ => standing);
        Show(menu + "\nFirst page", 1, "https://shop.example/1").Should().Contain("Part 30");
        Show(Anew(menu, 100) + "\nSecond page", 2, "https://www.shop.example/2").Should().Be("b101 navigation \"Main\", the same as before (30 to click or fill in) [on b101]\nSecond page");
        // What is different in it is why one looks there.
        Show(Anew(menu, 200).Replace("Part 7 ", "Part 7 (1) ") + "\nThird page", 3, "https://shop.example/3").Should().Contain("Part 7 (1)").And.Contain("Part 30");
        Show(Anew(menu, 300) + "\nAnother site", 4, "https://else.example/").Should().Contain("Part 30");
        standing = false;
        Show(Anew(menu, 400) + "\nFourth page", 5, "https://shop.example/5").Should().Contain("Part 30", "the earlier answer is not there any more");
        // Nor is what was shown of this page, so it is shown again.
        Show(Anew(menu, 400) + "\nFourth page", 5, "https://shop.example/5").Should().Contain("Part 30");
        // Nobody says whether it stands.
        Tell(memory, Page(Anew(menu, 500), "d6", "https://shop.example/6"), sites).Should().Contain("Part 30");
    }

    [Fact]
    public void Only_a_part()
    {
        var memory = new PageMemory();
        Tell(memory, Page(Basket));
        var now = Basket.ReplaceLineEndings("\n").Replace("15.50", "9.50").Replace("Call us.", "Write to us.").Replace("  row: [Mug b7] | 3.00\n", "").Replace("Orders", "Orders (1)");
        Tell(memory, Page(now), part: "b10").Should().Be("under b10 heading \"Help\":\n  ~ Write to us. We are here all day, and glad to hear from you. (was: Call)");
        Tell(memory, Page(now), part: "b10").Should().Be("Nothing in it is different.");
        Tell(memory, Page(now), part: "b3").Should().Be("in b1 navigation \"Main\":\n  ~ [Orders (1) b3] (was: [Orders])");
        Tell(memory, Page(now)).Should().Be("under b5 heading \"Your basket\":\n  - row: [Mug b7] | 3.00\n  ~ Total: 9.50 (was: 15.50)", "the rest is still news");
        Tell(memory, Page(now)).Should().Be("Nothing on the page is different.");
        FluentActions.Invoking(() => Tell(memory, Page(now), part: "b77")).Should().Throw<Connection.BrowserException>();
    }

    [Fact]
    public void A_very_long_page_takes_no_time()
    {
        static string Rows(int round) => "b1 heading \"Rows\" = \"1\"\n" + string.Join('\n', Enumerable.Range(0, 20_000).Select(n => n % 3 == round ? $"row: {n} | {n * 7 + round}" : $"row: Name {n} | [Open b{n + 10}]"));
        var memory = new PageMemory();
        var pages = Enumerable.Range(0, 3).Select(static n => Page(Rows(n))).ToList();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        foreach (var page in pages) PageTeller.Tell(memory, page).Length.Should().BeLessThan(13_000);
        output.WriteLine($"{clock.ElapsedMilliseconds} ms");
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Whatever_changes_it_keeps_to_its_size_and_every_line_is_told(int seed)
    {
        var random = new Random(seed);
        List<string> page = [.. Enumerable.Range(1, 150).Select(static n => n % 15 == 0 ? $"b{n} heading \"Part {n}\" = \"{n % 2 + 2}\"" : $"b{n} button \"Do {n}\"")];
        var (memory, next) = (new PageMemory(), 1000);
        Tell(memory, Page(string.Join('\n', page)));
        for (var round = 0; round < 60; round++)
        {
            var added = new List<string>();
            for (var i = random.Next(1, 8); i > 0; i--)
                switch (random.Next(3))
                {
                    case 0: page.RemoveAt(random.Next(page.Count)); break;
                    case 1: added.Add($"b{++next} button \"New {next}\""); page.Insert(random.Next(page.Count), added[^1]); break;
                    default: var at = random.Next(page.Count); added.Remove(page[at]); page[at] = Regex.Replace(page[at], "(Do|New|Part|Now) ", $"Now {round} "); break;
                }
            var text = PageTeller.Tell(memory, Page(string.Join('\n', page)));
            text.Length.Should().BeLessThan(PageTeller.MaxChanges + 100);
            foreach (var line in added.Where(page.Contains)) text.Should().Contain(line);
            PageTeller.Tell(memory, Page(string.Join('\n', page))).Should().EndWith("Nothing on the page is different.");
        }
    }
}
