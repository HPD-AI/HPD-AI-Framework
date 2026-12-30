using FluentAssertions;
using HPD.Base;
using HPD.Base.Sqlite;
using Microsoft.Data.Sqlite;
using System.Text.Json;

namespace HPD.Base.Sqlite.Tests.Storage;

public sealed class SqliteFileLifecycleTests
{
    [Fact]
    public async Task FileBackedStoreReleasesDatabaseFilesAfterOperation()
    {
        var path = Path.Combine(Path.GetTempPath(), "hpd-base-sqlite-lifecycle-" + Guid.NewGuid().ToString("N") + ".db");
        var store = SqliteTestFactory.Create(new HPDBaseSqliteOptions { DataSource = path, EnableWal = false });
        var create = await store.CreateAsync(Collection(), new RecordCreateRequest { RequestedId = RecordId.Create("one"), Payload = Payload() }, Operation(BaseOperationKind.Create));
        create.Status.Should().Be(OperationStatus.Created);

        TestFiles.Delete(path);
        File.Exists(path).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)] // each read fails: the schema was never applied
    [InlineData(true)] // reads are cancelled at any point
    public async Task ReadsThatDoNotComplete_LeaveNoConnectionOpen(bool cancelled)
    {
        var path = Path.Combine(Path.GetTempPath(), "hpd-base-sqlite-lifecycle-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            var incomplete = 0;
            await using (var store = SqliteTestFactory.Create(new HPDBaseSqliteOptions { DataSource = path }, initializeSchema: cancelled))
            {
                if (cancelled) // so that a read that completes succeeds, and only the others are counted
                    (await store.CreateAsync(Collection(), new RecordCreateRequest { RequestedId = RecordId.Create("one"), Payload = Payload() }, Operation(BaseOperationKind.Create)))
                        .Status.Should().Be(OperationStatus.Created);
                for (var index = 0; index < 300; index++)
                {
                    using var stop = new CancellationTokenSource();
                    var cancel = cancelled ? Task.Run(() => { Thread.SpinWait(index * 100); stop.Cancel(); }) : Task.CompletedTask;
                    try
                    {
                        if (!(await store.GetAsync(Collection(), RecordId.Create("one"), Operation(BaseOperationKind.Get), stop.Token)).IsSuccess())
                            incomplete++;
                    }
                    catch (Exception exception) when (exception is OperationCanceledException or InvalidOperationException)
                    {
                        incomplete++;
                    }
                    await cancel;
                }
            }
            incomplete.Should().BePositive();

            // SQLite removes the write-ahead log when the last connection to the file closes.
            using (var pool = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path }.ToString()))
            {
                pool.Open();
                using var read = pool.CreateCommand();
                read.CommandText = "PRAGMA user_version;";
                read.ExecuteScalar();
            }
            SqliteConnection.ClearAllPools();
            File.Exists(path + "-wal").Should().BeFalse("every connection to the database is closed");
        }
        finally
        {
            foreach (var candidate in new[] { path, path + "-wal", path + "-shm" })
                try { TestFiles.Delete(candidate); }
                catch (IOException) { } // held by a connection that was left open; the assertion says so
        }
    }

    private static CollectionDefinition Collection() => new() { Id = "items", Name = "items", Kind = BaseCollectionKinds.Document, SchemaMode = SchemaMode.Loose, UnknownFields = UnknownFieldPolicy.Preserve };
    private static OperationContext Operation(BaseOperationKind kind) => new() { Operation = kind, CollectionId = "items", Now = DateTimeOffset.UnixEpoch };
    private static RecordPayload Payload()
    {
        using var document = JsonDocument.Parse("""{"title":"life"}""");
        return new RecordPayload { Kind = RecordPayloadKind.Json, Json = document.RootElement.Clone() };
    }
}
