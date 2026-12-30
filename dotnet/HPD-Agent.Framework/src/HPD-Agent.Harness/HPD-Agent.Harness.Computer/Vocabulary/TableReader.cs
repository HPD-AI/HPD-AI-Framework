using HPD.Agent.ToolHarness.Computer.Vocabulary.Native;

namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// Runs a table operation through the generated per-OS steps (<c>tables.operations</c>): the first step that
/// answers wins; an unreadable step makes the result Unknown unless a later one answers; an operation the OS
/// does not expose is Absent. Backends supply only "run this one step".
/// </summary>
internal static class TableReader
{
    public static async ValueTask<Evidence<IReadOnlyList<string>>> RunAsync(
        AccessibilityPlatform platform,
        TableOperation operation,
        TableCellAddress cell,
        Func<TableRoute, ValueTask<Evidence<IReadOnlyList<string>>>> step)
    {
        ArgumentNullException.ThrowIfNull(step);
        var token = TableOperationInfo.Token(operation);
        if (TableOperationInfo.Returns(operation) == TableResult.Text && (cell.Row < 0 || cell.Column < 0))
            return Evidence<IReadOnlyList<string>>.Absent($"{token}: row and column are 0-based");
        var routes = NativeTableRoutes.For(platform, operation).ToList();
        if (routes.Count == 0) return Evidence<IReadOnlyList<string>>.Absent($"{token} is not exposed on {platform}");
        string? unknown = null, absent = null;
        foreach (var route in routes)
        {
            var e = await step(route).ConfigureAwait(false);
            if (e.IsKnown) return e;
            if (e.IsUnknown) unknown ??= e.Reason ?? "unreadable";
            else absent ??= e.Reason;
        }
        return unknown is not null ? Evidence<IReadOnlyList<string>>.Unknown(unknown) : Evidence<IReadOnlyList<string>>.Absent($"{token}: {absent ?? "no step answered"}");
    }

    /// <summary>
    /// A cell's text (spec: its value, else its name, else its first named child's). Each argument is read only
    /// when the earlier ones gave nothing; Unknown when one that could have answered was unreadable.
    /// </summary>
    public static async ValueTask<Evidence<string>> CellTextAsync(params Func<ValueTask<Evidence<string>>>[] candidates)
    {
        string? unknown = null;
        var emptyValue = false;
        for (var i = 0; i < candidates.Length; i++)
        {
            var e = await candidates[i]().ConfigureAwait(false);
            if (i == 0) emptyValue = e.IsKnown && string.IsNullOrEmpty(e.Value);
            if (i == 1 && emptyValue && e.IsKnown && IsAddress(e.Value)) return Evidence<string>.Known("");
            if (e.IsKnown && !string.IsNullOrEmpty(e.Value)) return e;
            if (e.IsUnknown) unknown ??= e.Reason;
        }
        return unknown is not null ? Evidence<string>.Unknown(unknown) : Evidence<string>.Known("");
    }

    /// <summary>A spreadsheet address such as <c>E14</c>: where a cell is, not what it holds.</summary>
    internal static bool IsAddress(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var letters = name.TakeWhile(char.IsAsciiLetterUpper).Count();
        return letters is > 0 and <= 3 && name.Length > letters && name[letters] != '0' && name.AsSpan(letters).IndexOfAnyExceptInRange('0', '9') < 0;
    }

    /// <summary>One text, as the one-item list a <see cref="TableResult.Text"/> operation returns.</summary>
    public static Evidence<IReadOnlyList<string>> One(Evidence<string> text) =>
        text.IsKnown ? Evidence<IReadOnlyList<string>>.Known([text.Value!])
        : text.IsAbsent ? Evidence<IReadOnlyList<string>>.Absent(text.Reason) : Evidence<IReadOnlyList<string>>.Unknown(text.Reason);

    /// <summary>All of the items, or Unknown/Absent from the first that is not known.</summary>
    public static Evidence<IReadOnlyList<string>> All(IEnumerable<Evidence<string>> items)
    {
        var list = new List<string>();
        foreach (var e in items)
        {
            if (!e.IsKnown) return e.IsAbsent ? Evidence<IReadOnlyList<string>>.Absent(e.Reason) : Evidence<IReadOnlyList<string>>.Unknown(e.Reason);
            list.Add(e.Value!);
        }
        return Evidence<IReadOnlyList<string>>.Known(list);
    }
}
