using HPD.Agent.ToolHarness.Computer.Linux.Atspi.Bindings;
using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Tmds.DBus.Protocol;

namespace HPD.Agent.ToolHarness.Computer.Linux;

public sealed partial class AtspiBackend
{
    /// <summary>Table steps this backend runs; a unit test checks the generated routes against it.</summary>
    internal static readonly HashSet<string> HandledTableCalls = new(StringComparer.Ordinal)
    {
        "Table.GetAccessibleAt", "Table.GetColumnHeader", "Table.GetRowHeader", "Table.GetSelectedRows",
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
                case "GetSelectedRows":
                    return (await AtspiCall.Run(t.GetSelectedRowsAsync, deadline, cancellationToken).ConfigureAwait(false))
                        .Map(rows => (IReadOnlyList<string>)rows.Order().Select(r => PropertyFormat.Integer(r)).ToArray());
                default:
                    return Evidence<IReadOnlyList<string>>.Unknown($"{call} not handled");
            }
        });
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
        return await TableReader.CellTextAsync(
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
