namespace HPD.ML.Core;

using System.Globalization;
using HPD.ML.Abstractions;

/// <summary>
/// The rules for a label that means yes or no, the same for every learner and metric. It is true or false, or 1 or 0.
/// Any other value is refused, because guessing what it means gives a wrong model and no error: is -1 no, or missing?
/// </summary>
internal static class YesNo
{
    /// <summary>Reads a column as yes or no, or throws an error that names the row.</summary>
    public static bool[] Read(ColumnBatch batch, string column)
    {
        var data = batch[column];
        var values = new bool[batch.Rows];
        var there = data.Validity;
        if (data.Type.Kind == DataKind.Bool)
        {
            var flags = data.Column<bool>().Values;
            for (int row = 0; row < values.Length; row++)
                values[row] = there[row] ? flags[row] : throw Wrong(batch.Sources[row].Row, column, null);
        }
        else if (data.Type.IsNumber)
        {
            var numbers = batch.ReadDoubles(column, MissingNumbers.NaN);
            for (int row = 0; row < values.Length; row++)
                values[row] = there[row] && numbers[row] is 0 or 1 ? numbers[row] == 1
                    : throw Wrong(batch.Sources[row].Row, column, data.GetValue(row));
        }
        else if (values.Length > 0)
            throw Wrong(batch.Sources[0].Row, column, data.GetValue(0));
        return values;
    }

    public static InvalidOperationException Wrong(long rowNumber, string column, object? value)
    {
        string shown = value switch
        {
            null => "missing",
            string text => $"the text '{text}'",
            IFormattable number => number.ToString(null, CultureInfo.InvariantCulture),
            _ => $"a {value.GetType().Name}"
        };
        string advice = value switch
        {
            null => "Drop such rows first.",
            string => "Use ValueToKey to turn the text into 1 and 0.",
            _ => "Convert the column or drop such rows first. For more than two classes, use a learner of several classes."
        };
        return new($"Row {rowNumber} of '{column}' is {shown}, but yes or no is true or false, or 1 or 0. {advice}");
    }

    /// <summary>Refuses training rows that are all yes or all no.</summary>
    public static void CheckBothKinds(ReadOnlySpan<bool> labels, string column)
    {
        if (labels.Length > 0 && !labels.ContainsAnyExcept(labels[0]))
            throw OnlyOneKind(labels[0], column);
    }

    public static InvalidOperationException OnlyOneKind(bool yes, string column) => new(
        $"Every row of the label '{column}' is {(yes ? "yes" : "no")}. There must be rows of both kinds to learn what tells them apart.");
}
