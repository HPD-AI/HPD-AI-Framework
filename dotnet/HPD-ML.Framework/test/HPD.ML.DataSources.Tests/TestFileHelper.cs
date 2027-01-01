namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

/// <summary>
/// Helpers for creating temporary test files and collecting data from handles.
/// </summary>
internal static class TestFileHelper
{
    /// <summary>Write content to a temp file and return the path. Caller should delete.</summary>
    public static string WriteTempFile(string content, string extension = ".csv")
    {
        var path = Path.Combine(Path.GetTempPath(), $"hpdml_test_{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, content);
        return path;
    }

    public static List<int> CollectIntColumn(IDataHandle handle, string column) => handle.Values<int>(column);
    public static List<double> CollectDoubleColumn(IDataHandle handle, string column) => handle.Values<double>(column);
    public static List<string> CollectStringColumn(IDataHandle handle, string column) => handle.Values<string>(column);

    public static int CountRows(IDataHandle handle) => handle.AllRows().Count;
}
