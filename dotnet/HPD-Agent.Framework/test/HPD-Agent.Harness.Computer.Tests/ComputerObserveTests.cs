using System.Text.Json;
using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The Observe actions over a fake accessibility backend: refs, outline, find, live reads and their evidence.</summary>
public sealed class ComputerObserveTests
{
    private static readonly ObserveOptions Options = new(TimeSpan.FromSeconds(5), 400);

    [Fact]
    public async Task Windows_get_refs_and_list_what_their_app_did_not_answer()
    {
        var (a11y, refs) = (new Desk(), new ObserveState());
        var result = await ComputerObserver.RunAsync(a11y, refs, new ObserveWindows(), Options, default);

        result.Ok.Should().BeTrue();
        result.Windows.Should().ContainSingle();
        var w = result.Windows![0];
        w.Ref.Should().Be("w1");
        w.Title.Should().Be("Report - Editor");
        w.Bounds.Should().BeNull();
        w.Unknown.Should().Equal("bounds");
        result.Complete.Should().BeFalse("one app did not answer");
        result.Issues.Should().ContainSingle().Which.Should().Contain("did not answer");
    }

    [Fact]
    public async Task The_first_look_waits_for_a_page_that_is_not_laid_out_yet()
    {
        var (a11y, refs, reads) = (new Desk(), new ObserveState(), 0);
        a11y.Nodes.Clear();
        a11y.Nodes.AddRange([Desk.Node(0, null, 0, Role.Window, "Page"), Desk.Node(1, 0, 1, Role.WebArea, "Page"), Desk.Node(2, 1, 2, Role.Button, "Save", present: [State.Hidden])]);
        a11y.OnRead = () => { if (++reads == 3) a11y.Nodes[2] = Desk.Node(2, 1, 2, Role.Button, "Save"); };
        await ComputerObserver.RunAsync(a11y, refs, new ObserveWindows(), Options, default);
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveTree("w1"), Options, default)).Tree!.Outline.Should().Contain("button \"Save\"");
        reads.Should().Be(3);
    }

    [Fact]
    public async Task The_first_look_waits_for_a_page_that_has_no_elements_yet()
    {
        var (a11y, refs, reads) = (new Desk(), new ObserveState(), 0);
        a11y.Nodes.Clear();
        a11y.Nodes.AddRange([Desk.Node(0, null, 0, Role.Window, "Page"), Desk.Node(1, 0, 1, Role.WebArea, null), Desk.Node(2, 0, 1, Role.Button, "Reload")]);
        a11y.OnRead = () =>
        {
            if (++reads != 3) return;
            a11y.Nodes[1] = Desk.Node(1, 0, 1, Role.WebArea, "Page");
            a11y.Nodes.Insert(2, Desk.Node(3, 1, 2, Role.Button, "Save"));
        };
        await ComputerObserver.RunAsync(a11y, refs, new ObserveWindows(), Options, default);
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveTree("w1"), Options, default)).Tree!.Outline.Should().Contain("button \"Save\"");
        reads.Should().Be(3);
    }

    [Fact]
    public async Task A_tree_is_an_outline_of_refs_with_evidence_and_the_same_refs_every_time()
    {
        var (a11y, refs) = (new Desk(), new ObserveState());
        await ComputerObserver.RunAsync(a11y, refs, new ObserveWindows(), Options, default);
        var first = (await ComputerObserver.RunAsync(a11y, refs, new ObserveTree("w1"), Options, default)).Tree!;

        first.Outline.Should().Be(
            "w1 \"Report - Editor\"  walked 5 (complete)  shown 5  folded 0  omitted 0 in 0 places\n" +
            "e1 window \"Report - Editor\"\n" +
            "  e2 button \"Save\" [focused]\n" +
            "  e3 textbox \"Title\" = \"Q3 report\"\n" +
            "  e4 textbox \"Password\" [secure]\n" +
            "  e5 button (unknown: name, state:disabled)\n");
        first.Viewed.Should().Be(5);
        first.Omissions.Should().BeEmpty();
        first.Complete.Should().BeTrue();
        first.Elements[2].Parent.Should().Be("e1");
        first.Elements[3].Value.Should().BeNull("a secure field's value is never read, and absent is not unknown");
        first.Elements[3].Unknown.Should().BeNull();

        var again = (await ComputerObserver.RunAsync(a11y, refs, new ObserveTree("w1"), Options, default)).Tree!;
        again.Elements.Select(e => e.Ref).Should().Equal(first.Elements.Select(e => e.Ref), "the same element keeps its ref");
    }

    [Fact]
    public async Task Find_matches_role_state_and_text_and_counts_what_the_limit_cut()
    {
        var (a11y, refs) = (new Desk(), new ObserveState());
        await ComputerObserver.RunAsync(a11y, refs, new ObserveWindows(), Options, default);

        var buttons = await ComputerObserver.RunAsync(a11y, refs, new ObserveFind("w1", Role: "button", Limit: 1), Options, default);
        buttons.Matches.Should().ContainSingle().Which.Name.Should().Be("Save");
        buttons.Total.Should().Be(2);

        (await ComputerObserver.RunAsync(a11y, refs, new ObserveFind("w1", State: "focused"), Options, default))
            .Matches.Should().ContainSingle().Which.Ref.Should().Be("e2");
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveFind("w1", Text: "q3"), Options, default))
            .Matches.Should().ContainSingle().Which.Name.Should().Be("Title", "text matches the value too, case-insensitively");

        var bad = await ComputerObserver.RunAsync(a11y, refs, new ObserveFind("w1", Role: "thingy"), Options, default);
        bad.Ok.Should().BeFalse();
        bad.Error!.Code.Should().Be("invalid_argument");
    }

    [Fact]
    public async Task Read_resolves_the_ref_live_and_keeps_each_property_evidence()
    {
        var (a11y, refs) = (new Desk(), new ObserveState());
        await ComputerObserver.RunAsync(a11y, refs, new ObserveWindows(), Options, default);
        await ComputerObserver.RunAsync(a11y, refs, new ObserveTree("w1"), Options, default);

        var read = await ComputerObserver.RunAsync(a11y, refs, new ObserveRead(["e4"], ["value", "placeholder"]), Options, default);
        var one = read.Read!.Single();
        one.Values.Should().BeEquivalentTo(new Dictionary<string, string> { ["placeholder"] = "p:n4" });
        one.None.Should().BeEquivalentTo(new Dictionary<string, string> { ["value"] = "secure: never read" });
        one.Unknown.Should().BeNull();
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveRead(["e4"], ["role", "states"]), Options, default)).Read!.Single().Values!.Keys.Should().Equal("role", "states");
        a11y.Resolved.Should().Contain("n4", "the identity is found again before reading");

        var all = (await ComputerObserver.RunAsync(a11y, refs, new ObserveRead(["e3"]), Options, default)).Read!.Single();
        all.Values!.Keys.Concat(all.Unknown?.Keys ?? []).Should().Contain(["name", "value"], "asked for nothing in particular, what there is comes back");

        a11y.Gone.Add("n3");
        var stale = await ComputerObserver.RunAsync(a11y, refs, new ObserveRead(["e3"]), Options, default);
        stale.Error!.Code.Should().Be("stale_element");
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveRead(["e3"], ["colour"]), Options, default)).Error!.Code.Should().Be("invalid_argument");
    }

    [Fact]
    public async Task Unknown_refs_are_refused_with_what_to_use()
    {
        var (a11y, refs) = (new Desk(), new ObserveState());
        var tree = await ComputerObserver.RunAsync(a11y, refs, new ObserveTree("w9"), Options, default);
        tree.Error!.Code.Should().Be("unknown_ref");
        tree.Error.Hint.Should().Contain("windows action");
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveText("e77"), Options, default)).Error!.Code.Should().Be("unknown_ref");
    }

    [Fact]
    public async Task Text_pages_and_tables_read_through_the_element()
    {
        var (a11y, refs) = (new Desk(), new ObserveState());
        await ComputerObserver.RunAsync(a11y, refs, new ObserveWindows(), Options, default);
        await ComputerObserver.RunAsync(a11y, refs, new ObserveTree("w1"), Options, default);

        var text = await ComputerObserver.RunAsync(a11y, refs, new ObserveText("e3"), Options, default);
        text.Text.Should().Be(new TextView("Q3 report", 0, 9, null));

        var cell = await ComputerObserver.RunAsync(a11y, refs, new ObserveTable("e1", "cell_at", "2,1"), Options, default);
        cell.Cells.Should().Equal("2,1");
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveTable("e1", "everything"), Options, default)).Error!.Code.Should().Be("invalid_argument");
    }

    [Fact]
    public async Task A_spreadsheets_block_is_asked_and_answered_in_its_own_names()
    {
        var (a11y, refs) = (new Desk { CellsNamed = true }, new ObserveState());
        await ComputerObserver.RunAsync(a11y, refs, new ObserveWindows(), Options, default);
        await ComputerObserver.RunAsync(a11y, refs, new ObserveTree("w1"), Options, default);

        var block = await ComputerObserver.RunAsync(a11y, refs, new ObserveTable("e1", "cells", At: "B3"), Options, default);
        block.Rows!.Select(r => $"{r.Row}: {string.Join('|', r.Cells)}").Should().Equal("3: 2,1", "4: ", "5: 4,1", "6: 5,1");
        block.Note.Should().Contain("the table ends at row 6").And.Contain("start at column B").And.Contain("\"at\":\"B3\"");
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveTable("e1", "cells"), Options, default)).Ok.Should().BeTrue("the start is the same in both ways");
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveTable("e1", "cell_at", At: "B5"), Options, default)).Cells.Should().Equal("4,1");
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveTable("e1", "cell_at", "4,1"), Options, default)).Error!.Message.Should().Contain("B5");
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveTable("e1", "cells", At: "five"), Options, default)).Error!.Code.Should().Be("invalid_argument");
    }

    [Fact]
    public async Task A_block_of_cells_comes_as_rows_of_text()
    {
        var (a11y, refs) = (new Desk(), new ObserveState());
        await ComputerObserver.RunAsync(a11y, refs, new ObserveWindows(), Options, default);
        await ComputerObserver.RunAsync(a11y, refs, new ObserveTree("w1"), Options, default);

        var block = await ComputerObserver.RunAsync(a11y, refs, new ObserveTable("e1", "cells", "2,0"), Options, default);
        block.Rows!.Select(r => $"{r.Row}: {string.Join('|', r.Cells)}").Should().Equal(["2: 2,0|2,1", "3: ", "4: 4,0|4,1", "5: 5,0|5,1"], "a row missing without a word is counted over");
        block.Note.Should().Be("the table ends at row 5; act on a cell with cell, e.g. {\"table\":\"e1\",\"at\":\"2,0\"}");
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveTable("e1", "cells", "9,0"), Options, default)).Error!.Code.Should().Be("no_table");
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveTable("e1", "cells", Rows: 100, Columns: 50), Options, default)).Error!.Code.Should().Be("invalid_argument");
    }

    [Fact]
    public async Task A_document_without_a_text_of_its_own_is_read_through_its_paragraphs()
    {
        var (desk, host) = await ActRunnerTests.StartAsync(d =>
        {
            d.Carets = [];
            d.Nodes.AddRange([
                ActRunnerTests.Desk.Node(4, 0, 1, Role.Document, "Letter"),
                ActRunnerTests.Desk.Node(5, 4, 2, Role.Heading, ""),
                ActRunnerTests.Desk.Node(6, 4, 2, Role.ListItem, ""),
                ActRunnerTests.Desk.Node(7, 6, 3, Role.Paragraph, ""),
                ActRunnerTests.Desk.Node(8, 4, 2, Role.Button, "Not text"),
                ActRunnerTests.Desk.Node(9, 4, 2, Role.Paragraph, ""),
            ]);
            (d.Values["n6"], d.Values["n7"], d.Values["n8"], d.Values["n10"]) = ("Title", "• the item", "the item", new string('x', 4500));
        });
        var read = await ComputerObserver.RunAsync(desk, host.Observed, new ObserveText("e5"), Options, default);
        read.Ok.Should().BeTrue(read.Error?.Message);
        read.Text!.Text.Should().StartWith("Title\nthe item\nxxx").And.HaveLength(4000);
        (read.Text.Total, read.Text.Next).Should().Be((4515, 4000));
        read.Text.Format.Should().Contain("bold");
        read.Note.Should().StartWith("the 3 paragraphs");

        var rest = await ComputerObserver.RunAsync(desk, host.Observed, new ObserveText("e5", 4000), Options, default);
        rest.Text!.Text.Should().Be(new string('x', 515));
        rest.Text.Next.Should().BeNull();
        (await ComputerObserver.RunAsync(desk, host.Observed, new ObserveText("e5", 5), Options, default)).Text!.Text.Should().StartWith("\nthe item\nx", "a page can start at a line's end");
        (await ComputerObserver.RunAsync(desk, host.Observed, new ObserveText("e2"), Options, default)).Ok.Should().BeFalse("a button has no paragraphs");
    }

    [Theory]
    [InlineData(TextFlowRules.BlankRun, true, true)]
    [InlineData(TextFlowRules.BlankRun - 1, true, false)] // a few empty lines are what they seem
    [InlineData(TextFlowRules.BlankRun, false, false)]    // in view an app has the text it shows
    public async Task Many_blank_paragraphs_out_of_view_are_said_to_be_not_read(int blank, bool outOfView, bool said)
    {
        var (desk, host) = await ActRunnerTests.StartAsync(d =>
        {
            d.Carets = [];
            d.Nodes.Add(ActRunnerTests.Desk.Node(4, 0, 1, Role.Document, "Letter"));
            for (var i = 0; i < blank + 2; i++)
            {
                var node = ActRunnerTests.Desk.Node(5 + i, 4, 2, Role.Paragraph, "");
                var empty = i > 0 && i <= blank;
                d.Nodes.Add(empty && outOfView ? node with { States = ActRunnerTests.Desk.States([State.Offscreen]) } : node);
                d.Values[node.Identity.NativeId] = empty ? "" : i == 0 ? "first" : "last";
            }
        });
        var read = await ComputerObserver.RunAsync(desk, host.Observed, new ObserveText("e5"), Options, default);
        read.Ok.Should().BeTrue(read.Error?.Message);
        if (said)
        {
            read.Text!.Text.Should().StartWith($"first\n[paragraphs 2 to {blank + 1} gave no text").And.EndWith("]\nlast");
            read.Text.Total.Should().Be(read.Text.Text.Length);
            read.Note.Should().Contain($"{blank} of them gave no text");
        }
        else
        {
            read.Text!.Text.Should().Be("first" + new string('\n', blank + 1) + "last");
            read.Note.Should().NotContain("gave no text");
        }
    }

    [Theory]
    [InlineData("", "E14", "")]          // an empty cell a spreadsheet names by its address
    [InlineData("", "January", "January")]
    [InlineData(null, "E14", "E14")]     // no value to read: the name is all there is
    [InlineData("7", "E14", "7")]
    public async Task A_cells_address_is_not_its_text(string? value, string name, string expected)
    {
        var text = await TableReader.CellTextAsync(
            () => new(value is null ? Evidence<string>.Absent("no Text") : Evidence<string>.Known(value)),
            () => new(Evidence<string>.Known(name)));
        text.Value.Should().Be(expected);
    }

    [Fact]
    public async Task Without_accessibility_the_result_says_so()
    {
        var result = await ComputerObserver.RunAsync(null, new ObserveState(), new ObserveWindows(), Options, default);
        result.Ok.Should().BeFalse();
        result.Error!.Code.Should().Be("no_accessibility");
    }

    [Fact]
    public void Old_element_refs_expire_past_the_capacity_and_window_refs_stay()
    {
        var refs = new RefTable { Capacity = 2 };
        var w = new WindowId("x");
        var a = refs.Element(new ElementIdentity(w, "a", new Dictionary<string, string>()));
        refs.Element(new ElementIdentity(w, "b", new Dictionary<string, string>()));
        refs.Element(new ElementIdentity(w, "c", new Dictionary<string, string>()));
        refs.TryElement(a, out _).Should().BeFalse();
        refs.TryElement("e3", out var c).Should().BeTrue();
        c.NativeId.Should().Be("c");
        refs.Window(w).Should().Be(refs.Window(new WindowId("x")));
    }

    [Fact]
    public void The_result_serializes_camel_case_without_absent_parts()
    {
        var result = new ObserveResult { Ok = true, Windows = [new WindowView("w1", "T", 1, null, true, null)], Complete = true };
        var json = JsonSerializer.Serialize(result, ComputerToolHarnessJsonContext.Default.ObserveResult);
        json.Should().Be("{\"ok\":true,\"windows\":[{\"ref\":\"w1\",\"title\":\"T\",\"processId\":1,\"focused\":true}],\"complete\":true}");
    }

    [Fact]
    public async Task A_rooted_tree_shows_only_the_subtree_and_focused_finds_the_focus()
    {
        var (a11y, state) = (new Desk(), new ObserveState());
        await ComputerObserver.RunAsync(a11y, state, new ObserveWindows(), Options, default);

        var focused = (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1", Root: "focused"), Options, default)).Tree!;
        Body(focused.Outline).Should().Be("e1 button \"Save\" [focused]\n");
        focused.Root.Should().Be("e1");
        focused.Elements.Single().Parent.Should().BeNull("the root's parent is outside the read");

        var shallow = (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1", MaxDepth: 0), Options, default)).Tree!;
        Body(shallow.Outline).Should().Be("e2 window \"Report - Editor\" (+4 inside)\n", "a depth cut says how much is below");

        var rooted = await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1", Root: "e2", MaxDepth: 1, Query: "title"), Options, default);
        Body(rooted.Tree!.Outline).Should().Be("e2 window \"Report - Editor\"\n  e3 textbox \"Title\" = \"Q3 report\"\n", "a match comes with its ancestors");
    }

    [Fact]
    public async Task A_box_found_by_its_name_shows_the_words_in_it()
    {
        var (a11y, state) = (new Desk(), new ObserveState());
        a11y.Nodes.Add(Desk.Node(5, 0, 1, Role.Group, "Shape 1"));
        a11y.Nodes.Add(Desk.Node(6, 5, 2, Role.Paragraph, "Target audience"));
        a11y.Nodes.Add(Desk.Node(7, 5, 2, Role.Button, "Rotate"));
        await ComputerObserver.RunAsync(a11y, state, new ObserveWindows(), Options, default);
        (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1", Query: "Shape 1"), Options, default))
            .Tree!.Outline.Should().Contain("Target audience").And.NotContain("Rotate");
    }

    [Fact]
    public async Task Interactive_keeps_the_controls_with_their_ancestors()
    {
        var (a11y, state) = (new Desk(), new ObserveState());
        await ComputerObserver.RunAsync(a11y, state, new ObserveWindows(), Options, default);
        var tree = (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1", Interactive: true), Options, default)).Tree!;
        tree.Elements.Select(e => e.Role).Should().Equal("window", "button", "textbox", "textbox", "button");
        a11y.Nodes.Add(Desk.Node(5, 0, 1, Role.Text, "Status: saved"));
        (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1", Interactive: true), Options, default))
            .Tree!.Outline.Should().NotContain("Status", "static text is not a control");
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(State.Focused, true)] // the keyboard is in the page
    [InlineData(State.Selected, true)] // no tab is told to be closed when this one is open too
    internal async Task What_a_tab_that_is_not_open_holds_is_one_line(State? also, bool shown)
    {
        var (a11y, state) = (new Desk(), new ObserveState());
        a11y.Nodes.AddRange([
            Desk.Node(5, 0, 1, Role.TabList, "Pages"),
            Desk.Node(6, 5, 2, Role.Tab, "Font", present: also == State.Selected ? [State.Selected] : []),
            Desk.Node(7, 6, 3, Role.Button, "Bold", present: also == State.Focused ? [State.Offscreen, State.Focused] : [State.Offscreen]),
            Desk.Node(8, 6, 3, Role.Button, "Italic", present: [State.Offscreen]),
            Desk.Node(9, 5, 2, Role.Tab, "Borders", present: [State.Selected]),
            Desk.Node(10, 9, 3, Role.Button, "Left line"),
            Desk.Node(11, 5, 2, Role.Tab, "Web page"),
            Desk.Node(12, 11, 3, Role.Button, "Close"),
        ]);
        await ComputerObserver.RunAsync(a11y, state, new ObserveWindows(), Options, default);
        var tree = (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1"), Options, default)).Tree!;

        tree.Outline.Should().Contain("Left line").And.Contain("Close", "a button that shows on a closed tab stays");
        if (shown) { tree.Outline.Should().Contain("Italic"); return; }
        tree.Outline.Should().NotContain("Italic").And.Contain("not the open tab: 2 inside");
        tree.Omissions.Should().ContainSingle(o => o.Kind == "closed_tab").Which.Count.Should().Be(2);
    }

    [Fact]
    public async Task Over_its_budget_the_outline_trims_the_lowest_priority_runs_and_says_how_to_see_them()
    {
        var (a11y, state) = (new Desk(), new ObserveState());
        await ComputerObserver.RunAsync(a11y, state, new ObserveWindows(), Options, default);
        var tree = (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1"), Options with { OutlineMaxChars = 60 }, default)).Tree!;

        tree.Truncated.Should().BeTrue();
        tree.Viewed.Should().Be(5);
        tree.Elements.Select(e => e.Name).Should().Equal(["Report - Editor", "Save", "Password"],
            "the root, the focused button and the secure field hold states: they are never trimmed");
        var budget = tree.Omissions.Where(o => o.Kind == "budget").ToList();
        budget.Sum(o => o.Count).Should().Be(2);
        budget.Select(o => o.Next).OfType<ObserveTree>().Select(n => (n.Root, n.From)).Should().BeEquivalentTo(new[] { ("e1", (int?)1), ("e1", (int?)3) },
            "each trim names the read that shows what it hid: the root's children from that index");
        tree.Outline.Should().Contain("… 1 more not shown (over the character budget) [tree root=e1 from=1]");
        tree.Elements.Should().HaveCount(tree.Shown, "the rows are the lines the outline shows");
    }

    [Fact]
    public async Task Changes_return_only_what_was_added_changed_or_removed()
    {
        var (a11y, state) = (new Desk(), new ObserveState());
        await ComputerObserver.RunAsync(a11y, state, new ObserveWindows(), Options, default);
        var first = (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1", Changes: true), Options, default)).Tree!;
        first.Changes!.Baseline.Should().Be("none");
        first.Shown.Should().Be(5, "with no baseline the whole tree comes back");

        a11y.Nodes[2] = Desk.Node(2, 0, 1, Role.TextBox, "Title", value: Evidence<string>.Known("Q4 report"));
        a11y.Nodes.RemoveAt(3);
        a11y.Nodes.Add(Desk.Node(5, 0, 1, Role.Dialog, "Saved"));
        a11y.Nodes[1] = Desk.Node(1, 0, 1, Role.Button, "Save", present: [State.Focused]) with { Bounds = Evidence<Rect>.Known(new Rect(500, 500, 10, 10)) };

        var second = (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1", Changes: true), Options, default)).Tree!;
        second.Changes.Should().BeEquivalentTo(new TreeChanges("used", "changes") { Added = ["e6"], Changed = ["e3"], Removed = ["e4"], Removals = "all" });
        second.Outline.Should().Be(
            "+ e6 dialog \"Saved\"\n" +
            "~ e3 textbox \"Title\" = \"Q4 report\" (was \"Q3 report\")\n" +
            "- e4 textbox \"Password\" [secure]\n", "a surface that opened first, then what changed, removals last; a moved button is not a change");
        second.Elements.Select(e => e.Ref).Should().Equal("e6", "e3");

        (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1", Changes: true), Options, default))
            .Tree!.Outline.Should().BeEmpty("nothing changed since the last read");
    }

    [Fact]
    public async Task Every_new_element_is_reported_under_its_own_ref()
    {
        // Found by the first run with a real model: an opened menu's five items were all printed as "e36", so pressing the
        // ref in the text pressed another item. One new element hid it.
        var (a11y, state) = (new Desk(), new ObserveState());
        await ComputerObserver.RunAsync(a11y, state, new ObserveWindows(), Options, default);
        await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1", Changes: true), Options, default);
        a11y.Nodes.Add(Desk.Node(5, 0, 1, Role.Button, "Comfortable"));
        a11y.Nodes.Add(Desk.Node(6, 0, 1, Role.Button, "Compact"));

        var tree = (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1", Changes: true), Options, default)).Tree!;
        tree.Outline.Should().Be("+ e6 button \"Comfortable\"\n+ e7 button \"Compact\"\n");
        tree.Elements.Select(e => (e.Ref, e.Name)).Should().Equal(("e6", "Comfortable"), ("e7", "Compact"));
    }

    [Fact]
    public async Task Removals_are_not_claimed_when_a_read_was_incomplete()
    {
        var (a11y, state) = (new Desk(), new ObserveState());
        await ComputerObserver.RunAsync(a11y, state, new ObserveWindows(), Options, default);
        await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1"), Options, default);
        a11y.Nodes.RemoveAt(4);
        a11y.Complete = false;
        var tree = (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1", Changes: true), Options, default)).Tree!;
        tree.Changes!.Removed.Should().BeEmpty();
        tree.Changes.Removals.Should().Be("none", "an element missing from a cut-short walk is unknown, not gone");
    }

    [Fact]
    public async Task Removals_are_claimed_region_by_region()
    {
        var (a11y, state) = (new Desk(), new ObserveState());
        a11y.Nodes.Add(Desk.Node(5, 0, 1, Role.Group, "Panel"));
        a11y.Nodes.Add(Desk.Node(6, 5, 2, Role.Button, "Inner"));
        await ComputerObserver.RunAsync(a11y, state, new ObserveWindows(), Options, default);
        var before = (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1"), Options, default)).Tree!;
        var panel = before.Elements.Single(e => e.Name == "Panel").Ref;
        var unnamed = before.Elements.Single(e => e.Role == "button" && e.Name is null).Ref;

        // The panel's children were not read this time; the unnamed button elsewhere is gone.
        a11y.Nodes.RemoveAt(6);
        a11y.Nodes[5] = a11y.Nodes[5] with { Unwalked = new WalkCut(WalkCut.Unreadable, null, "children unreadable (timeout)") };
        a11y.Nodes.RemoveAt(4);
        a11y.Complete = false;
        var tree = (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1", Changes: true), Options, default)).Tree!;
        tree.Changes!.Removed.Should().Equal([unnamed], "it was outside any cut: it is gone");
        tree.Changes.Removals.Should().Be("partial");
        tree.Changes.UnknownUnder.Should().Equal([panel], "what was under the panel is unknown: Inner is not claimed removed");
    }

    [Fact]
    public async Task A_presentation_change_is_never_a_change()
    {
        async Task<TreeChanges> Read(bool fold)
        {
            var (a11y, state) = (new Desk(), new ObserveState());
            a11y.Nodes.Add(Desk.Node(5, 0, 1, Role.Group, null) with { Name = Evidence<string>.Known("") });
            await ComputerObserver.RunAsync(a11y, state, new ObserveWindows(), Options, default);
            await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1"), Options, default);
            a11y.Nodes[2] = Desk.Node(2, 0, 1, Role.TextBox, "Title", value: Evidence<string>.Known("Q4 report"));
            return (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1", Changes: true, Fold: fold), Options, default)).Tree!.Changes!;
        }
        (await Read(fold: false)).Should().BeEquivalentTo(await Read(fold: true), "changes compare the view, never the presentation");
    }

    [Fact]
    public async Task Find_issues_refs_only_for_what_it_returns()
    {
        var (a11y, state) = (new Desk(), new ObserveState());
        await ComputerObserver.RunAsync(a11y, state, new ObserveWindows(), Options, default);
        var found = await ComputerObserver.RunAsync(a11y, state, new ObserveFind("w1", Role: "button", Limit: 1), Options, default);
        found.Matches!.Single().Ref.Should().Be("e2");
        found.Matches![0].Parent.Should().Be("e1");
        state.Refs.LookUp("e3", out _).Should().Be(RefLookup.Unknown, "the elements find walked past got no refs");
    }

    [Fact]
    public async Task A_ref_that_aged_out_is_stale_not_unknown()
    {
        var (a11y, state) = (new Desk(), new ObserveState { Refs = new RefTable { Capacity = 2 } });
        await ComputerObserver.RunAsync(a11y, state, new ObserveWindows(), Options, default);
        await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1"), Options, default);

        var old = await ComputerObserver.RunAsync(a11y, state, new ObserveRead(["e1"]), Options, default);
        old.Error!.Code.Should().Be("stale_element");
        old.Error.Message.Should().Contain("expired");
        (await ComputerObserver.RunAsync(a11y, state, new ObserveRead(["e99"]), Options, default)).Error!.Code.Should().Be("unknown_ref");
    }

    [Fact]
    public void Elements_without_a_native_id_are_told_apart_by_their_identity_fields()
    {
        var refs = new RefTable();
        var w = new WindowId("ax|1|0|tFixture");
        ElementIdentity Ax(string path, string name) => new(w, "", new Dictionary<string, string> { ["index_path"] = path, ["name"] = name });
        var a = refs.Element(Ax("0.1", "Save"));
        var b = refs.Element(Ax("0.2", "Cancel"));
        a.Should().NotBe(b, "AX gives no native id; its index path and name tell elements apart");
        refs.Element(Ax("0.1", "Save")).Should().Be(a, "the same element keeps its ref");
    }

    [Fact]
    public async Task Two_nodes_with_one_identity_are_shown_once()
    {
        var (a11y, state) = (new Desk(), new ObserveState());
        a11y.Nodes.Add(Desk.Node(0, 0, 1, Role.Text, "Report - Editor")); // the same identity as the window (n1)
        await ComputerObserver.RunAsync(a11y, state, new ObserveWindows(), Options, default);
        var tree = (await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1"), Options, default)).Tree!;
        tree.Elements.Select(e => e.Ref).Should().OnlyHaveUniqueItems();
        tree.Elements.Should().HaveCount(5);
    }

    [Fact]
    public async Task Cell_at_needs_a_row_and_a_column()
    {
        var (a11y, state) = (new Desk(), new ObserveState());
        await ComputerObserver.RunAsync(a11y, state, new ObserveWindows(), Options, default);
        await ComputerObserver.RunAsync(a11y, state, new ObserveTree("w1"), Options, default);
        (await ComputerObserver.RunAsync(a11y, state, new ObserveTable("e1", "cell_at"), Options, default)).Error!.Code.Should().Be("invalid_argument");
        (await ComputerObserver.RunAsync(a11y, state, new ObserveTable("e1", "column_headers"), Options, default)).Ok.Should().BeTrue();
    }

    [Fact]
    public void Observe_is_one_read_only_function_with_a_declared_result_shape()
    {
        var harness = new ComputerToolHarness(new FixedConfig());
        var factory = Infrastructure.Factory();
        var function = (HPDAIFunctionFactory.HPDAIFunction)factory.CreateFunctions(harness, null, null).Single(f => f.Name == "Observe");

        function.ReadOnly.Should().BeTrue();
        var schema = function.JsonSchema.GetRawText();
        foreach (var action in new[] { "windows", "tree", "find", "read", "text", "table" })
            schema.Should().Contain($"\"{action}\"");
        var returns = function.ReturnJsonSchema!.Value.GetRawText();
        returns.Should().Contain("\"outline\"").And.Contain("\"matches\"").And.Contain("\"unknown\"");
    }

    /// <summary>
    /// What has a default is optional in the schema the model reads. Nothing else here goes through that schema: the other
    /// tests build requests in C#, where the defaults always worked.
    /// </summary>
    [Fact]
    public void No_function_requires_a_parameter_that_has_a_default()
    {
        foreach (var function in Functions())
        {
            var required = new List<string>();
            Collect(function.JsonSchema, required);
            required.Should().NotContain(["changes", "amount", "count", "dx", "dy", "settle", "gone", "absent", "settleMs"], function.Name);
        }

        static void Collect(JsonElement node, List<string> required)
        {
            if (node.ValueKind == JsonValueKind.Array)
                foreach (var item in node.EnumerateArray()) Collect(item, required);
            if (node.ValueKind != JsonValueKind.Object) return;
            foreach (var property in node.EnumerateObject())
            {
                if (property.NameEquals("required") && property.Value.ValueKind == JsonValueKind.Array)
                    required.AddRange(property.Value.EnumerateArray().Select(name => name.GetString()!));
                else
                    Collect(property.Value, required);
            }
        }
    }

    /// <summary>The harness's functions, as the agent builds them.</summary>
    internal static IReadOnlyList<HPDAIFunctionFactory.HPDAIFunction> Functions() =>
        Infrastructure.Factory().CreateFunctions(new ComputerToolHarness(new FixedConfig()), null, null).Cast<HPDAIFunctionFactory.HPDAIFunction>().ToList();

    /// <summary>An outline without its header line.</summary>
    internal static string Body(string outline) => outline[(outline.IndexOf('\n', StringComparison.Ordinal) + 1)..];

    private sealed class FixedConfig : IConfig<ComputerHarnessConfig>
    {
        public ComputerHarnessConfig AgentDefaults { get; } = new();
        public ComputerHarnessConfig For(IConfigContext context) => AgentDefaults;
        public TConfig Middleware<TConfig>(IConfigContext context, string identity) where TConfig : class => throw new NotSupportedException();
    }

    private static class Infrastructure
    {
        public static ToolHarnessFactory Factory()
        {
            var config = new AgentConfig { Name = "computer" }.WithToolHarness<ComputerToolHarness>();
            var runtime = new AgentRuntimeBuilder().BuildAsync().GetAwaiter().GetResult();
            var build = new AgentInstanceBuilder(config, runtime, "computer", sourceDirectory: null);
            build.ResolveConfigToolHarnesses();
            return build._selectedToolHarnessFactories.Single(f => f.Name == nameof(ComputerToolHarness));
        }
    }

    /// <summary>One editor window, and one app that does not answer.</summary>
    private sealed class Desk : IAccessibilityBackend
    {
        private static readonly WindowId Window = new("win-1");
        public HashSet<string> Gone { get; } = [];
        public List<string> Resolved { get; } = [];

        public AccessibilityPlatform Platform => AccessibilityPlatform.Atspi;
        public BackendCapabilities Capabilities { get; } = new(new HashSet<AccessibleAction>(), new HashSet<string>());

        public ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken ct = default) =>
            new(new WindowInventory([new WindowInfo(Window, 7, Evidence<string>.Known("Report - Editor"), Evidence<Rect>.Unknown("busy"), Evidence.True, Evidence<string>.Known("Editor"))],
                false, ["org.example.Frozen did not answer"]));

        /// <summary>The window's elements, in walk order; a test edits them between reads.</summary>
        public List<ObservedNode> Nodes { get; } =
        [
            Node(0, null, 0, Role.Window, "Report - Editor"),
            Node(1, 0, 1, Role.Button, "Save", present: [State.Focused]),
            Node(2, 0, 1, Role.TextBox, "Title", value: Evidence<string>.Known("Q3 report")),
            Node(3, 0, 1, Role.TextBox, "Password", present: [State.Secure], value: Evidence<string>.Absent("secure: never read")),
            Node(4, 0, 1, Role.Button, null, unknown: [State.Disabled]),
        ];

        public bool Complete { get; set; } = true;

        public Action? OnRead { get; set; }

        public ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken ct = default)
        {
            OnRead?.Invoke();
            return new(new ObservedTree(window, Nodes.Take(query.MaxNodes).ToList(), Complete && Nodes.Count <= query.MaxNodes, Nodes.Count > query.MaxNodes ? "node limit" : Complete ? null : "timeout"));
        }

        public ValueTask<SearchResult> FindAsync(WindowId window, ElementSearch search, Deadline deadline, CancellationToken ct = default) =>
            ElementSearchRunner.WalkAsync(this, window, search, deadline, ct);

        public ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken ct = default) => new(Evidence<ObservedNode>.Unknown("not in this fake"));

        public ValueTask<Evidence<ObservedNode>> MenuBarAsync(WindowId window, Deadline deadline, CancellationToken ct = default) => new(Evidence<ObservedNode>.Absent("no menu bar"));

        public ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken ct = default)
        {
            Resolved.Add(identity.NativeId);
            return new(Gone.Contains(identity.NativeId)
                ? Evidence<LiveElement>.Absent("stale: the element is gone")
                : Evidence<LiveElement>.Known(new RemoteTests.FakeElement(identity)));
        }

        public ValueTask<Outcome> PerformAsync(LiveElement element, AccessibleActionRequest request, Deadline deadline, CancellationToken ct = default) =>
            throw new NotSupportedException("Observe never acts");

        public ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(LiveElement element, IReadOnlyCollection<Property> properties, Deadline deadline, CancellationToken ct = default) =>
            new(properties.ToDictionary(p => p, p => element.Identity.NativeId == "n4" && p == Property.Value
                ? Evidence<string>.Absent("secure: never read")
                : Evidence<string>.Known(p == Property.Placeholder ? "p:" + element.Identity.NativeId : "v")));

        public ValueTask<Evidence<ObservedNode>> CellAsync(LiveElement table, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) =>
            new(CellsNamed ? Evidence<ObservedNode>.Known(Node(0, null, 0, Role.Cell, CellNames.Of(cell))) : Evidence<ObservedNode>.Absent());

        /// <summary>The table's cells call themselves A1, B2.</summary>
        public bool CellsNamed;

        public ValueTask<Evidence<IReadOnlyList<string>>> ReadTableAsync(LiveElement table, TableOperation operation, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) =>
            // Six rows by three columns; row 3 and the last column are empty.
            new(cell is { Row: < 6, Column: < 3 }
                ? Evidence<IReadOnlyList<string>>.Known([cell.Row == 3 || cell.Column == 2 ? "" : $"{cell.Row},{cell.Column}"])
                : Evidence<IReadOnlyList<string>>.Absent("no such cell"));

        public ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken ct = default) =>
            new(operation switch
            {
                TextOperation.Length => Evidence<TextAnswer>.Known(new TextAnswer(Length: 9)),
                TextOperation.ReadRange => Evidence<TextAnswer>.Known(new TextAnswer(Text: TextUnits.Slice("Q3 report", target.Start, target.Length))),
                _ => Evidence<TextAnswer>.Absent("not in this fake"),
            });

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        internal static ObservedNode Node(int index, int? parent, int depth, Role role, string? name,
            State[]? present = null, State[]? unknown = null, Evidence<string>? value = null) =>
            new(index, parent, depth, new RoleResolution(role, null, true, false, false),
                new StateResolution(new HashSet<State>(present ?? []), new HashSet<State>(unknown ?? []), new HashSet<State>()),
                name is null ? Evidence<string>.Unknown("timeout") : Evidence<string>.Known(name),
                Evidence<string>.Absent(), Evidence<Rect>.Known(new Rect(index * 10, 0, 10, 10)),
                new ElementIdentity(Window, "n" + (index + 1), new Dictionary<string, string>()),
                null, null, new Dictionary<string, IReadOnlyList<string>>(),
                value is { } v ? new Dictionary<Property, Evidence<string>> { [Property.Value] = v } : new Dictionary<Property, Evidence<string>>());
    }
}

public class DisabledReasonTests
{
    [Theory]
    [InlineData("disabled", "Only a manager can send", "e1 button \"Send\" [disabled] (app says: \"Only a manager can send\")\n")]
    [InlineData("disabled", "Send", "e1 button \"Send\" [disabled]\n")]
    [InlineData("disabled", null, "e1 button \"Send\" [disabled]\n")]
    [InlineData("focused", "Only a manager can send", "e1 button \"Send\" [focused]\n")]
    public void Only_a_disabled_element_shows_its_description_when_that_adds_something(string state, string? description, string line) =>
        ComputerObserver.Outline([new ElementView("e1", "button", "Send", null, description, [state], null, null, 0, null)]).Should().Be(line);
}

public class WindowRootRefTests
{
    [Fact]
    public void A_window_ref_keeps_its_root_elements_identity()
    {
        var refs = new RefTable();
        var w = refs.Window(new WindowId("win-1"));
        refs.TryWindowRoot(w, out _).Should().BeFalse("no walk of the window has been seen");
        var root = new ElementIdentity(new WindowId("win-1"), "root", new Dictionary<string, string> { ["index_path"] = "0" });
        refs.WindowRoot(new WindowId("win-1"), root);
        refs.TryWindowRoot(w, out var got).Should().BeTrue();
        got.Should().Be(root);
        refs.WindowRoot(new WindowId("unseen"), root); // a window with no ref is not given one by this
        refs.TryWindow("w2", out _).Should().BeFalse();
    }
}
