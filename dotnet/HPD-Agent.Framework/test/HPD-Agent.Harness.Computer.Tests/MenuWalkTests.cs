using FluentAssertions;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The menu walk through Act's menu step, over a fake menu bar whose submenus fill in only once opened.</summary>
public sealed class MenuWalkTests
{
    private static readonly ObserveOptions Options = new(TimeSpan.FromSeconds(5), 400);

    private static async Task<(Menus Desk, ActHost Host)> StartAsync(AccessibilityPlatform platform = AccessibilityPlatform.Atspi, bool popups = false)
    {
        var desk = new Menus(platform) { Popups = popups };
        var observed = new ObserveState();
        var host = new ActHost(desk, desk, null, observed, new ActState(),
            new ActSettings(ActSettings.DefaultAllowed, [], null, Options) { AppearWait = TimeSpan.FromMilliseconds(300) });
        await ComputerObserver.RunAsync(desk, observed, new ObserveWindows(), Options, default);
        return (desk, host);
    }

    private static Task<ActResult> Menu(ActHost host, params string[] path) =>
        ActRunner.RunAsync(host, new ActRequest { Window = "w1", Steps = [new ActMenu { Path = path }], Changes = false }, null, default);

    [Fact]
    public async Task A_path_opens_each_level_and_activates_the_last_item()
    {
        var (desk, host) = await StartAsync();
        var result = await Menu(host, "File", "Recent", "Report.txt");

        result.Ok.Should().BeTrue(result.Steps[0].Error?.Message);
        desk.Performed.Should().Equal("File:press", "Recent:press", "Report.txt:press");
        result.Steps[0].Target.Should().NotBeNull("the activated item gets a ref");
        result.Steps[0].Route.Should().Contain("File>Recent>Report.txt");
    }

    [Theory]
    [InlineData("File", "Recent", "Report.txt")]
    [InlineData("Recent", "Report.txt")]
    public async Task A_menu_that_is_the_target_may_be_named_in_the_path_too(params string[] path)
    {
        var (desk, host) = await StartAsync();
        var result = await ActRunner.RunAsync(host, new ActRequest { Window = "w1", Steps = [new ActMenu { Find = new ActQuery { Name = "File" }, Path = path }], Changes = false }, null, default);

        result.Ok.Should().BeTrue(result.Error?.Message ?? result.Steps[0].Error?.Message);
        desk.Performed.Should().Equal("File:show_menu", "Recent:press", "Report.txt:press");
    }

    [Fact]
    public async Task A_label_that_is_neither_in_the_target_nor_its_own_is_refused()
    {
        var (_, host) = await StartAsync();
        var result = await ActRunner.RunAsync(host, new ActRequest { Window = "w1", Steps = [new ActMenu { Find = new ActQuery { Name = "File" }, Path = ["Edit", "Recent"] }], Changes = false }, null, default);

        result.Steps[0].Error!.Code.Should().Be("menu_item_not_found");
    }

    [Fact]
    public async Task Labels_match_exactly_first_then_without_ellipsis_mnemonics_and_shortcuts()
    {
        var (desk, host) = await StartAsync();
        (await Menu(host, "file", "save as")).Ok.Should().BeTrue("\"Save as…\" matches without its ellipsis");
        (await Menu(host, "File", "Print")).Ok.Should().BeTrue("\"&Print\\tCtrl+P\" matches without its mnemonic and shortcut");
        desk.Performed.Should().Contain(["Save as…:press", "&Print\tCtrl+P:press"]);

        MenuWalk.Normalize("_Open...").Should().Be("open");
        MenuWalk.Normalize("Fish && Chips").Should().Be("fish & chips");
    }

    [Fact]
    public async Task A_missing_label_lists_the_level_and_closes_what_was_opened()
    {
        var (desk, host) = await StartAsync();
        var result = await Menu(host, "File", "Nope");

        result.Ok.Should().BeFalse();
        var error = result.Steps[0].Error!;
        error.Code.Should().Be("menu_item_not_found");
        error.Message.Should().Contain("\"Open\"").And.Contain("\"Recent\"").And.Contain("were closed");
        desk.Sent.Should().Equal(["escape"], "AT-SPI has no close action: Escape closes the opened menu");
        result.InputEmitted.Should().BeTrue("File was opened");
        result.Steps[0].Retry.Should().Be("unsafe", "menus were opened and closed: repeating is not safe");
    }

    [Fact]
    public async Task A_closed_submenu_is_never_searched()
    {
        var (desk, host) = await StartAsync();
        var result = await Menu(host, "File", "Report.txt");
        result.Steps[0].Error!.Code.Should().Be("menu_item_not_found", "Report.txt is in Recent, which was not opened");
        desk.ReadUnder.Should().NotContain("Recent");
    }

    [Fact]
    public async Task Disabled_and_ambiguous_items_activate_nothing()
    {
        var (desk, host) = await StartAsync();
        (await Menu(host, "File", "Disabled item")).Steps[0].Error!.Code.Should().Be("menu_item_disabled");
        (await Menu(host, "File", "Copy")).Steps[0].Error!.Code.Should().Be("menu_item_ambiguous");
        desk.Performed.Should().Equal("File:press", "File:press");
    }

    [Fact]
    public async Task On_UIA_a_level_opens_by_expand_and_closes_by_collapse()
    {
        var (desk, host) = await StartAsync(AccessibilityPlatform.Uia);
        (await Menu(host, "File", "Nope")).Steps[0].Error!.Code.Should().Be("menu_item_not_found");
        desk.Performed.Should().Equal("File:expand", "File:collapse");
        desk.Sent.Should().BeEmpty();
    }

    [Fact]
    public async Task On_AX_an_item_runs_in_its_closed_menu_and_nothing_is_opened()
    {
        var (desk, host) = await StartAsync(AccessibilityPlatform.Ax);
        var result = await Menu(host, "File", "Recent", "Report.txt");
        result.Ok.Should().BeTrue(result.Steps[0].Error?.Message);
        desk.Performed.Should().Equal("win:raise", "Report.txt:press");
        desk.ReadUnder.Should().NotContain("Open", "only the levels the path names are read");

        desk.Performed.Clear();
        (await Menu(host, "File", "Copy")).Steps[0].Error!.Code.Should().Be("menu_item_ambiguous");
        desk.Performed.Should().Equal("win:raise");
    }

    [Fact]
    public async Task On_AX_a_closed_submenu_the_walk_skips_is_read_by_itself()
    {
        var (desk, host) = await StartAsync(AccessibilityPlatform.Ax);
        desk.SkipsClosed = true;
        (await Menu(host, "File", "Recent", "Report.txt")).Ok.Should().BeTrue();
        desk.Performed.Should().Equal("win:raise", "Report.txt:press");
    }

    [Fact]
    public async Task On_AX_a_menu_that_fills_in_when_opened_is_opened_and_closed_after_its_item_ran()
    {
        var (desk, host) = await StartAsync(AccessibilityPlatform.Ax);
        desk.Lazy = true;
        var result = await Menu(host, "File", "Recent", "Report.txt");
        result.Ok.Should().BeTrue(result.Steps[0].Error?.Message);
        desk.Performed.Should().Equal("win:raise", "File:press", "Recent:press", "Report.txt:press", "File:cancel");
        result.Steps[0].Warning.Should().BeNull("it was closed");

        desk.CancelDoesNothing = true;
        (await Menu(host, "File", "Open")).Steps[0].Warning.Should().Contain("may still be open");
    }

    [Fact]
    public async Task On_AX_only_a_menu_gone_from_the_screen_is_said_to_be_closed()
    {
        var (desk, host) = await StartAsync(AccessibilityPlatform.Ax);
        (await Menu(host, "File", "Nope")).Steps[0].Error!.Message.Should().Contain("were closed");
        desk.Performed.Should().Equal("win:raise", "File:press", "File:cancel");

        desk.CancelDoesNothing = true; // the call answers success all the same
        (await Menu(host, "File", "Nope")).Steps[0].Error!.Message.Should().Contain("may still be open").And.NotContain("were closed");
    }

    [Fact]
    public async Task On_AX_a_menu_that_vanished_before_it_was_closed_may_still_be_open()
    {
        var (desk, host) = await StartAsync(AccessibilityPlatform.Ax);
        desk.Vanishes = true;
        (await Menu(host, "File", "Nope")).Steps[0].Error!.Message.Should().Contain("may still be open").And.NotContain("were closed");
    }

    [Fact]
    public async Task Menus_that_open_as_windows_are_searched_one_level_at_a_time()
    {
        // WinForms: each dropdown is a window of the app whose top node is a menu named after its item.
        var (desk, host) = await StartAsync(AccessibilityPlatform.Uia, popups: true);
        var result = await Menu(host, "File", "Recent", "Report.txt");
        result.Ok.Should().BeTrue(result.Steps[0].Error?.Message);
        desk.Performed.Should().Equal("File:expand", "Recent:expand", "Report.txt:press");
        (await Menu(host, "File", "Report.txt")).Steps[0].Error!.Code.Should().Be("menu_item_not_found", "Report.txt is in Recent's window, not File's");
    }

    [Fact]
    public async Task A_dropdown_named_after_its_item_holds_the_items_and_is_not_one()
    {
        var desk = new Menus(AccessibilityPlatform.Uia) { NamedDropdowns = true };
        var observed = new ObserveState();
        var host = new ActHost(desk, desk, null, observed, new ActState(),
            new ActSettings(ActSettings.DefaultAllowed, [], null, Options) { AppearWait = TimeSpan.FromMilliseconds(300) });
        await ComputerObserver.RunAsync(desk, observed, new ObserveWindows(), Options, default);
        var result = await Menu(host, "File", "Recent", "Report.txt");
        result.Ok.Should().BeTrue(result.Steps[0].Error?.Message);
        desk.Performed.Should().Equal("File:expand", "Recent:expand", "Report.txt:press");
    }

    [Fact]
    public async Task A_closed_submenus_items_listed_under_it_belong_to_it_not_to_the_level()
    {
        var desk = new Menus(AccessibilityPlatform.Atspi) { GtkSubmenus = true };
        var observed = new ObserveState();
        var host = new ActHost(desk, desk, null, observed, new ActState(),
            new ActSettings(ActSettings.DefaultAllowed, [], null, Options) { AppearWait = TimeSpan.FromMilliseconds(300) });
        await ComputerObserver.RunAsync(desk, observed, new ObserveWindows(), Options, default);
        (await Menu(host, "File", "Recent", "Report.txt")).Ok.Should().BeTrue();
        (await Menu(host, "File", "Report.txt")).Steps[0].Error!.Code.Should().Be("menu_item_not_found");
    }

    [Fact]
    public async Task A_window_without_a_menu_bar_is_refused_before_anything_is_sent()
    {
        var (desk, host) = await StartAsync();
        desk.HasBar = false;
        var result = await Menu(host, "File");
        result.Steps[0].Error!.Code.Should().Be("menu_item_not_found");
        result.InputEmitted.Should().BeFalse();
    }

    /// <summary>A window with a menu bar: File (Open, Recent > Report.txt, Disabled item, Save as…, &amp;Print, Copy, Copy).</summary>
    private sealed class Menus(AccessibilityPlatform platform) : IAccessibilityBackend, IInputBackend
    {
        private static readonly WindowId Window = new("win-1");
        public readonly List<string> Performed = [], Sent = [], ReadUnder = [];
        public bool HasBar = true;
        /// <summary>A cancel that answers success and leaves the menu open.</summary>
        public bool CancelDoesNothing;
        /// <summary>AX: a menu's items exist only once it is opened (most are there all along).</summary>
        public bool Lazy;
        /// <summary>AX: an opened menu leaves the screen by itself.</summary>
        public bool Vanishes;
        /// <summary>AX: a walk that meets a closed menu reads its child count, not its items.</summary>
        public bool SkipsClosed;
        /// <summary>An opened menu's items are in a window of their own (classic Win32), not under the item.</summary>
        public bool Popups;
        /// <summary>The menu under an opened item is named after it (UIA's view of a WinForms dropdown).</summary>
        public bool NamedDropdowns;
        /// <summary>A closed submenu's items are listed under its item, with no container (GTK on AT-SPI).</summary>
        public bool GtkSubmenus;
        private readonly HashSet<string> _open = [];

        // (id, parent id, role, name, disabled)
        private static readonly (string Id, string? Parent, Role Role, string? Name, bool Disabled)[] All =
        [
            ("win", null, Role.Window, "Editor", false),
            ("bar", "win", Role.MenuBar, null, false),
            ("File", "bar", Role.Menu, "File", false),
            ("file-popup", "File", Role.Menu, null, false),
            ("Open", "file-popup", Role.MenuItem, "Open", false),
            ("Recent", "file-popup", Role.Menu, "Recent", false),
            ("recent-popup", "Recent", Role.Menu, null, false),
            ("Report.txt", "recent-popup", Role.MenuItem, "Report.txt", false),
            ("Disabled item", "file-popup", Role.MenuItem, "Disabled item", true),
            ("Save as…", "file-popup", Role.MenuItem, "Save as…", false),
            ("&Print\tCtrl+P", "file-popup", Role.MenuItem, "&Print\tCtrl+P", false),
            ("Copy1", "file-popup", Role.MenuItem, "Copy", false),
            ("Copy2", "file-popup", Role.MenuItem, "Copy", false),
        ];

        public AccessibilityPlatform Platform => platform;
        public BackendCapabilities Capabilities { get; } = new(new HashSet<AccessibleAction>(), new HashSet<string>());
        public IReadOnlyList<InputRoute> AvailableRoutes => [];

        public ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken ct = default)
        {
            var windows = new List<WindowInfo> { new(Window, 7, Evidence<string>.Known("Editor"), Evidence<Rect>.Unknown(), Evidence.True, Evidence<string>.Known("Editor")) };
            if (Popups)
                foreach (var open in _open.OrderBy(o => o, StringComparer.Ordinal))
                    windows.Add(new(new WindowId("popup-" + open), 7, Evidence<string>.Known(""), Evidence<Rect>.Unknown(), Evidence.False, Evidence<string>.Known("Editor")));
            return new(new WindowInventory(windows, true, []));
        }

        /// <summary>A submenu's items exist only while it is open (GTK builds them lazily).</summary>
        private bool Shown((string Id, string? Parent, Role Role, string? Name, bool Disabled) n)
        {
            if (GtkSubmenus || platform == AccessibilityPlatform.Ax && !Lazy) return true;
            for (var p = n.Parent; p is not null; p = All.First(a => a.Id == p).Parent)
                if (All.First(a => a.Id == p) is { Role: Role.Menu, Name: not null } item && !_open.Contains(item.Id)) return false;
            return true;
        }

        public ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken ct = default)
        {
            var popupOf = window.Value.StartsWith("popup-", StringComparison.Ordinal) ? window.Value["popup-".Length..] : null;
            var root = query.Root?.NativeId ?? "win";
            ReadUnder.Add(popupOf is null ? root : window.Value);
            var nodes = new List<ObservedNode>();
            void Add(string id, int? parent, int depth)
            {
                var n = All.First(a => a.Id == id);
                var index = nodes.Count;
                var name = n.Name ?? (NamedDropdowns && n.Id.EndsWith("-popup", StringComparison.Ordinal) ? All.First(a => a.Id == n.Parent).Name : null);
                nodes.Add(Node(index, parent, depth, n.Role, name, n.Id, n.Disabled, platform == AccessibilityPlatform.Ax && _open.Contains(n.Id)));
                if (depth >= query.MaxDepth) return;
                if (SkipsClosed && depth > 0 && n.Id.EndsWith("-popup", StringComparison.Ordinal) && !_open.Contains(n.Parent!))
                {
                    nodes[index] = nodes[index] with { Unwalked = new WalkCut(WalkCut.ClosedMenu, 1, "a menu nobody opened") };
                    return;
                }
                // With popups, an opened item's menu is in its own window, not under it.
                if (Popups && n.Role == Role.Menu && n.Name is not null && depth > 0 || Popups && n.Role == Role.Menu && n.Name is not null && popupOf is null && depth == 0 && id != "win") return;
                foreach (var child in All.Where(a => a.Parent == id && Shown(a)))
                {
                    // GTK: no container between an item and its submenu's items.
                    if (GtkSubmenus && child.Role == Role.Menu && child.Name is null)
                        foreach (var grandchild in All.Where(a => a.Parent == child.Id)) Add(grandchild.Id, index, depth + 1);
                    else Add(child.Id, index, depth + 1);
                }
            }
            if (popupOf is not null)
            {
                // WinForms: the window is a pane holding a menu named after its item; the items are under that menu.
                nodes.Add(Node(0, null, 0, Role.Group, null, "pane-" + popupOf, false));
                nodes.Add(Node(1, 0, 1, Role.Menu, popupOf, "top-" + popupOf, false));
                var container = All.First(a => a.Parent == popupOf).Id;
                foreach (var child in All.Where(a => a.Parent == container && Shown(a))) Add(child.Id, 1, 2);
            }
            else Add(root, null, 0);
            return new(new ObservedTree(window, nodes, true, null));
        }

        public ValueTask<Evidence<ObservedNode>> MenuBarAsync(WindowId window, Deadline deadline, CancellationToken ct = default) =>
            new(HasBar ? Evidence<ObservedNode>.Known(Node(0, null, 0, Role.MenuBar, null, "bar", false)) : Evidence<ObservedNode>.Absent("no menu bar"));

        public ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken ct = default) =>
            new(Evidence<LiveElement>.Known(new RemoteTests.FakeElement(identity)));

        public ValueTask<Outcome> PerformAsync(LiveElement element, AccessibleActionRequest request, Deadline deadline, CancellationToken ct = default)
        {
            var id = element.Identity.NativeId;
            Performed.Add($"{id}:{AccessibleActionInfo.Token(request.Action)}");
            if (request.Action is AccessibleAction.Expand or AccessibleAction.ShowMenu || (request.Action == AccessibleAction.Press && All.First(a => a.Id == id).Role == Role.Menu)) _open.Add(id);
            if (request.Action is AccessibleAction.Collapse or AccessibleAction.Cancel && !CancelDoesNothing) _open.Remove(id);
            if (request.Action == AccessibleAction.Cancel)
                return new(new Outcome(Vanishes ? Delivery.NotDelivered : Delivery.DeliveredVerified, _open.Contains(id) ? ActionEffect.SuspectedNoop : ActionEffect.Confirmed, "fake.cancel", []));
            return new(new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, "fake." + AccessibleActionInfo.Token(request.Action), []));
        }

        public ValueTask<Evidence<bool>> ReachesAsync(ElementIdentity field, Deadline deadline, CancellationToken ct = default) => new(Evidence<bool>.Unknown("not in this fake"));

        public ValueTask<Outcome> SendAsync(InputRequest request, WindowId? target, Effect allowed, Deadline deadline, CancellationToken ct = default)
        {
            if (request is KeyChordInput k) { Sent.Add(KeyInfo.Token(k.Key)); _open.Clear(); }
            return new(new Outcome(Delivery.DeliveredUnverified, ActionEffect.Unverifiable, "fake.key", []));
        }

        public ValueTask<SearchResult> FindAsync(WindowId window, ElementSearch search, Deadline deadline, CancellationToken ct = default) => ElementSearchRunner.WalkAsync(this, window, search, deadline, ct);
        public ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken ct = default) => new(Evidence<ObservedNode>.Unknown());
        public ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(LiveElement element, IReadOnlyCollection<Property> properties, Deadline deadline, CancellationToken ct = default) =>
            new(properties.ToDictionary(p => p, _ => Evidence<string>.Absent()));
        public ValueTask<Evidence<ObservedNode>> CellAsync(LiveElement table, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) => new(Evidence<ObservedNode>.Absent());

        public ValueTask<Evidence<IReadOnlyList<string>>> ReadTableAsync(LiveElement table, TableOperation operation, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) => new(Evidence<IReadOnlyList<string>>.Absent());
        public ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken ct = default) => new(Evidence<TextAnswer>.Absent());
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static ObservedNode Node(int index, int? parent, int depth, Role role, string? name, string id, bool disabled, bool selected = false) =>
            new(index, parent, depth, new RoleResolution(role, null, true, false, false),
                new StateResolution(new HashSet<State>([.. disabled ? [State.Disabled] : Array.Empty<State>(), .. selected ? [State.Selected] : Array.Empty<State>()]), new HashSet<State>(), new HashSet<State>()),
                name is null ? Evidence<string>.Absent() : Evidence<string>.Known(name), Evidence<string>.Absent(), Evidence<Rect>.Unknown(),
                new ElementIdentity(Window, id, new Dictionary<string, string>()), null, null, new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<Property, Evidence<string>>());
    }
}
