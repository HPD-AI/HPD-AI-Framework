using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The Act batch runner over a fake desktop: validation, targets, guards, the stop rule, waits, replay and results.</summary>
public sealed class ActRunnerTests
{
    private static readonly ObserveOptions Options = new(TimeSpan.FromSeconds(5), 400);

    internal static async Task<(Desk Desk, ActHost Host)> StartAsync(Action<Desk>? setup = null, Func<ActSettings, ActSettings>? settings = null)
    {
        var desk = new Desk();
        setup?.Invoke(desk);
        var observed = new ObserveState();
        observed.Picture.ListenTo(desk.Subscribe);
        var s = new ActSettings(ActSettings.DefaultAllowed, [], null, Options) { AppearWait = TimeSpan.FromMilliseconds(300) };
        var host = new ActHost(desk, desk, null, observed, new ActState(), settings?.Invoke(s) ?? s);
        await ComputerObserver.RunAsync(desk, observed, new ObserveWindows(), Options, default);
        await ComputerObserver.RunAsync(desk, observed, new ObserveTree("w1"), Options, default);
        return (desk, host);
    }

    internal static Task<ActResult> Run(ActHost host, string? key = null, string? window = "w1", params ActStep[] steps) =>
        ActRunner.RunAsync(host, new ActRequest { Window = window, Steps = steps }, key, default);

    /// <summary>A capture backend that only keeps a ledger: pointer steps validate against it.</summary>
    private sealed class Ledgered : ICaptureBackend
    {
        public IReadOnlyList<InputRoute> AvailableRoutes { get; } = [];
        public CaptureLedger Ledger { get; } = new();
        public ValueTask<CaptureShot> CaptureAsync(CaptureTarget target, TimeSpan settle, Deadline deadline, CancellationToken ct = default) =>
            new(Image is { } r ? CaptureShot.Taken(new CapturedImage(Ledger.Register(200, 100, r, target.Window), "image/png", new byte[] { 1 }, 200, 100, r, 2, 2, true)) : CaptureShot.Refused(RefusalCode.CaptureUnavailable));
        public Rect? Image { get; init; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static async Task<(Desk Desk, ActHost Host, string Capture)> StartWithCaptureAsync()
    {
        var (desk, host) = await StartAsync();
        var capture = new Ledgered();
        var id = capture.Ledger.Register(200, 100, new Rect(0, 0, 400, 200), Desk.Main);
        return (desk, host with { Capture = capture }, id);
    }

    [Fact]
    public async Task Pointer_steps_are_checked_against_the_ledger_before_any_input()
    {
        var (desk, host, id) = await StartWithCaptureAsync();
        (await Run(host, null, "w1", new ActClick { At = new ActPoint { Capture = "cap-000000-9", X = 1, Y = 1 } })).Error!.Code.Should().Be("capture_expired");
        (await Run(host, null, "w1", new ActClick { At = new ActPoint { Capture = id, X = 200, Y = 1 } })).Error!.Code.Should().Be("invalid_argument", "x = width is outside: never clamped");
        (await Run(host, null, "w1", new ActClick { At = new ActPoint { Capture = id, X = 1, Y = 1 }, Count = 4 })).Error!.Code.Should().Be("invalid_argument");
        (await Run(host, null, "w1", new ActClick { At = new ActPoint { Capture = id, X = 1, Y = 1 }, Button = "thumb" })).Error!.Code.Should().Be("invalid_argument");
        (await Run(host, null, "w1", new ActDrag { Path = [new ActPoint { Capture = id, X = 1, Y = 1 }] })).Error!.Code.Should().Be("invalid_argument");
        (await Run(host, null, "w1", new ActScrollAt { At = new ActPoint { Capture = id, X = 1, Y = 1 } })).Error!.Code.Should().Be("invalid_argument", "a scroll of nothing");
        desk.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_click_goes_to_the_captured_window_with_its_image_point_and_does_not_stop_the_batch()
    {
        var (desk, host, id) = await StartWithCaptureAsync();
        var r = await Run(host, null, "w1",
            new ActClick { At = new ActPoint { Capture = id, X = 10, Y = 20 }, Modifiers = ["shift"] },
            new ActDrag { Path = [new ActPoint { Capture = id, X = 1, Y = 1 }, new ActPoint { Capture = id, X = 50, Y = 50 }] });
        r.Ok.Should().BeTrue(r.Error?.Message);
        desk.Sent.Should().Equal($"click:10,20/{id}@{Desk.Main.Value}", $"drag:2@{Desk.Main.Value}");
    }

    [Fact]
    public async Task A_control_whose_app_hears_only_a_click_is_clicked_and_read_back()
    {
        var (desk, start) = await StartAsync();
        desk.Unheard.Add("n4");
        desk.OnClick = () => desk.Checked.Add("n4");
        var blind = await Run(start with { Capture = new Ledgered() }, null, "w1", new ActCheck { Target = "e4" });
        blind.Steps[0].Error!.Code.Should().Be("needs_click", "nothing shows where it is");
        desk.Sent.Should().BeEmpty();

        var host = start with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } };
        var r = await Run(host, null, "w1", new ActCheck { Target = "e4" });
        r.Ok.Should().BeTrue(r.Error?.Message);
        r.Steps[0].Effect.Should().Be("confirmed");
        desk.Sent.Should().HaveCount(2, "the pointer arrives, then clicks").And.Subject.Last().Should().StartWith("click:17.25,2.25/");
        (desk.Hovered!.X, desk.Hovered.Y).Should().Be((100, 50), "it comes into the window at the middle");

        desk.OnClick = null;
        (await Run(host, null, "w1", new ActToggle { Target = "e4" })).Steps[0].Effect.Should().Be("suspected_noop", "the click turned nothing over");
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]   // the words of the row were named
    [InlineData(true, false)]   // the list keeps the keyboard elsewhere
    public async Task A_box_in_a_list_is_ticked_with_the_keyboard(bool box, bool focused)
    {
        var (desk, start) = await StartAsync();
        var n = desk.Nodes.Count;
        ObservedNode Part(int i, Role role, string name, double y) => Desk.Node(n + i, n, 2, role, name) with { Bounds = Evidence<Rect>.Known(new Rect(role == Role.Checkbox ? 30 : 34, y, role == Role.Checkbox ? 0 : 200, 20)), NativeRole = "TABLE_CELL" };
        lock (desk.Nodes)
            desk.Nodes.AddRange([Desk.Node(n, 0, 1, Role.Grid, "Attributes"), Part(1, Role.Checkbox, "", 40), Part(2, Role.Cell, "Font", 40),
                Part(3, Role.Checkbox, "", 60) with { States = Desk.States(focused ? [State.Focused] : []) }, Part(4, Role.Cell, "Font posture", 60)]);
        var tick = $"n{n + 4}";
        desk.Unheard.Add(tick);
        foreach (var kind in new[] { "toggle", "check", "uncheck" }) desk.Refuses.Add($"n{n + 5}:{kind}");
        desk.OnKey = key => { if (key == "space" && !desk.Checked.Remove(tick)) desk.Checked.Add(tick); };
        var r = await Run(start, null, "w1", new ActCheck { Find = box ? new ActQuery { Role = "checkbox", Nth = 2 } : new ActQuery { Name = "Font posture" } });
        if (!focused)
        {
            r.Steps[0].Error!.Code.Should().Be("needs_click");
            desk.Sent.Should().BeEmpty("the space would tick another box");
            return;
        }
        r.Ok.Should().BeTrue(r.Error?.Message);
        r.Steps[0].Effect.Should().Be("confirmed");
        desk.Sent.Should().Equal($"keys:space@{tick}");
        desk.Checked.Should().Contain(tick);
    }

    [Fact]
    public async Task A_pointer_step_at_an_element_finds_its_own_point_and_needs_no_picture()
    {
        var (desk, start) = await StartAsync();
        (await Run(start, null, "w1", new ActClick { Target = "e4" })).Error!.Code.Should().Be("capture_unavailable");
        var host = start with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } };
        var r = await Run(host, null, "w1", new ActClick { Target = "e4", Count = 2 }, new ActHover { Find = new ActQuery { Name = "Draft" } }, new ActScrollAt { Target = "e4", Dy = 2 },
            new ActDrag { Target = "e4", To = new ActDragEnd { Dx = 20 } }, new ActDrag { Target = "e4", To = new ActDragEnd { Target = "e2" } });
        r.Ok.Should().BeTrue(string.Join("; ", r.Steps.Select(s => s.Error?.Message ?? s.Effect)));
        r.Steps[0].Target.Should().Be("e4");
        desk.Sent.Should().HaveCount(6, "the pointer is brought into the window once");
        desk.Sent[0].Should().Be($"HoverInput@{Desk.Main.Value}");
        desk.Sent[1].Should().StartWith("click:17.25,2.25/");
        (await Run(host, null, "w1", new ActDrag { Target = "e4", To = new ActDragEnd { Dx = 5000 } })).Steps[0].Error!.Message.Should().Contain("outside its window");
        desk.Sent.Should().HaveCount(6);
    }

    [Theory]
    [InlineData(Role.Button, 1, null, true)]
    [InlineData(Role.Button, 2, null, false)]        // a double click is not a press
    [InlineData(Role.Button, 1, "right", false)]
    [InlineData(Role.Paragraph, 1, null, false)]     // nothing to press
    internal async Task A_click_on_a_control_that_shows_nowhere_presses_it(Role role, int count, string? button, bool pressed)
    {
        var (desk, start) = await StartAsync(d => d.Nodes.Add(ActRunnerTests.Desk.Node(4, 0, 1, role, "Menu") with { Bounds = Evidence<Rect>.Absent("no place") }));
        var host = start with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } };

        var r = await Run(host, null, "w1", new ActClick { Target = "e5", Count = count, Button = button });

        r.Ok.Should().Be(pressed, r.Steps[0].Error?.Message);
        desk.Performed.Contains("n5:press").Should().Be(pressed);
        if (pressed) r.Steps[0].Warning.Should().Contain("not on the screen");
        else r.Steps[0].Error!.Message.Should().Contain("does not say where it is");
        desk.Sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Role.Menu, 10, false, true)]
    [InlineData(Role.MenuItem, 10, false, true)]
    [InlineData(Role.Menu, 500, false, false)]     // the menu reaches past its window's edge
    [InlineData(Role.MenuItem, 10, true, false)]   // the menu is closed: where its entries would be is something else
    internal async Task An_entry_of_an_open_menu_shows_though_the_menu_bar_is_in_a_scroll_area(Role role, int x, bool closed, bool clicked)
    {
        var (desk, start) = await StartAsync(d => d.Nodes.AddRange(
        [
            ActRunnerTests.Desk.Node(4, 0, 1, Role.ScrollArea, "") with { Bounds = Evidence<Rect>.Known(new Rect(0, 0, 400, 20)) },
            ActRunnerTests.Desk.Node(5, 4, 2, Role.MenuBar, "") with { Bounds = Evidence<Rect>.Known(new Rect(0, 0, 400, 20)) },
            ActRunnerTests.Desk.Node(6, 5, 3, Role.Menu, "Insert") with { Bounds = Evidence<Rect>.Known(new Rect(10, 0, 40, 20)) },
            ActRunnerTests.Desk.Node(7, 6, 4, role, "Media") with { Bounds = Evidence<Rect>.Known(new Rect(x, 60, 100, 20)) },
        ]));
        if (closed) lock (desk.Nodes) desk.Nodes[7] = desk.Nodes[7] with { States = ActRunnerTests.Desk.States([State.Offscreen]) };
        var host = start with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } };

        var r = await Run(host, null, "w1", new ActClick { Target = "e8" });

        r.Ok.Should().BeTrue(r.Steps[0].Error?.Message);
        desk.Sent.Any(s => s.StartsWith("click:29.75,34.75/", StringComparison.Ordinal)).Should().Be(clicked, string.Join("; ", desk.Sent));
        desk.Performed.Contains("n8:press").Should().Be(!clicked);
    }

    /// <summary>A list as high as 100 with an entry in it, whose app has no scrolling.</summary>
    private static async Task<(Desk Desk, ActHost Host)> ListAsync(Role holder, Role entry, int top = 20)
    {
        var (desk, start) = await StartAsync(d => d.Nodes.AddRange(
        [
            ActRunnerTests.Desk.Node(4, 0, 1, holder, "Colours") with { Bounds = Evidence<Rect>.Known(new Rect(10, 10, 200, 100)) },
            ActRunnerTests.Desk.Node(5, 4, 2, entry, "Blue") with { Bounds = Evidence<Rect>.Known(new Rect(10, top, 200, 90)) },
        ]));
        desk.Refuses.Add("n5:scroll");
        desk.Refuses.Add("n6:scroll");
        return (desk, start with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } });
    }

    [Fact]
    public async Task What_does_not_scroll_by_itself_is_scrolled_by_what_holds_it()
    {
        var (desk, host) = await ListAsync(Role.Document, Role.Paragraph);
        desk.Refuses.Remove("n5:scroll");
        var r = await Run(host, null, "w1", new ActScroll { Target = "e6", Direction = "down", Amount = 2 });
        r.Ok.Should().BeTrue(r.Steps[0].Error?.Message);
        desk.Performed.Count(p => p == "n5:scroll").Should().Be(2);
        r.Steps[0].Warning.Should().Contain("e5, which it is in, was scrolled");
        desk.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task Where_the_app_has_no_scrolling_the_wheel_is_turned_and_what_moved_proves_it()
    {
        var (desk, host) = await ListAsync(Role.ListBox, Role.Option, top: 60);
        ScrollInput? sent = null;
        desk.OnWheel = w => { sent = w; lock (desk.Nodes) desk.Nodes[5] = desk.Nodes[5] with { Bounds = Evidence<Rect>.Known(new Rect(10, 20, 200, 90)) }; };
        var r = await Run(host, null, "w1", new ActScroll { Target = "e5", Direction = "down", Amount = 3 });
        r.Steps[0].Effect.Should().Be("confirmed", r.Steps[0].Error?.Message);
        (sent!.NotchesX, sent.NotchesY).Should().Be((0, 3), "a notch for each 100 px that show, and three pages");
    }

    [Theory]
    [InlineData(20, "are on the screen already")]
    [InlineData(60, "as far up as it goes")]
    public async Task A_wheel_that_moves_nothing_says_whether_everything_shows(int top, string says)
    {
        var (_, host) = await ListAsync(Role.ListBox, Role.Option, top);
        var r = await Run(host, null, "w1", new ActScroll { Target = "e5", Direction = "up" });
        r.Steps[0].Effect.Should().Be("suspected_noop");
        System.Text.Json.JsonSerializer.Serialize(r.Steps[0]).Should().Contain(says);
    }

    [Fact]
    public async Task The_wheel_is_not_turned_over_what_it_would_change()
    {
        var (desk, host) = await ListAsync(Role.ScrollArea, Role.SpinButton);
        var r = await Run(host, null, "w1", new ActScroll { Target = "e5", Direction = "down" });
        r.Ok.Should().BeFalse();
        r.Steps[0].Error!.Message.Should().Contain("would change e6");
        desk.Sent.Should().NotContain(s => s.StartsWith("ScrollInput", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_app_that_learns_where_it_is_from_the_pointer_is_clicked_where_it_really_is()
    {
        var (desk, start) = await StartAsync();
        var host = start with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } };
        desk.OnHover = () => { lock (desk.Nodes) desk.Nodes[3] = desk.Nodes[3] with { Bounds = Evidence<Rect>.Known(desk.Nodes[3].Bounds.Value with { Y = desk.Nodes[3].Bounds.Value.Y + 25 }) }; desk.OnHover = null; };
        (await Run(host, null, "w1", new ActClick { Target = "e4" })).Ok.Should().BeTrue();
        desk.Sent[1].Should().StartWith("click:17.25,14.75/", "25 px down, in an image half as high");
        await Run(host, null, "w1", new ActClick { Target = "e4" });
        desk.Sent.Should().HaveCount(3, "it knows its place from then on");
    }

    [Theory]
    [InlineData(Role.Paragraph, "e4", true, "8.5,8.25")] // the second of its four letters
    [InlineData(Role.Paragraph, "e3", true, "8.5,8.25")] // a box that holds nothing but the text
    [InlineData(Role.Paragraph, "e4", false, "29.75,14.75")] // the app does not say where its letters are
    [InlineData(Role.Button, "e4", true, "29.75,14.75")]
    [InlineData(Role.Button, "e3", true, "29.75,14.75")]
    internal async Task A_text_is_clicked_on_a_letter_and_not_between_its_words(Role role, string target, bool places, string at)
    {
        var (desk, start) = await StartAsync();
        var host = start with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } };
        var box = Evidence<Rect>.Known(new Rect(10, 10, 100, 40));
        lock (desk.Nodes)
        {
            desk.Nodes[2] = desk.Nodes[2] with { Role = desk.Nodes[2].Role with { Role = Role.Group }, Bounds = box };
            desk.Nodes[3] = desk.Nodes[3] with { Parent = 2, Role = desk.Nodes[3].Role with { Role = role }, Bounds = box };
        }
        desk.Pen = new() { Letters = places ? i => new Rect(10 + i * 5, 12, 5, 10) : null };
        desk.Values["n4"] = "ab  cd";
        desk.Values.Remove("n3");
        (await Run(host, null, "w1", new ActClick { Target = target })).Ok.Should().BeTrue();
        desk.Sent[^1].Should().StartWith($"click:{at}/");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_click_on_another_cell_ends_an_open_formula_first(bool refuses)
    {
        var (desk, start) = await StartAsync(d => { d.CellAt = (13, 1); d.NextCell = (13, 2); d.KeepsEditing = refuses; d.Values["cell"] = d.Values["next"] = ""; });
        var host = start with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } };

        var r = await Run(host, null, "w1", new ActType { Cell = At(1), Text = "=SUM(B2:B11)" }, new ActClick { Cell = At(2) });

        desk.Sent.Should().Contain("keys:enter@editor");
        r.Ok.Should().Be(!refuses, r.Error?.Message);
        desk.Sent.Any(s => s.StartsWith("click:", StringComparison.Ordinal)).Should().Be(!refuses);
        if (refuses) r.Steps[1].Error!.Message.Should().Contain("still being edited");
        else desk.Values["cell"].Should().Be("=SUM(B2:B11)");
    }

    [Theory]
    [InlineData(Role.Group, Role.Paragraph, true, 2)] // the box took the click: once more opens the text
    [InlineData(Role.Group, Role.Paragraph, false, 1)] // the text has it a moment later
    [InlineData(Role.ListItem, Role.Paragraph, true, 1)] // a second one would open the item twice
    [InlineData(Role.Group, Role.Text, true, 1)]
    internal async Task A_double_click_that_only_selected_the_box_around_a_text_is_sent_once_more(Role box, Role text, bool keeps, int clicks)
    {
        var (desk, start) = await StartAsync();
        var host = start with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } };
        ObservedNode opened;
        lock (desk.Nodes)
        {
            desk.Nodes[2] = desk.Nodes[2] with { Role = desk.Nodes[2].Role with { Role = box }, States = new StateResolution(new HashSet<State> { State.Selected }, new HashSet<State>(), new HashSet<State>()) };
            opened = desk.Nodes[3] = desk.Nodes[3] with { Parent = 2, Role = desk.Nodes[3].Role with { Role = text } };
        }
        var sent = 0;
        desk.OnClick = () =>
        {
            desk.Focus = ++sent == 2 ? opened : desk.Nodes[2];
            if (!keeps) _ = Task.Delay(150).ContinueWith(_ => desk.Focus = opened);
        };
        var step = (await Run(host, null, "w1", new ActClick { Target = "e4", Count = 2 })).Steps[0];
        desk.Sent.Count(s => s.StartsWith("click:", StringComparison.Ordinal)).Should().Be(clicks);
        (step.Warning is not null).Should().Be(clicks == 2);
        sent = 0;
        desk.Sent.Clear();
        await Run(host, null, "w1", new ActClick { Target = "e4" });
        desk.Sent.Should().ContainSingle("one click selects a box, and was asked for");
    }

    [Theory]
    [InlineData(Role.Paragraph, 2)]
    [InlineData(Role.Image, 1)] // no text in it to open
    internal async Task A_double_click_aimed_at_the_box_itself_opens_its_text_too(Role inside, int clicks)
    {
        var (desk, start) = await StartAsync();
        var host = start with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } };
        ObservedNode text;
        lock (desk.Nodes)
        {
            desk.Nodes[2] = desk.Nodes[2] with { Role = desk.Nodes[2].Role with { Role = Role.Group }, States = new StateResolution(new HashSet<State> { State.Selected }, new HashSet<State>(), new HashSet<State>()) };
            text = desk.Nodes[3] = desk.Nodes[3] with { Parent = 2, Role = desk.Nodes[3].Role with { Role = inside } };
        }
        var sent = 0;
        desk.OnClick = () => desk.Focus = ++sent == 2 ? text : desk.Nodes[2];
        (await Run(host, null, "w1", new ActClick { Target = "e3", Count = 2 })).Ok.Should().BeTrue();
        sent.Should().Be(clicks);
    }

    [Fact]
    public async Task An_answer_says_where_the_keyboard_is_and_what_is_selected_there()
    {
        var (desk, host) = await StartAsync();
        desk.Carets = [4];
        desk.Values["n3"] = "Dear Anna";
        var now = (await Run(host, null, "w1", new ActFocus { Target = "e3" })).Now!;
        now.Cursor.Should().Be("\"Dear| Anna\"", now.ToString());
        now.Focus.Should().StartWith("e3 ").And.NotContain("Dear Anna", "the words are around the cursor already");
        now.Format.Should().Be("bold, size 12");
        desk.SelectedLength = 5;
        now = (await Run(host, null, "w1", new ActFocus { Target = "e3" })).Now!;
        (now.Selected, now.Cursor).Should().Be(("\" Anna\"", null));
    }

    [Fact]
    public async Task The_model_reads_no_bookkeeping()
    {
        var (_, host) = await StartAsync();
        var json = System.Text.Json.JsonSerializer.Serialize(await Run(host, null, "w1", new ActSetValue { Target = "e3", Value = "Q4" }), ComputerToolHarnessJsonContext.Default.ActResult);
        foreach (var word in new[] { "\"added\"", "\"route\"", "\"delivery\"", "\"retry\"", "\"omissions\"", "\"surfaces\"" }) json.Should().NotContain(word);
        json.Should().Contain("\"outline\"").And.Contain("\"effect\"");
    }

    [Fact]
    public async Task A_pointer_step_names_one_place_to_aim_at()
    {
        var (desk, start) = await StartAsync();
        var host = start with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } };
        var point = new ActPoint { Capture = host.Capture!.Ledger.Register(200, 100, new Rect(0, 0, 400, 200), Desk.Main), X = 1, Y = 1 };
        foreach (ActStep bad in new ActStep[]
        {
            new ActClick(), new ActClick { Target = "e4", At = point }, new ActClick { Target = "e4", Count = 4 }, new ActClick { Target = "e4", Text = " " },
            new ActScrollAt { Target = "e4" }, new ActDrag { Target = "e4" }, new ActDrag { Target = "e4", To = new ActDragEnd() },
            new ActDrag { Target = "e4", To = new ActDragEnd { Target = "e2", Dx = 5 } }, new ActDrag { Target = "e4", To = new ActDragEnd { Dx = 1 }, Path = [point, point] },
        })
            (await Run(host, null, "w1", bad)).Error!.Code.Should().Be("invalid_argument", bad.ToString());
        (await Run(host, null, "w1", new ActDrag { Target = "e4", To = new ActDragEnd { Target = "e99" } })).Error!.Code.Should().Be("unknown_ref");
        desk.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_capture_is_stale_once_an_earlier_step_proved_a_change_in_its_window()
    {
        var (desk, host, id) = await StartWithCaptureAsync();
        var r = await Run(host, null, "w1",
            new ActSetValue { Target = "e3", Value = "Q4 report" },
            new ActClick { At = new ActPoint { Capture = id, X = 10, Y = 20 } });
        r.Ok.Should().BeFalse();
        r.StoppedAt.Should().Be(1);
        r.Steps[1].Error!.Code.Should().Be("layout_changed");
        desk.Sent.Should().NotContain(x => x.StartsWith("click:", StringComparison.Ordinal), "the click planned before the change is not sent");
    }

    [Fact]
    public async Task A_batch_that_fails_validation_sends_nothing_and_names_the_step()
    {
        var (desk, host) = await StartAsync();

        var bad = await Run(host, null, "w1", new ActPress { Target = "e2" }, new ActKeys { Keys = "ctrl+banana" });
        bad.Ok.Should().BeFalse();
        bad.InputEmitted.Should().BeFalse();
        bad.StoppedAt.Should().Be(1);
        bad.NotAttempted.Should().Be(2);
        bad.Error!.Code.Should().Be("unsupported_key");
        bad.Error.Message.Should().StartWith("Step 1 (keys)");
        desk.Performed.Should().BeEmpty("validation runs before the first input");

        (await Run(host, null, "w1", new ActKeys { Keys = "alt+f4" })).Error!.Code.Should().Be("blocked_combo");
        (await Run(host, null, "w1", new ActFocus { Target = "e2", Cell = new ActCell { Table = "e2", At = "0,0" } })).Error!.Code.Should().Be("invalid_argument");
        (await Run(host, null, "w1", new ActFocus { Cell = new ActCell { Table = "e2", At = "-1,0" } })).Error!.Code.Should().Be("invalid_argument");
        (await Run(host, null, "w1", new ActFocus { Cell = new ActCell { Table = "e99", At = "0,0" } })).Error!.Code.Should().Be("unknown_ref");
        (await Run(host, null, "w1", new ActPress { Target = "e99" })).Error!.Code.Should().Be("unknown_ref");
        (await Run(host, null, "w1", new ActClick { At = new ActPoint { Capture = "c1", X = 1, Y = 1 } })).Error!.Code.Should().Be("capture_required");
        (await Run(host, null, "w1", new ActOpen { App = "bash" })).Error!.Code.Should().Be("app_not_declared");
        (await Run(host, null, "w1", new ActWait { Until = new WaitCondition { Settle = true, Text = new WaitText { Contains = "x" } } })).Error!.Code.Should().Be("invalid_argument");
        (await Run(host, null, "w1", new ActType { Text = new string('a', ActRules.MaxTextChars + 1), Target = "e3" })).Error!.Code.Should().Be("invalid_argument");
        (await Run(host, null, "w1")).Error!.Message.Should().Contain("1 to 64");
    }

    [Fact]
    public void Delete_is_one_key_where_the_keyboard_has_one()
    {
        foreach (var os in new[] { "windows", "linux" })
        {
            KeyInfo.ParseOn(os, "Delete", out var key, out _, out _).Should().Be(KeyParseResult.Key);
            key.Should().Be(Key.ForwardDelete);
        }
        KeyInfo.ParseOn("macos", "delete", out _, out _, out var candidates).Should().Be(KeyParseResult.Ambiguous, "a Mac's delete key is backspace");
        candidates.Should().HaveCount(2);
    }

    [Fact]
    public async Task A_step_names_a_cell_by_its_place_and_an_edit_is_committed_when_the_cell_changes()
    {
        var (desk, host) = await StartAsync(d => { d.CellAt = (13, 1); d.Values["cell"] = "10"; });

        var r = await Run(host, null, "w1",
            new ActType { Cell = new ActCell { Table = "e2", At = "13,1" }, Text = "1" },
            new ActKeys { Keys = "Return" });

        r.Ok.Should().BeTrue(r.Error?.Message);
        desk.Performed.Should().Contain("cell:focus");
        desk.Values["cell"].Should().Be("1");
        r.Steps[0].Typing!.Outcome.Should().Be("confirmed");
        r.Steps[0].Committed.Should().Be("committed", "the cell read 10 while its editor was open");
        r.Steps[0].Cell.Should().Be("13,1 \"10\"", "what the cell held shows whether it was the right one");

        var missing = await Run(host, null, "w1", new ActFocus { Cell = new ActCell { Table = "e2", At = "99,1" } });
        missing.Ok.Should().BeFalse();
        missing.InputEmitted.Should().BeFalse();
        missing.Steps[0].Error!.Message.Should().Contain("99,1");
    }

    private static ActCell At(int column) => new() { Table = "e2", At = $"13,{column}" };

    [Theory]
    [InlineData("=SUM(B2:B11)", "keys:enter@editor")] // an open formula keeps the keyboard, so its edit is ended first
    [InlineData("Total", "keys:enter@editor")]
    public async Task Text_for_several_cells_goes_into_each_of_them(string first, string ended)
    {
        var (desk, host) = await StartAsync(d => { d.CellAt = (13, 1); d.NextCell = (13, 2); d.Values["cell"] = d.Values["next"] = ""; });

        var r = await Run(host, null, "w1", new ActType { Cell = At(1), Text = first }, new ActType { Cell = At(2), Text = "=SUM(C2:C11)" }, new ActKeys { Keys = "Return" });

        r.Ok.Should().BeTrue(r.Error?.Message);
        (desk.Values["cell"], desk.Values["next"]).Should().Be((first, "=SUM(C2:C11)"));
        desk.Sent.Should().Contain(ended);
        r.Steps[0].Committed.Should().Be("committed");
        r.Steps[1].Committed.Should().Be("committed");
    }

    [Fact]
    public async Task An_edit_left_open_by_an_earlier_call_is_ended_for_another_cell_and_goes_on_in_its_own()
    {
        var (desk, host) = await StartAsync(d => { d.CellAt = (13, 1); d.NextCell = (13, 2); d.Values["cell"] = d.Values["next"] = ""; });
        await Run(host, null, "w1", new ActType { Cell = At(1), Text = "=1" });

        (await Run(host, null, "w1", new ActType { Cell = At(1), Text = "+2" })).Ok.Should().BeTrue();
        desk.Values["editor"].Should().Be("=1+2", "it is this cell's own editor");
        desk.Sent.Should().NotContain("keys:enter@editor");

        (await Run(host, null, "w1", new ActType { Cell = At(1), Text = "=1+2", Mode = "replace" })).Steps[0].Typing!.Outcome.Should().Be("confirmed");
        desk.Sent.Should().Contain("keys:escape@editor", "the old text goes, and enter would move on to another cell").And.NotContain("keys:enter@editor");
        desk.Values["editor"].Should().Be("=1+2");

        (await Run(host, null, "w1", new ActSetValue { Cell = At(2), Value = "7" })).Ok.Should().BeTrue();
        (desk.Values["cell"], desk.Values["next"]).Should().Be(("=1+2", "7"));
    }

    [Theory]
    [InlineData(3, true)]
    [InlineData(int.MaxValue, false)]
    public async Task Typing_waits_for_the_field_a_shortcut_opens(int looks, bool typed)
    {
        var (desk, host) = await StartAsync();
        (desk.Focus, desk.FocusMovesFor) = (desk.Nodes[1], looks);

        var r = await Run(host, null, "w1", new ActKeys { Keys = "ctrl+f" }, new ActType { Text = "word" });

        r.Completed.Should().Be(typed ? 2 : 1, r.Steps[^1].Error?.Message);
        if (!typed) r.Steps[1].Error!.Code.Should().Be("focus_unproven");
    }

    [Fact]
    public async Task Nothing_is_typed_for_a_cell_while_another_edit_does_not_end()
    {
        var (desk, host) = await StartAsync(d => { d.CellAt = (13, 1); d.NextCell = (13, 2); d.KeepsEditing = true; d.Values["cell"] = d.Values["next"] = ""; });

        var r = await Run(host, null, "w1", new ActType { Cell = At(1), Text = "=SUM(" }, new ActType { Cell = At(2), Text = "2" });

        r.Ok.Should().BeFalse();
        r.Completed.Should().Be(1);
        r.Steps[1].Error!.Code.Should().Be("focus_unproven");
        r.Steps[1].Error!.Message.Should().Contain("still being edited");
        desk.Values["editor"].Should().Be("=SUM(");
    }

    [Fact]
    public async Task An_editor_the_session_did_not_type_in_is_not_ended_and_nothing_is_typed_past_it()
    {
        var (desk, host) = await StartAsync(d => { d.CellAt = (13, 1); d.NextCell = (13, 2); d.Values["next"] = ""; });
        desk.OpenEditor("=A1");

        var r = await Run(host, null, "w1", new ActType { Cell = At(2), Text = "2" });

        r.Ok.Should().BeFalse();
        r.Steps[0].Error!.Code.Should().Be("focus_unproven");
        r.Steps[0].Error!.Message.Should().Contain("keeps the keyboard");
        desk.Values["editor"].Should().Be("=A1");
        desk.Sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(Role.Window)]
    [InlineData(Role.Button)]
    internal async Task What_is_no_text_is_no_open_edit_when_it_keeps_the_keyboard(Role role)
    {
        var (desk, host) = await StartAsync(d => { d.CellAt = (13, 1); d.NextCell = (13, 2); d.Values["next"] = ""; });
        desk.OpenEditor("=A1", role);

        var r = await Run(host, null, "w1", new ActFocus { Cell = At(1) }, new ActType { Cell = At(2), Text = "2" });

        r.Steps.Should().NotContain(s => s.Error != null && s.Error.Message.Contains("being edited"));
    }

    [Fact]
    public async Task Steps_run_in_order_and_an_already_so_step_continues()
    {
        var (desk, host) = await StartAsync(d => d.Checked.Add("n4"));

        var result = await Run(host, null, "w1", new ActCheck { Target = "e4" }, new ActPress { Target = "e2" });

        result.Ok.Should().BeTrue();
        result.Completed.Should().Be(2);
        result.InputEmitted.Should().BeTrue();
        result.Steps[0].Delivery.Should().Be("not_delivered");
        result.Steps[0].Effect.Should().Be("confirmed");
        result.Steps[0].Retry.Should().BeNull("nothing went wrong");
        result.Steps[1].Effect.Should().Be("unverifiable");
        result.Steps[1].Retry.Should().BeNull();
        result.Steps[1].Target.Should().Be("e2");
        desk.Performed.Should().Equal(["n2:press"], "nothing is sent for a box that is already checked");
        result.Next.Should().BeNull();
    }

    [Fact]
    public async Task A_no_op_on_a_step_that_should_flip_a_state_stops_the_batch()
    {
        var (desk, host) = await StartAsync(d => d.NoEffect.Add("n4"));

        var result = await Run(host, null, "w1", new ActToggle { Target = "e4" }, new ActPress { Target = "e2" });

        result.Ok.Should().BeFalse();
        result.StoppedAt.Should().Be(0);
        result.Completed.Should().Be(0);
        result.NotAttempted.Should().Be(1);
        result.Steps.Should().ContainSingle().Which.Error!.Code.Should().Be("suspected_noop");
        desk.Performed.Should().Equal("n4:toggle");
        result.Next!.Call.Should().Be("Observe");
        result.Next.Request.Should().BeOfType<ObserveTree>().Which.Changes.Should().BeTrue();
    }

    [Fact]
    public async Task A_no_op_press_continues_with_a_warning()
    {
        var (_, host) = await StartAsync(d => d.NoEffect.Add("n2"));
        var result = await Run(host, null, "w1", new ActPress { Target = "e2" }, new ActPress { Target = "e2" });
        result.Ok.Should().BeTrue();
        result.Steps[0].Warning.Should().Contain("did not change");
    }

    [Fact]
    public async Task A_query_prefers_an_exact_name_refuses_ambiguity_and_waits_for_an_element_to_appear()
    {
        var (desk, host) = await StartAsync(d => d.Nodes.Add(Desk.Node(5, 0, 1, Role.Button, "Save as…")));

        var exact = await Run(host, null, "w1", new ActPress { Find = new ActQuery { Role = "button", Name = "save" } });
        exact.Ok.Should().BeTrue();
        desk.Performed.Should().Equal("n2:press");

        var ambiguous = await Run(host, null, "w1", new ActPress { Find = new ActQuery { Role = "button" } });
        ambiguous.Steps[0].Error!.Code.Should().Be("ambiguous_target");
        ambiguous.Steps[0].Error!.Message.Should().Contain("e2").And.Contain("Save as");
        ambiguous.InputEmitted.Should().BeFalse();

        (await Run(host, null, "w1", new ActPress { Find = new ActQuery { Role = "button", Nth = 1 } })).Ok.Should().BeTrue();

        _ = Task.Run(async () => { await Task.Delay(100); lock (desk.Nodes) desk.Nodes.Add(Desk.Node(6, 0, 1, Role.Button, "Export")); });
        var appeared = await Run(host, null, "w1", new ActPress { Find = new ActQuery { Name = "Export" } });
        appeared.Ok.Should().BeTrue("the query waits for the element to appear");
        appeared.Steps[0].Target.Should().NotBeNull();

        var missing = await Run(host, null, "w1", new ActPress { Find = new ActQuery { Name = "Nowhere" } });
        missing.Steps[0].Error!.Code.Should().Be("stale_element");
    }

    [Fact]
    public async Task A_target_that_is_gone_is_stale_and_nothing_is_sent()
    {
        var (desk, host) = await StartAsync(d => d.Gone.Add("n2"));
        var result = await Run(host, null, "w1", new ActPress { Target = "e2" });
        result.Steps[0].Error!.Code.Should().Be("stale_element");
        result.InputEmitted.Should().BeFalse();
        desk.Performed.Should().BeEmpty();
    }

    [Fact]
    public async Task Pressing_a_key_is_the_keys_step_whichever_way_it_is_written()
    {
        var (desk, host) = await StartAsync(d => d.Focus = d.Nodes[3]);
        var result = await Run(host, null, "w1", new ActPress { Keys = "enter" });
        result.Steps.Should().ContainSingle().Which.Step.Should().Be("keys");
        desk.Sent.Should().ContainSingle().Which.Should().ContainEquivalentOf("enter");
        (await Run(host, null, "w1", new ActPress { Keys = "nokey" })).Error!.Code.Should().NotBeNull();
        (await Run(host, null, "w1", new ActPress())).Error!.Code.Should().Be("invalid_argument");
    }

    [Fact]
    public async Task A_step_can_name_its_window_and_one_that_disagrees_with_its_ref_is_refused()
    {
        var (desk, host) = await StartAsync();
        desk.OpenInFront();
        await ComputerObserver.RunAsync(desk, host.Observed, new ObserveWindows(), host.Settings.Observe, default);
        desk.Focus = desk.OtherNodes[1];
        (await Run(host, null, "w1", new ActKeys { Keys = "escape" })).Ok.Should().BeFalse("the keyboard is in w2");
        desk.Sent.Should().BeEmpty();
        (await Run(host, null, "w1", new ActKeys { Keys = "escape", Window = "w2" })).Steps[0].Window.Should().Be("w2");
        desk.Sent.Should().ContainSingle();

        var button = host.Observed.Refs.Element(desk.Nodes[1].Identity);
        (await Run(host, null, "w1", new ActPress { Target = button, Window = "w2" })).Error!.Message.Should().Contain("is in w1, not in w2");
        (await Run(host, null, "w1", new ActKeys { Keys = "escape", Window = "w9" })).Error!.Code.Should().Be("unknown_ref");
    }

    [Fact]
    public async Task A_wait_takes_its_time_limit_in_either_place()
    {
        var (_, host) = await StartAsync();
        var never = new WaitCondition { Window = new WaitWindow { TitleContains = "never there" }, TimeoutMs = 60 };
        var clock = System.Diagnostics.Stopwatch.StartNew();
        (await Run(host, null, "w1", new ActWait { Until = never })).Steps[0].Error!.Message.Should().Contain("60 ms");
        clock.ElapsedMilliseconds.Should().BeLessThan(3000);
        (await Run(host, null, "w1", new ActWait { Until = never, TimeoutMs = 70 })).Error!.Code.Should().Be("invalid_argument");
        (await Run(host, null, "w1", new ActWait { Until = never with { TimeoutMs = 0 } })).Error!.Code.Should().Be("invalid_argument");
    }

    [Fact]
    public async Task Keys_without_a_target_need_focus_shown_in_the_current_window()
    {
        var (desk, host) = await StartAsync();

        desk.Focus = null;
        (await Run(host, null, "w1", new ActKeys { Keys = "ctrl+s" })).Steps[0].Error!.Code.Should().Be("focus_unproven");

        desk.Focus = Desk.Node(0, null, 0, Role.Dialog, "Save changes?", window: Desk.Other);
        var moved = await Run(host, null, "w1", new ActKeys { Keys = "enter" });
        moved.Steps[0].Error!.Code.Should().Be("window_changed");
        moved.Steps[0].Error!.Message.Should().Contain("not w1");
        desk.Sent.Should().BeEmpty();

        desk.Focus = desk.Nodes[2];
        var sent = await Run(host, null, "w1", new ActKeys { Keys = "primary+a" });
        sent.Ok.Should().BeTrue();
        desk.Sent.Should().ContainSingle().Which.Should().Be("keys:a@n3");

        var targeted = await Run(host, null, "w1", new ActKeys { Keys = "enter", Target = "e2" });
        targeted.Ok.Should().BeTrue();
        desk.Performed.Should().Contain("n2:focus");
    }

    [Fact]
    public async Task A_batch_that_names_no_window_starts_in_the_one_last_worked_in()
    {
        var (desk, host) = await StartAsync();
        desk.Focus = desk.Nodes[2];
        (await Run(host, null, null, new ActKeys { Keys = "primary+a" })).Ok.Should().BeTrue("the session just read w1");

        desk.Focus = Desk.Node(0, null, 0, Role.Dialog, "Save changes?", window: Desk.Other);
        (await Run(host, null, null, new ActKeys { Keys = "enter" })).Steps[0].Error!.Code.Should().Be("window_changed", "focus must still be shown to be there");

        (await Run(host, null, null, new ActClose())).Steps[0].Error!.Message.Should().Contain("name the window", "what closes is never guessed");
        desk.Sent.Should().ContainSingle();
    }

    [Fact]
    public async Task Keys_for_an_element_that_cannot_take_focus_are_not_sent_to_whatever_has_it()
    {
        var (desk, host) = await StartAsync(d => d.Unfocusable.Add("n2"));
        desk.Focus = desk.Nodes[2];
        var refused = await Run(host, null, "w1", new ActKeys { Keys = "f2", Target = "e2" });
        refused.Steps[0].Error!.Code.Should().Be("focus_unproven");
        refused.Steps[0].Error!.Message.Should().Contain("the keyboard is in e3 textbox \"Title\"");
        desk.Sent.Should().BeEmpty();

        desk.Focus = desk.Nodes[1];
        (await Run(host, null, "w1", new ActKeys { Keys = "f2", Target = "e2" })).Ok.Should().BeTrue("it has the keyboard already");
    }

    [Fact]
    public async Task Nothing_is_typed_when_the_app_leaves_the_keyboard_where_it_was()
    {
        var (desk, host) = await StartAsync(d => d.Ignoring.Add("n2"));
        desk.Focus = null;
        foreach (var step in new ActStep[] { new ActKeys { Keys = "enter", Target = "e2" }, new ActType { Text = "=1", Target = "e2" } })
        {
            var refused = await Run(host, null, "w1", step);
            refused.Steps[0].Error!.Code.Should().Be("focus_unproven");
            refused.Steps[0].Error!.Message.Should().Contain("did not move the keyboard to e2").And.Contain("does not say what has it");
        }
        desk.Focus = desk.Nodes[2];
        (await Run(host, null, "w1", new ActKeys { Keys = "enter", Target = "e2" })).Steps[0].Error!.Message.Should().Contain("the keyboard is in e3");
        desk.Sent.Should().BeEmpty();

        desk.Focus = desk.Nodes[1];
        (await Run(host, null, "w1", new ActKeys { Keys = "enter", Target = "e2" })).Ok.Should().BeTrue("something reports it there");
    }

    [Fact]
    public async Task A_window_that_stays_behind_is_typed_into_only_where_its_own_keyboard_is_shown_to_be()
    {
        var (desk, host) = await StartAsync();
        desk.OpenOther();
        desk.OtherNodes.Add(Desk.Node(2, 0, 1, Role.TextBox, "Name", window: Desk.Other));
        await ComputerObserver.RunAsync(desk, host.Observed, new ObserveWindows(), Options, default);
        ActStep[] steps = [new ActType { Text = "a", Mode = "replace", Find = new ActQuery { Name = "Name" } }, new ActKeys { Keys = "enter", Find = new ActQuery { Name = "Name" } }];
        foreach (var says in new bool?[] { null, false })
            foreach (var step in steps)
            {
                desk.Reaches = says;
                var refused = await Run(host, null, "w2", step);
                refused.Steps[0].Error!.Code.Should().Be("focus_unproven");
                refused.Steps[0].Error!.Message.Should().Contain("w2 is behind other windows").And.Contain("nothing sent");
            }
        desk.Sent.Should().BeEmpty();
        desk.Performed.Should().OnlyContain(p => p.EndsWith(":focus", StringComparison.Ordinal), "nothing is cleared before the refusal");

        desk.Reaches = true;
        foreach (var step in steps) await Run(host, null, "w2", step);
        desk.Sent.Should().HaveCount(2);
    }

    [Fact]
    public async Task Keys_and_text_follow_a_click_into_a_place_that_reports_no_focus()
    {
        var (desk, host) = await StartAsync();
        desk.Focus = null;
        host.State.Clicked = Desk.Main;
        (await Run(host, null, "w1", new ActKeys { Keys = "primary+a" }, new ActType { Text = "B14" }, new ActKeys { Keys = "enter" })).Ok.Should().BeTrue();
        desk.Sent.Should().HaveCount(3);

        (await Run(host, null, "w1", new ActSelect { Target = "e2" })).Ok.Should().BeTrue();
        (await Run(host, null, "w1", new ActKeys { Keys = "enter" })).Steps[0].Error!.Code.Should().Be("focus_unproven", "the step may have moved it");
    }

    [Theory]
    [InlineData(10, true)]   // the field lies in the box
    [InlineData(70, false)]  // a field elsewhere has the keyboard
    public async Task Text_for_a_box_goes_to_the_field_in_it_that_took_the_keyboard(int at, bool inside)
    {
        var (desk, host) = await StartAsync(d => d.Nodes.Add(Desk.Node(4, 0, 1, Role.Group, "") with { Bounds = Evidence<Rect>.Known(new Rect(0, 0, 60, 20)) }));
        // The app does not list the field: only the keyboard shows it, a moment later.
        var field = Desk.Node(9, 0, 1, Role.TextBox, "") with { Bounds = Evidence<Rect>.Known(new Rect(at, 2, 20, 10)) };
        desk.Values["n10"] = "A1";
        desk.OnPerform = () => _ = Task.Delay(40).ContinueWith(_ => desk.Focus = field);
        var typed = await Run(host, null, "w1", new ActType { Target = "e5", Text = "B5:B6", Mode = "replace" });
        desk.Values["n10"].Should().Be(inside ? "B5:B6" : "A1", typed.ToString());
        if (!inside) return;
        typed.Steps[0].Effect.Should().Be("confirmed");
        typed.Now!.Focus.Should().Contain("textbox");

        // The box says it has the keyboard: it is given it again, and the field takes the text.
        desk.Focus = desk.Nodes[4];
        (await Run(host, null, "w1", new ActType { Text = "C1", Mode = "replace" })).Ok.Should().BeTrue();
        desk.Values["n10"].Should().Be("C1");
    }

    [Fact]
    public async Task A_field_that_takes_the_keyboard_is_looked_for_a_few_times_on_a_computer_that_stalls()
    {
        var (desk, host) = await StartAsync(d => d.Nodes.Add(Desk.Node(4, 0, 1, Role.Group, "") with { Bounds = Evidence<Rect>.Known(new Rect(0, 0, 60, 20)) }));
        var field = Desk.Node(9, 0, 1, Role.TextBox, "") with { Bounds = Evidence<Rect>.Known(new Rect(10, 2, 20, 10)) };
        desk.Values["n10"] = "A1";
        // Each look takes longer than the whole time to wait, and the field has the keyboard at the fourth.
        var looks = 0;
        desk.OnFocusAsked = () =>
        {
            if (desk.Performed.Count == 0 || looks >= 4) return;
            if (++looks == 4) desk.Focus = field;
            else System.Threading.Thread.Sleep(TypingRules.FieldInWithinMs + 20);
        };
        var typed = await Run(host, null, "w1", new ActType { Target = "e5", Text = "B5:B6", Mode = "replace" });
        desk.Values["n10"].Should().Be("B5:B6", typed.ToString());
    }

    [Fact]
    public async Task An_app_without_accessibility_still_gets_text_and_nothing_claims_it_arrived()
    {
        var (desk, host) = await StartAsync();
        desk.Focus = Desk.Node(0, null, 0, Role.Window, "Terminal") with { Identity = new ElementIdentity(Desk.Main, Desk.Main.Value, new Dictionary<string, string>()) };
        var typed = await Run(host, null, "w1", new ActType { Text = "ls" });
        typed.Ok.Should().BeTrue();
        typed.Steps[0].Effect.Should().Be("unverifiable");
        typed.Steps[0].Warning.Should().Contain("not read back");
        (await Run(host, null, "w1", new ActType { Text = "ls", Mode = "replace" })).Steps[0].Error!.Code.Should().Be("focus_unproven");
        desk.Sent.Should().Equal("text@");
    }

    [Fact]
    public async Task An_element_that_only_repeats_its_parent_does_not_make_a_query_ambiguous()
    {
        var (desk, host) = await StartAsync(d =>
        {
            ObservedNode Plain(ObservedNode n) => n with { NativeDetail = new Dictionary<string, IReadOnlyList<string>> { ["actions"] = [] } };
            d.Nodes.Add(Plain(Desk.Node(4, 0, 1, Role.Cell, "notes.txt")));
            d.Nodes.Add(Plain(Desk.Node(5, 4, 2, Role.Cell, "notes.txt")));
        });
        var picked = await Run(host, null, "w1", new ActSelect { Find = new ActQuery { Role = "cell", Name = "notes.txt" } });
        picked.Ok.Should().BeTrue();
        desk.Performed.Should().Equal("n5:select");
        var found = await ComputerObserver.RunAsync(desk, host.Observed, new ObserveFind("w1", Role: "cell"), Options, default);
        found.Total.Should().Be(1);
    }

    [Fact]
    public async Task Type_reads_the_field_back_and_reports_the_typing()
    {
        var (desk, host) = await StartAsync();

        var result = await Run(host, null, "w1", new ActType { Target = "e3", Text = " final", Mode = "insert" });
        result.Ok.Should().BeTrue();
        var step = result.Steps[0];
        step.Effect.Should().Be("confirmed");
        step.Typing.Should().Be(new TypingView("confirmed", 6, 6));
        step.Committed.Should().Be("unproven");
        desk.Values["n3"].Should().Be("Q3 report final");

        desk.Transform = t => t[..2];
        var partial = await Run(host, null, "w1", new ActType { Target = "e3", Text = "abcdef" }, new ActPress { Target = "e2" });
        partial.Ok.Should().BeFalse();
        partial.Steps[0].Typing!.Outcome.Should().Be("partial");
        partial.Steps[0].Error!.Code.Should().Be("text_dropped");
        partial.NotAttempted.Should().Be(1);
    }

    [Fact]
    public async Task SetValue_ends_the_edit_with_the_fields_gesture_and_proves_the_value_held()
    {
        var (desk, host) = await StartAsync();
        var held = await Run(host, null, "w1", new ActSetValue { Target = "e3", Value = "Q4 report" });
        held.Steps[0].Committed.Should().Be("committed");
        held.Steps[0].Route.Should().EndWith("+commit:tab", "UIA and AT-SPI route no confirm: Tab ends the edit");
        desk.Sent.Should().Equal("keys:tab@n3");

        desk.OnKey = key => { if (key == "tab") desk.Values["n3"] = "Q3 report"; };
        var reverted = await Run(host, null, "w1", new ActSetValue { Target = "e3", Value = "Q5 report" });
        reverted.Steps[0].Committed.Should().Be("not_committed");
        reverted.Steps[0].Evidence!.Last().Detail.Should().Contain("Q3 report");
    }

    [Fact]
    public async Task A_field_that_takes_a_tab_as_text_keeps_what_was_set()
    {
        var (desk, host) = await StartAsync(d => d.OnKey = key => { if (key == "tab") d.Values["n3"] = "\t"; });
        var set = await Run(host, null, "w1", new ActSetValue { Target = "e3", Value = "a long note" });
        desk.Values["n3"].Should().Be("a long note");
        set.Steps[0].Committed.Should().Be("unproven");

        desk.Sent.Clear();
        await Run(host, null, "w1", new ActSetValue { Target = "e3", Value = "two\nlines" });
        desk.Sent.Should().BeEmpty("a value of several lines has no key that ends its edit");
    }

    [Fact]
    public async Task A_long_text_set_on_macOS_gets_an_edit_that_leaves_it_as_it_was()
    {
        static ObservedNode Long(ObservedNode n) => n with { Role = n.Role with { Variant = "multiline" } };
        var (desk, host) = await StartAsync(d => { d.Platform = AccessibilityPlatform.Ax; d.Carets = []; d.Nodes[2] = Long(d.Nodes[2]); });
        var held = await Run(host, null, "w1", new ActSetValue { Target = "e3", Value = "one\ntwo" });
        held.Steps[0].Committed.Should().Be("committed");
        held.Steps[0].Route.Should().EndWith("+commit:space, backspace");
        desk.Sent.Should().Equal("keys:space@n3", "keys:backspace@n3");
        desk.Carets.Should().Equal([0, 7], "the edit is made before the first word, and the caret ends where setting the text leaves it");

        desk.OnKey = key => { if (key == "space") desk.Values["n3"] = " " + desk.Values["n3"]; };
        var left = await Run(host, null, "w1", new ActSetValue { Target = "e3", Value = "three" });
        left.Steps[0].Committed.Should().Be("not_committed", "the space was not taken back");

        desk.Sent.Clear();
        desk.Carets = null;
        var blind = await Run(host, null, "w1", new ActSetValue { Target = "e3", Value = "four" });
        blind.Steps[0].Committed.Should().Be("unproven");
        desk.Sent.Should().BeEmpty("without a caret at the start a key could change the text");
    }

    [Fact]
    public async Task No_end_of_edit_key_goes_to_a_window_with_a_web_page_or_a_value_that_needs_none()
    {
        var (desk, host) = await StartAsync(d =>
        {
            d.Nodes.Add(Desk.Node(4, 0, 1, Role.WebArea, "Page"));
            d.Nodes.Add(Desk.Node(5, 4, 2, Role.TextBox, "Search the web"));
        });
        await ComputerObserver.RunAsync(desk, host.Observed, new ObserveTree("w1"), Options, default);

        var web = await Run(host, null, "w1", new ActSetValue { Find = new ActQuery { Name = "Search the web" }, Value = "hpd" });
        web.Steps[0].Committed.Should().Be("unproven");
        web.Steps[0].Evidence!.Last().Detail.Should().Contain("web page");

        var browser = await Run(host, null, "w1", new ActSetValue { Target = "e3", Value = "x" });
        browser.Steps[0].Committed.Should().Be("unproven");
        desk.Sent.Should().BeEmpty("no key is sent to a page's field or to the address bar beside it");

        desk.Nodes[4] = Desk.Node(4, 0, 1, Role.Document, "Page");
        (await Run(host, null, "w1", new ActSetValue { Find = new ActQuery { Name = "Search the web" }, Value = "more" })).Steps[0].Committed.Should().Be("unproven", "the field is in a document");
        desk.App = "Archive Manager"; // a name says nothing
        (await Run(host, null, "w1", new ActSetValue { Target = "e3", Value = "y" })).Steps[0].Committed.Should().Be("committed", "a document beside the field is no web page");

        desk.Sent.Clear();
        desk.Stopped = "max_nodes";
        (await Run(host, null, "w1", new ActSetValue { Target = "e3", Value = "z" })).Steps[0].Committed.Should().Be("unproven", "a page can be in what was not read");
        desk.Sent.Should().BeEmpty();
        desk.Stopped = null;
        (await Run(host, null, "w1", new ActCheck { Target = "e4" })).Steps[0].Committed.Should().BeNull("a checkbox has no edit to end");
    }

    [Fact]
    public async Task Typed_text_is_committed_once_focus_leaves_the_field()
    {
        var (desk, host) = await StartAsync();
        var result = await Run(host, null, "w1", new ActType { Target = "e3", Text = " v2" }, new ActPress { Target = "e2" });
        result.Ok.Should().BeTrue();
        result.Steps[0].Committed.Should().Be("committed", "focus moved to the button and the field kept the text");
        desk.Sent.Should().NotContain(x => x.StartsWith("keys:", StringComparison.Ordinal), "nothing is sent after typed text");

        desk.OnPerform = () => desk.Values["n3"] = "Q3 report"; // the app puts its own value back when focus leaves
        var reverted = await Run(host, null, "w1", new ActType { Target = "e3", Text = " v3" }, new ActPress { Target = "e2" });
        reverted.Steps[0].Committed.Should().Be("not_committed");
        reverted.Steps[0].Warning.Should().Contain("did not keep it");

        var alone = await Run(host, null, "w1", new ActType { Target = "e3", Text = " v4" });
        alone.Steps[0].Committed.Should().Be("unproven", "focus never left the field");
    }

    [Fact]
    public async Task A_window_wait_moves_the_current_window_and_a_timeout_stops()
    {
        var (desk, host) = await StartAsync();
        _ = Task.Run(async () => { await Task.Delay(100); desk.OpenOther(); });

        var result = await Run(host, null, "w1",
            new ActPress { Target = "e2" },
            new ActWait { Until = new WaitCondition { Window = new WaitWindow { TitleContains = "export" } }, TimeoutMs = 3000 },
            new ActWait { Until = new WaitCondition { Text = new WaitText { Contains = "PDF" } }, TimeoutMs = 3000 });

        result.Ok.Should().BeTrue();
        result.Steps[1].Matched.Should().Be("w2");
        result.Steps[2].Window.Should().Be("w2", "text waits read the window the earlier wait moved to");
        result.Windows!.Opened.Should().Equal("w2");

        var timeout = await Run(host, null, "w1", new ActWait { Until = new WaitCondition { Window = new WaitWindow { TitleContains = "never" } }, TimeoutMs = 200 });
        timeout.Ok.Should().BeFalse();
        timeout.Steps[0].Error!.Code.Should().Be("wait_timeout");
    }

    [Fact]
    public async Task A_flicker_does_not_satisfy_a_wait()
    {
        var (desk, host) = await StartAsync();
        var reads = 0;
        desk.OnList = () => Interlocked.Increment(ref reads) == 2; // shown on one read only
        var result = await Run(host, null, "w1", new ActWait { Until = new WaitCondition { Window = new WaitWindow { TitleContains = "export" } }, TimeoutMs = 400 });
        result.Steps[0].Error!.Code.Should().Be("wait_timeout");
    }

    [Fact]
    public async Task Settle_before_any_input_passes_once_the_desktop_is_quiet()
    {
        var (_, host) = await StartAsync();
        var r = await Run(host, null, "w1", new ActWait { Until = new WaitCondition { Settle = true }, TimeoutMs = 5000 });
        r.Ok.Should().BeTrue(r.Steps[0].Error?.Message);
        r.Steps[0].Warning.Should().Contain("Nothing was sent before");
    }

    [Fact]
    public async Task A_refusal_on_an_empty_desktop_says_that_no_window_is_open()
    {
        var (desk, host) = await StartAsync();
        async Task<ComputerError> Error(string? window, ActStep step)
        {
            var r = await Run(host, null, window, step);
            r.Ok.Should().BeFalse();
            return (r.Error ?? r.Steps[0].Error)!;
        }
        ActStep text = new ActWait { Until = new WaitCondition { Text = new WaitText { Contains = "x" } }, TimeoutMs = 200 };
        host.Observed.WorkedIn = null;
        (await Error(null, text)).Message.Should().Contain("Name the window", "one is open");
        desk.Empty = true;
        foreach (var asks in new[] { await Error(null, text), await Error(null, new ActFocus { Find = new ActQuery { Role = "button" } }), await Error(null, new ActKeys { Keys = "escape" }), await Error("w9", text) })
        {
            asks.Message.Should().Be("No window is open on this desktop: there is nothing to act on.");
            asks.Hint.Should().Be("The host declared no apps to open.");
        }
        (await Error(null, new ActOpen { App = "Files" })).Message.Should().Contain("'Files' is not an app the host declared. No window is open");
        (await Error(null, new ActWait { Until = new WaitCondition { Window = new WaitWindow { TitleContains = "photo" } }, TimeoutMs = 200 })).Message.Should().StartWith("Not satisfied after").And.EndWith("No window is open on this desktop.");
    }

    [Fact]
    public async Task Settle_needs_a_change_after_the_previous_step()
    {
        var (desk, host) = await StartAsync();
        var quiet = await Run(host, null, "w1", new ActPress { Target = "e2" }, new ActWait { Until = new WaitCondition { Settle = true }, TimeoutMs = 600 });
        quiet.Steps[1].Error!.Code.Should().Be("no_change");

        desk.SignalOnPerform = true;
        var settled = await Run(host, null, "w1", new ActPress { Target = "e2" }, new ActWait { Until = new WaitCondition { Settle = true }, TimeoutMs = 3000 });
        settled.Ok.Should().BeTrue();
    }

    [Fact]
    public async Task The_same_call_again_returns_its_stored_result_and_sends_nothing()
    {
        var (desk, host) = await StartAsync();
        var first = await Run(host, "call-1", "w1", new ActPress { Target = "e2" });
        var again = await Run(host, "call-1", "w1", new ActPress { Target = "e2" });

        again.Replayed.Should().BeTrue();
        again.Steps.Should().BeEquivalentTo(first.Steps);
        desk.Performed.Should().ContainSingle();

        var clock = DateTimeOffset.UtcNow;
        var store = new ReplayStore { Clock = () => clock };
        store.Keep("k", first);
        clock += TimeSpan.FromMilliseconds(ActRules.ReplayKeepMs + 1);
        store.Find("k", out _).Should().Be(ReplayLookup.Evicted);
        store.Find("other", out _).Should().Be(ReplayLookup.New);
    }

    [Fact]
    public async Task A_second_call_waits_for_the_lock_and_is_refused_as_busy_when_it_does_not_come()
    {
        var (_, host) = await StartAsync(settings: s => s with { BatchLimit = TimeSpan.FromMilliseconds(200) });
        await host.State.Input.WaitAsync();
        try
        {
            var busy = await Run(host, null, "w1", new ActPress { Target = "e2" });
            busy.Error!.Code.Should().Be("input_busy");
            busy.InputEmitted.Should().BeFalse();
        }
        finally { host.State.Input.Release(); }
    }

    [Fact]
    public async Task Changes_compare_with_the_tree_last_read_and_list_the_surfaces_that_appeared()
    {
        var (desk, host) = await StartAsync();
        desk.OnPerform = () =>
        {
            desk.Values["n3"] = "Saved";
            lock (desk.Nodes) desk.Nodes.Add(Desk.Node(7, 0, 1, Role.Menu, "Context"));
        };

        var result = await Run(host, null, "w1", new ActPress { Target = "e2" });

        var changes = result.Changes.Should().ContainSingle().Subject;
        changes.Window.Should().Be("w1");
        changes.Outline.Should().Contain("~ e3").And.Contain("+ e");
        result.Surfaces.Should().ContainSingle().Which.Role.Should().Be("menu");
    }

    [Fact]
    public async Task A_window_that_opened_is_shown_whole_with_refs_the_next_step_can_use()
    {
        var (desk, host) = await StartAsync();
        desk.OnPerform = desk.OpenOther;

        var result = await Run(host, null, "w1", new ActPress { Target = "e2" });

        result.Windows!.Opened.Should().Equal("w2");
        var dialog = result.Changes!.Single(c => c.Window == "w2");
        dialog.Changes.Baseline.Should().Be("none");
        dialog.Outline.Should().Contain("Format: PDF").And.MatchRegex(@"e\d+");
        host.Observed.Told.LastAsked("w2").Should().NotBeNull("the next step's changes compare with what was shown");
    }

    [Fact]
    public async Task A_window_that_opens_a_moment_after_the_input_is_still_reported()
    {
        var (desk, host) = await StartAsync();
        desk.SignalOnPerform = true;
        var since = new System.Diagnostics.Stopwatch(); // by the clock when it is looked for: no timer that can come late
        desk.OnPerform = since.Start;
        desk.OnList = () => since.ElapsedMilliseconds >= 50;

        var result = await Run(host, null, "w1", new ActPress { Target = "e2" });

        result.Windows!.Opened.Should().Equal("w2");
        result.Changes!.Select(c => c.Window).Should().Contain("w2");
    }

    [Theory]
    [InlineData(true, true)] // an app that speaks: its silence is listened to until late changes have come
    [InlineData(true, false)] // and it is read again though nothing was heard: not all that an app says is
    [InlineData(false, false)] // one never heard: it gets that time before it is read at all
    public async Task A_change_that_comes_late_is_still_reported(bool speaks, bool tells)
    {
        ActResult result;
        var since = new System.Diagnostics.Stopwatch();
        var tries = 0;
        do
        {
            var (desk, host) = await StartAsync();
            if (speaks) { await host.Observed.Picture.FeedAsync(default); desk.Stir(); }
            desk.OnPerform = () => { since.Restart(); if (tells) _ = Task.Delay(220).ContinueWith(_ => desk.Stir()); };
            desk.OnRead = () => { if (since.ElapsedMilliseconds >= 220) desk.Values["n3"] = "Saved"; };

            result = await Run(host, null, "w1", new ActPress { Target = "e2" });
        }
        // A machine so slow that the first look took all the time a late change is given tells nothing: once more.
        while (result.Changes!.Single().Outline is not { Length: > 0 } && since.ElapsedMilliseconds >= 350 && ++tries < 5);

        result.Changes!.Single().Outline.Should().Contain("~ e3");
        result.Steps[0].Effect.Should().Be("change_seen");
    }

    [Fact]
    public async Task An_app_that_reacted_is_read_once_though_nothing_shows()
    {
        var (desk, host) = await StartAsync();
        desk.SignalOnPerform = true;
        var trees = desk.TreesRead;

        var result = await Run(host, null, "w1", new ActPress { Target = "e2" });

        (desk.TreesRead - trees).Should().Be(1);
        result.Steps[0].Warning.Should().StartWith("Nothing that can be read changed");
    }

    [Theory]
    [InlineData("14 pt", "14", true)]
    [InlineData("0.54″", "0.54\"", true)]
    [InlineData("0.38″", "0.375\"", true)]
    [InlineData("50%", "50", true)]
    [InlineData("70 pt", "60 pt", false)]
    [InlineData("14 mm", "14 pt", false)]
    [InlineData("7.87″", "20 cm", true)] // the app's own unit
    [InlineData("11.81″", "30 cm", true)]
    [InlineData("7.80″", "20 cm", false)]
    [InlineData("0.00″", "0.01 mm", false)]
    [InlineData("5.00 sec", "00:00:05", true)]
    [InlineData("90 s", "1:30", true)]
    [InlineData("5.00 sec", "5 cm", false)]
    [InlineData("5.00", "00:00:05", false)]
    [InlineData("0", "0.4", false)]
    [InlineData("C059", "Times New Roman", false)]
    [InlineData("14 May 2026", "14", false)]
    [InlineData("", "14", false)]
    public void A_field_writes_a_value_its_own_way(string shown, string wanted, bool kept) => Commits.Kept(shown, wanted).Should().Be(kept);

    [Theory]
    [InlineData(1, true)] // the app was still filling its fields
    [InlineData(int.MaxValue, false)]
    public async Task A_value_the_app_wrote_over_is_set_once_more_and_never_called_confirmed_when_it_is_gone(int times, bool holds)
    {
        var (desk, host) = await StartAsync();
        desk.OnKey = key => { if (key == "tab" && times-- > 0) desk.Values["n3"] = "70 pt"; };
        var result = await Run(host, null, "w1", new ActSetValue { Target = "e3", Value = "60 pt" });
        (result.Ok, result.Steps[0].Effect, result.Steps[0].Committed).Should().Be(holds ? (true, "confirmed", "committed") : (false, "suspected_noop", "not_committed"));
        if (!holds) result.Steps[0].Error!.Message.Should().Contain("70 pt");
    }

    [Fact]
    public async Task A_cursor_that_moved_is_something_that_changed()
    {
        var (desk, host) = await StartAsync();
        desk.Carets = [4];
        desk.Values["n3"] = "Dear Anna";
        desk.Focus = desk.Nodes[2];
        await Run(host, null, "w1", new ActKeys { Keys = "end" });

        desk.OnKey = key => { if (key == "home") desk.Carets.Add(0); };
        var moved = await Run(host, null, "w1", new ActKeys { Keys = "home" });
        (moved.Now!.Cursor, moved.Steps[0].Effect, moved.Steps[0].Warning).Should().Be(("\"|Dear Anna\"", "change_seen", null));

        var again = await Run(host, null, "w1", new ActKeys { Keys = "home" });
        again.Steps[0].Effect.Should().Be("unverifiable", "the cursor was there already");
    }

    [Fact]
    public async Task What_has_the_keyboard_is_asked_once_for_the_first_step_unless_something_was_heard()
    {
        var (desk, host) = await StartAsync(d => { d.Runs = [new TextPiece(0, 3, "H2O", Format: ["size 12"])]; d.Focus = d.Nodes[2]; });
        async Task<int> AskedAsync()
        {
            var before = desk.FocusAsked;
            (await Run(host, null, "w1", new ActKeys { Keys = "down" })).Ok.Should().BeTrue();
            return desk.FocusAsked - before;
        }

        (await AskedAsync()).Should().Be(2, "once before the first step, once for the answer");
        desk.OnList = () => { desk.Stir(); return false; };
        (await AskedAsync()).Should().BeGreaterThan(2, "the focus may have moved since it was read");
    }

    [Fact]
    public async Task Closing_a_dialog_shows_what_changed_in_its_apps_other_window_though_nothing_has_focus()
    {
        var (desk, host) = await StartAsync();
        desk.OpenOther();
        await ComputerObserver.RunAsync(desk, host.Observed, new ObserveWindows(), Options, default);
        await ComputerObserver.RunAsync(desk, host.Observed, new ObserveTree("w1"), Options, default);
        await ComputerObserver.RunAsync(desk, host.Observed, new ObserveTree("w2"), Options, default);
        desk.OnPerform = () => { desk.CloseOther(); desk.Values["n3"] = "Exported"; };

        // The step runs in the dialog; the change it makes is in the editor.
        var result = await Run(host, null, "w2", new ActPress { Find = new ActQuery { Name = "Format: PDF" } });

        result.Windows!.Closed.Should().Equal("w2");
        result.Changes.Should().ContainSingle().Which.Window.Should().Be("w1");
    }

    [Fact]
    public async Task A_window_that_opened_is_not_read_when_changes_are_off()
    {
        var (desk, host) = await StartAsync();
        desk.OnPerform = desk.OpenOther;

        var result = await ActRunner.RunAsync(host, new ActRequest { Window = "w1", Steps = [new ActPress { Target = "e2" }], Changes = false }, null, default);

        result.Windows!.Opened.Should().Equal("w2");
        result.Changes.Should().BeNull();
    }

    [Theory]
    [InlineData("=SUM(B2:B11)", false)]
    [InlineData("Total", true)]
    public async Task Cells_that_an_open_formula_hides_are_not_called_empty(string open, bool ok)
    {
        var (desk, host) = await StartAsync(d => { d.CellAt = (0, 0); d.Values["cell"] = ""; });
        desk.OpenEditor(open);
        var r = await ComputerObserver.RunAsync(desk, host.Observed, new ObserveTable("e2", "cells", Rows: 1, Columns: 1), Options, default, host.State);
        r.Ok.Should().Be(ok);
        if (!ok) r.Error!.Message.Should().Contain("a formula is being edited");
    }

    [Fact]
    public async Task Observe_wait_reads_only_and_says_whether_it_was_satisfied()
    {
        var (desk, host) = await StartAsync();
        var done = await ComputerObserver.RunAsync(desk, host.Observed,
            new ObserveWait(new WaitCondition { Ref = new WaitRef { Ref = "e3", ValueContains = "q3" } }), Options, default, host.State);
        done.Wait!.Satisfied.Should().BeTrue();
        done.Wait.Matched.Should().Be("e3");

        var not = await ComputerObserver.RunAsync(desk, host.Observed,
            new ObserveWait(new WaitCondition { Element = new WaitElement { Find = new ActQuery { Name = "Nope" } } }, "w1", 200), Options, default, host.State);
        not.Ok.Should().BeTrue();
        not.Wait!.Satisfied.Should().BeFalse();
        desk.Performed.Should().BeEmpty();
    }

    private static ActSelectRange Block(int row, int column, int toRow, int toColumn) => new()
    {
        Cell = new ActCell { Table = "e2", At = $"{row},{column}" },
        To = new ActRangeEnd { Cell = new ActCell { Table = "e2", At = $"{toRow},{toColumn}" } },
    };

    [Fact]
    public async Task A_block_of_cells_is_selected_with_arrows_and_proven_at_its_corners()
    {
        var (desk, host) = await StartAsync();
        desk.Sheet = new();
        var r = await Run(host, null, "w1", Block(1, 3, 28, 4));
        r.Ok.Should().BeTrue(r.Error?.Message);
        desk.Sent.Should().Equal("shift+downx27", "shift+rightx1");
        (r.Steps[0].Effect, desk.Sheet.Start, desk.Sheet.End).Should().Be(("confirmed", (1, 3), (28, 4)));

        desk.Sent.Clear();
        (await Run(host, null, "w1", Block(5, 5, 2, 5))).Ok.Should().BeTrue("a range may run upwards");
        desk.Sent.Should().Equal("shift+upx3");
    }

    [Theory]
    [InlineData("e2", "n2:press", null)]
    [InlineData("e3", null, "keys:enter@n3")]
    public async Task Confirm_without_a_confirm_action_presses_a_button_and_sends_enter_to_anything_else(string target, string? performed, string? sent)
    {
        var (desk, host) = await StartAsync();
        var r = await Run(host, null, "w1", new ActConfirm { Target = target });
        r.Ok.Should().BeTrue(r.Error?.Message);
        if (performed is not null) desk.Performed.Should().Contain(performed);
        desk.Sent.Should().Equal(sent is null ? [] : new[] { sent });
    }

    /// <summary>The four lines around a square: boxes without an action or a state, drawn in the middle of a wider picture and said to be at its corner.</summary>
    private static void Lines(Desk desk, int hit)
    {
        (string Name, Rect At)[] lines = [("Left", new(5, 5, 20, 110)), ("Right", new(95, 5, 20, 110)), ("Top", new(5, 5, 110, 20)), ("Bottom", new(5, 95, 110, 20))];
        desk.Nodes.Add(Desk.Node(4, 0, 1, Role.Group, "Lines") with { Bounds = Evidence<Rect>.Known(new Rect(0, 0, 200, 120)) });
        void Show(int focused)
        {
            for (var i = 0; i < lines.Length; i++)
                desk.Nodes[5 + i] = Desk.Node(5 + i, 4, 2, Role.Checkbox, lines[i].Name) with
                {
                    Bounds = Evidence<Rect>.Known(lines[i].At),
                    States = new(i == focused ? new HashSet<State> { State.Focused } : [], new HashSet<State> { State.Checked }, new HashSet<State>()),
                };
        }
        desk.Nodes.AddRange(Enumerable.Range(5, 4).Select(i => Desk.Node(i, 4, 2, Role.Checkbox, "")));
        Show(-1);
        foreach (var id in new[] { "n6", "n7", "n8", "n9" }) foreach (var a in new[] { "toggle", "check", "press" }) desk.Refuses.Add($"{id}:{a}");
        desk.OnClick = () => Show(hit);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(0, false)]
    public async Task A_box_without_an_action_or_a_state_is_clicked_where_it_is_drawn_and_the_one_that_was_hit_is_told(int hit, bool ok)
    {
        var (desk, host) = await StartAsync(d => Lines(d, hit));
        host = host with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } };
        var r = await Run(host, null, "w1", new ActToggle { Target = "e7" });
        r.Ok.Should().Be(ok, r.Error?.Message);
        desk.Sent.Where(s => s.StartsWith("click", StringComparison.Ordinal)).Should().ContainSingle().Which.Should().StartWith("click:72.25,29.75/", "40 pixels further than it says, in a picture of half the size");
        desk.Performed.Should().NotContain(p => p.EndsWith(":focus"), "the picture turns a line on when it gets the keyboard");
        r.Steps[0].Effect.Should().Be(ok ? "unverifiable" : "partial");
        if (!ok) (r.Steps[0].Error!.Message + r.Steps[0].Error!.Hint).Should().Contain("e6");
    }

    [Fact]
    public void A_line_is_clicked_where_no_other_one_crosses_it()
    {
        Rect picture = new(0, 0, 120, 120), across = new(5, 50, 110, 20), down = new(50, 5, 20, 110), whole = new(5, 5, 110, 110);
        CrossedBoxes.PointIn(across, [down], picture)!.Value.Should().Match<(double X, double Y)>(p => p.Y == 60 && (p.X < 44 || p.X > 76));
        CrossedBoxes.PointIn(across, [down, whole], picture).Should().NotBeNull("a diagonal's place is the whole square");
        CrossedBoxes.PointIn(whole, [whole], picture).Should().BeNull("two diagonals say the same place");
        CrossedBoxes.PointIn(new Rect(10, 10, 20, 20), [new Rect(10, 40, 20, 20)], new Rect(0, 0, 500, 500)).Should().Be((20.0, 20.0), "boxes in a column are where they say");
    }

    [Fact]
    public async Task A_box_that_does_not_say_whether_it_is_on_is_not_checked()
    {
        var (desk, host) = await StartAsync(d => Lines(d, 1));
        var r = await Run(host, null, "w1", new ActCheck { Target = "e7" });
        (r.Ok, r.InputEmitted, r.Steps[0].Error!.Code).Should().Be((false, false, "action_unsupported"));
        (r.Steps[0].Error!.Message + r.Steps[0].Error!.Hint).Should().Contain("Toggle it");
        desk.Sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(2, 2, true)]
    [InlineData(2, 3, false)]
    [InlineData(1, 2, false)]
    [InlineData(64, 64, true)]
    [InlineData(64, 65, false)]
    [InlineData(100, 65, true)]
    public async Task A_call_has_as_many_steps_as_the_host_allows(int most, int given, bool runs)
    {
        var (desk, host) = await StartAsync();
        host = host with { Settings = host.Settings with { MaxSteps = most } };
        var r = await Run(host, null, "w1", [.. Enumerable.Range(0, given).Select(_ => new ActCancel { Target = "e2" })]);
        if (runs) { (r.Error?.Code).Should().NotBe("invalid_argument"); return; }
        (r.Ok, r.InputEmitted, r.Error!.Code).Should().Be((false, false, "invalid_argument"));
        r.Error.Message.Should().Contain(most == 1 ? "takes 1 step (" : $"1 to {most} steps");
        desk.Sent.Should().BeEmpty();
    }

    [Theory]
    [InlineData(0, "keys:down")] // from row 0 no key goes up
    [InlineData(Desk.Grid.LastRow, "keys:down,keys:up")]
    public async Task A_block_inside_the_selected_one_is_selected_anew(int keyboardRow, string ended)
    {
        var (desk, host) = await StartAsync();
        var (first, last) = keyboardRow == 0 ? (0, 9) : (keyboardRow, keyboardRow - 9);
        desk.Sheet = new() { Start = (first, 0), End = (last, 4) };
        var (from, to) = (Math.Min(first, last) + 2, Math.Min(first, last) + 3);
        var r = await Run(host, null, "w1", Block(from, 0, to, 1));
        r.Ok.Should().BeTrue(r.Error?.Message);
        (desk.Sheet.Start, desk.Sheet.End).Should().Be(((from, 0), (to, 1)));
        string.Join(',', desk.Sent.Where(s => s.StartsWith("keys:", StringComparison.Ordinal)).Select(s => s.Split('@')[0])).Should().Be(ended);
    }

    [Fact]
    public async Task A_spreadsheets_cells_go_by_their_own_names_and_no_others()
    {
        ActCell Named(string name) => new() { Table = "e2", At = name };
        var (desk, host) = await StartAsync();
        desk.Sheet = new() { Named = true };
        var r = await Run(host, null, "w1", new ActSelectRange { Cell = Named("D2"), To = new ActRangeEnd { Cell = Named("e29") } });
        r.Ok.Should().BeTrue(r.Error?.Message);
        (r.Steps[0].Effect, desk.Sheet.Start, desk.Sheet.End).Should().Be(("confirmed", (1, 3), (28, 4)));

        desk.Sent.Clear();
        var counted = await Run(host, null, "w1", new ActSelect { Cell = new ActCell { Table = "e2", At = "12,0" } });
        (counted.Ok, counted.InputEmitted).Should().Be((false, false));
        $"{counted.Steps[0].Error!.Message} {counted.Steps[0].Error!.Hint}".Should().Contain("A13", "row 12 is most often meant as the sheet's own");

        desk.Sheet = new();
        var unnamed = await Run(host, null, "w1", new ActSelect { Cell = Named("A13") });
        (unnamed.Ok, unnamed.InputEmitted).Should().Be((false, false));
        unnamed.Steps[0].Error!.Hint.Should().Contain("counted from 0");

        foreach (var wrong in new[] { Named("12"), Named("Total"), Named("A0"), Named("1,"), Named("1,2,3"), Named("-1,0"), Named("") })
            (await Run(host, null, "w1", new ActSelect { Cell = wrong })).Error!.Code.Should().Be("invalid_argument");
        desk.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_block_that_went_too_far_stops_the_batch_and_one_nobody_can_read_says_so()
    {
        var (desk, host) = await StartAsync();
        desk.Sheet = new() { HiddenRow = true };
        var far = await Run(host, null, "w1", Block(1, 1, 4, 1), new ActKeys { Keys = "delete" });
        (far.Ok, far.NotAttempted, far.Steps[0].Effect).Should().Be((false, 1, "partial"));

        desk.Sheet = new() { Mute = true };
        (await Run(host, null, "w1", Block(1, 1, 4, 1))).Steps[0].Effect.Should().Be("unverifiable");
    }

    [Theory]
    [InlineData("one\ntwo wanted three", int.MaxValue)]
    [InlineData("a line that is far longer than the screen is wide\nand another such line\nthen wanted at last", 7)]
    [InlineData("\U0001F600 e\u0301\nwanted \U0001F600", int.MaxValue)]
    [InlineData("wanted\nand more\nbelow", 5)]
    public async Task Text_an_app_does_not_let_be_selected_is_selected_with_arrow_keys(string text, int wrap)
    {
        var (desk, host) = await StartAsync();
        desk.Values["n3"] = text;
        var start = TextUnits.CodePointIndex(text, text.IndexOf("wanted", StringComparison.Ordinal));
        foreach (var from in new[] { 0, TextUnits.CodePoints(text) })
        {
            desk.Pen = new() { Anchor = from, Caret = from, Wrap = wrap };
            var r = await Run(host, null, "w1", new ActSelectText { Target = "e3", Text = "wanted" });
            r.Steps[0].Effect.Should().Be("confirmed", r.Steps[0].Error?.Message);
            (desk.Pen.Anchor, desk.Pen.Caret).Should().Be((start, start + 6));

            // The caret goes elsewhere from there: the selection is given up first.
            var put = await Run(host, null, "w1", new ActSetCaret { Target = "e3", Offset = start + 2 });
            put.Steps[0].Effect.Should().Be("confirmed", put.Steps[0].Error?.Message);
            (desk.Pen.Anchor, desk.Pen.Caret).Should().Be((start + 2, start + 2));
        }
        desk.Sent.Clear();
        (await Run(host, null, "w1", new ActSetCaret { Target = "e3", Offset = start + 2 })).InputEmitted.Should().BeFalse("it is there");
        desk.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_caret_that_arrow_keys_do_not_bring_there_stops_the_batch_and_one_too_far_is_never_begun()
    {
        var (desk, host) = await StartAsync();
        desk.Values["n3"] = "0123456789";
        desk.Pen = new() { Stuck = 4 };
        var r = await Run(host, null, "w1", new ActSetCaret { Target = "e3", Offset = 8 }, new ActType { Text = "x" });
        (r.Ok, r.NotAttempted, r.Steps[0].Effect).Should().Be((false, 1, "partial"));
        r.Steps[0].Error!.Message.Should().Contain("caret at 4");

        desk.Values["n3"] = new string('x', ActRules.TextKeysMax + 1);
        desk.Pen = new();
        desk.Sent.Clear();
        var far = await Run(host, null, "w1", new ActSetCaret { Target = "e3", Offset = ActRules.TextKeysMax + 1 });
        far.Steps[0].Error!.Code.Should().Be("action_unsupported");
        desk.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task A_menu_the_app_has_no_action_for_is_opened_with_a_right_click_and_a_menu_buttons_with_a_press()
    {
        var (desk, start) = await StartAsync();
        var host = start with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } };
        desk.Refuses.UnionWith(["n2:show_menu", "n3:show_menu"]);
        desk.Nodes[1] = Desk.Node(1, 0, 1, Role.ListItem, "notes.txt");
        desk.Nodes[2] = Desk.Node(2, 0, 1, Role.MenuButton, "Main menu");
        (await Run(host, null, "w1", new ActShowMenu { Target = "e2" })).Ok.Should().BeTrue();
        desk.Button.Should().Be(PointerButton.Right);

        desk.Button = null;
        desk.Performed.Clear();
        (await Run(host, null, "w1", new ActShowMenu { Target = "e3" })).Ok.Should().BeTrue();
        desk.Performed.Should().Contain("n3:press");
        desk.Button.Should().BeNull();

        // Its press has to be a click too.
        desk.Refuses.Add("n3:press");
        (await Run(host, null, "w1", new ActShowMenu { Target = "e3" })).Ok.Should().BeTrue();
        desk.Button.Should().Be(PointerButton.Left);
    }

    [Theory]
    [InlineData("Save", null, true)]
    [InlineData("Save", "text", true)]
    [InlineData("Sav", null, false)]
    public async Task A_control_is_meant_before_a_text_that_says_its_name(string name, string? role, bool one)
    {
        var (desk, host) = await StartAsync(d => d.Nodes.Add(Desk.Node(4, 0, 1, Role.Text, "save")));
        (await Run(host, null, "w1", new ActPress { Find = new ActQuery { Name = name, Role = role } })).Ok.Should().Be(one);
        if (one) desk.Performed.Should().Equal(role is null ? "n2:press" : "n5:press");
        (await Run(host, null, "w1", new ActPress { Find = new ActQuery { Name = name, Nth = 1 } })).Ok.Should().BeTrue("a place in the list counts them all");
        desk.Performed[^1].Should().Be("n5:press");
    }

    [Fact]
    public void What_was_walked_last_goes_back_to_its_place()
    {
        ObservedNode[] walked = [Desk.Node(0, 0, 0, Role.Window, "w") with { Parent = null }, Desk.Node(1, 0, 1, Role.Tab, "one"), Desk.Node(2, 0, 1, Role.Tab, "two"),
            Desk.Node(3, 2, 2, Role.Button, "in two"), Desk.Node(4, 0, 1, Role.Button, "OK"), Desk.Node(5, 1, 2, Role.Group, "in one"), Desk.Node(6, 5, 3, Role.Button, "deep"), Desk.Node(7, 1, 2, Role.Button, "last in one")];
        var ordered = TreeShape.InOrder(walked);
        ordered.Select(n => n.Name.Value).Should().Equal("w", "one", "in one", "deep", "last in one", "two", "in two", "OK");
        ordered.Select(n => n.Parent).Should().Equal(null, 0, 1, 2, 1, 0, 5, 0);
        ordered.Select(n => n.Index).Should().Equal(Enumerable.Range(0, 8));
    }

    [Theory]
    [InlineData(null, false, true)]
    [InlineData(State.Focused, false, true)]
    [InlineData(null, true, false)]
    internal async Task The_button_in_a_menu_button_is_no_second_match(State? state, bool other, bool one)
    {
        var (desk, host) = await StartAsync();
        desk.Nodes[1] = Desk.Node(1, 0, 1, Role.MenuButton, "Main menu");
        desk.Nodes.Add(Desk.Node(4, 1, 2, Role.Button, other ? "Main menu options" : "Main menu") with { States = Desk.States(state is { } s ? [s] : []) });
        (await Run(host, null, "w1", new ActPress { Find = new ActQuery { Name = other ? "menu" : "Main menu" } })).Ok.Should().Be(one);
        (await Run(host, null, "w1", new ActPress { Find = new ActQuery { Name = "Main menu", Role = "button" } })).Ok.Should().BeTrue("its role was asked for");
    }

    [Fact]
    public async Task A_menu_opened_by_hand_is_the_one_that_was_not_in_the_window_before()
    {
        var (desk, start) = await StartAsync();
        var host = start with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } };
        desk.Refuses.Add("n2:show_menu");
        desk.Nodes[1] = Desk.Node(1, 0, 1, Role.ListItem, "notes.txt");
        desk.Nodes.Add(Desk.Node(4, 0, 1, Role.Menu, ""));
        desk.Nodes.Add(Desk.Node(5, 4, 2, Role.MenuItem, "Rename…"));
        desk.OnClick = () => desk.Nodes.AddRange([Desk.Node(6, 0, 1, Role.Menu, ""), Desk.Node(7, 6, 2, Role.Group, ""), Desk.Node(8, 7, 3, Role.MenuItem, "Rename…")]);
        var r = await Run(host, null, "w1", new ActMenu { Target = "e2", Path = ["Rename"] });
        r.Ok.Should().BeTrue(r.Steps[0].Error?.Message);
        desk.Performed.Should().Contain("n9:press").And.NotContain("n6:press");
    }

    [Fact]
    public async Task Keys_right_after_a_select_go_to_the_selected_item_when_the_keyboard_is_elsewhere()
    {
        async Task<Desk> After(Action<Desk>? change, params ActStep[] steps)
        {
            var (desk, start) = await StartAsync();
        var host = start with { Capture = new Ledgered { Image = new Rect(0, 0, 400, 200) } };
            ObservedNode Item(int i, string name, params State[] states) => Desk.Node(i, 4, 2, Role.ListItem, name) with { States = Desk.States(states) };
            desk.Nodes.Add(Desk.Node(4, 0, 1, Role.List, "Files"));
            desk.Nodes.AddRange([Item(5, "a.txt", State.Selected), Item(6, "b.txt")]);
            desk.Unfocusable.Add("n6");
            desk.Focus = desk.Nodes[1];
            desk.OnClick = () => desk.Focus = desk.Nodes[5];
            change?.Invoke(desk);
            (await Run(host, null, "w1", steps)).Steps[0].Effect.Should().Be("confirmed");
            return desk;
        }
        ActSelect select = new() { Find = new ActQuery { Name = "a.txt" } };
        ActKeys keys = new() { Keys = "f2" };
        (await After(null, select, keys)).Sent.Should().EndWith("keys:f2@n6").And.ContainSingle(s => s.StartsWith("click:", StringComparison.Ordinal));
        // The list has it: its own keys work on what is selected.
        (await After(d => d.Focus = d.Nodes[4], select, keys)).Sent.Should().Equal("keys:f2@n5");
        // A click would leave one of several.
        (await After(d => d.Nodes[6] = d.Nodes[6] with { States = Desk.States([State.Selected]) }, select, keys)).Sent.Should().Equal("keys:f2@n2");
        // Another step came between.
        (await After(null, select, new ActPress { Target = "e2" }, keys)).Sent.Should().Equal("keys:f2@n2");
    }

    [Fact]
    public async Task A_range_needs_two_ends_that_go_together()
    {
        var (desk, host) = await StartAsync();
        var cell = new ActCell { Table = "e2", At = "0,0" };
        (await Run(host, null, "w1", new ActSelectRange { Target = "e2", To = new ActRangeEnd() })).Error!.Code.Should().Be("invalid_argument");
        (await Run(host, null, "w1", new ActSelectRange { Target = "e2", To = new ActRangeEnd { Cell = cell } })).Error!.Code.Should().Be("invalid_argument");
        (await Run(host, null, "w1", new ActSelectRange { Cell = cell, To = new ActRangeEnd { Target = "e2" } })).Error!.Code.Should().Be("invalid_argument");
        (await Run(host, null, "w1", Block(0, 0, 5000, 0))).Error!.Code.Should().Be("invalid_argument");
        (await Run(host, null, "w1", new ActSelectRange { Target = "e2", To = new ActRangeEnd { Target = "e99" } })).Error!.Code.Should().Be("unknown_ref");
        desk.Sent.Should().BeEmpty();
    }

    [Fact]
    public void Act_is_one_synchronous_function_whose_schema_lists_every_step()
    {
        var function = ComputerObserveTests.Functions().Single(f => f.Name == "Act");
        function.ReadOnly.Should().BeFalse();
        var schema = function.JsonSchema.GetRawText();
        foreach (var step in new[] { "press", "check", "setValue", "type", "selectText", "keys", "menu", "click", "activate", "place", "open", "setClipboard", "wait" })
            schema.Should().Contain($"\"{step}\"");
        schema.Should().Contain("\"until\"").And.Contain("\"nth\"");
        function.ReturnJsonSchema!.Value.GetRawText().Should().Contain("\"notAttempted\"").And.Contain("\"inputEmitted\"");
    }

    /// <summary>Two windows of one app: an editor (w1) and an export dialog that opens on demand (w2).</summary>
    internal sealed class Desk : IAccessibilityBackend, IInputBackend
    {
        public static readonly WindowId Main = new("win-1"), Other = new("win-2");
        public readonly List<ObservedNode> Nodes =
        [
            Node(0, null, 0, Role.Window, "Report - Editor"),
            Node(1, 0, 1, Role.Button, "Save"),
            Node(2, 0, 1, Role.TextBox, "Title"),
            Node(3, 0, 1, Role.Checkbox, "Draft"),
        ];
        public readonly List<ObservedNode> OtherNodes = [Node(0, null, 0, Role.Dialog, "Export", window: Other), Node(1, 0, 1, Role.Text, "Format: PDF", window: Other)];
        public readonly Dictionary<string, string> Values = new() { ["n3"] = "Q3 report" };
        public readonly HashSet<string> Checked = [], NoEffect = [], Gone = [], Unfocusable = [];
        /// <summary>Accepts focus and does not take it.</summary>
        public readonly HashSet<string> Ignoring = [];
        /// <summary>"id:action" that the element has no route for.</summary>
        public readonly HashSet<string> Refuses = [];
        /// <summary>Controls whose app hears only a real click.</summary>
        public readonly HashSet<string> Unheard = [];
        public readonly Dictionary<string, string> Ranges = [], Numbers = [];
        /// <summary>What typing puts into a field, when it is not added to its end.</summary>
        public Func<string, string, string?>? OnText;
        public readonly List<string> Performed = [], Sent = [];
        public ObservedNode? Focus;
        public ScreenPoint? Hovered;
        public Func<string, string>? Transform;
        public Action? OnPerform, OnClick, OnHover, OnFocusAsked;
        public Action<ScrollInput>? OnWheel;
        public Func<bool>? OnList;
        /// <summary>Before a window is read.</summary>
        public Action? OnRead;
        public bool SignalOnPerform;
        public string App = "Editor", MainTitle = "Report - Editor";
        /// <summary>What the app does when a key ends an edit (a field that reverts on Tab).</summary>
        public Action<string>? OnKey;
        /// <summary>The one cell of a table. Typing into it opens an editor, whose text the cell takes on Return.</summary>
        public (int Row, int Column)? CellAt;
        private static readonly ObservedNode Cell = Node(0, null, 0, Role.Cell, "") with { Identity = new ElementIdentity(Main, "cell", new Dictionary<string, string>()) };
        /// <summary>A second cell. An open formula keeps the keyboard when it is given focus; plain text is kept and the keyboard moves.</summary>
        public (int Row, int Column)? NextCell;
        /// <summary>The app does not take what is in the editor: Return leaves it open.</summary>
        public bool KeepsEditing;
        private string _edited = "cell";
        private static readonly ObservedNode Next = Node(0, null, 0, Role.Cell, "") with { Identity = new ElementIdentity(Main, "next", new Dictionary<string, string>()) };
        private static readonly ObservedNode Editor = Node(0, null, 0, Role.TextBox, "") with { Identity = new ElementIdentity(Main, "editor", new Dictionary<string, string>()) };
        private volatile bool _otherOpen;
        private readonly ChangeFeed _feed = new();

        public void OpenEditor(string text, Role role = Role.TextBox) => (Values["editor"], Focus) = (text, Editor with { Role = Editor.Role with { Role = role } });
        public void OpenOther() => _otherOpen = true;
        /// <summary>The other window takes the front, as a dialog does, and the app says something changed.</summary>
        public void OpenInFront()
        {
            (_otherFront, _otherOpen) = (true, true);
            _feed.Publish(new ChangeSignal(EventKind.WindowOpened, 7, "fake", DateTimeOffset.UtcNow));
        }
        public void Say(string text, int process = 7) => _feed.Publish(new ChangeSignal(EventKind.Announcement, process, "fake", DateTimeOffset.UtcNow) { Text = text });
        /// <summary>The app says something changed, without saying what.</summary>
        public void Stir(int process = 7) => _feed.Publish(new ChangeSignal(EventKind.PropertyChanged, process, "fake", DateTimeOffset.UtcNow));
        /// <summary>The app does not answer: its windows are there, and nothing in them is.</summary>
        public volatile bool Hung;
        /// <summary>No window is open at all.</summary>
        public bool Empty { get; set; }
        public void ToFront(bool other) => _otherFront = other;
        public int TreesRead;
        private volatile bool _otherFront;
        public int OtherProcess = 7, Listed;
        public string OtherApp = "Editor";
        public void CloseOther() => _otherOpen = false;

        public ValueTask<ChangeFeed?> Subscribe(CancellationToken ct) => new(_feed);

        public AccessibilityPlatform Platform { get; set; } = AccessibilityPlatform.Atspi;
        /// <summary>Where the caret was put; null when the fields' text cannot be reached.</summary>
        public List<int>? Carets;
        public BackendCapabilities Capabilities { get; } = new(new HashSet<AccessibleAction>(), new HashSet<string>());
        public IReadOnlyList<InputRoute> AvailableRoutes => [];

        public ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken ct = default)
        {
            AppName = App;
            Listed++;
            if (Empty) return new(new WindowInventory([], true, []));
            var front = _otherOpen && _otherFront;
            var windows = new List<WindowInfo> { Window(Main, MainTitle) with { Focused = front ? Evidence.False : Evidence.True } };
            if (_otherOpen || OnList?.Invoke() == true)
                windows.Add(Window(Other, "Export PDF") with { ProcessId = OtherProcess, App = Evidence<string>.Known(OtherProcess == 7 ? App : OtherApp), Focused = front ? Evidence.True : Evidence.False });
            return new(new WindowInventory(windows.ConvertAll(w => w with { Silent = Hung }), !Hung, []));
        }

        private static WindowInfo Window(WindowId id, string title) =>
            new(id, 7, Evidence<string>.Known(title), Evidence<Rect>.Known(new Rect(0, 0, 100, 100)), id == Main ? Evidence.True : Evidence.False, Evidence<string>.Known(AppName));

        private static string AppName = "Editor";

        private List<ObservedNode> Of(WindowId window)
        {
            lock (Nodes)
                return (window == Other ? OtherNodes : Nodes).Select(n => n with
                {
                    Properties = Values.TryGetValue(n.Identity.NativeId, out var v) ? new Dictionary<Property, Evidence<string>> { [Property.Value] = Evidence<string>.Known(v) } : n.Properties,
                    States = Checked.Contains(n.Identity.NativeId) ? States([State.Checked]) : n.States,
                }).ToList();
        }

        public ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken ct = default)
        {
            if (query.Root is null) TreesRead++;
            OnRead?.Invoke();
            var nodes = Of(window);
            if (query.Root is { } root)
            {
                if (Sheet is { } sheet && root.NativeId.StartsWith("at:", StringComparison.Ordinal))
                    return new(new ObservedTree(window, [sheet.Cell(int.Parse(root.NativeId.Split(':')[1]), int.Parse(root.NativeId.Split(':')[2]))], true, null));
                var hit = root.NativeId == "cell" ? Cell : root.NativeId == "next" ? Next : root.NativeId == "editor" ? Editor : nodes.FirstOrDefault(n => n.Identity.NativeId == root.NativeId);
                if (hit is null) return new(new ObservedTree(window, [], false, TreeQuery.StaleRoot));
                if (query.MaxNodes == 1 || hit == Cell || hit == Next || hit == Editor) return new(new ObservedTree(window, [hit], true, null));
                // The element and what is under it, numbered from it.
                var under = new List<ObservedNode> { hit };
                foreach (var n in nodes) if (n.Parent is { } parent && under.Any(u => u.Index == parent)) under.Add(n);
                var at = under.Select((n, i) => (n.Index, i)).ToDictionary(x => x.Index, x => x.i);
                return new(new ObservedTree(window, [.. under.Select((n, i) => n with { Index = i, Parent = i == 0 ? null : at[n.Parent!.Value] })], true, null));
            }
            return new(new ObservedTree(window, nodes, Stopped is null, Stopped));
        }

        /// <summary>Why a window's walk ends before its end; null: it does not.</summary>
        public string? Stopped { get; set; }

        public ValueTask<SearchResult> FindAsync(WindowId window, ElementSearch search, Deadline deadline, CancellationToken ct = default) =>
            ElementSearchRunner.WalkAsync(this, window, search, deadline, ct);

        public int FocusAsked;
        /// <summary>So many looks after the first input, nothing says that it has the keyboard.</summary>
        internal int FocusMovesFor;

        public ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken ct = default)
        {
            OnFocusAsked?.Invoke();
            return new(++FocusAsked > 0 && (Sent.Count == 0 || FocusMovesFor-- <= 0) && Focus is { } f ? Evidence<ObservedNode>.Known(f) : Evidence<ObservedNode>.Unknown("no focus event yet"));
        }

        public ValueTask<Evidence<ObservedNode>> MenuBarAsync(WindowId window, Deadline deadline, CancellationToken ct = default) => new(Evidence<ObservedNode>.Absent());

        public ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken ct = default) =>
            new(Gone.Contains(identity.NativeId) ? Evidence<LiveElement>.Absent("gone") : Evidence<LiveElement>.Known(new RemoteTests.FakeElement(identity)));

        public ValueTask<Outcome> PerformAsync(LiveElement element, AccessibleActionRequest request, Deadline deadline, CancellationToken ct = default)
        {
            var id = element.Identity.NativeId;
            var token = AccessibleActionInfo.Token(request.Action);
            if (request.Action == AccessibleAction.Check && Checked.Contains(id))
                return new(new Outcome(Delivery.NotDelivered, ActionEffect.Confirmed, "fake.check", [new("state_readback", "already checked")]));
            if (request.Action == AccessibleAction.Confirm) return new(Outcome.Refused(RefusalCode.ActionUnsupported, "fake.confirm"));
            if (request.Action == AccessibleAction.Focus && Unfocusable.Contains(id)) return new(Outcome.Refused(RefusalCode.ActionUnsupported, "fake.focus"));
            if (request.Action == AccessibleAction.Focus && Ignoring.Contains(id)) return new(new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, "fake.focus", []));
            Performed.Add($"{id}:{token}");
            OnPerform?.Invoke();
            if (Sheet is { Mute: false } held && held.Start != held.End && request.Action == AccessibleAction.Select && id.Split(':') is ["at", var hr, var hc] && held.Holds(int.Parse(hr), int.Parse(hc)))
                return new(new Outcome(Delivery.NotDelivered, ActionEffect.Confirmed, "fake.select", [new("state_readback", "already selected")]));
            if (Sheet is { } grid && request.Action == AccessibleAction.Select && id.Split(':') is ["at", var r, var c]) grid.Start = grid.End = (int.Parse(r), int.Parse(c));
            // Focus follows a focus action and a press, as it does in an app.
            if (request.Action is AccessibleAction.Focus or AccessibleAction.Press) Focus = Of(element.Identity.Window).FirstOrDefault(n => n.Identity.NativeId == id) ?? Focus;
            if (id is "cell" or "next" && request.Action == AccessibleAction.Focus && !(Focus == Editor && Values["editor"].StartsWith('=')))
            {
                if (Focus == Editor) Values[_edited] = Values["editor"];
                Focus = id == "cell" ? Cell : Next;
            }
            if (SignalOnPerform) _feed.Publish(new ChangeSignal(EventKind.StructureChanged, 7, "test", DateTimeOffset.UtcNow));
            if (NoEffect.Contains(id)) return new(new Outcome(Delivery.DeliveredUnverified, ActionEffect.SuspectedNoop, "fake." + token, []));
            if (Unheard.Contains(id) && request.Action != AccessibleAction.Focus) return new(Outcome.Refused(RefusalCode.NeedsClick, "fake." + token));
            if (Refuses.Contains($"{id}:{token}")) return new(Outcome.Refused(RefusalCode.ActionUnsupported, "fake." + token));
            if (request.Action == AccessibleAction.SetValue) Values[id] = request.Value ?? "";
            return new(request.Action is AccessibleAction.Press || (request.Action == AccessibleAction.Focus && NextCell is null) // a sheet with several cells says that focus moved, whatever its editor does
                ? new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, "fake." + token, [])
                : new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, "fake." + token, [new("state_readback", token)]));
        }

        /// <summary>What the input system says of a window's own keyboard; null when it does not say.</summary>
        public bool? Reaches;
        public ValueTask<Evidence<bool>> ReachesAsync(ElementIdentity field, Deadline deadline, CancellationToken ct = default) =>
            new(Reaches is { } known ? Evidence<bool>.Known(known) : Evidence<bool>.Unknown("not said"));

        public ValueTask<Outcome> SendAsync(InputRequest request, WindowId? target, Effect allowed, Deadline deadline, CancellationToken ct = default)
        {
            switch (request)
            {
                case TextInput t:
                    if (t.Field is null) { Sent.Add("text@"); break; }
                    if (t.Field.NativeId is "cell" or "next")
                    {
                        // Keys go where the keyboard is, whatever they are meant for.
                        if (Focus == Editor) { Values["editor"] += t.Text; break; }
                        (_edited, Values["editor"], Focus) = (t.Field.NativeId, t.Text, Editor);
                        break;
                    }
                    if (OnText?.Invoke(t.Field.NativeId, t.Text) is { } taken) { Values[t.Field.NativeId] = taken; Sent.Add($"text@{t.Field.NativeId}"); break; }
                    Values[t.Field.NativeId] = Values.GetValueOrDefault(t.Field.NativeId, "") + (Transform?.Invoke(t.Text) ?? t.Text);
                    Sent.Add($"text@{t.Field.NativeId}");
                    break;
                case ClickInput c:
                    Button = c.Button;
                    Sent.Add($"click:{c.Point.X},{c.Point.Y}/{c.Point.CaptureId}@{target?.Value}");
                    OnClick?.Invoke();
                    break;
                case DragInput d:
                    Sent.Add($"drag:{d.Path.Count}@{target?.Value}");
                    break;
                case HoverInput or ScrollInput:
                    Sent.Add($"{request.GetType().Name}@{target?.Value}");
                    if (request is HoverInput hover)
                    {
                        Hovered = hover.Point;
                        OnHover?.Invoke();
                    }
                    else if (request is ScrollInput wheel) OnWheel?.Invoke(wheel);
                    break;
                case KeyChordInput k when Pen is { } pen && pen.Moves(k, Values[k.Field!.NativeId]):
                    Sent.Add($"{(k.Modifiers.Count > 0 ? "shift+" : "")}{KeyInfo.Token(k.Key)}x{k.Taps}");
                    break;
                case KeyChordInput { Modifiers: [Modifier.Shift] } k when Sheet is { } sheet:
                    Sent.Add($"shift+{KeyInfo.Token(k.Key)}x{k.Taps}");
                    var by = k.Taps + (sheet.HiddenRow ? 1 : 0);
                    sheet.End = k.Key switch { Key.Down => (sheet.End.Row + by, sheet.End.Column), Key.Up => (sheet.End.Row - by, sheet.End.Column), Key.Right => (sheet.End.Row, sheet.End.Column + by), _ => (sheet.End.Row, sheet.End.Column - by) };
                    break;
                case KeyChordInput { Modifiers.Count: 0, Key: Key.Up or Key.Down } k when Sheet is { } sheet:
                    Sent.Add($"keys:{KeyInfo.Token(k.Key)}@{k.Field?.NativeId}");
                    var row = Math.Clamp(sheet.Start.Row + (k.Key == Key.Down ? 1 : -1), 0, Grid.LastRow);
                    if (row != sheet.Start.Row) sheet.Start = sheet.End = (row, sheet.Start.Column);
                    break;
                case KeyChordInput k:
                    Sent.Add($"keys:{KeyInfo.Token(k.Key)}@{k.Field?.NativeId}");
                    OnKey?.Invoke(KeyInfo.Token(k.Key));
                    if (k.Key == Key.Tab) Focus = null;
                    if (k.Key == Key.Escape && Focus == Editor) Focus = _edited == "cell" ? Cell : Next;
                    if (k.Key == Key.Enter && Focus == Editor && !KeepsEditing) { Values[_edited] = Values["editor"]; Focus = Of(Main)[0]; }
                    break;
            }
            return new(new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, "fake.input", []));
        }

        public ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(LiveElement element, IReadOnlyCollection<Property> properties, Deadline deadline, CancellationToken ct = default) =>
            new(properties.ToDictionary(p => p, p => p == Property.Value && Values.TryGetValue(element.Identity.NativeId, out var v) ? Evidence<string>.Known(v)
                : p == Property.Range && Ranges.TryGetValue(element.Identity.NativeId, out var r) ? Evidence<string>.Known(r)
                : p == Property.Number && Numbers.TryGetValue(element.Identity.NativeId, out var at) ? Evidence<string>.Known(at)
                : p == Property.Name && Of(element.Identity.Window).FirstOrDefault(n => n.Identity.NativeId == element.Identity.NativeId) is { } named ? named.Name : Evidence<string>.Absent()));

        public ValueTask<Evidence<ObservedNode>> CellAsync(LiveElement table, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) =>
            new(Sheet is { } s ? Evidence<ObservedNode>.Known(s.Cell(cell.Row, cell.Column)) : CellAt == (cell.Row, cell.Column) ? Evidence<ObservedNode>.Known(Cell) : NextCell == (cell.Row, cell.Column) ? Evidence<ObservedNode>.Known(Next) : Evidence<ObservedNode>.Absent("no such cell"));

        public ValueTask<Evidence<IReadOnlyList<string>>> ReadTableAsync(LiveElement table, TableOperation operation, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) =>
            new(operation == TableOperation.CellAt && CellAt == (cell.Row, cell.Column) ? Evidence<IReadOnlyList<string>>.Known([Values.GetValueOrDefault("cell", "")]) : Evidence<IReadOnlyList<string>>.Absent());

        public ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken ct = default) =>
            new(Pen is not null && Values.TryGetValue(element.Identity.NativeId, out var written) ? Pen.Answer(written, operation, target) : Carets is not null && Values.TryGetValue(element.Identity.NativeId, out var text) ? Evidence<TextAnswer>.Known(CaretAnswer(text, operation, target)) : Runs is null ? Evidence<TextAnswer>.Absent() : operation switch
            {
                TextOperation.Length => Evidence<TextAnswer>.Known(new TextAnswer(Length: Runs.Sum(r => r.Length))),
                TextOperation.ReadFormat => Evidence<TextAnswer>.Known(new TextAnswer { Pieces = Runs }),
                _ => Evidence<TextAnswer>.Absent(),
            });

        public int SelectedLength;

        private TextAnswer CaretAnswer(string text, TextOperation operation, TextTarget target)
        {
            if (operation == TextOperation.SetCaret) Carets!.Add(target.Start);
            return operation switch
            {
                TextOperation.Length => new(Length: text.Length),
                TextOperation.ReadRange => new(text.Substring(target.Start, target.Length)),
                TextOperation.ReadSelection => new(Start: Carets!.LastOrDefault(), Length: SelectedLength),
                TextOperation.ReadFormat => new() { Pieces = [new TextPiece(target.Start, target.Length, "", Format: ["bold", "size 12"])] },
                _ => new(Start: Carets!.LastOrDefault(), Route: "fake"),
            };
        }

        public PointerButton? Button;

        /// <summary>A text whose app says where its caret and selection are and lets only keys move them.</summary>
        public Typewriter? Pen;

        internal sealed class Typewriter
        {
            /// <summary>In code points, as the app counts them.</summary>
            public int Anchor, Caret;
            /// <summary>A line longer than this goes on in the next one on the screen.</summary>
            public int Wrap = int.MaxValue;
            /// <summary>Where each letter is drawn.</summary>
            public Func<int, Rect>? Letters;
            /// <summary>The caret goes no further than here.</summary>
            public int Stuck = int.MaxValue;

            public bool Moves(KeyChordInput k, string text)
            {
                if (k.Key is not (Key.Left or Key.Right or Key.Up or Key.Down)) return false;
                var held = k.Modifiers.Count > 0;
                for (var i = 0; i < k.Taps; i++)
                {
                    if (!held && Anchor != Caret) { Caret = Anchor = k.Key is Key.Left or Key.Up ? Math.Min(Anchor, Caret) : Math.Max(Anchor, Caret); continue; }
                    var next = Next(k.Key, text);
                    if (next <= Stuck) Caret = next;
                    if (!held) Anchor = Caret;
                }
                return true;
            }

            private int Next(Key key, string text)
            {
                // Where each letter starts: a letter can be several code points, and the caret never stands inside one.
                var stops = System.Globalization.StringInfo.ParseCombiningCharacters(text).Select(u => TextUnits.CodePointIndex(text, u)).Append(TextUnits.CodePoints(text)).ToList();
                var at = stops.IndexOf(Caret);
                if (key is Key.Left or Key.Right) return stops[Math.Clamp(at + (key == Key.Right ? 1 : -1), 0, stops.Count - 1)];
                List<int> rows = [0];
                for (var i = 1; i < stops.Count; i++)
                    if (text[TextUnits.Utf16Index(text, stops[i - 1])] == '\n' || i - rows[^1] >= Wrap) rows.Add(i);
                var row = rows.FindLastIndex(r => r <= at);
                var to = row + (key == Key.Down ? 1 : -1);
                if (to < 0 || to >= rows.Count) return Caret;
                var last = to + 1 < rows.Count ? rows[to + 1] - 1 : stops.Count - 1;
                return stops[Math.Min(rows[to] + at - rows[row], last)];
            }

            public Evidence<TextAnswer> Answer(string text, TextOperation operation, TextTarget target) => operation switch
            {
                TextOperation.Length => Evidence<TextAnswer>.Known(new TextAnswer(Length: TextUnits.CodePoints(text))),
                TextOperation.ReadRange => Evidence<TextAnswer>.Known(new TextAnswer(TextUnits.Slice(text, target.Start, target.Length))),
                TextOperation.ReadCaret => Evidence<TextAnswer>.Known(new TextAnswer(Start: Caret)),
                TextOperation.ReadSelection when Anchor != Caret => Evidence<TextAnswer>.Known(new TextAnswer(Start: Math.Min(Anchor, Caret), Length: Math.Abs(Anchor - Caret))),
                TextOperation.RangeBounds when Letters is not null => Evidence<TextAnswer>.Known(new TextAnswer(Bounds: Letters(target.Start))),
                _ => Evidence<TextAnswer>.Absent("not supported"),
            };
        }

        /// <summary>A sheet whose cells say whether they are selected.</summary>
        public Grid? Sheet;

        internal sealed class Grid
        {
            public (int Row, int Column) Start = (-1, -1), End = (-1, -1);
            /// <summary>An arrow down or up passes one row the app hides.</summary>
            public bool HiddenRow;
            public bool Mute;
            /// <summary>The cells call themselves A1, B2.</summary>
            public bool Named;
            public const int LastRow = 99;
            public bool Holds(int row, int column) =>
                row >= Math.Min(Start.Row, End.Row) && row <= Math.Max(Start.Row, End.Row) && column >= Math.Min(Start.Column, End.Column) && column <= Math.Max(Start.Column, End.Column);
            public ObservedNode Cell(int row, int column)
            {
                var on = Holds(row, column);
                return Node(0, null, 0, Role.Cell, Named ? CellNames.Of(new(row, column)) : "") with
                {
                    Identity = new ElementIdentity(Main, $"at:{row}:{column}", new Dictionary<string, string>()),
                    States = Mute ? new StateResolution(new HashSet<State>(), new HashSet<State> { State.Selected }, new HashSet<State>()) : States(on ? [State.Selected] : []),
                };
            }
        }

        /// <summary>The formatted text every element has, when a test gives one.</summary>
        public IReadOnlyList<TextPiece>? Runs;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        internal static StateResolution States(State[] present) => new(new HashSet<State>(present), new HashSet<State>(), new HashSet<State>());

        internal static ObservedNode Node(int index, int? parent, int depth, Role role, string name, WindowId? window = null) =>
            new(index, parent, depth, new RoleResolution(role, null, true, false, false), States([]),
                Evidence<string>.Known(name), Evidence<string>.Absent(), Evidence<Rect>.Known(index == 0 ? new Rect(0, 0, 400, 200) : new Rect(index * 10, 0, 10, 10)),
                new ElementIdentity(window ?? Main, (window == Other ? "o" : "n") + (index + 1), new Dictionary<string, string>()),
                null, null, new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<Property, Evidence<string>>());
    }
}
