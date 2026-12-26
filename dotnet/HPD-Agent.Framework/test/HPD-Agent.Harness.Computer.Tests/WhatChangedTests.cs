using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>What an action is said to have changed: rebuilt elements, what a value was, formatting, and changes outside the part last read.</summary>
public sealed class WhatChangedTests
{
    private static readonly ObserveOptions Options = new(TimeSpan.FromSeconds(5), 400);

    private static ObservedNode Slide(int index, string id, string name, params State[] states)
    {
        var n = ActRunnerTests.Desk.Node(index, 4, 2, Role.ListItem, name);
        return n with { Identity = n.Identity with { NativeId = id }, States = new StateResolution(states.ToHashSet(), new HashSet<State>(), new HashSet<State>()) };
    }

    private static async Task<(ActRunnerTests.Desk Desk, ActHost Host)> SlidesAsync() => await ActRunnerTests.StartAsync(d =>
    {
        d.Nodes.Add(ActRunnerTests.Desk.Node(4, 0, 1, Role.List, "Slides"));
        d.Nodes.Add(Slide(5, "a1", "Forests", State.Selected));
        d.Nodes.Add(Slide(6, "a2", "Quiz"));
        d.Nodes.Add(ActRunnerTests.Desk.Node(7, 0, 1, Role.Text, "Slide 1 of 12"));
    });

    private static void Rebuild(ActRunnerTests.Desk d, string status)
    {
        d.Nodes[5] = Slide(5, "b1", "Forests", State.Selected);
        d.Nodes[6] = Slide(6, "b2", "Quiz");
        d.Nodes[7] = d.Nodes[7] with { Name = Evidence<string>.Known(status) };
    }

    [Fact]
    public async Task A_list_the_app_only_rebuilt_is_not_new_and_its_refs_still_name_its_items()
    {
        var (desk, host) = await SlidesAsync();
        var (quiz, _) = (host.Observed.Refs.Element(desk.Nodes[6].Identity), 0);
        desk.OnPerform = () => Rebuild(desk, "Slide 1 of 13");

        var changes = (await ActRunnerTests.Run(host, null, "w1", new ActPress { Target = "e2" })).Changes!.Single();

        changes.Outline.Should().Be("~ e8 text \"Slide 1 of 13\" (was named \"Slide 1 of 12\")\n");
        changes.Changes.Added.Should().BeEmpty();
        changes.Changes.Removed.Should().BeEmpty();
        host.Observed.Refs.TryElement(quiz, out var now).Should().BeTrue();
        now.NativeId.Should().Be("b2");
    }

    [Fact]
    public async Task A_rebuilt_item_whose_name_is_not_its_own_is_new()
    {
        var (desk, host) = await ActRunnerTests.StartAsync(d =>
        {
            d.Nodes.Add(ActRunnerTests.Desk.Node(4, 0, 1, Role.List, "Slides"));
            d.Nodes.Add(Slide(5, "a1", "Untitled"));
            d.Nodes.Add(Slide(6, "a2", "Untitled"));
        });
        desk.OnPerform = () => { desk.Nodes[5] = Slide(5, "b1", "Untitled"); desk.Nodes[6] = Slide(6, "b2", "Untitled"); };

        var changes = (await ActRunnerTests.Run(host, null, "w1", new ActPress { Target = "e2" })).Changes!.Single().Changes;

        changes.Added.Should().HaveCount(2, "which of the two each one was cannot be known");
        changes.Removed.Should().HaveCount(2);
    }

    [Fact]
    public async Task Rebuilt_controls_without_a_name_are_the_ones_at_the_same_place()
    {
        var (desk, host) = await ActRunnerTests.StartAsync(d =>
        {
            d.Nodes.Add(ActRunnerTests.Desk.Node(4, 0, 1, Role.Group, ""));
            d.Nodes.Add(ActRunnerTests.Desk.Node(5, 4, 2, Role.Button, ""));
            d.Nodes.Add(ActRunnerTests.Desk.Node(6, 0, 1, Role.Button, ""));
        });
        static ObservedNode New(ObservedNode n, string id, Rect at) => n with { Identity = n.Identity with { NativeId = id }, Bounds = Evidence<Rect>.Known(at) };
        desk.OnPerform = () =>
        {
            desk.Nodes[4] = New(desk.Nodes[4], "b1", desk.Nodes[4].Bounds.Value);
            desk.Nodes[5] = New(desk.Nodes[5], "b2", desk.Nodes[5].Bounds.Value);
            desk.Nodes[6] = New(desk.Nodes[6], "b3", new Rect(200, 0, 10, 10));
        };

        var changes = (await ActRunnerTests.Run(host, null, "w1", new ActPress { Target = "e2" })).Changes!.Single().Changes;

        changes.Added.Should().ContainSingle("only the one somewhere else can be another control");
        changes.Removed.Should().ContainSingle();
    }

    [Fact]
    public async Task What_changed_outside_the_part_last_read_is_reported_and_the_next_read_stays_that_part()
    {
        var (desk, host) = await SlidesAsync();
        var list = host.Observed.Refs.Element(desk.Nodes[4].Identity);
        await ComputerObserver.RunAsync(desk, host.Observed, new ObserveTree("w1", Root: list), Options, default);
        desk.OnPerform = () => Rebuild(desk, "Slide 1 of 13");

        var result = await ActRunnerTests.Run(host, null, "w1", new ActPress { Target = "e2" });

        result.Changes!.Single().Outline.Should().Contain("Slide 1 of 13");
        host.Observed.Told.LastAsked("w1")!.Root.Should().Be(list);
    }

    [Fact]
    public async Task An_unproven_step_says_whether_the_window_changed_after_it()
    {
        var (desk, host) = await SlidesAsync();
        desk.OnKey = _ => Rebuild(desk, "Slide 1 of 13");
        desk.Focus = desk.Nodes[2];

        var seen = await ActRunnerTests.Run(host, null, "w1", new ActKeys { Keys = "ctrl+m" });
        seen.Steps[0].Effect.Should().Be("change_seen", seen.Steps[0].ToString());
        seen.Steps[0].Retry.Should().BeNull("it did not fail");

        desk.OnKey = null;
        var nothing = await ActRunnerTests.Run(host, null, "w1", new ActKeys { Keys = "ctrl+m" });
        nothing.Steps[0].Effect.Should().Be("unverifiable");
        nothing.Steps[0].Warning.Should().Contain("Nothing that can be read changed");
        nothing.Ok.Should().BeTrue();
    }

    [Fact]
    public async Task A_window_nobody_read_is_looked_at_before_the_first_input()
    {
        var (desk, host) = await SlidesAsync();
        host = host with { Observed = new ObserveState() };
        await ComputerObserver.RunAsync(desk, host.Observed, new ObserveWindows(), Options, default);
        desk.OnPerform = () => Rebuild(desk, "Slide 1 of 13");

        var result = await ActRunnerTests.Run(host, null, "w1", new ActPress { Find = new ActQuery { Name = "Save" } });

        result.Changes!.Single().Outline.Should().Contain("(was named \"Slide 1 of 12\")");
    }

    [Fact]
    public async Task What_changed_out_of_sight_is_a_count_unless_it_is_all_that_changed()
    {
        static ObservedNode Item(params State[] s) => ActRunnerTests.Desk.Node(8, 0, 1, Role.MenuItem, "Undo") with { States = new StateResolution(s.ToHashSet(), new HashSet<State>(), new HashSet<State>()) };
        var (desk, host) = await ActRunnerTests.StartAsync(d => d.Nodes.Add(Item(State.Offscreen, State.Disabled)));
        desk.OnPerform = () => { desk.Nodes[4] = Item(State.Offscreen); desk.Values["n3"] = "Q4 report"; };
        (await ActRunnerTests.Run(host, null, "w1", new ActPress { Target = "e2" })).Changes!.Single().Outline
            .Should().Be("~ e3 textbox \"Title\" = \"Q4 report\" (was \"Q3 report\")\n… 1 more changed out of sight (closed menus, hidden controls)\n");
        desk.OnPerform = () => desk.Nodes[4] = Item(State.Offscreen, State.Disabled);
        var alone = await ActRunnerTests.Run(host, null, "w1", new ActPress { Target = "e2" });
        alone.Changes!.Single().Outline.Should().Contain("\"Undo\"").And.Contain("now disabled");
        alone.Steps[^1].Effect.Should().NotBe("change_seen", "nobody can see it");
    }

    [Theory]
    [InlineData(State.Checked, "change_seen")]
    [InlineData(State.Selected, "unverifiable")]
    internal async Task An_item_of_a_closed_menu_that_was_turned_on_by_its_own_step_is_a_change_seen(State after, string effect)
    {
        static ObservedNode Item(params State[] s) => ActRunnerTests.Desk.Node(4, 0, 1, Role.MenuItem, "Show Grid") with { States = ActRunnerTests.Desk.States([State.Offscreen, .. s]) };
        var (desk, host) = await ActRunnerTests.StartAsync(d => d.Nodes.Add(Item()));
        desk.OnPerform = () => desk.Nodes[^1] = Item(after);
        var step = (await ActRunnerTests.Run(host, null, "w1", new ActPress { Find = new ActQuery { Name = "Show Grid" } })).Steps[0];
        step.Effect.Should().Be(effect);
        (step.Warning is null).Should().Be(effect == "change_seen");
    }

    [Fact]
    public async Task What_went_with_a_removed_element_is_counted_on_it()
    {
        var (desk, host) = await SlidesAsync();
        desk.OnPerform = () => desk.Nodes.RemoveRange(4, 3);
        var changes = (await ActRunnerTests.Run(host, null, "w1", new ActPress { Target = "e2" })).Changes!.Single();
        changes.Outline.Should().Be("- e5 list \"Slides\" (+2 inside)\n");
        changes.Changes.Removed.Should().HaveCount(3);
    }

    [Fact]
    public async Task What_a_toolbar_has_no_room_for_is_a_count_and_a_new_level_is_not_a_move()
    {
        var (desk, host) = await SlidesAsync();
        static ObservedNode Out(int i, int parent, int depth, Role role, string name) => ActRunnerTests.Desk.Node(i, parent, depth, role, name) with { States = new StateResolution(new HashSet<State> { State.Offscreen }, new HashSet<State>(), new HashSet<State>()) };
        desk.OnPerform = () =>
        {
            desk.Values["n3"] = "Q4 report";
            var n = desk.Nodes.Count;
            desk.Nodes.Add(Out(40, 0, 1, Role.Toolbar, "Font"));
            desk.Nodes.Add(Out(41, n, 2, Role.Button, "Bold"));
        };
        (await ActRunnerTests.Run(host, null, "w1", new ActPress { Target = "e2" })).Changes!.Single().Outline
            .Should().Contain("Q4 report").And.EndWith("… 2 more changed out of sight (closed menus, hidden controls)\n").And.NotContain("Bold");
    }

    /// <summary>A form whose every box says it has the keyboard, until one is clicked.</summary>
    private static async Task<(ActRunnerTests.Desk Desk, ActHost Host)> FormAsync(double second = 50)
    {
        static ObservedNode Box(int i, double y, bool claims) => ActRunnerTests.Desk.Node(i, 0, 1, Role.TextBox, "box " + i) with
        {
            Bounds = Evidence<Rect>.Known(new Rect(20, y, 40, 10)),
            States = new StateResolution(claims ? new HashSet<State> { State.Focused } : new HashSet<State>(), new HashSet<State>(), new HashSet<State>()),
        };
        var (desk, host) = await ActRunnerTests.StartAsync(d =>
        {
            d.Nodes.Clear();
            d.Nodes.AddRange([ActRunnerTests.Desk.Node(0, null, 0, Role.Window, "Form"), Box(1, 20, true), Box(2, second, true)]);
        });
        desk.OnClick = () => { desk.Focus = null; desk.Nodes[1] = Box(1, 20, false); desk.Nodes[2] = Box(2, second, false); };
        return (desk, host with { Capture = new Shots() });
    }

    private sealed class Shots : ICaptureBackend
    {
        public IReadOnlyList<InputRoute> AvailableRoutes { get; } = [];
        public CaptureLedger Ledger { get; } = new();
        public ValueTask<CaptureShot> CaptureAsync(CaptureTarget target, TimeSpan settle, Deadline deadline, CancellationToken ct = default) =>
            new(CaptureShot.Taken(new CapturedImage(Ledger.Register(100, 100, new Rect(0, 0, 100, 100), target.Window), "image/png", new byte[] { 1 }, 100, 100, new Rect(0, 0, 100, 100), 1, 1, true)));
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task A_field_that_only_says_it_has_the_keyboard_is_clicked_before_text_is_sent()
    {
        var (desk, host) = await FormAsync();
        var typed = await ActRunnerTests.Run(host, null, "w1", new ActType { Target = "e2", Text = "John" });
        typed.Ok.Should().BeTrue(typed.ToString());
        desk.Sent.Should().HaveCount(3, "the pointer arrives, clicks, and the text follows").And.HaveElementAt(2, "text@n2");
        // An app that needs a while to take its claim back.
        (desk, host) = await FormAsync();
        var react = desk.OnClick!;
        desk.OnClick = () => _ = Task.Delay(600).ContinueWith(_ => react());
        (await ActRunnerTests.Run(host, null, "w1", new ActType { Target = "e2", Text = "John" })).Ok.Should().BeTrue();
        desk.Sent[1].Should().StartWith("click:40,25/", "the middle of the box, as an image point");
    }

    [Fact]
    public async Task A_click_for_the_keyboard_is_not_sent_where_it_could_land_elsewhere()
    {
        // Both boxes in one place: where they are is not known.
        var (desk, host) = await FormAsync(second: 20);
        var typed = await ActRunnerTests.Run(host, null, "w1", new ActType { Target = "e2", Text = "John" });
        typed.Steps[0].Error!.Code.Should().Be("focus_unproven");
        desk.Sent.Should().BeEmpty();

        // The click changed nothing: what is typed would land anywhere.
        (desk, host) = await FormAsync();
        desk.OnClick = null;
        var unmoved = await ActRunnerTests.Run(host, null, "w1", new ActType { Target = "e2", Text = "John" });
        unmoved.Steps[0].Error!.Code.Should().Be("focus_unproven");
        unmoved.InputEmitted.Should().BeTrue("the click was sent");
        desk.Sent.Where(s => !s.StartsWith("Hover", StringComparison.Ordinal)).Should().ContainSingle().Which.Should().StartWith("click:");
    }

    [Fact]
    public async Task Formatting_that_changed_is_reported_by_its_words()
    {
        var (desk, host) = await ActRunnerTests.StartAsync();
        desk.Runs = [new TextPiece(0, 3, "H2O", Format: ["size 12"])];
        desk.Focus = desk.Nodes[2];
        desk.OnPerform = () => desk.Runs = [new TextPiece(0, 1, "H", Format: ["size 12"]), new TextPiece(1, 1, "2", Format: ["subscript", "size 12"]), new TextPiece(2, 1, "O", Format: ["size 12"])];

        var result = await ActRunnerTests.Run(host, null, "w1", new ActPress { Target = "e2" });

        result.Formatting.Should().Equal([new FormatChange("e3", "2", "subscript"), new FormatChange("e2", "2", "subscript")], "the text with the keyboard, then those the steps aim at");
    }

    [Fact]
    public void Only_the_formatting_that_differs_is_named()
    {
        TextFormats.Difference(["italic", "size 24"], ["bold", "size 12"]).Should().Be("italic, size 24, not bold");
        TextFormats.Changes([new(0, 2, "ab", Format: ["bold"])], [new(0, 2, "ab", Format: ["bold"])]).Should().BeEmpty();
        TextFormats.Changes([new(0, 2, "ab", Format: [])], [new(0, 2, "xy", Format: ["bold"])]).Should().BeEmpty("the text is another one");
        TextFormats.Changes([new(0, 5, "a b c", Format: [])], [new(0, 1, "a", Format: ["bold"]), new(1, 3, " b ", Format: []), new(4, 1, "c", Format: ["bold"])])
            .Should().Equal(("a", "bold"), ("c", "bold"));
    }

    [Fact]
    public void Text_attributes_read_as_canonical_formats()
    {
        // As LibreOffice, GTK and web pages name them.
        TextFormats.Of(AccessibilityPlatform.Atspi, new Dictionary<string, string>
        {
            ["weight"] = "600", ["style"] = "normal", ["underline"] = "single", ["strikethrough"] = "none", ["vertical-align"] = "-8%",
            ["family-name"] = "Arial", ["size"] = "24", ["fg-color"] = "255,0,0", ["bg-color"] = "65535,65535,0",
        }).Should().Equal("bold", "underline", "subscript", "font Arial", "size 24", "color #ff0000", "highlight #ffff00");
        TextFormats.Of(AccessibilityPlatform.Atspi, new Dictionary<string, string> { ["vertical-align"] = "baseline", ["weight"] = "400", ["bg-color"] = "rgba(0, 0, 0, 0)" }).Should().BeEmpty();
        TextFormats.Of(AccessibilityPlatform.Atspi, new Dictionary<string, string> { ["text-position"] = "super" }).Should().Equal("superscript");
    }
}

/// <summary>Fields without a name, told apart by the words beside them.</summary>
public sealed class NearLabelTests
{
    [Fact]
    public async Task A_control_nothing_says_a_word_of_is_shown_with_its_place()
    {
        static ObservedNode At(int i, int parent, Role role, string name) => ActRunnerTests.Desk.Node(i, parent, parent + 1, role, name) with { Bounds = Evidence<Rect>.Known(new Rect(40 * i, 20, 30, 30)) };
        ObservedNode[] nodes = [At(0, 0, Role.Window, "Paint") with { Parent = null }, At(1, 0, Role.Button, ""), At(2, 0, Role.Button, ""), At(3, 2, Role.Text, "Crop"), At(4, 0, Role.Button, "OK"),
            At(5, 0, Role.Button, "") with { Description = Evidence<string>.Known("Undo") }, At(6, 0, Role.Button, "") with { States = ActRunnerTests.Desk.States([State.Offscreen]) }];
        (await NearLabels.MarkAsync(new ActRunnerTests.Desk(), nodes, Deadline.After(TimeSpan.FromSeconds(5)), CancellationToken.None))
            .Select(n => n.Near).Should().Equal(null, "", null, null, null, null, null);
    }

    [Fact]
    public async Task Places_are_in_the_pixels_of_the_picture_beside_the_answer()
    {
        ObservedNode[] nodes = [ActRunnerTests.Desk.Node(1, 0, 1, Role.Button, "") with { Near = "", Bounds = Evidence<Rect>.Known(new Rect(300, 200, 40, 20)) }, ActRunnerTests.Desk.Node(2, 0, 1, Role.Button, "OK")];
        async Task<string?> At(Task<CapturedImage?>? picture) => (await NearLabels.PlaceAsync(nodes, picture))[0].Place;
        var half = new CapturedImage("cap-1", "image/png", default, 400, 300, new Rect(200, 100, 800, 600), 2, 2, true);
        (await At(Task.FromResult<CapturedImage?>(half))).Should().Be("60,55", "its middle, of a window at 200,100 shown at half its size");
        (await At(Task.FromResult<CapturedImage?>(half with { NativeBounds = new Rect(900, 100, 800, 600) }))).Should().BeNull("it is not on it");
        (await At(Task.FromResult<CapturedImage?>(null))).Should().BeNull("a place on a picture nobody has says nothing");
        (await At(null)).Should().Be("300,200");
        (await NearLabels.PlaceAsync(nodes, null))[1].Place.Should().BeNull();
    }

    private static NearLabels.Word W(string text, double x, double y, double w = 80, double h = 18) => new(text, new Rect(x, y, w, h));

    [Fact]
    public void A_field_is_told_by_the_words_above_it_or_before_it()
    {
        // The head of a printed form: labels above their boxes, three to a row, with the next row's labels in between.
        Rect name = new(824, 361, 132, 19), id = new(957, 361, 135, 19), position = new(824, 395, 132, 19);
        Rect[] fields = [name, id, position];
        NearLabels.Word[] words = [W("EMPLOYEE NAME", 826, 343), W("EMPLOYEE ID", 960, 343), W("POSITION HELD", 826, 381, 80, 13)];
        NearLabels.Near(name, false, words, fields).Should().Be("EMPLOYEE NAME");
        NearLabels.Near(id, false, words, fields).Should().Be("EMPLOYEE ID");
        NearLabels.Near(position, false, words, fields).Should().Be("POSITION HELD");

        NearLabels.Near(new(100, 50, 200, 20), false, [W("Section A", 100, 20), W("City", 40, 50, 50)], [new(100, 50, 200, 20)]).Should().Be("City");
        NearLabels.Near(new(100, 500, 200, 20), false, [W("Far above", 100, 20)], [new(100, 500, 200, 20)]).Should().BeNull();
    }

    [Fact]
    public void In_a_table_of_fields_it_is_the_row_and_the_column()
    {
        var fields = (from r in Enumerable.Range(0, 12) from c in Enumerable.Range(0, 3) select new Rect(200 + 60 * c, 100 + 20 * r, 58, 19)).ToList();
        var words = Enumerable.Range(0, 12).Select(r => W($"Row {r}", 60, 100 + 20 * r, 100)).Concat([W("POOR", 205, 80, 40), W("FAIR", 265, 80, 40), W("GOOD", 325, 80, 40)]).ToList();
        NearLabels.Near(fields[^1], false, words, fields).Should().Be("Row 11 / GOOD");
        NearLabels.Near(fields[0], false, words, fields).Should().Be("Row 0 / POOR");
    }

    [Fact]
    public async Task A_box_in_a_list_is_told_by_the_words_of_its_row()
    {
        ObservedNode Part(int i, Role role, string name, double x, double y) => ActRunnerTests.Desk.Node(i, 1, 2, role, name) with { Bounds = Evidence<Rect>.Known(new Rect(x, y, role == Role.Checkbox ? 0 : 200, 20)) };
        ObservedNode[] nodes = [ActRunnerTests.Desk.Node(0, null, 0, Role.Window, "Attributes"), ActRunnerTests.Desk.Node(1, 0, 1, Role.Grid, ""),
            Part(2, Role.Checkbox, "", 30, 10), Part(3, Role.Cell, "Alignment", 34, 10), Part(4, Role.Checkbox, "", 30, 33), Part(5, Role.Cell, "Blinking", 34, 33),
            Part(6, Role.Cell, "Last", 30, 56), Part(7, Role.Checkbox, "", 240, 56), Part(8, Role.Checkbox, "", 30, 79)];
        var marked = await NearLabels.MarkAsync(new ActRunnerTests.Desk(), nodes, Deadline.After(TimeSpan.FromSeconds(5)), CancellationToken.None);
        marked.Where(n => n.Role.Role == Role.Checkbox).Select(n => n.Near).Should().Equal("Alignment", "Blinking", "Last", null);
        NearLabels.RowOf(nodes, 5).Should().Equal(4);

        // Scrolled out of view, a row has no place.
        ObservedNode[] unseen = [.. nodes[..6].Select(n => n with { Bounds = Evidence<Rect>.Absent() })];
        (await NearLabels.MarkAsync(new ActRunnerTests.Desk(), unseen, Deadline.After(TimeSpan.FromSeconds(5)), CancellationToken.None))
            .Where(n => n.Role.Role == Role.Checkbox).Select(n => n.Near).Should().Equal("Alignment", "Blinking");
        NearLabels.RowOf(unseen, 5).Should().Equal(4);
        ObservedNode[] last = [.. unseen[..2], unseen[3] with { Index = 2 }, unseen[2] with { Index = 3 }, unseen[5] with { Index = 4 }];
        NearLabels.RowOf(last, 3).Should().BeEmpty("the box may stand at the end of its row");
    }

    [Fact]
    public void The_words_of_a_box_to_tick_follow_it() =>
        NearLabels.Near(new(100, 50, 16, 16), true, [W("Before", 20, 50, 60), W("I agree", 122, 50)], [new(100, 50, 16, 16)]).Should().Be("I agree");

    [Fact]
    public void Characters_are_pieced_together_as_they_are_drawn()
    {
        var p = new TextPlacer();
        var x = 0.0;
        var i = 0;
        void Put(string s, double y = 0) { foreach (var c in s) { if (c == ' ') { p.Space(false); x += 5; } else p.Add(i, c.ToString(), new Rect(x, y, 8, 12)); i++; x += 8; } }
        Put("POSITION HELD");
        x += 60; // the next label follows without a space
        Put("DEPARTMENT");
        x = 0;
        Put("NEXT LINE", 20);
        p.Done().Select(t => (t.Text, t.Start, t.Length)).Should().Equal(("POSITION HELD", 0, 13), ("DEPARTMENT", 13, 10), ("NEXT LINE", 23, 9));
    }

    [Fact]
    public void The_current_item_of_a_list_is_not_what_has_the_keyboard_beside_a_field_that_says_it_has_it()
    {
        ObservedNode N(int i, int? parent, Role role, bool focused) => ActRunnerTests.Desk.Node(i, parent, 1, role, "n" + i) with { States = new StateResolution(focused ? new HashSet<State> { State.Focused } : [], new HashSet<State>(), new HashSet<State>()) };
        bool[] Shown(bool field, bool list = false) => LookAlikes.OneFocus([N(0, null, Role.Window, false), N(1, 0, Role.TextBox, field), N(2, 0, Role.List, list), N(3, 2, Role.ListItem, true), N(4, 0, Role.TabList, false), N(5, 4, Role.Tab, true)])
            .Select(n => n.States.Present.Contains(State.Focused)).ToArray();
        Shown(field: true).Should().Equal([false, true, false, false, false, false], "a row and an open tab are only the current ones");
        Shown(field: false, list: true).Should().Equal([false, false, true, true, false, false], "a list that has it has it in its row");
        Shown(field: false).Should().Equal([false, false, false, true, false, true], "nothing says which");
        LookAlikes.OneFocus([N(0, null, Role.Window, false), N(1, 0, Role.Group, true), N(2, 0, Role.List, false), N(3, 2, Role.ListItem, true)])
            .Select(n => n.States.Present.Contains(State.Focused)).Should().Equal([false, true, false, true], "a mere container that says it takes it from no row");
    }

    [Fact]
    public void When_every_field_says_it_has_the_keyboard_none_is_shown_with_it()
    {
        ObservedNode F(int i, int? parent, params State[] s) => ActRunnerTests.Desk.Node(i, parent, 1, Role.TextBox, "f" + i) with { States = new StateResolution(s.ToHashSet(), new HashSet<State>(), new HashSet<State>()) };
        var nodes = LookAlikes.OneFocus([F(0, null, State.Focused), F(1, 0, State.Focused, State.Required), F(2, 0, State.Focused)]);
        nodes.Select(n => n.States.Present.Contains(State.Focused)).Should().Equal(true, false, false);
        nodes[1].States.Present.Should().Contain(State.Required);

        // Apart from each other too; and one claim inside another is one claim.
        LookAlikes.OneFocus([F(0, null, State.Focused), F(1, 0), F(2, 1, State.Focused), F(3, 0), F(4, 3, State.Focused), F(5, 0), F(6, 5, State.Focused)]).Select(n => n.States.Present.Contains(State.Focused)).Should().Equal(true, false, false, false, false, false, false);
        LookAlikes.OneFocus([F(0, null), F(1, 0), F(2, 1, State.Focused), F(3, 1, State.Focused), F(4, 0, State.Focused)]).Select(n => n.States.Present.Contains(State.Focused)).Should().Equal([false, false, false, false, true], "a list that says it of every row says nothing about the field beside it");
        LookAlikes.OneFocus([F(0, null), F(1, 0, State.Focused), F(2, 1, State.Focused)]).Select(n => n.States.Present.Contains(State.Focused)).Should().Equal(false, true, true);
    }
}
