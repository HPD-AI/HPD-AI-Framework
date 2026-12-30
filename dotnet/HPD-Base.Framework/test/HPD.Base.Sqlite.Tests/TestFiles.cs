using Microsoft.Data.Sqlite;

namespace HPD.Base.Sqlite.Tests;

internal static class TestFiles
{
    /// <summary>Deletes a test's database file. Windows refuses while a pooled connection still has it open.</summary>
    public static void Delete(string path)
    {
        SqliteConnection.ClearAllPools();
        File.Delete(path);
    }
}
