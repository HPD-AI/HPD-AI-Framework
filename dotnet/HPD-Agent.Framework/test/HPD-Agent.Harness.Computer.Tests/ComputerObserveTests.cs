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
        var (a11y, refs) = (new Desk(), new RefTable());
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
    public async Task A_tree_is_an_outline_of_refs_with_evidence_and_the_same_refs_every_time()
    {
        var (a11y, refs) = (new Desk(), new RefTable());
        await ComputerObserver.RunAsync(a11y, refs, new ObserveWindows(), Options, default);
        var first = (await ComputerObserver.RunAsync(a11y, refs, new ObserveTree("w1"), Options, default)).Tree!;

        first.Outline.Should().Be(
            "e1 window \"Report - Editor\"\n" +
            "  e2 button \"Save\" [focused]\n" +
            "  e3 textbox \"Title\" = \"Q3 report\"\n" +
            "  e4 textbox \"Password\" [secure]\n" +
            "  e5 button (unknown: name, state:disabled)\n");
        first.Count.Should().Be(5);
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
        var (a11y, refs) = (new Desk(), new RefTable());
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
        var (a11y, refs) = (new Desk(), new RefTable());
        await ComputerObserver.RunAsync(a11y, refs, new ObserveWindows(), Options, default);
        await ComputerObserver.RunAsync(a11y, refs, new ObserveTree("w1"), Options, default);

        var read = await ComputerObserver.RunAsync(a11y, refs, new ObserveRead("e4", ["value", "placeholder"]), Options, default);
        read.Properties.Should().BeEquivalentTo(new[]
        {
            new PropertyView("value", "absent", null, "secure: never read"),
            new PropertyView("placeholder", "known", "p:n4", null),
        });
        a11y.Resolved.Should().Contain("n4", "the identity is found again before reading");

        (await ComputerObserver.RunAsync(a11y, refs, new ObserveRead("e3"), Options, default))
            .Properties!.Select(p => p.Name).Should().Equal("name", "value", "description", "bounds");

        a11y.Gone.Add("n3");
        var stale = await ComputerObserver.RunAsync(a11y, refs, new ObserveRead("e3"), Options, default);
        stale.Error!.Code.Should().Be("stale_element");
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveRead("e3", ["colour"]), Options, default)).Error!.Code.Should().Be("invalid_argument");
    }

    [Fact]
    public async Task Unknown_refs_are_refused_with_what_to_use()
    {
        var (a11y, refs) = (new Desk(), new RefTable());
        var tree = await ComputerObserver.RunAsync(a11y, refs, new ObserveTree("w9"), Options, default);
        tree.Error!.Code.Should().Be("unknown_ref");
        tree.Error.Hint.Should().Contain("windows action");
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveText("e77"), Options, default)).Error!.Code.Should().Be("unknown_ref");
    }

    [Fact]
    public async Task Text_pages_and_tables_read_through_the_element()
    {
        var (a11y, refs) = (new Desk(), new RefTable());
        await ComputerObserver.RunAsync(a11y, refs, new ObserveWindows(), Options, default);
        await ComputerObserver.RunAsync(a11y, refs, new ObserveTree("w1"), Options, default);

        var text = await ComputerObserver.RunAsync(a11y, refs, new ObserveText("e3"), Options, default);
        text.Text.Should().Be(new TextView("Q3 report", 0, 9, null));

        var cell = await ComputerObserver.RunAsync(a11y, refs, new ObserveTable("e1", "cell_at", 2, 1), Options, default);
        cell.Cells.Should().Equal("2,1");
        (await ComputerObserver.RunAsync(a11y, refs, new ObserveTable("e1", "everything"), Options, default)).Error!.Code.Should().Be("invalid_argument");
    }

    [Fact]
    public async Task Without_accessibility_the_result_says_so()
    {
        var result = await ComputerObserver.RunAsync(null, new RefTable(), new ObserveWindows(), Options, default);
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
            new(new WindowInventory([new WindowInfo(Window, 7, Evidence<string>.Known("Report - Editor"), Evidence<Rect>.Unknown("busy"), Evidence.True)],
                false, ["org.example.Frozen did not answer"]));

        public ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken ct = default) =>
            new(new ObservedTree(window,
            [
                Node(0, null, 0, Role.Window, "Report - Editor"),
                Node(1, 0, 1, Role.Button, "Save", present: [State.Focused]),
                Node(2, 0, 1, Role.TextBox, "Title", value: Evidence<string>.Known("Q3 report")),
                Node(3, 0, 1, Role.TextBox, "Password", present: [State.Secure], value: Evidence<string>.Absent("secure: never read")),
                Node(4, 0, 1, Role.Button, null, unknown: [State.Disabled]),
            ], true, null));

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

        public ValueTask<Evidence<IReadOnlyList<string>>> ReadTableAsync(LiveElement table, TableOperation operation, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) =>
            new(Evidence<IReadOnlyList<string>>.Known([$"{cell.Row},{cell.Column}"]));

        public ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken ct = default) =>
            new(operation switch
            {
                TextOperation.Length => Evidence<TextAnswer>.Known(new TextAnswer(Length: 9)),
                TextOperation.ReadRange => Evidence<TextAnswer>.Known(new TextAnswer(Text: TextUnits.Slice("Q3 report", target.Start, target.Length))),
                _ => Evidence<TextAnswer>.Absent("not in this fake"),
            });

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static ObservedNode Node(int index, int? parent, int depth, Role role, string? name,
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
