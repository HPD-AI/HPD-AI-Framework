using System.IO.Pipelines;
using HPD.Agent.ToolHarness.Computer.Remote;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>The stdio bridge: codec round trips, and a client and server over in-memory pipes with fake backends.</summary>
public class RemoteTests
{
    internal sealed class FakeElement(ElementIdentity id) : LiveElement(id);

    internal class FakeA11y : IAccessibilityBackend
    {
        public int Resolves;
        public AccessibilityPlatform Platform => AccessibilityPlatform.Atspi;
        public BackendCapabilities Capabilities { get; } = new(new HashSet<AccessibleAction> { AccessibleAction.Press }, new HashSet<string> { "fake" });

        public ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken ct = default) =>
            new(new WindowInventory([new WindowInfo(new WindowId("w1"), 42, Evidence<string>.Known("Title"), Evidence<Rect>.Unknown("busy"), Evidence.True, Evidence<string>.Known("gedit"), Silent: true)], true, []));

        public TreeQuery? LastQuery;

        public ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken ct = default)
        {
            LastQuery = query;
            return new(new ObservedTree(window, [Node()], true, null));
        }

        public ValueTask<SearchResult> FindAsync(WindowId window, ElementSearch search, Deadline deadline, CancellationToken ct = default) =>
            new(ElementSearchRunner.Select(window, [Node(), Node() with { Name = Evidence<string>.Known("OK all") }], search, false, "max_nodes", "native"));

        public ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken ct = default) => new(Evidence<ObservedNode>.Known(Node()));

        public ValueTask<Evidence<ObservedNode>> MenuBarAsync(WindowId window, Deadline deadline, CancellationToken ct = default) =>
            new(Evidence<ObservedNode>.Absent("the window has no menu bar"));

        public ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken ct = default)
        {
            Interlocked.Increment(ref Resolves);
            return new(identity.NativeId == "gone" ? Evidence<LiveElement>.Absent("stale: gone") : Evidence<LiveElement>.Known(new FakeElement(identity)));
        }

        public ValueTask<Outcome> PerformAsync(LiveElement element, AccessibleActionRequest request, Deadline deadline, CancellationToken ct = default) =>
            request.Action == AccessibleAction.Toggle
                ? throw new InvalidOperationException("boom")
                : request.Action == AccessibleAction.SetValue
                    ? new(new Outcome(Delivery.DeliveredUnverified, ActionEffect.Partial, "fake.type", [], RefusalCode.TextDropped, "h", new PartialCount(3, 5), CommitState.Unproven, TypingOutcome.Partial))
                    : new(new Outcome(Delivery.DeliveredVerified, ActionEffect.Confirmed, "fake.press", [new EvidenceItem("k", element.Identity.NativeId)]));

        public ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(LiveElement element, IReadOnlyCollection<Property> properties, Deadline deadline, CancellationToken ct = default) =>
            new(properties.ToDictionary(p => p, p => p == Property.Value ? Evidence<string>.Absent("secure: never read") : Evidence<string>.Known("v")));

        public ValueTask<Evidence<ObservedNode>> CellAsync(LiveElement table, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) => new(Evidence<ObservedNode>.Absent());

        public ValueTask<Evidence<IReadOnlyList<string>>> ReadTableAsync(LiveElement table, TableOperation operation, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) =>
            new(Evidence<IReadOnlyList<string>>.Known([$"{cell.Row},{cell.Column}"]));

        public ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken ct = default) =>
            new(Evidence<TextAnswer>.Known(new TextAnswer("é✓", target.Start, 2, null, new Rect(1, 2, 3, 4))));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeDocuments : IDocumentFiles
    {
        public ValueTask<DocumentWrites> WrittenAsync(int processId, IReadOnlyList<string> titles, TimeSpan since, Deadline deadline, CancellationToken ct = default) =>
            new(new DocumentWrites([new($"/{processId}/{string.Join('+', titles)}", since / 2)], false, "slow"));
    }

    [Fact]
    public async Task Written_documents_cross_the_wire_with_their_age()
    {
        var (d, _, _, _) = await ConnectAsync();
        await using var _d = d;
        var w = await d.Documents!.WrittenAsync(7, ["a", "b"], TimeSpan.FromMilliseconds(400), Deadline.After(TimeSpan.FromSeconds(5)));
        w.Files.Should().Equal(new DocumentWrite("/7/a+b", TimeSpan.FromMilliseconds(200)));
        (w.Complete, w.Reason).Should().Be((false, "slow"));
    }

    internal sealed class FakeCapture : ICaptureBackend
    {
        public IReadOnlyList<InputRoute> AvailableRoutes { get; } = InputRouteCatalog.All.Where(r => r.Id == "x11_getimage").ToList();
        public CaptureLedger Ledger { get; } = new();

        public ValueTask<CaptureShot> CaptureAsync(CaptureTarget target, TimeSpan settle, Deadline deadline, CancellationToken ct = default)
        {
            if (target.Window == new WindowId("minimized")) return new(CaptureShot.Refused(RefusalCode.WindowMinimized, "iconic"));
            var id = Ledger.Register(10, 5, new Rect(100, 50, 20, 10), target.Window, new Rect(98, 48, 24, 14));
            return new(CaptureShot.Taken(new CapturedImage(id, "image/png", new byte[] { 0x89, 1, 2, 255 }, 10, 5, new Rect(100, 50, 20, 10), 2, 2, true, "x11_getimage")));
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static ObservedNode Node() => new(0, null, 0, new RoleResolution(Role.Button, "toggle", true, false, false),
        new StateResolution(new HashSet<State> { State.Pressed }, new HashSet<State> { State.Focused }, new HashSet<State>()),
        Evidence<string>.Known("OK"), Evidence<string>.Absent(), Evidence<Rect>.Known(new Rect(1, 2, 3, 4)),
        new ElementIdentity(new WindowId("w1"), "n1", new Dictionary<string, string> { ["index_path"] = "0" }), "PUSH_BUTTON", null,
        new Dictionary<string, IReadOnlyList<string>> { ["states"] = ["PRESSED"] }, new Dictionary<Property, Evidence<string>> { [Property.Name] = Evidence<string>.Known("OK") });

    /// <summary>A connected client and a running server over two in-memory pipes.</summary>
    internal static async Task<(RemoteDesktop Desktop, Pipe ToServer, Task Server, FakeA11y A11y)> ConnectAsync(FakeA11y? backend = null)
    {
        var toServer = new Pipe();
        var toClient = new Pipe();
        var a11y = backend ?? new FakeA11y();
        var server = Task.Run(() => new RemoteDesktopServer(a11y, null, new FakeCapture(), documents: new FakeDocuments()).RunAsync(toServer.Reader.AsStream(), toClient.Writer.AsStream()));
        var desktop = await RemoteDesktop.ConnectAsync(toClient.Reader.AsStream(), toServer.Writer.AsStream(), Deadline.After(TimeSpan.FromSeconds(5)));
        return (desktop, toServer, server, a11y);
    }

    [Fact]
    public async Task Every_member_crosses_the_wire_with_its_evidence_intact()
    {
        var (d, _, _, _) = await ConnectAsync();
        await using var _d = d;
        d.Input.Should().BeNull("the helper has no input backend");
        d.Accessibility!.Capabilities.Notes.Should().Contain("fake");
        var inv = await d.Accessibility.ListWindowsAsync(Deadline.After(TimeSpan.FromSeconds(5)));
        inv.Windows.Should().ContainSingle().Which.Bounds.Reason.Should().Be("busy");
        inv.Windows[0].Silent.Should().BeTrue();
        var tree = await d.Accessibility.ReadTreeAsync(new WindowId("w1"), new TreeQuery(), Deadline.After(TimeSpan.FromSeconds(5)));
        var node = tree.Nodes.Single();
        node.Should().BeEquivalentTo(Node(), o => o.ComparingByMembers<ObservedNode>().ComparingByMembers<StateResolution>());
        var el = (await d.Accessibility.ResolveAsync(node.Identity, Deadline.After(TimeSpan.FromSeconds(5)))).Value!;
        (await d.Accessibility.PerformAsync(el, new AccessibleActionRequest(AccessibleAction.Press), Deadline.After(TimeSpan.FromSeconds(5)))).Evidence.Single().Detail.Should().Be("n1");
        (await d.Accessibility.ReadPropertiesAsync(el, [Property.Value, Property.Name], Deadline.After(TimeSpan.FromSeconds(5))))[Property.Value].Reason.Should().Be("secure: never read");
        (await d.Accessibility.ReadTableAsync(el, TableOperation.CellAt, new(2, 1), Deadline.After(TimeSpan.FromSeconds(5)))).Value.Should().Equal("2,1");
        var text = await d.Accessibility.TextAsync(el, TextOperation.Length, default, Deadline.After(TimeSpan.FromSeconds(5)));
        text.Value!.Text.Should().Be("é✓");
        text.Value.Bounds.Should().Be(new Rect(1, 2, 3, 4));
    }

    [Fact]
    public async Task A_capture_keeps_its_bytes_and_is_mirrored_into_the_local_ledger()
    {
        var (d, _, _, _) = await ConnectAsync();
        await using var _d = d;
        var shot = await d.Capture!.CaptureAsync(new CaptureTarget(CaptureTargetKind.Window, new WindowId("w1")), TimeSpan.Zero, Deadline.After(TimeSpan.FromSeconds(5)));
        shot.Image!.Bytes.ToArray().Should().Equal(0x89, 1, 2, 255);
        d.Capture.Ledger.TryGet(shot.Image!.CaptureId, out var w, out _, out var native, out var window, out var windowRect).Should().BeTrue();
        (w, native, window, windowRect).Should().Be((10, new Rect(100, 50, 20, 10), new WindowId("w1"), new Rect(98, 48, 24, 14)));
    }

    [Fact]
    public async Task A_capture_refusal_crosses_the_wire_as_its_token()
    {
        var (d, _, _, _) = await ConnectAsync();
        await using var _d = d;
        var shot = await d.Capture!.CaptureAsync(new CaptureTarget(CaptureTargetKind.Window, new WindowId("minimized")), TimeSpan.Zero, Deadline.After(TimeSpan.FromSeconds(5)));
        shot.Ok.Should().BeFalse();
        (shot.Refusal, shot.Detail).Should().Be((RefusalCode.WindowMinimized, "iconic"));
    }

    [Fact]
    public async Task A_helper_side_error_throws_and_a_stale_element_is_refused()
    {
        var (d, _, _, a11y) = await ConnectAsync();
        await using var _d = d;
        var el = (await d.Accessibility!.ResolveAsync(new ElementIdentity(new WindowId("w1"), "n1", new Dictionary<string, string>()), Deadline.After(TimeSpan.FromSeconds(5)))).Value!;
        var act = async () => await d.Accessibility.PerformAsync(el, new AccessibleActionRequest(AccessibleAction.Toggle), Deadline.After(TimeSpan.FromSeconds(5)));
        await act.Should().ThrowAsync<RemoteDesktopException>().WithMessage("*boom*");
        (await d.Accessibility.ResolveAsync(new ElementIdentity(new WindowId("w1"), "gone", new Dictionary<string, string>()), Deadline.After(TimeSpan.FromSeconds(5)))).Reason.Should().Be("stale: gone");
    }

    [Fact]
    public async Task When_the_helper_dies_results_are_unknown_and_an_action_is_unverifiable()
    {
        var (d, toServer, server, _) = await ConnectAsync();
        await using var _d = d;
        var el = (await d.Accessibility!.ResolveAsync(new ElementIdentity(new WindowId("w1"), "n1", new Dictionary<string, string>()), Deadline.After(TimeSpan.FromSeconds(5)))).Value!;
        await toServer.Writer.CompleteAsync(); // the helper's stdin closes: it stops serving
        await server;
        var inv = await d.Accessibility.ListWindowsAsync(Deadline.After(TimeSpan.FromMilliseconds(200)));
        inv.Complete.Should().BeFalse();
        var o = await d.Accessibility.PerformAsync(el, new AccessibleActionRequest(AccessibleAction.Press), Deadline.After(TimeSpan.FromMilliseconds(200)));
        o.Delivery.Should().Be(Delivery.DeliveryUncertain, "an unanswered action may have run, and nothing confirms it did");
        o.Effect.Should().Be(ActionEffect.Unverifiable);
        o.Refusal.Should().Be(RefusalCode.DeliveryUncertain);
        o.Retry.Should().Be(RetrySafety.Unsafe);
    }

    private sealed class FakeEvents : FakeA11y, IAccessibilityEvents, IChangeSubscription
    {
        public ChangeFeed Feed { get; } = new();
        public IReadOnlySet<EventKind> Listening { get; } = new HashSet<EventKind> { EventKind.StructureChanged };

        /// <summary>Signals at once, so the first may be on its way before the answer to the subscription.</summary>
        public ValueTask<IChangeSubscription> SubscribeAsync(WindowId? window, IReadOnlySet<EventKind> kinds, Deadline deadline, CancellationToken cancellationToken = default)
        {
            Say("first");
            return new(this);
        }

        public void Say(string native) => Feed.Publish(new ChangeSignal(EventKind.StructureChanged, 7, native, DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Every_signal_of_a_subscription_arrives_from_the_first_to_the_last()
    {
        var events = new FakeEvents();
        var (d, _, _, _) = await ConnectAsync(events);
        await using var _d = d;
        var sub = await ((IAccessibilityEvents)d.Accessibility!).SubscribeAsync(null, events.Listening, Deadline.After(TimeSpan.FromSeconds(5)));
        for (var i = 0; i < 50; i++) { events.Say($"{i}"); if (i % 10 == 0) await Task.Delay(2); }
        var heard = new List<string>();
        for (var until = Deadline.After(TimeSpan.FromSeconds(5)); heard.Count < 51 && !until.Expired;) { heard.AddRange(sub.Feed.Drain(out _).Select(s => s.Native)); await Task.Delay(5); }
        heard.Should().Equal(Enumerable.Range(0, 50).Select(i => $"{i}").Prepend("first"));
        await sub.DisposeAsync();
    }

    [Fact]
    public async Task Search_focus_menu_bar_roots_app_names_and_outcome_details_cross_the_wire()
    {
        var (d, _, _, a11y) = await ConnectAsync();
        await using var _d = d;
        var deadline = Deadline.After(TimeSpan.FromSeconds(5));
        (await d.Accessibility!.ListWindowsAsync(deadline)).Windows.Single().App.Value.Should().Be("gedit");

        var root = Node().Identity;
        await d.Accessibility.ReadTreeAsync(new WindowId("w1"), new TreeQuery(MaxNodes: 7, Root: root, NativeFacts: true, Flow: true), deadline);
        a11y.LastQuery!.Root.Should().BeEquivalentTo(root);
        a11y.LastQuery.MaxNodes.Should().Be(7);
        a11y.LastQuery.NativeFacts.Should().BeTrue();
        a11y.LastQuery.Flow.Should().BeTrue();

        var found = await d.Accessibility.FindAsync(new WindowId("w1"), new ElementSearch(Roles: new HashSet<Role> { Role.Button }, Name: "ok all", Limit: 5), deadline);
        found.Route.Should().Be("native");
        found.Complete.Should().BeFalse();
        found.Matches.Should().ContainSingle().Which.Name.Value.Should().Be("OK all");

        (await d.Accessibility.FocusedAsync(deadline)).Value!.Identity.NativeId.Should().Be("n1");
        (await d.Accessibility.MenuBarAsync(new WindowId("w1"), deadline)).Reason.Should().Be("the window has no menu bar");

        var el = (await d.Accessibility.ResolveAsync(root, deadline)).Value!;
        var typed = await d.Accessibility.PerformAsync(el, new AccessibleActionRequest(AccessibleAction.SetValue, "hello"), deadline);
        (typed.Count, typed.Committed, typed.Typing, typed.Refusal).Should().Be((new PartialCount(3, 5), CommitState.Unproven, TypingOutcome.Partial, RefusalCode.TextDropped));
    }

    // The field an input is meant for travels with it, so the helper can post to it where nothing holds focus.
    private static readonly ElementIdentity FieldIdentity = new(new WindowId("uia|42|1a2b"), "42.7",
        new Dictionary<string, string> { ["index_path"] = "0/3", ["native_window"] = "1a2c" });

    [Fact]
    public void Every_input_request_round_trips()
    {
        InputRequest[] all =
        [
            new KeyChordInput([Modifier.Ctrl, Modifier.Shift], Key.A),
            new KeyChordInput([], Key.Backspace) { Field = FieldIdentity },
            new TextInput("é✓\n"),
            new TextInput("typed") { Field = FieldIdentity, CaughtUp = true },
            new ClickInput(new ScreenPoint(1.5, 2, "cap-1"), PointerButton.Right, 2, [Modifier.Alt]),
            new ScrollInput(new ScreenPoint(3, 4, "cap-2"), -1, 5, [Modifier.Ctrl]),
            new DragInput([new ScreenPoint(0, 0, "cap-3"), new ScreenPoint(9, 9, "cap-3")], PointerButton.Left, TimeSpan.FromMilliseconds(250), [Modifier.Ctrl, Modifier.Shift]),
        ];
        foreach (var r in all)
        {
            var back = new WireIn(new WireOut().Input(r).ToArray()).Input();
            back.Should().BeEquivalentTo(r, o => o.RespectingRuntimeTypes());
        }
    }
}
