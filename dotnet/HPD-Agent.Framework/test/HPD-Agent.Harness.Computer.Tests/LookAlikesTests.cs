using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.Tests;

/// <summary>Refs among elements that look the same: what is recorded when they are seen, and what a reused row does to them.</summary>
public class LookAlikesTests
{
    private static readonly WindowId W = new("w");

    private static ObservedNode N(int index, int? parent, Role role, string name, string id) => new(index, parent, parent is null ? 0 : 1,
        new RoleResolution(role, null, true, false, false), new StateResolution(new HashSet<State>(), new HashSet<State>(), new HashSet<State>()),
        Evidence<string>.Known(name), Evidence<string>.Absent(""), Evidence<Rect>.Unknown(""), new ElementIdentity(W, id, new Dictionary<string, string> { ["name"] = name }), null, null,
        new Dictionary<string, IReadOnlyList<string>>(), new Dictionary<Property, Evidence<string>>());

    /// <summary>A list whose rows each hold Edit, a text and Delete.</summary>
    private static List<ObservedNode> List(params string[] items)
    {
        var nodes = new List<ObservedNode> { N(0, null, Role.List, "Files", "list") };
        foreach (var (item, r) in items.Select((t, r) => (t, r)))
        {
            var row = nodes.Count;
            nodes.Add(N(row, 0, Role.ListItem, "", $"row{r}"));
            nodes.Add(N(row + 1, row, Role.Button, "Edit", $"edit{r}"));
            nodes.Add(N(row + 2, row, Role.Text, item, $"text{r}"));
            nodes.Add(N(row + 3, row, Role.Button, "Delete", $"delete{r}"));
        }
        nodes.Add(N(nodes.Count, 0, Role.Button, "Save", "save"));
        return nodes;
    }

    [Fact]
    public void Only_an_element_nothing_else_looks_like_is_marked_unique()
    {
        var marked = LookAlikes.Mark(List("a.txt", "b.txt"));
        marked.Where(n => n.Identity.Fields.ContainsKey(ElementIdentity.Unique)).Select(n => n.Identity.NativeId).Should().Equal("list", "text0", "text1", "save");
    }

    [Fact]
    public void A_look_alike_in_a_row_keeps_the_rows_own_words_not_another_look_alikes()
    {
        var marked = LookAlikes.Mark(List("a.txt", "b.txt"));
        var delete = marked.Single(n => n.Identity.NativeId == "delete1").Identity.Row;
        delete!.Label.Should().Be("b.txt");
        delete.Row.NativeId.Should().Be("row1");
        marked.Single(n => n.Identity.NativeId == "save").Identity.Row.Should().BeNull();
    }

    [Fact]
    public async Task A_reused_row_makes_the_ref_stale_and_an_unchanged_one_does_not()
    {
        var delete = LookAlikes.Mark(List("a.txt", "b.txt")).Single(n => n.Identity.NativeId == "delete1").Identity;
        var d = Deadline.After(TimeSpan.FromSeconds(5));
        (await LookAlikes.ResolveAsync(new Rows(List("a.txt", "b.txt")), delete, d, default)).IsKnown.Should().BeTrue();
        // a.txt is deleted: the toolkit shows c.txt in the second row's widgets, the same elements as before.
        var stale = await LookAlikes.ResolveAsync(new Rows(List("b.txt", "c.txt")), delete, d, default);
        stale.IsKnown.Should().BeFalse();
        stale.Reason.Should().Contain("\"b.txt\"").And.Contain("\"c.txt\"");
        // A row that cannot be read proves nothing against the element itself.
        (await LookAlikes.ResolveAsync(new Rows([]), delete, d, default)).IsKnown.Should().BeTrue();
    }

    /// <summary>A desktop whose elements all resolve by id, as a toolkit that reuses its rows answers.</summary>
    private sealed class Rows(List<ObservedNode> nodes) : IAccessibilityBackend
    {
        public AccessibilityPlatform Platform => AccessibilityPlatform.Atspi;
        public BackendCapabilities Capabilities { get; } = new(new HashSet<AccessibleAction>(), new HashSet<string>());
        public ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken ct = default) => new(Evidence<LiveElement>.Known(new RemoteTests.FakeElement(identity)));
        public ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken ct = default)
        {
            var root = nodes.FindIndex(n => n.Identity.NativeId == query.Root!.NativeId);
            return new(root < 0 ? new ObservedTree(window, [], false, TreeQuery.StaleRoot) : new ObservedTree(window, nodes.Where((n, i) => i == root || n.Parent == root).ToList(), true, null));
        }
        public ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<SearchResult> FindAsync(WindowId window, ElementSearch search, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<Evidence<ObservedNode>> MenuBarAsync(WindowId window, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<Outcome> PerformAsync(LiveElement element, AccessibleActionRequest request, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(LiveElement element, IReadOnlyCollection<Property> properties, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<Evidence<ObservedNode>> CellAsync(LiveElement table, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) => new(Evidence<ObservedNode>.Absent());

        public ValueTask<Evidence<IReadOnlyList<string>>> ReadTableAsync(LiveElement table, TableOperation operation, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
