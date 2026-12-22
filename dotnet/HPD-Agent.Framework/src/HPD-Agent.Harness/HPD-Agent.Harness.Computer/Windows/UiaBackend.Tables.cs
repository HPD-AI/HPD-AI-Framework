using HPD.Agent.ToolHarness.Computer.Vocabulary;
using Windows.Win32;
using System.Runtime.Versioning;
using Windows.Win32.UI.Accessibility;

namespace HPD.Agent.ToolHarness.Computer.Windows;

[SupportedOSPlatform("windows10.0")]
public sealed partial class UiaBackend
{
    /// <summary>Table steps this backend runs; a unit test checks the generated routes against it.</summary>
    internal static readonly HashSet<string> HandledTableCalls = new(StringComparer.Ordinal)
    {
        "Grid.GetItem", "Table.GetCurrentColumnHeaders", "Table.GetCurrentRowHeaders", "Selection.GetCurrentSelection",
    };

    /// <summary>Properties a table step's <c>then</c> may read on each item.</summary>
    internal static readonly Dictionary<string, UIA_PROPERTY_ID> TableThenProperties = new(StringComparer.Ordinal)
    {
        ["GridItemRow"] = UIA_PROPERTY_ID.UIA_GridItemRowPropertyId,
        ["GridItemColumn"] = UIA_PROPERTY_ID.UIA_GridItemColumnPropertyId,
        ["IsOffscreen"] = UIA_PROPERTY_ID.UIA_IsOffscreenPropertyId,
    };

    public ValueTask<Evidence<IReadOnlyList<string>>> ReadTableAsync(LiveElement table, TableOperation operation, TableCellAddress cell, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (table is not UiaElement el) throw new ArgumentException("Not a UIA element.", nameof(table));
        return TableReader.RunAsync(AccessibilityPlatform.Uia, operation, cell, async route =>
        {
            var call = $"{route.Owner}.{route.Member}";
            if (route.Kind != TableMemberKind.Call || !HandledTableCalls.Contains(call) || (route.Then is { } th && !TableThenProperties.ContainsKey(th)))
                return Evidence<IReadOnlyList<string>>.Unknown($"table step {call} not handled by the UIA backend");
            var got = await UiaCall.Run(() => RunTableStep(el.Element, route, cell), deadline, cancellationToken).ConfigureAwait(false);
            return got.IsKnown ? got.Value : got.IsAbsent ? Evidence<IReadOnlyList<string>>.Absent(got.Reason) : Evidence<IReadOnlyList<string>>.Unknown(got.Reason);
        });
    }

    public async ValueTask<Evidence<ObservedNode>> CellAsync(LiveElement table, TableCellAddress cell, Deadline deadline, CancellationToken cancellationToken = default)
    {
        if (table is not UiaElement el) throw new ArgumentException("Not a UIA element.", nameof(table));
        if (!TryDecodeWindow(el.Identity.Window, out _, out _, out var hwnd)) return Evidence<ObservedNode>.Absent("not a UIA window id");
        var got = await UiaCall.Run(() =>
        {
            if (el.Element.GetCurrentPattern(UIA_PATTERN_ID.UIA_GridPatternId) is not IUIAutomationGridPattern grid) return Evidence<IUIAutomationElement>.Absent("no Grid pattern");
            return cell.Row >= grid.get_CurrentRowCount() || cell.Column >= grid.get_CurrentColumnCount() || grid.GetItem(cell.Row, cell.Column) is not { } item
                ? Evidence<IUIAutomationElement>.Absent($"no cell at {cell.Row},{cell.Column}")
                : Evidence<IUIAutomationElement>.Known(item.BuildUpdatedCache(_cache));
        }, deadline, cancellationToken).ConfigureAwait(false);
        var found = got.IsKnown ? got.Value! : got.IsAbsent ? Evidence<IUIAutomationElement>.Absent(got.Reason) : Evidence<IUIAutomationElement>.Unknown(got.Reason);
        if (!found.IsKnown) return found.IsAbsent ? Evidence<ObservedNode>.Absent(found.Reason) : Evidence<ObservedNode>.Unknown(found.Reason);
        var node = await NodeAsync(el.Identity.Window, hwnd, found.Value!, UiaNodeFacts.FromCache(found.Value!, null), null, needPath: true, deadline, cancellationToken).ConfigureAwait(false);
        return node is null ? Evidence<ObservedNode>.Unknown("the cell could not be placed in its window") : Evidence<ObservedNode>.Known(node);
    }

    private Evidence<IReadOnlyList<string>> RunTableStep(IUIAutomationElement e, TableRoute route, TableCellAddress cell)
    {
        switch (route.Member)
        {
            case "GetItem" when route.Per == TableAxis.Row:
            {
                // Rows whose first cell is not offscreen, at most the generated probe bound (spec virtualization).
                if (e.GetCurrentPattern(UIA_PATTERN_ID.UIA_GridPatternId) is not IUIAutomationGridPattern grid) return Evidence<IReadOnlyList<string>>.Absent("no Grid pattern");
                var rows = Math.Min(grid.get_CurrentRowCount(), VirtualizationInfo.MaxProbe);
                var visible = new List<string>();
                for (var r = 0; r < rows; r++)
                {
                    var item = grid.GetItem(r, 0);
                    if (item is null) continue;
                    var off = Current(item, UIA_PROPERTY_ID.UIA_IsOffscreenPropertyId, "IsOffscreen");
                    if (!off.IsKnown) return Evidence<IReadOnlyList<string>>.Unknown($"row {r}: IsOffscreen unreadable");
                    if (off.Value == "false") visible.Add(PropertyFormat.Integer(r));
                }
                return Evidence<IReadOnlyList<string>>.Known(visible);
            }
            case "GetItem":
            {
                if (e.GetCurrentPattern(UIA_PATTERN_ID.UIA_GridPatternId) is not IUIAutomationGridPattern grid) return Evidence<IReadOnlyList<string>>.Absent("no Grid pattern");
                var item = grid.GetItem(cell.Row, cell.Column);
                return item is null ? Evidence<IReadOnlyList<string>>.Absent($"no cell at {cell.Row},{cell.Column}") : TableReader.One(CellText(item));
            }
            case "GetCurrentColumnHeaders":
            case "GetCurrentRowHeaders":
            {
                if (e.GetCurrentPattern(UIA_PATTERN_ID.UIA_TablePatternId) is not IUIAutomationTablePattern t) return Evidence<IReadOnlyList<string>>.Absent("no Table pattern");
                var headers = route.Member == "GetCurrentColumnHeaders" ? t.GetCurrentColumnHeaders() : t.GetCurrentRowHeaders();
                var items = Items(headers);
                return items.Count == 0 ? Evidence<IReadOnlyList<string>>.Absent("no headers") : TableReader.All(items.Select(CellText));
            }
            case "GetCurrentSelection":
            {
                if (e.GetCurrentPattern(UIA_PATTERN_ID.UIA_SelectionPatternId) is not IUIAutomationSelectionPattern s) return Evidence<IReadOnlyList<string>>.Absent("no Selection pattern");
                var id = TableThenProperties[route.Then ?? "GridItemRow"];
                var rows = new SortedSet<int>();
                foreach (var item in Items(s.GetCurrentSelection()))
                {
                    var v = item.GetCurrentPropertyValue(id);
                    try
                    {
                        var r = UiaProperties.Render(route.Then ?? "GridItemRow", ref v);
                        if (!r.IsKnown || !int.TryParse(r.Value, out var n)) return Evidence<IReadOnlyList<string>>.Unknown($"a selected item has no {route.Then}");
                        rows.Add(n);
                    }
                    finally { v.Dispose(); }
                }
                return Evidence<IReadOnlyList<string>>.Known(rows.Select(n => PropertyFormat.Integer(n)).ToArray());
            }
            default:
                return Evidence<IReadOnlyList<string>>.Unknown($"{route.Member} not handled");
        }
    }

    private static List<IUIAutomationElement> Items(IUIAutomationElementArray? array)
    {
        var list = new List<IUIAutomationElement>();
        if (array is null) return list;
        var n = array.get_Length();
        for (var i = 0; i < n; i++) list.Add(array.GetElement(i));
        return list;
    }

    private static Evidence<string> Current(IUIAutomationElement e, UIA_PROPERTY_ID id, string name)
    {
        var v = e.GetCurrentPropertyValue(id);
        try { return UiaProperties.Render(name, ref v); }
        finally { v.Dispose(); }
    }

    /// <summary>The spec's cell text: its value, else its name, else its first named child's.</summary>
    private Evidence<string> CellText(IUIAutomationElement cell) =>
        TableReader.CellTextAsync(
            () => new(Current(cell, UIA_PROPERTY_ID.UIA_ValueValuePropertyId, "ValueValue")),
            () => new(Current(cell, UIA_PROPERTY_ID.UIA_NamePropertyId, "Name")),
            () =>
            {
                var k = _walker.GetFirstChildElement(cell);
                for (var i = 0; k is not null && i < 8; i++, k = _walker.GetNextSiblingElement(k))
                {
                    var n = Current(k, UIA_PROPERTY_ID.UIA_NamePropertyId, "Name");
                    if (!n.IsKnown || !string.IsNullOrEmpty(n.Value)) return new(n);
                }
                return new(Evidence<string>.Absent("no named child"));
            }).AsTask().GetAwaiter().GetResult();
}
