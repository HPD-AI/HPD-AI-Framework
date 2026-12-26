using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

internal sealed partial class AtspiBackend
{
    /// <summary>Table steps this backend runs; a unit test checks the generated routes against it.</summary>
    internal static readonly HashSet<string> HandledTableCalls = new(StringComparer.Ordinal)
    {
        "Table.GetAccessibleAt", "Table.GetColumnHeader", "Table.GetRowHeader", "Table.GetSelectedRows", "Selection.GetSelectedChild", "Component.GetAccessibleAtPoint",
    };

    public ValueTask<Evidence<IReadOnlyList<string>>> ReadTableAsync(LiveElement table, TableOperation operation, TableCellAddress cell, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (table is not AtspiElement el) throw new ArgumentException("Not an AT-SPI element.", nameof(table));
        var (bus, path) = (el.Facts.Bus, el.Facts.Path);
        return TableReader.RunAsync(AccessibilityPlatform.Atspi, operation, cell, async route =>
        {
            var call = $"{route.Owner}.{route.Member}";
            if (route.Kind != TableMemberKind.Call || !HandledTableCalls.Contains(call))
                return Evidence<IReadOnlyList<string>>.Unknown($"table step {call} not handled by the AT-SPI backend");
            if (!el.Facts.Implements("Table")) return Evidence<IReadOnlyList<string>>.Absent("not a Table");
            var t = new Table(_a11y, bus, path);
            switch (route.Member)
            {
                case "GetAccessibleAt":
                {
                    var at = await AtspiCall.Run(() => t.GetAccessibleAtAsync(cell.Row, cell.Column), deadline, cancellationToken).ConfigureAwait(false);
                    if (!at.IsKnown) return Fail(at);
                    if (IsNull(at.Value)) return Evidence<IReadOnlyList<string>>.Absent($"no cell at {cell.Row},{cell.Column}");
                    return TableReader.One(await CellTextAsync(at.Value.Item1, at.Value.Item2, deadline, cancellationToken).ConfigureAwait(false));
                }
                case "GetColumnHeader":
                case "GetRowHeader":
                {
                    var columns = route.Per == TableAxis.Column;
                    var n = await AtspiCall.Run(() => columns ? t.GetNColumnsAsync() : t.GetNRowsAsync(), deadline, cancellationToken).ConfigureAwait(false);
                    if (!n.IsKnown) return Fail(n);
                    var texts = new List<Evidence<string>>();
                    for (var i = 0; i < n.Value; i++)
                    {
                        var index = i;
                        var h = await AtspiCall.Run(() => columns ? t.GetColumnHeaderAsync(index) : t.GetRowHeaderAsync(index), deadline, cancellationToken).ConfigureAwait(false);
                        if (!h.IsKnown) return Fail(h);
                        if (IsNull(h.Value)) return Evidence<IReadOnlyList<string>>.Absent(columns ? "no column headers" : "no row headers");
                        texts.Add(await CellTextAsync(h.Value.Item1, h.Value.Item2, deadline, cancellationToken).ConfigureAwait(false));
                    }
                    return TableReader.All(texts);
                }
                case "GetAccessibleAtPoint":
                {
                    // Hit-test down the table's left edge every 4 px; each hit's row through Table.GetRowAtIndex(IndexInParent).
                    if (!el.Facts.Bounds.IsKnown) return Evidence<IReadOnlyList<string>>.Unknown("the table's extents are unknown");
                    var b = el.Facts.Bounds.Value;
                    var component = new Component(_a11y, bus, path);
                    var rows = new SortedSet<int>();
                    for (var y = b.Y + 2; y < b.Y + b.Height - 1 && rows.Count < VirtualizationInfo.MaxProbe; y += 4)
                    {
                        var py = (int)y;
                        var hit = await AtspiCall.Run(() => component.GetAccessibleAtPointAsync((int)b.X + 5, py, 0), deadline, cancellationToken).ConfigureAwait(false);
                        if (!hit.IsKnown) return Fail(hit);
                        if (IsNull(hit.Value)) continue;
                        var index = await AtspiCall.Run(new Accessible(_a11y, hit.Value.Item1, hit.Value.Item2).GetIndexInParentAsync, deadline, cancellationToken).ConfigureAwait(false);
                        if (!index.IsKnown || index.Value < 0) continue;
                        var row = await AtspiCall.Run(() => t.GetRowAtIndexAsync(index.Value), deadline, cancellationToken).ConfigureAwait(false);
                        if (row.IsKnown && row.Value >= 0) rows.Add(row.Value);
                    }
                    return Evidence<IReadOnlyList<string>>.Known(rows.Select(r => PropertyFormat.Integer(r)).ToArray());
                }
                case "GetSelectedRows":
                    return (await AtspiCall.Run(t.GetSelectedRowsAsync, deadline, cancellationToken).ConfigureAwait(false))
                        .Map(rows => (IReadOnlyList<string>)rows.Order().Select(r => PropertyFormat.Integer(r)).ToArray());
                case "GetSelectedChild":
                {
                    if (!el.Facts.Implements("Selection")) return Evidence<IReadOnlyList<string>>.Absent("not a Selection");
                    var selection = new Selection(_a11y, bus, path);
                    var n = await AtspiCall.Run(selection.GetNSelectedChildrenAsync, deadline, cancellationToken).ConfigureAwait(false);
                    if (!n.IsKnown) return Fail(n);
                    if (n.Value < 2) return Evidence<IReadOnlyList<string>>.Absent("no block of cells is selected");
                    if (await PlaceAsync(0).ConfigureAwait(false) is not { } first || await PlaceAsync(n.Value - 1).ConfigureAwait(false) is not { } last)
                        return Evidence<IReadOnlyList<string>>.Unknown("the selected cells do not say where they are");
                    // Cells here and there have corners too, but fewer cells than the block between them.
                    if (last.Row < first.Row || last.Column < first.Column || (long)(last.Row - first.Row + 1) * (last.Column - first.Column + 1) != n.Value)
                        return Evidence<IReadOnlyList<string>>.Absent("the selected cells are no single block");
                    return Evidence<IReadOnlyList<string>>.Known([.. new[] { first.Row, first.Column, last.Row, last.Column }.Select(i => PropertyFormat.Integer(i))]);

                    async Task<TableCellAddress?> PlaceAsync(int i)
                    {
                        var child = await AtspiCall.Run(() => selection.GetSelectedChildAsync(i), deadline, cancellationToken).ConfigureAwait(false);
                        if (!child.IsKnown || IsNull(child.Value)) return null;
                        var acc = new Accessible(_a11y, child.Value.Item1, child.Value.Item2);
                        // A sheet's cells say it in their name; their index is past what a whole number holds.
                        if (await AtspiCall.Run(acc.GetNameAsync, deadline, cancellationToken).ConfigureAwait(false) is { IsKnown: true } name && CellNames.TryParse(name.Value, out var at)) return at;
                        var index = await AtspiCall.Run(acc.GetIndexInParentAsync, deadline, cancellationToken).ConfigureAwait(false);
                        if (!index.IsKnown || index.Value < 0) return null;
                        var row = await AtspiCall.Run(() => t.GetRowAtIndexAsync(index.Value), deadline, cancellationToken).ConfigureAwait(false);
                        var column = await AtspiCall.Run(() => t.GetColumnAtIndexAsync(index.Value), deadline, cancellationToken).ConfigureAwait(false);
                        return row is { IsKnown: true, Value: >= 0 } && column is { IsKnown: true, Value: >= 0 } ? new(row.Value, column.Value) : null;
                    }
                }
                default:
                    return Evidence<IReadOnlyList<string>>.Unknown($"{call} not handled");
            }
        });
    }

    public async ValueTask<Evidence<ObservedNode>> CellAsync(LiveElement table, TableCellAddress cell, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (table is not AtspiElement el) throw new ArgumentException("Not an AT-SPI element.", nameof(table));
        if (!el.Facts.Implements("Table")) return Evidence<ObservedNode>.Absent("not a Table");
        var at = await AtspiCall.Run(() => new Table(_a11y, el.Facts.Bus, el.Facts.Path).GetAccessibleAtAsync(cell.Row, cell.Column), deadline, cancellationToken).ConfigureAwait(false);
        if (!at.IsKnown) return at.IsAbsent ? Evidence<ObservedNode>.Absent(at.Reason) : Evidence<ObservedNode>.Unknown(at.Reason);
        if (IsNull(at.Value)) return Evidence<ObservedNode>.Absent($"no cell at {cell.Row},{cell.Column}");
        return await NodeAsync(el.Identity.Window, at.Value.Item1, at.Value.Item2, el.Role.Role, "", null, deadline, cancellationToken).ConfigureAwait(false) is { } node
            ? Evidence<ObservedNode>.Known(node) : Evidence<ObservedNode>.Unknown("the cell did not answer");
    }

    private static Evidence<IReadOnlyList<string>> Fail<T>(Evidence<T> e) =>
        e.IsAbsent ? Evidence<IReadOnlyList<string>>.Absent(e.Reason) : Evidence<IReadOnlyList<string>>.Unknown(e.Reason);

    /// <summary>AT-SPI's null reference: a path of /org/a11y/atspi/null (or an empty bus name).</summary>
    private static bool IsNull((string Bus, ObjectPath Path) r) =>
        string.IsNullOrEmpty(r.Bus) || r.Path.ToString() is "/org/a11y/atspi/null" or "" or "/";

    /// <summary>The spec's cell text: its value (Text), else its name, else its first named child's.</summary>
    private async Task<Evidence<string>> CellTextAsync(string bus, ObjectPath path, Deadline d, CancellationToken ct)
    {
        var acc = new Accessible(_a11y, bus, path);
        var text = await ReadCellAsync().ConfigureAwait(false);
        if (text is not { IsKnown: true, Value: "" }) return text;
        // A cell the app has let go of answers every question with nothing: that is not an empty cell.
        var states = (await AtspiCall.Run(acc.GetStateAsync, d, ct).ConfigureAwait(false)).Map(AtspiStates.Of);
        return !states.IsKnown ? Evidence<string>.Unknown(states.Reason) : states.Value.Bits == 0 || states.Value.Contains("DEFUNCT") ? Evidence<string>.Unknown("the app no longer has this cell; observe the table again") : text;

        async Task<Evidence<string>> ReadCellAsync() => await TableReader.CellTextAsync(
            async () =>
            {
                var ifaces = await AtspiCall.Run(acc.GetInterfacesAsync, d, ct).ConfigureAwait(false);
                if (!ifaces.IsKnown || !ifaces.Value!.Any(i => i.EndsWith(".Text", StringComparison.Ordinal))) return Evidence<string>.Absent("no Text");
                var text = new Text(_a11y, bus, path);
                var count = await AtspiCall.Run(text.GetCharacterCountAsync, d, ct).ConfigureAwait(false);
                return count.IsKnown ? await AtspiCall.Run(() => text.GetTextAsync(0, count.Value), d, ct).ConfigureAwait(false) : Evidence<string>.Unknown(count.Reason);
            },
            () => new ValueTask<Evidence<string>>(AtspiCall.Run(acc.GetNameAsync, d, ct)),
            async () =>
            {
                var kids = await AtspiCall.Run(acc.GetChildrenAsync, d, ct).ConfigureAwait(false);
                if (!kids.IsKnown) return Evidence<string>.Unknown(kids.Reason);
                foreach (var (kb, kp) in kids.Value!.Take(8))
                {
                    var name = await AtspiCall.Run(new Accessible(_a11y, kb, kp).GetNameAsync, d, ct).ConfigureAwait(false);
                    if (!name.IsKnown || !string.IsNullOrEmpty(name.Value)) return name;
                }
                return Evidence<string>.Absent("no named child");
            }).ConfigureAwait(false);
    }

    /// <summary>
    /// Selects the row a cell is in, instead of the rows selected before. Null: not a cell of a table, or of one of another
    /// toolkit than <paramref name="toolkit"/>.
    /// </summary>
    private async Task<(Evidence<bool> Delivered, string How)?> SelectRowAsync(AtspiNodeFacts f, string? toolkit, Deadline d, CancellationToken ct)
    {
        var parent = await AtspiCall.Run(new Accessible(_a11y, f.Bus, f.Path).GetParentAsync, d, ct).ConfigureAwait(false);
        if (!parent.IsKnown || IsNull(parent.Value)) return null;
        var (bus, path) = parent.Value;
        if (toolkit is not null)
        {
            var attributes = await AtspiCall.Run(new Accessible(_a11y, bus, path).GetAttributesAsync, d, ct).ConfigureAwait(false);
            if (!attributes.IsKnown || attributes.Value!.GetValueOrDefault("toolkit") != toolkit) return null;
        }
        if (await TablePositionAsync(f, row: true, d, ct).ConfigureAwait(false) is not { IsKnown: true } at || !int.TryParse(at.Value, out var row)) return null;
        var selected = await AtspiCall.Run(new Table(_a11y, bus, path).GetSelectedRowsAsync, d, ct).ConfigureAwait(false);
        // Which rows would stay selected is not known: adding to them is not what was asked.
        if (!selected.IsKnown) return null;
        return (await ActuateAsync(bus, async (c, b) =>
        {
            var table = new Table(c, b, path);
            var added = await table.AddRowSelectionAsync(row).ConfigureAwait(false);
            // Added first, so a table that always keeps one row selected lets the others go.
            if (added) foreach (var other in selected.Value!.Where(r => r != row)) await table.RemoveRowSelectionAsync(other).ConfigureAwait(false);
            return added;
        }, d, ct).ConfigureAwait(false), $"Parent.AddRowSelection({row})");
    }

    /// <summary>Spec computed sources table_row_of_child / table_column_of_child: the parent table's Get{Row,Column}AtIndex(IndexInParent).</summary>
    private async Task<Evidence<string>> TablePositionAsync(AtspiNodeFacts f, bool row, Deadline d, CancellationToken ct)
    {
        var acc = new Accessible(_a11y, f.Bus, f.Path);
        var parent = await AtspiCall.Run(acc.GetParentAsync, d, ct).ConfigureAwait(false);
        if (!parent.IsKnown) return Evidence<string>.Unknown(parent.Reason);
        if (IsNull(parent.Value)) return Evidence<string>.Absent("no parent");
        var (pb, pp) = parent.Value;
        var ifaces = await AtspiCall.Run(new Accessible(_a11y, pb, pp).GetInterfacesAsync, d, ct).ConfigureAwait(false);
        if (!ifaces.IsKnown) return Evidence<string>.Unknown(ifaces.Reason);
        if (!ifaces.Value!.Any(i => i.EndsWith(".Table", StringComparison.Ordinal))) return Evidence<string>.Absent("not in a table");
        var index = await AtspiCall.Run(acc.GetIndexInParentAsync, d, ct).ConfigureAwait(false);
        if (!index.IsKnown) return Evidence<string>.Unknown(index.Reason);
        var t = new Table(_a11y, pb, pp);
        var at = await AtspiCall.Run(() => row ? t.GetRowAtIndexAsync(index.Value) : t.GetColumnAtIndexAsync(index.Value), d, ct).ConfigureAwait(false);
        return at.IsKnown && at.Value < 0 ? Evidence<string>.Absent("not a cell") : at.Map(n => PropertyFormat.Integer(n));
    }
}
