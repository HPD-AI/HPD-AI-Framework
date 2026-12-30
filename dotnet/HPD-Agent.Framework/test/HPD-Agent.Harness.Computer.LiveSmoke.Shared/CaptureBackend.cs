using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.LiveSmoke;

/// <summary>
/// A captured window served as if live: reads come from the capture (subtrees, depth and node limits applied as a backend
/// applies them), searches run over it, nothing can be acted on. What replay tests and the census run Observe against.
/// </summary>
internal sealed class CaptureBackend(ObservedTree tree, AccessibilityPlatform platform = AccessibilityPlatform.Atspi) : IAccessibilityBackend
{
    public ObservedTree Tree { get; } = tree;
    public AccessibilityPlatform Platform { get; } = platform;
    public BackendCapabilities Capabilities { get; } = new(new HashSet<AccessibleAction>(), new HashSet<string>());

    public ValueTask<WindowInventory> ListWindowsAsync(Deadline deadline, CancellationToken ct = default) =>
        new(new WindowInventory([new WindowInfo(Tree.Window, 1, Tree.Nodes.Count > 0 ? Tree.Nodes[0].Name : Evidence<string>.Unknown("empty capture"),
            Tree.Nodes.Count > 0 ? Tree.Nodes[0].Bounds : Evidence<Rect>.Unknown(), Evidence.True, Evidence<string>.Known("capture"))], true, []));

    public ValueTask<ObservedTree> ReadTreeAsync(WindowId window, TreeQuery query, Deadline deadline, CancellationToken ct = default)
    {
        var nodes = Tree.Nodes;
        var start = 0;
        if (query.Root is { } root)
        {
            start = -1;
            for (var i = 0; i < nodes.Count; i++) if (nodes[i].Identity.Key == root.Key) { start = i; break; }
            if (start < 0) return new(new ObservedTree(window, [], false, TreeQuery.StaleRoot));
        }
        // The subtree under the start node, in walk order, reindexed, cut by depth and node budget as a walk is.
        var map = new Dictionary<int, int>();
        var result = new List<ObservedNode>();
        var cut = false;
        var baseDepth = nodes.Count > 0 ? nodes[start].Depth : 0;
        for (var i = start; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (i > start && (n.Parent is not { } p || !map.ContainsKey(p))) { if (n.Depth <= baseDepth) break; continue; }
            if (n.Depth - baseDepth > query.MaxDepth) continue;
            if (result.Count >= query.MaxNodes) { cut = true; break; }
            map[i] = result.Count;
            result.Add(n with { Index = result.Count, Parent = i == start ? null : map[n.Parent!.Value], Depth = n.Depth - baseDepth });
        }
        return new(new ObservedTree(window, result, Tree.Complete && !cut, cut ? "node limit" : Tree.IncompleteReason));
    }

    public ValueTask<SearchResult> FindAsync(WindowId window, ElementSearch search, Deadline deadline, CancellationToken ct = default) =>
        ElementSearchRunner.WalkAsync(this, window, search, deadline, ct);

    public ValueTask<Evidence<ObservedNode>> FocusedAsync(Deadline deadline, CancellationToken ct = default) =>
        new(Tree.Nodes.LastOrDefault(n => n.States.Present.Contains(State.Focused)) is { } f ? Evidence<ObservedNode>.Known(f) : Evidence<ObservedNode>.Absent("nothing focused in the capture"));

    public ValueTask<Evidence<ObservedNode>> MenuBarAsync(WindowId window, Deadline deadline, CancellationToken ct = default) =>
        new(Tree.Nodes.FirstOrDefault(n => n.Role.Role == Role.MenuBar) is { } bar ? Evidence<ObservedNode>.Known(bar) : Evidence<ObservedNode>.Absent("no menu bar"));

    public ValueTask<Evidence<LiveElement>> ResolveAsync(ElementIdentity identity, Deadline deadline, CancellationToken ct = default) =>
        new(Tree.Nodes.Any(n => n.Identity.Key == identity.Key) ? Evidence<LiveElement>.Known(new Captured(identity)) : Evidence<LiveElement>.Absent("stale: not in the capture"));

    public ValueTask<Outcome> PerformAsync(LiveElement element, AccessibleActionRequest request, Deadline deadline, CancellationToken ct = default) =>
        new(Outcome.Refused(RefusalCode.ActionUnsupported, "capture", "A capture cannot be acted on."));

    public ValueTask<IReadOnlyDictionary<Property, Evidence<string>>> ReadPropertiesAsync(LiveElement element, IReadOnlyCollection<Property> properties, Deadline deadline, CancellationToken ct = default)
    {
        var node = Tree.Nodes.First(n => n.Identity.Key == element.Identity.Key);
        return new(properties.ToDictionary(p => p, p => node.Properties.TryGetValue(p, out var e) ? e : Evidence<string>.Unknown("not captured")));
    }

    public ValueTask<Evidence<ObservedNode>> CellAsync(LiveElement table, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) => new(Evidence<ObservedNode>.Absent());

    public ValueTask<Evidence<IReadOnlyList<string>>> ReadTableAsync(LiveElement table, TableOperation operation, TableCellAddress cell, Deadline deadline, CancellationToken ct = default) =>
        new(Evidence<IReadOnlyList<string>>.Unknown("not captured"));

    public ValueTask<Evidence<TextAnswer>> TextAsync(LiveElement element, TextOperation operation, TextTarget target, Deadline deadline, CancellationToken ct = default) =>
        new(Evidence<TextAnswer>.Unknown("not captured"));

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private sealed class Captured(ElementIdentity identity) : LiveElement(identity);
}
