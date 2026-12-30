using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// How things stand where the keyboard is, after a batch: what has the focus, what is selected or where the cursor is, and
/// what the text there looks like. A change says what became different; this says what is so, also when nothing changed.
/// </summary>
public sealed record NowView
{
    /// <summary>The element with the keyboard focus: ref, role, name and value.</summary>
    public string? Focus { get; init; }
    /// <summary>The selected text, or the selected items beside or in what has the focus.</summary>
    public string? Selected { get; init; }
    /// <summary>With nothing selected in a text: the words around the cursor, which is the <c>|</c>.</summary>
    public string? Cursor { get; init; }
    /// <summary>What the selected text looks like, or the text at the cursor: <c>bold, font Arial, size 12, align left</c>.</summary>
    public string? Format { get; init; }

    /// <summary>The ref in <see cref="Focus"/>, and whether it is what a click only puts the cursor in: a text or a cell.</summary>
    internal (string Ref, bool TakesCursor) On { get; init; }

    /// <summary>The text of a cell that has the focus, which stands in <see cref="Focus"/>.</summary>
    internal string? CellText { get; init; }

    public override string ToString() => string.Join("; ", new[] { Focus is null ? null : "focus " + Focus, Selected is null ? null : "selected " + Selected, Cursor is null ? null : "cursor " + Cursor, Format }.OfType<string>());
}

/// <summary>Reads a <see cref="NowView"/>: a few short reads of the focused element.</summary>
internal static class NowReader
{
    private const int Around = 30, MaxItems = 5, MaxNeighbours = 20, MaxTables = 3;

    public static async Task<NowView?> ReadAsync(IAccessibilityBackend a11y, ObserveState state, Deadline deadline, CancellationToken ct, Func<WindowId, bool>? may = null, Evidence<ObservedNode>? on = null)
    {
        var focused = on ?? await a11y.FocusedAsync(deadline, ct).ConfigureAwait(false);
        if (!focused.IsKnown || focused.Value is not { } node || may?.Invoke(node.Identity.Window) == false) return null;
        var refs = state.Refs;
        var view = ComputerObserver.ElementOf(node, refs.Element(node.Identity), null);
        var now = new NowView();
        var whole = state.Told.Whole(refs.Window(node.Identity.Window));
        if (Holds(node) && await LookAlikes.ResolveAsync(a11y, node.Identity, deadline, ct).ConfigureAwait(false) is { IsKnown: true } live)
            now = await TextAsync(a11y, live.Value!, node, whole, deadline, ct).ConfigureAwait(false);
        if (node.Role.Role is Role.Cell or Role.Table or Role.Grid) now = await BlockAsync(a11y, now, node, whole, refs, deadline, ct).ConfigureAwait(false);
        var states = view.States.Where(s => s is "selected" or "checked" or "unchecked" or "pressed" or "expanded" or "collapsed" or "readonly" or "invalid").ToList();
        // The words of a text are in what is selected or around the cursor.
        var value = now.Cursor is null && now.Selected is null && view.Value is { Length: > 0 } v && v != view.Name ? $" = \"{ComputerObserver.Clip(v)}\""
            : now.CellText is { Length: > 0 } held && held != view.Name ? $" = \"{ComputerObserver.Clip(held)}\"" : "";
        return now with
        {
            On = (view.Ref, Holds(node)),
            Focus = $"{view.Ref} {view.Role}{(view.Name is { } name ? $" \"{ComputerObserver.Clip(name)}\"" : "")}{(states.Count > 0 ? $" [{string.Join(", ", states)}]" : "")}{value}",
            Selected = now.Selected ?? Items(node, whole, refs),
        };
    }

    /// <summary>With a block of cells selected: which, and what its cells look like, instead of the look of the one with the keyboard.</summary>
    private static async Task<NowView> BlockAsync(IAccessibilityBackend a11y, NowView now, ObservedNode node, TreeBaseline? whole, RefTable refs, Deadline deadline, CancellationToken ct)
    {
        foreach (var table in whole?.Elements.Values.Where(e => e.Role is "table" or "grid" && !e.States.Contains("hidden")).Take(MaxTables) ?? [])
        {
            if (await a11y.ResolveAsync(table.Identity, deadline, ct).ConfigureAwait(false) is not { IsKnown: true, Value: { } live }) continue;
            if (await BlockLook.SelectedAsync(a11y, live, deadline, ct).ConfigureAwait(false) is not { } block) continue;
            // Another table's selection stays while this cell has the keyboard.
            if (node.Role.Role == Role.Cell && CellNames.TryParse(node.Name.ValueOr(null!), out var at)
                && (at.Row < block.First.Row || at.Row > block.Last.Row || at.Column < block.First.Column || at.Column > block.Last.Column)) continue;
            var cells = (long)(block.Last.Row - block.First.Row + 1) * (block.Last.Column - block.First.Column + 1);
            var look = cells > BlockLook.MaxCells ? null : await BlockLook.ReadAsync(a11y, live, block.First, block.Last, block.Named, deadline, ct).ConfigureAwait(false);
            return now with
            {
                Selected = $"cells {BlockLook.Name(block.First, block.Last, block.Named)} of {refs.Element(table.Identity)}",
                Format = look ?? (now.Format is { } one ? $"{one} (the cell with the focus only)" : null),
            };
        }
        return now;
    }

    private static bool Holds(ObservedNode n) => n.Role.Role is Role.TextBox or Role.ComboBox or Role.SpinButton or Role.Document or Role.Paragraph or Role.Heading or Role.Cell && !n.States.Present.Contains(State.Secure);

    private static async Task<NowView> TextAsync(IAccessibilityBackend a11y, LiveElement element, ObservedNode node, TreeBaseline? whole, Deadline deadline, CancellationToken ct)
    {
        var now = new NowView();
        ValueTask<Evidence<TextAnswer>> Ask(TextOperation what, int start = 0, int count = 0) => a11y.TextAsync(element, what, new TextTarget(start, count), deadline, ct);
        if (await Ask(TextOperation.Length).ConfigureAwait(false) is not { IsKnown: true, Value.Length: var length }) return now;
        if (node.Role.Role == Role.Cell) // not being edited, it has no cursor
            return now with
            {
                Format = await LookAsync(0, Math.Min(1, length)).ConfigureAwait(false),
                CellText = length > 0 ? (await Ask(TextOperation.ReadRange, 0, Math.Min(length, ProjectionRules.ClipChars + 1)).ConfigureAwait(false)).ValueOr(null!)?.Text : null,
            };
        if (await Ask(TextOperation.ReadSelection).ConfigureAwait(false) is not { IsKnown: true, Value: { Start: >= 0 } at } || at.Start > length) return now;
        var (start, count) = (at.Start, Math.Min(at.Length, length - at.Start));
        if (count > 0)
        {
            var text = await Ask(TextOperation.ReadRange, start, Math.Min(count, ProjectionRules.ClipChars + 1)).ConfigureAwait(false);
            if (!text.IsKnown) return now;
            // A selection that ends at an edge of this text can go on in the ones beside it.
            var more = (start == 0 ? await BesideAsync(-1).ConfigureAwait(false) : 0) + (start + count >= length ? await BesideAsync(1).ConfigureAwait(false) : 0);
            now = now with { Selected = $"\"{ComputerObserver.Clip(text.Value!.Text ?? "")}\"" + (more > 0 ? $" and {(more >= MaxNeighbours ? "at least " : "")}{more} more paragraph{(more > 1 ? "s" : "")}" : "") };
        }
        else
        {
            var from = Math.Max(0, start - Around);
            var text = await Ask(TextOperation.ReadRange, from, Math.Min(length, start + Around) - from).ConfigureAwait(false);
            if (length > 0 && !text.IsKnown) return now;
            var words = length > 0 ? text.Value!.Text ?? "" : "";
            string Part(int s, int n) => TextUnits.Slice(words, s, n).Replace('\n', ' ');
            now = now with { Cursor = $"\"{(from > 0 ? "…" : "")}{Part(0, start - from)}|{Part(start - from, Around)}{(start + Around < length ? "…" : "")}\"" };
        }
        // Typing goes on with the look of the letter before the cursor.
        return now with { Format = count > 0 ? await LookAsync(start, Math.Min(count, TextOperations.PageSize)).ConfigureAwait(false) : await LookAsync(Math.Max(0, start - 1), Math.Min(1, length)).ConfigureAwait(false) };

        async Task<string?> LookAsync(int from, int of) =>
            NativeTextRoutes.For(a11y.Platform, TextOperation.ReadFormat).Any()
            && await Ask(TextOperation.ReadFormat, from, of).ConfigureAwait(false) is { IsKnown: true, Value.Pieces: { Count: > 0 } pieces }
            && TextFormats.Common([.. pieces.Select(p => p.Format ?? [])]) is { Length: > 0 } look ? look : null;

        async Task<int> BesideAsync(int step)
        {
            if (whole is null || !whole.Elements.TryGetValue(node.Identity.Key, out var own)) return 0;
            var row = whole.Elements.Values.Where(e => e.Role == own.Role && e.Ancestors.FirstOrDefault() == own.Ancestors.FirstOrDefault()).ToList();
            var found = 0;
            for (var i = row.IndexOf(own) + step; i >= 0 && i < row.Count && found < MaxNeighbours; i += step)
            {
                if (await a11y.ResolveAsync(row[i].Identity, deadline, ct).ConfigureAwait(false) is not { IsKnown: true, Value: { } beside }) break;
                if (await a11y.TextAsync(beside, TextOperation.ReadSelection, default, deadline, ct).ConfigureAwait(false) is not { IsKnown: true, Value.Length: > 0 }) break;
                found++;
            }
            return found;
        }
    }

    /// <summary>The selected items of the list, table or page that has the focus, or that what has it is in; null when only the focused one is.</summary>
    private static string? Items(ObservedNode node, TreeBaseline? whole, RefTable refs)
    {
        if (whole is null || !whole.Elements.TryGetValue(node.Identity.Key, out var own)) return null;
        var holder = own.Ancestors.FirstOrDefault();
        var items = whole.Elements.Values.Where(e => e.States.Contains("selected") && (e.Ancestors.Contains(own.Key) || (holder is not null && e.Ancestors.FirstOrDefault() == holder))).ToList();
        if (items.Count == 0 || (items is [var only] && only.Key == own.Key)) return null;
        return string.Join(", ", items.Take(MaxItems).Select(e => $"{refs.Element(e.Identity)} {e.Role}{(e.Name is { } name ? $" \"{ComputerObserver.Clip(name)}\"" : "")}")) + (items.Count > MaxItems ? $" and {items.Count - MaxItems} more" : "");
    }
}
