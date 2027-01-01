using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

namespace HPD.ML.Core.Tests;

/// <summary>
/// Shared helpers for DataHandle tests.
/// </summary>
internal static class TestHelpers
{
    public static Table CreateSimpleHandle(int rowCount = 5)
    {
        var ids = Enumerable.Range(0, rowCount).ToArray();
        var values = Enumerable.Range(0, rowCount).Select(i => (float)i * 10).ToArray();
        return Table.From(
            ("Id", ids),
            ("Value", values));
    }

    public static Table CreateThreeColumnHandle(int rowCount = 5)
    {
        var a = Enumerable.Range(0, rowCount).ToArray();
        var b = Enumerable.Range(0, rowCount).Select(i => (float)i).ToArray();
        var c = Enumerable.Range(0, rowCount).Select(i => (double)i * 100).ToArray();
        return Table.From(("A", a), ("B", b), ("C", c));
    }

    public static List<int> CollectIntColumn(IDataHandle handle, string columnName) => handle.Values<int>(columnName);

    public static List<float> CollectFloatColumn(IDataHandle handle, string columnName) => handle.Values<float>(columnName);
}
