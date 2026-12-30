using System.Globalization;

namespace HPD.Agent.ToolHarness.Computer.Vocabulary;

/// <summary>
/// How a spreadsheet names its cells (spec <c>tables.cell_names</c>): column letters and a row number from 1, <c>A12</c>. A table
/// is one when its cells call themselves so; every other table's cells are counted, from 0.
/// </summary>
internal static class CellNames
{
    public static string Of(TableCellAddress at) => Column(at.Column) + (at.Row + 1).ToString(CultureInfo.InvariantCulture);

    public static string Column(int column)
    {
        var letters = "";
        for (var c = column + 1; c > 0; c = (c - 1) / 26) letters = (char)('A' + (c - 1) % 26) + letters;
        return letters;
    }

    public static bool TryParse(string? name, out TableCellAddress at)
    {
        at = default;
        var s = Plain(name);
        var letters = s.TakeWhile(char.IsAsciiLetter).Count();
        if (letters is 0 or > 3 || s.Length - letters is 0 or > 7 || !int.TryParse(s.AsSpan(letters), NumberStyles.None, CultureInfo.InvariantCulture, out var row) || row < 1) return false;
        at = new(row - 1, s[..letters].Aggregate(0, (n, c) => n * 26 + (char.ToUpperInvariant(c) - 'A' + 1)) - 1);
        return true;
    }

    /// <summary>A cell as a request says it: its name, or in a table without names <c>row,column</c> counted from 0.</summary>
    public static bool TryParsePlace(string? said, out TableCellAddress at, out bool byName)
    {
        if (byName = TryParse(said, out at)) return true;
        var parts = (said ?? "").Split(',', StringSplitOptions.TrimEntries);
        if (parts is not [var r, var c] || !int.TryParse(r, NumberStyles.None, CultureInfo.InvariantCulture, out var row) || !int.TryParse(c, NumberStyles.None, CultureInfo.InvariantCulture, out var column)) return false;
        at = new(row, column);
        return true;
    }

    /// <summary>The cell as a request to this table says it.</summary>
    public static string Say(TableCellAddress at, bool named) => named ? Of(at) : string.Create(CultureInfo.InvariantCulture, $"{at.Row},{at.Column}");

    /// <summary>Whether the cell at this place calls itself by its spreadsheet name.</summary>
    public static bool Holds(ObservedNode cell, TableCellAddress at)
    {
        ArgumentNullException.ThrowIfNull(cell);
        return cell.Name.IsKnown && TryParse(cell.Name.Value, out var said) && said == at;
    }

    // Some apps write "A" 12, with the quotes; a formula may fix a cell with $.
    private static string Plain(string? name) => string.Concat((name ?? "").Where(c => c is not ('"' or ' ' or '$')));
}
