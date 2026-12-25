using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer;

/// <summary>
/// What a block of cells looks like: what most of them have, then the cells that differ, as blocks of their own:
/// <c>font Arial, size 10; A1:E1 size 9, align center; A3:E3, A5:E5 highlight #d9d9d9</c>.
/// </summary>
internal static class BlockLook
{
    /// <summary>Cells whose look one read tells at most: each is several reads.</summary>
    public const int MaxCells = 200;
    private const int AtOnce = 8, MaxGroups = 8, MaxParts = 8;

    /// <summary>One cell's look, or null when it was not read. Of a cell with nothing in it only the fill and the lines can be seen.</summary>
    public static async Task<(IReadOnlyList<string> Look, bool Empty)?> OfCellAsync(IAccessibilityBackend a11y, LiveElement table, TableCellAddress at, Deadline deadline, CancellationToken ct)
    {
        if (!NativeTextRoutes.For(a11y.Platform, TextOperation.ReadFormat).Any()) return null;
        if (await a11y.CellAsync(table, at, deadline, ct).ConfigureAwait(false) is not { IsKnown: true, Value: { } cell }) return null;
        if (await a11y.ResolveAsync(cell.Identity, deadline, ct).ConfigureAwait(false) is not { IsKnown: true, Value: { } live }) return null;
        // Its first letter; without one, what a letter typed there would get.
        foreach (var letters in (int[])[1, 0])
            if (await a11y.TextAsync(live, TextOperation.ReadFormat, new TextTarget(0, letters), deadline, ct).ConfigureAwait(false) is { IsKnown: true, Value.Pieces: [{ } first, ..] })
                return (first.Format ?? [], letters == 0);
        return null;
    }

    /// <summary>The look of the block between two cells, both included; null when nothing of it could be read.</summary>
    public static async Task<string?> ReadAsync(IAccessibilityBackend a11y, LiveElement table, TableCellAddress first, TableCellAddress last, bool named, Deadline deadline, CancellationToken ct)
    {
        var places = (from r in Enumerable.Range(first.Row, last.Row - first.Row + 1) from c in Enumerable.Range(first.Column, last.Column - first.Column + 1) select new TableCellAddress(r, c)).ToList();
        var looks = new (IReadOnlyList<string> Look, bool Empty)?[places.Count];
        var next = -1;
        await Task.WhenAll(Enumerable.Range(0, Math.Min(AtOnce, places.Count)).Select(async _ =>
        {
            for (int i; (i = Interlocked.Increment(ref next)) < places.Count && !deadline.Expired;)
                looks[i] = await OfCellAsync(a11y, table, places[i], deadline, ct).ConfigureAwait(false);
        })).ConfigureAwait(false);
        return Say([.. places.Zip(looks).Where(p => p.Second is not null).Select(p => (p.First, p.Second!.Value.Look, p.Second.Value.Empty))], places.Count, named);
    }

    internal static string? Say(IReadOnlyList<(TableCellAddress At, IReadOnlyList<string> Look, bool Empty)> cells, int total, bool named)
    {
        if (cells.Count == 0) return null;
        var shown = cells.Any(c => !c.Empty) ? cells.Where(c => !c.Empty) : cells;
        var usual = shown.GroupBy(c => string.Join(", ", c.Look), StringComparer.Ordinal).MaxBy(g => g.Count())!.First().Look;
        IReadOnlyList<string> bare = [.. usual.Where(TextFormats.ShowsWhenEmpty)];
        var groups = cells.Select(c => (c.At, How: c.Empty ? TextFormats.Difference([.. c.Look.Where(TextFormats.ShowsWhenEmpty)], bare) : TextFormats.Difference(c.Look, usual)))
            .Where(c => c.How.Length > 0).GroupBy(c => c.How, StringComparer.Ordinal).ToList();
        var parts = groups.Take(MaxGroups).Select(g => $"{Blocks([.. g.Select(c => c.At)], named)} {g.Key}").ToList();
        if (groups.Count > MaxGroups) parts.Add($"{groups.Skip(MaxGroups).Sum(g => g.Count())} more cells differ otherwise");
        if (cells.Count < total) parts.Add($"{total - cells.Count} cells not read");
        return string.Join("; ", (string[])[string.Join(", ", usual), .. parts]);
    }

    /// <summary>The cells as few blocks: <c>A1:E1, B2</c>.</summary>
    internal static string Blocks(IReadOnlyList<TableCellAddress> cells, bool named)
    {
        var blocks = new List<(TableCellAddress First, TableCellAddress Last)>();
        foreach (var row in cells.GroupBy(c => c.Row).OrderBy(g => g.Key))
        {
            var columns = row.Select(c => c.Column).Order().ToList();
            for (var i = 0; i < columns.Count;)
            {
                var end = i;
                while (end + 1 < columns.Count && columns[end + 1] == columns[end] + 1) end++;
                var above = blocks.FindIndex(b => b.Last.Row == row.Key - 1 && b.First.Column == columns[i] && b.Last.Column == columns[end]);
                if (above >= 0) blocks[above] = (blocks[above].First, new(row.Key, columns[end]));
                else blocks.Add((new(row.Key, columns[i]), new(row.Key, columns[end])));
                i = end + 1;
            }
        }
        return string.Join(named ? ", " : " and ", blocks.Take(MaxParts).Select(b => Name(b.First, b.Last, named))) + (blocks.Count > MaxParts ? $" and {blocks.Count - MaxParts} more" : "");
    }

    /// <summary>A block by its corners: <c>A1:E15</c>, in a table without names <c>0,0 to 14,4</c>.</summary>
    public static string Name(TableCellAddress first, TableCellAddress last, bool named) =>
        first == last ? CellNames.Say(first, named) : $"{CellNames.Say(first, named)}{(named ? ":" : " to ")}{CellNames.Say(last, named)}";

    /// <summary>The one block of cells selected in a table, and whether its cells have names; null when there is none, or the app does not say.</summary>
    public static async Task<(TableCellAddress First, TableCellAddress Last, bool Named)?> SelectedAsync(IAccessibilityBackend a11y, LiveElement table, Deadline deadline, CancellationToken ct)
    {
        if (!NativeTableRoutes.For(a11y.Platform, TableOperation.SelectedBlock).Any()) return null;
        if (await a11y.ReadTableAsync(table, TableOperation.SelectedBlock, default, deadline, ct).ConfigureAwait(false) is not { IsKnown: true, Value: [var r0, var c0, var r1, var c1] }) return null;
        TableCellAddress first = new(Number(r0), Number(c0)), last = new(Number(r1), Number(c1));
        return (first, last, await a11y.CellAsync(table, first, deadline, ct).ConfigureAwait(false) is { IsKnown: true, Value: { } cell } && CellNames.Holds(cell, first));

        static int Number(string s) => int.Parse(s, System.Globalization.CultureInfo.InvariantCulture);
    }
}
