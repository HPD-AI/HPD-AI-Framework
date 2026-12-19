using System.Globalization;
using System.Runtime.Versioning;
using HPD.Agent.ToolHarness.Computer.MacOS.Native;
using HPD.Agent.ToolHarness.Computer.Vocabulary;

namespace HPD.Agent.ToolHarness.Computer.MacOS;

[SupportedOSPlatform("macos")]
public sealed partial class AxBackend
{
    /// <summary>Table steps this backend runs; a unit test checks the generated routes against it.</summary>
    internal static bool HandlesTableStep(TableRoute r) => r.Kind switch
    {
        TableMemberKind.ParameterizedAttribute => r.Member == "AXCellForColumnAndRow",
        TableMemberKind.Attribute => r.Per is null && (r.Then is null or "AXIndex" or "AXChildren" or "AXHeader"),
        _ => false,
    };

    public ValueTask<Evidence<IReadOnlyList<string>>> ReadTableAsync(LiveElement table, TableOperation operation, TableCellAddress cell, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (table is not AxElement el) throw new ArgumentException("Not an AX element.", nameof(table));
        var returns = TableOperationInfo.Returns(operation);
        return TableReader.RunAsync(AccessibilityPlatform.Ax, operation, cell, route =>
            new ValueTask<Evidence<IReadOnlyList<string>>>(HandlesTableStep(route)
                ? AxCall.Run(() => RunTableStep(el.Facts.Element.Ptr, route, returns, cell), deadline, cancellationToken)
                : Task.FromResult(Evidence<IReadOnlyList<string>>.Unknown($"table step {route.Member} not handled by the AX backend"))));
    }

    private static Evidence<IReadOnlyList<string>> RunTableStep(nint table, TableRoute route, TableResult returns, TableCellAddress cell)
    {
        if (route.Kind == TableMemberKind.ParameterizedAttribute)
        {
            var got = AxCall.CopyParameterized(table, route.Member, cell.Column, cell.Row);
            if (!got.IsKnown) return Fail(got);
            using var c = got.Value!;
            return TableReader.One(CellText(c.Ptr));
        }
        var items = AxCall.Items(table, route.Member);
        if (!items.IsKnown) return Fail(items);
        try
        {
            var list = items.Value!;
            IReadOnlyList<CFRef> chosen = list;
            if (route.At is { } at)
            {
                var i = at == TableAxis.Row ? cell.Row : cell.Column;
                if (i >= list.Count) return Evidence<IReadOnlyList<string>>.Absent($"no {(at == TableAxis.Row ? "row" : "column")} {i}");
                chosen = [list[i]];
            }
            var texts = new List<Evidence<string>>();
            foreach (var item in chosen)
            {
                if (route.Then is not { } then) { texts.Add(CellText(item.Ptr)); continue; }
                if (route.ThenAt is { } thenAt)
                {
                    var sub = AxCall.Items(item.Ptr, then);
                    if (!sub.IsKnown) return Fail(sub);
                    var j = thenAt == TableAxis.Row ? cell.Row : cell.Column;
                    try { texts.Add(j < sub.Value!.Count ? CellText(sub.Value[j].Ptr) : Evidence<string>.Absent($"no item {j} in {then}")); }
                    finally { foreach (var s in sub.Value!) s.Dispose(); }
                }
                else texts.Add(ItemText(item.Ptr, then));
            }
            if (returns == TableResult.Indexes)
            {
                var all = TableReader.All(texts);
                return all.IsKnown ? Evidence<IReadOnlyList<string>>.Known(all.Value!.Select(t => long.Parse(t, CultureInfo.InvariantCulture)).Order().Select(n => PropertyFormat.Integer(n)).ToArray()) : all;
            }
            if (returns == TableResult.Texts && texts.Count == 0) return Evidence<IReadOnlyList<string>>.Absent("no items");
            return TableReader.All(texts);
        }
        finally
        {
            foreach (var i in items.Value!) i.Dispose();
        }
    }

    /// <summary>An attribute of an item: an element (a column's AXHeader) reads as its cell text, anything else as rendered.</summary>
    private static Evidence<string> ItemText(nint item, string attribute)
    {
        var v = AxCall.Copy(item, attribute);
        if (!v.IsKnown) return v.IsAbsent ? Evidence<string>.Absent(v.Reason) : Evidence<string>.Unknown(v.Reason);
        using var r = v.Value!;
        return CF.CFGetTypeID(r.Ptr) == AX.AXUIElementGetTypeID() ? CellText(r.Ptr) : AxCall.Render(r.Ptr);
    }

    private static Evidence<IReadOnlyList<string>> Fail<T>(Evidence<T> e) =>
        e.IsAbsent ? Evidence<IReadOnlyList<string>>.Absent(e.Reason) : Evidence<IReadOnlyList<string>>.Unknown(e.Reason);

    /// <summary>The spec's cell text: its value, else its name (title, description), else its first named child's.</summary>
    private static Evidence<string> CellText(nint cell) =>
        TableReader.CellTextAsync(
            () => new(Text(cell, "AXValue")),
            () => new(Text(cell, "AXTitle")),
            () => new(Text(cell, "AXDescription")),
            () =>
            {
                var kids = AxCall.Items(cell, "AXChildren", missingIsEmpty: true);
                if (!kids.IsKnown) return new(Evidence<string>.Unknown(kids.Reason));
                try
                {
                    foreach (var k in kids.Value!.Take(8))
                    {
                        var v = Text(k.Ptr, "AXValue");
                        if (v.IsKnown && !string.IsNullOrEmpty(v.Value)) return new(v);
                        var t = Text(k.Ptr, "AXTitle");
                        if (t.IsKnown && !string.IsNullOrEmpty(t.Value)) return new(t);
                    }
                    return new(Evidence<string>.Absent("no named child"));
                }
                finally { foreach (var k in kids.Value!) k.Dispose(); }
            }).AsTask().GetAwaiter().GetResult();

    /// <summary>An attribute as text, but never an array or element placeholder (Render's "array:n" / "element").</summary>
    private static Evidence<string> Text(nint el, string attribute)
    {
        var e = AxCall.CopyText(el, attribute);
        return e.IsKnown && (e.Value == "element" || e.Value!.StartsWith("array:", StringComparison.Ordinal)) ? Evidence<string>.Absent("not text") : e;
    }
}
