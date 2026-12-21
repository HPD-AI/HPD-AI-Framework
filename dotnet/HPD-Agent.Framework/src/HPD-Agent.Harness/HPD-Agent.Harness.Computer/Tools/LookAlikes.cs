using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Evidence that keeps a ref on its own element when others look the same (a Delete button in every row). Two things go wrong
/// with those: an element rebuilt by its application is found again only by label, which a twin shares; and a list reuses
/// its rows, so the very same element can come to stand for another item (accessibility-vocabulary.yaml resolution).
/// </summary>
internal static class LookAlikes
{
    private const int RowNodes = 64;

    /// <summary>The nodes with that evidence on their identities.</summary>
    public static IReadOnlyList<ObservedNode> Mark(IReadOnlyList<ObservedNode> nodes)
    {
        static (Role, string, string) Look(ObservedNode n) => (n.Role.Role, n.Name.ValueOr("") ?? "", n.Identity.Fields.GetValueOrDefault("automation_id") ?? "");
        var count = nodes.GroupBy(Look).ToDictionary(g => g.Key, g => g.Count());
        var rowOf = new int?[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
            rowOf[i] = nodes[i].Parent is { } p ? ResolutionRules.RowRoles.Contains(nodes[p].Role.Role) ? p : rowOf[p] : null;
        var texts = Enumerable.Range(0, nodes.Count).Where(i => rowOf[i] is not null && Text(nodes[i]).Length > 0).ToLookup(i => rowOf[i]!.Value);

        var marked = new List<ObservedNode>(nodes.Count);
        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            var identity = n.Identity;
            if (count[Look(n)] == 1)
            {
                if (Text(n).Length > 0) identity = identity with { Fields = new Dictionary<string, string>(identity.Fields, StringComparer.Ordinal) { [ElementIdentity.Unique] = "true" } };
            }
            else if (rowOf[i] is { } row)
            {
                // The row's own words: preferably ones no other element has, so a button every row shares is not its label.
                var others = texts[row].Where(t => t != i).ToList();
                var label = others.Where(t => count[Look(nodes[t])] == 1).Concat(others).Select(t => Text(nodes[t])).FirstOrDefault() ?? Text(nodes[row]);
                if (label.Length > 0) identity = identity with { Row = new RowEvidence(nodes[row].Identity, label) };
            }
            marked.Add(ReferenceEquals(identity, n.Identity) ? n : n with { Identity = identity });
        }
        return marked;
    }

    private static string Text(ObservedNode n) => n.Name.ValueOr("") ?? "";

    /// <summary>
    /// The live element behind an identity, still standing for what it stood for when it was seen: found by the backend, and in
    /// a row that still says what it said. A row that cannot be read proves nothing against it.
    /// </summary>
    public static async ValueTask<Evidence<LiveElement>> ResolveAsync(IAccessibilityBackend a11y, ElementIdentity identity, Deadline deadline, CancellationToken ct)
    {
        var live = await a11y.ResolveAsync(identity, deadline, ct).ConfigureAwait(false);
        if (!live.IsKnown || identity.Row is not { } row) return live;
        var now = await a11y.ReadTreeAsync(identity.Window, new TreeQuery(MaxNodes: RowNodes, Root: row.Row), deadline, ct).ConfigureAwait(false);
        if (now.Nodes.Count == 0 || now.Nodes.Any(n => Text(n) == row.Label) || !now.Complete) return live;
        var says = string.Join(", ", now.Nodes.Select(Text).Where(t => t.Length > 0).Distinct().Take(4).Select(t => $"\"{t}\""));
        return Evidence<LiveElement>.Absent($"stale: it was in the row \"{row.Label}\", and that row now holds {(says.Length > 0 ? says : "no text")}");
    }
}
