using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// Tells fields without a name apart by the words beside them (accessibility-vocabulary.yaml <c>projection.near_label</c>): a
/// form's boxes are often nameless, and its labels are only drawn next to them. The words come from text elements, and from the
/// text of a container that holds the field, read with where each part of it is drawn. It is read from the layout, so it is
/// shown as <c>near</c>, never as the name, and no input is aimed by it.
/// </summary>
internal static class NearLabels
{
    /// <summary>Containers whose text is read for one tree at most.</summary>
    private const int MaxContainers = 4;

    /// <summary>The nodes, with <see cref="ObservedNode.Near"/> on the fields that needed it.</summary>
    public static async ValueTask<IReadOnlyList<ObservedNode>> MarkAsync(IAccessibilityBackend a11y, IReadOnlyList<ObservedNode> nodes, Deadline deadline, CancellationToken ct)
    {
        // A button drawn in a dropdown's place says nothing of what it is; the hidden dropdown's name does.
        var stands = StandIns.Of(nodes).Where(s => !Has(s.Button.Name)).ToList();
        if (stands.Count > 0)
        {
            var named = nodes.ToList();
            foreach (var s in stands)
                if (named.FindIndex(n => ReferenceEquals(n, s.Button)) is >= 0 and var at)
                    named[at] = s.Button with { Near = Has(s.Dropdown.Name) ? s.Dropdown.Name.Value!.Trim() : "", States = s.Button.States with { Present = s.Button.States.Present.Append(State.HasPopup).ToHashSet() } };
            nodes = named;
        }
        nodes = WithPlaces(WithRowWords(nodes));
        var fields = Enumerable.Range(0, nodes.Count).Where(i => Unnamed(nodes[i])).ToList();
        if (fields.Count < ProjectionRules.NearLabelMinFields && stands.Count == 0) return nodes; // one alone needs no telling apart
        var words = nodes.Where(n => ProjectionRules.NearLabelSources.Contains(n.Role.Role) && Drawn(n) && Has(n.Name)).Select(n => new Word(n.Name.Value!.Trim(), n.Bounds.Value)).ToList();
        foreach (var container in fields.Select(i => TextContainer(nodes, i)).OfType<int>().Distinct().Take(MaxContainers))
        {
            var live = await a11y.ResolveAsync(nodes[container].Identity, deadline, ct).ConfigureAwait(false);
            if (!live.IsKnown) continue;
            var length = await a11y.TextAsync(live.Value!, TextOperation.Length, default, deadline, ct).ConfigureAwait(false);
            if (!length.IsKnown || length.Value!.Length is not (> 0 and var total)) continue;
            var placed = await a11y.TextAsync(live.Value!, TextOperation.PlaceText, new TextTarget(0, Math.Min(total, ProjectionRules.NearLabelMaxTextChars)), deadline, ct).ConfigureAwait(false);
            if (placed.IsKnown) words.AddRange((placed.Value!.Pieces ?? []).Where(p => p.Bounds is not null).Select(p => new Word(p.Text, p.Bounds!.Value)));
        }
        var boxes = fields.Select(i => nodes[i].Bounds.Value).ToList();
        var marked = nodes.ToList();
        foreach (var i in fields)
            marked[i] = nodes[i] with { Near = Near(nodes[i].Bounds.Value, ProjectionRules.NearLabelAfterRoles.Contains(nodes[i].Role.Role), words, boxes) ?? "" };
        return marked;
    }

    /// <summary>
    /// The nodes, with where each marked one is: the middle of it in the pixels of the picture made for the same answer, which
    /// the model has beside the text, or its corner on the screen when none is made.
    /// </summary>
    public static async ValueTask<IReadOnlyList<ObservedNode>> PlaceAsync(IReadOnlyList<ObservedNode> nodes, Task<CapturedImage?>? picture)
    {
        if (!nodes.Any(n => n.Near is not null && n.Bounds.IsKnown)) return nodes;
        var shot = picture is null ? null : await picture.ConfigureAwait(false);
        string? At(Rect r)
        {
            if (picture is null) return FormattableString.Invariant($"{r.X:0},{r.Y:0}");
            if (shot is null) return null;
            var (x, y) = CaptureLedger.ToImage(shot, r.X + r.Width / 2, r.Y + r.Height / 2);
            return x < 0 || y < 0 || x >= shot.Width || y >= shot.Height ? null : FormattableString.Invariant($"{x:0},{y:0}");
        }
        return [.. nodes.Select(n => n.Near is null || !n.Bounds.IsKnown ? n : n with { Place = At(n.Bounds.Value) })];
    }

    /// <summary>The nodes, with every control marked that no word says anything of: shown with where it is, it can be found on a picture.</summary>
    private static IReadOnlyList<ObservedNode> WithPlaces(IReadOnlyList<ObservedNode> nodes)
    {
        HashSet<int>? said = null;
        List<ObservedNode>? marked = null;
        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (n.Near is not null || !ProjectionRules.NearLabelPlaceOnly.Contains(n.Role.Role) || !Drawn(n) || !Wordless(n)) continue;
            if (said is null)
            {
                said = [];
                for (var k = 0; k < nodes.Count; k++)
                    if (!Wordless(nodes[k]))
                        for (var up = nodes[k].Parent; up is { } p && p >= 0 && said.Add(p); up = nodes[p].Parent) { }
            }
            if (!said.Contains(i)) (marked ??= [.. nodes])[i] = n with { Near = "" };
        }
        return marked ?? nodes;
    }

    private static bool Wordless(ObservedNode n) => !n.Name.IsUnknown && !Has(n.Name) && !n.Description.IsUnknown && !Has(n.Description);

    /// <summary>The nodes, with the words of its row on every nameless box in a list.</summary>
    private static IReadOnlyList<ObservedNode> WithRowWords(IReadOnlyList<ObservedNode> nodes)
    {
        List<ObservedNode>? marked = null;
        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            if (!ProjectionRules.NearLabelAfterRoles.Contains(n.Role.Role) || n.Near is not null || n.Name.IsUnknown || Has(n.Name) || Has(n.Description)) continue;
            // The first words after it, else those before it.
            var said = RowOf(nodes, i).Where(j => ProjectionRules.NearLabelRowWords.Contains(nodes[j].Role.Role) && Has(nodes[j].Name)).ToList();
            if (said.Count > 0) (marked ??= [.. nodes])[i] = n with { Near = ComputerObserver.Clip(nodes[said.Find(j => j > i) is > 0 and var after ? after : said[^1]].Name.Value!.Trim()) };
        }
        return marked ?? nodes;
    }

    /// <summary>
    /// The other parts of the row an element is in, in the order of the tree: what its row holds, or, in a list that holds the
    /// parts of all its rows itself, those drawn at the same height. A row scrolled out of view is drawn nowhere: where the
    /// list's rows begin with a box, it goes from its box to the next.
    /// </summary>
    internal static IEnumerable<int> RowOf(IReadOnlyList<ObservedNode> nodes, int at)
    {
        if (nodes[at].Parent is not { } parent || parent < 0 || !ProjectionRules.NearLabelRowIn.Contains(nodes[parent].Role.Role)) return [];
        var row = new List<int>();
        var whole = nodes[parent].Role.Role is Role.Row or Role.ListItem or Role.TreeItem;
        var drawn = nodes[at].Bounds.IsKnown;
        bool Box(int i) => ProjectionRules.NearLabelAfterRoles.Contains(nodes[i].Role.Role);
        if (!whole && !drawn)
        {
            var first = parent + 1;
            while (first < at && (nodes[first].Parent != parent || !(Box(first) || ProjectionRules.NearLabelRowWords.Contains(nodes[first].Role.Role)))) first++;
            if (!Box(first)) return [];
        }
        foreach (var way in (ReadOnlySpan<int>)[-1, 1])
            for (var i = at + way; i > parent && i < nodes.Count && nodes[i].Depth >= nodes[at].Depth; i += way)
            {
                if (nodes[i].Parent != parent) continue; // in one of the parts
                if (!whole && (nodes[i].Bounds.IsKnown != drawn || (drawn && !Across(nodes[i].Bounds.Value, nodes[at].Bounds.Value, Side.After)))) break;
                if (!whole && !drawn && (way > 0 ? Box(i) : Box(at))) break;
                row.Add(i);
                if (!whole && !drawn && Box(i)) break;
            }
        row.Sort();
        return row;
    }

    /// <summary>A field on screen that nothing says the purpose of.</summary>
    private static bool Unnamed(ObservedNode n) => n.Near is null or "" && (ProjectionRules.NearLabelFields.Contains(n.Role.Role) || (n.Near is "" && n.States.Present.Contains(State.HasPopup))) && Drawn(n) && Wordless(n);

    private static bool Has(Evidence<string> e) => e.IsKnown && !string.IsNullOrWhiteSpace(e.Value);

    private static bool Drawn(ObservedNode n) => n.Bounds.IsKnown && n.Bounds.Value is { Width: > 1, Height: > 1 } && !n.States.Present.Any(ProjectionRules.VisibilityStates.Contains);

    /// <summary>The nearest element around a field that has a text of its own: a page, not another control.</summary>
    private static int? TextContainer(IReadOnlyList<ObservedNode> nodes, int field)
    {
        for (var p = nodes[field].Parent; p is { } k && k >= 0; p = nodes[k].Parent)
            if (RoleInfo.Kind(nodes[k].Role.Role) != RoleKind.Interactive && nodes[k].Properties.TryGetValue(Property.Value, out var v) && Has(v)) return k;
        return null;
    }

    internal readonly record struct Word(string Text, Rect At);

    private enum Side { Before, After, Above }

    /// <summary>
    /// The words that say what a field is. Before it (after it for a box one ticks) or above it; in a table of fields both, the
    /// row's words and the column's.
    /// </summary>
    internal static string? Near(Rect field, bool after, IReadOnlyList<Word> words, IReadOnlyList<Rect> fields)
    {
        if (after && Look(field, Side.After, words, fields) is { Passed: false } beside) return ComputerObserver.Clip(beside.Text);
        var before = Look(field, Side.Before, words, fields);
        var above = Look(field, Side.Above, words, fields);
        if (before is { } row && above is { } column)
        {
            var inTable = fields.Any(f => f != field && Across(f, field, Side.Before) && !Across(f, field, Side.Above)) && fields.Any(f => f != field && Across(f, field, Side.Above) && !Across(f, field, Side.Before));
            if (inTable) return $"{ComputerObserver.Clip(row.Text)} / {ComputerObserver.Clip(column.Text)}";
            return ComputerObserver.Clip(row.Passed && !column.Passed ? column.Text : row.Text);
        }
        return (before ?? above) is { } one ? ComputerObserver.Clip(one.Text) : null;
    }

    /// <summary>The first words on one side, looking past other fields of the same row or column but never past other words.</summary>
    private static (string Text, bool Passed)? Look(Rect field, Side side, IReadOnlyList<Word> words, IReadOnlyList<Rect> fields)
    {
        var reach = field.Height * (side == Side.Above ? ProjectionRules.NearLabelAboveHeights : ProjectionRules.NearLabelBesideHeights);
        var from = field;
        for (var passed = 0; passed <= fields.Count; passed++)
        {
            Word? word = null;
            foreach (var w in words) if (Across(w.At, field, side) && Gap(from, w.At, side) >= -2 && (word is null || Gap(from, w.At, side) < Gap(from, word.Value.At, side))) word = w;
            Rect? next = null;
            foreach (var f in fields) if (f != from && Across(f, field, side) && Gap(from, f, side) >= -2 && (next is null || Gap(from, f, side) < Gap(from, next.Value, side))) next = f;
            if (word is { } found && (next is null || Gap(from, found.At, side) <= Gap(from, next.Value, side)))
                return Gap(from, found.At, side) <= reach ? (found.Text, passed > 0) : null;
            if (next is not { } other || Gap(from, other, side) > reach) return null;
            from = other;
        }
        return null;
    }

    /// <summary>How far something is on that side of a field; negative when it is not on that side.</summary>
    private static double Gap(Rect from, Rect to, Side side) => side switch
    {
        Side.Before => from.X - (to.X + to.Width),
        Side.After => to.X - (from.X + from.Width),
        _ => from.Y - (to.Y + to.Height),
    };

    /// <summary>In the same row (or, looking above, the same column): they share at least half of the smaller one's extent.</summary>
    private static bool Across(Rect a, Rect b, Side side)
    {
        var (a0, a1, b0, b1) = side == Side.Above ? (a.X, a.X + a.Width, b.X, b.X + b.Width) : (a.Y, a.Y + a.Height, b.Y, b.Y + b.Height);
        return Math.Min(a1, b1) - Math.Max(a0, b0) >= Math.Min(a1 - a0, b1 - b0) / 2;
    }
}
