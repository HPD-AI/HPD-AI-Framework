namespace HPD.ML.Transforms.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

internal static class TestHelper
{
    /// <summary>A table of these arrays.</summary>
    public static Table Data(params (string Name, Array Values)[] columns) => Table.From(columns);

    /// <summary>Collect all values from a number column, NaN for missing ones.</summary>
    public static List<float> CollectFloat(IDataHandle handle, string col)
        => [.. handle.ReadSingles(col, MissingNumbers.NaN)];

    /// <summary>Collect all values from a whole number column.</summary>
    public static List<int> CollectInt(IDataHandle handle, string col)
        => [.. handle.ReadValues(col).Select(v => Convert.ToInt32(v))];

    /// <summary>Collect all values from a text column.</summary>
    public static List<string?> CollectString(IDataHandle handle, string col) => [.. handle.ReadTexts(col)];

    /// <summary>Collect all values of a column, null for missing ones.</summary>
    public static List<object?> CollectObject(IDataHandle handle, string col) => [.. handle.ReadValues(col)];

    /// <summary>Collect all values from a bool column.</summary>
    public static List<bool> CollectBool(IDataHandle handle, string col) => [.. handle.ReadYesNo(col)];

    /// <summary>Collect float[] vector column values.</summary>
    public static List<float[]> CollectFloatArray(IDataHandle handle, string col)
        => [.. handle.ReadValues(col).Select(v => (float[])v!)];

    /// <summary>Count rows in a data handle.</summary>
    public static int CountRows(IDataHandle handle)
    {
        int count = 0;
        foreach (var batch in handle.Batches())
            using (batch)
                count += batch.Rows;
        return count;
    }
}
