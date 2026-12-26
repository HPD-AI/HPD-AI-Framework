using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// The search rules every backend shares (accessibility-vocabulary.yaml <c>search.rules</c>): which elements match, how
/// they rank, and the walk a backend without native search filters. A native search hands its candidates to
/// <see cref="Select"/>, which applies the filters the OS could not (names on AT-SPI, for instance).
/// </summary>
internal static class ElementSearchRunner
{
    /// <summary>Searches over a walk of the window or the search's root: for a platform with no native search, and as a fallback.</summary>
    public static async ValueTask<SearchResult> WalkAsync(IAccessibilityBackend backend, WindowId window, ElementSearch search, Deadline deadline, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(backend);
        ArgumentNullException.ThrowIfNull(search);
        var tree = await backend.ReadTreeAsync(window, new TreeQuery(MaxNodes: search.MaxNodes, Properties: search.Properties, Root: search.Root), deadline, ct).ConfigureAwait(false);
        var shape = new TreeShape(tree.Nodes, backend.Platform);
        var nodes = tree.Nodes.Where((n, i) => !(shape.Repeats(i) && Matches(tree.Nodes[n.Parent!.Value], search)));
        return Select(window, nodes, search, tree.Complete, tree.IncompleteReason, "walk");
    }

    /// <summary>Filters candidates, ranks exact name matches first, elements found by their description last (stable otherwise), and keeps <see cref="ElementSearch.Limit"/>.</summary>
    public static SearchResult Select(WindowId window, IEnumerable<ObservedNode> candidates, ElementSearch search, bool complete, string? incompleteReason, string route)
    {
        var matches = candidates.Where(n => Matches(n, search)).ToList();
        var ranked = matches.Select((n, i) => (n, i)).OrderBy(x => search.Name is not { Length: > 0 } ? 0 : Name(x.n) is null ? 2 : IsExact(x.n, search) ? 0 : 1).ThenBy(x => x.i).Select(x => x.n);
        var kept = ranked.Take(Math.Max(0, search.Limit)).Select((n, i) => n with { Index = i, Parent = null }).ToList();
        return new SearchResult(window, kept, matches.Count, complete, incompleteReason, route);
    }

    /// <summary>Every given filter holds: a role in the set, the name (exact or contains, case-insensitive), every state present.</summary>
    public static bool Matches(ObservedNode node, ElementSearch search)
    {
        if (search.Roles is { Count: > 0 } roles && !roles.Contains(node.Role.Role)) return false;
        if (search.States is { Count: > 0 } states && !states.All(node.States.Present.Contains)) return false;
        if (search.Name is { Length: > 0 } name)
        {
            if (Label(node) is not { } actual) return false;
            return search.NameExact
                ? string.Equals(actual.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase)
                : actual.Contains(name, StringComparison.OrdinalIgnoreCase);
        }
        return true;
    }

    /// <summary>What an element is found by when a name is asked for: its name, or its description when it is known to have none.</summary>
    public static string? Label(ObservedNode node) =>
        Name(node) ?? (!node.Name.IsUnknown && node.Description is { IsKnown: true, Value: { } said } && !string.IsNullOrWhiteSpace(said) ? said : null);

    private static string? Name(ObservedNode node) => node.Name is { IsKnown: true, Value: { } name } && !string.IsNullOrWhiteSpace(name) ? name : null;

    private static bool IsExact(ObservedNode node, ElementSearch search) =>
        search.Name is { Length: > 0 } name &&
        string.Equals(Label(node)?.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase);
}
