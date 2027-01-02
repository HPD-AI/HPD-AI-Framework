using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

namespace HPD.ML.Core.Tests;

public class TableTests
{
    [Fact]
    public void RowCount_IsKnown()
        => Assert.Equal(3L, TestHelpers.CreateSimpleHandle(3).RowCount);

    [Fact]
    public void ATableOfATable_SharesItsMemory()
    {
        var pool = new BatchPool(1 << 20);
        var table = Table.From(("V", ColumnData.From<int>([1, 2, 3], pool: pool)));
        long used = pool.Used;

        var copy = table.ToTable();

        Assert.Equal(used, pool.Used);
        Assert.Equal([1, 2, 3], copy.Values<int>("V"));
    }

    [Fact]
    public async Task Read_IteratesAllRows_AndIsCancelled()
    {
        var handle = TestHelpers.CreateSimpleHandle(100);
        await using var reader = handle.Read(new());
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () => await reader.NextAsync(cancelled.Token));

        int count = 0;
        while (await reader.NextAsync() is { } batch)
            using (batch)
                count += batch.Rows;
        Assert.Equal(100, count);
    }

    [Fact]
    public void AColumn_IsATensor_AndASliceStaysWithinIt()
    {
        var table = Table.From(("Values", new[] { 1f, 2f, 3f, 4f, 5f }));
        var batch = table.Batches[0];
        using var slice = batch.Slice(1, 3);

        Assert.Equal(3, slice.Column<float>("Values").Tensor.FlattenedLength);
        Assert.Throws<ArgumentOutOfRangeException>(() => batch.Slice(3, 10));
        Assert.Throws<KeyNotFoundException>(() => batch["Bogus"]);
    }

    [Fact]
    public void From_InfersSchemaFromArrayTypes()
    {
        var table = Table.From(
            ("Age", new[] { 25, 30 }),
            ("Name", new[] { "Alice", "Bob" }));

        Assert.Equal(DataType.Int32, table.Schema["Age"].Type);
        Assert.Equal(DataType.Text, table.Schema["Name"].Type);
    }

    [Fact]
    public void From_RoundTrips()
    {
        var table = Table.From(("Id", new[] { 1, 2, 3 }), ("Score", new[] { 10f, 20f, 30f }));

        Assert.Equal([1, 2, 3], table.Values<int>("Id"));
        Assert.Equal([10f, 20f, 30f], table.Values<float>("Score"));
    }

    [Fact]
    public void From_ArraysOfDifferentLengths_Throws()
        => Assert.Throws<ArgumentException>(() => Table.From(("A", new[] { 1 }), ("B", new[] { 1, 2 })));

    [Fact]
    public void Rows_GiveEachRow_ByItsNames()
    {
        var table = Table.From(("Id", new[] { 10, 20 }), ("Score", new[] { 1.1f, 2.2f }));
        ColumnName<int> id = "Id";
        ColumnName<float> score = "Score";

        var rows = table.Rows().GetEnumerator();
        bool before = false;
        try { rows.Current.Get(id); }
        catch (InvalidOperationException) { before = true; }
        Assert.True(before, "There is no row before the first MoveNext.");
        Assert.True(rows.MoveNext());
        Assert.Equal((10, 1.1f), (rows.Current.Get(id), rows.Current.Get(score)));
        Assert.True(rows.Current.TryGet(id, out int first));
        Assert.Equal(10, first);
        Assert.True(rows.MoveNext());
        Assert.Equal((20, 2.2f), (rows.Current.Get(id), rows.Current.Get(score)));
        Assert.False(rows.MoveNext());
        rows.Dispose();

        Assert.Throws<KeyNotFoundException>(() =>
        {
            foreach (var row in table.Rows())
                row.IsMissing("Bogus");
        });
        Assert.False(TestHelpers.CreateSimpleHandle(0).Rows().GetEnumerator().MoveNext());
    }

    // ── Shuffled ──

    private static List<int> Shuffled(IDataHandle data, int seed)
    {
        var table = data.ToTable(new() { Order = Order.FullShuffle(seed) });
        return table.Values<int>("Id");
    }

    [Fact]
    public void Shuffled_IsDeterministicBySeed_AndHasEveryRowOnce()
    {
        var source = TestHelpers.CreateSimpleHandle(100);

        Assert.Equal(Shuffled(source, 42), Shuffled(source, 42));
        Assert.NotEqual(Shuffled(source, 42), Shuffled(source, 99));
        Assert.Equal(Enumerable.Range(0, 100), Shuffled(source, 42).Order());
    }

    // ── Where ──

    [Fact]
    public void Where_GivesTheMatchingRows_AndDoesNotKnowTheCount()
    {
        var handle = TestHelpers.CreateSimpleHandle(5);
        ColumnName<int> id = "Id";

        Assert.Null(handle.Where(_ => true).RowCount);
        Assert.Equal([3, 4], handle.Where(row => row.Get(id) > 2).Values<int>("Id"));
        Assert.Equal([3, 4], handle.Where(id > 2).Values<int>("Id"));
        Assert.Equal(3L, handle.Where(row => row.Get(id) < 3).ToTable().RowCount);
        Assert.Empty(handle.Where(_ => false).Values<int>("Id"));
        Assert.Equal(5, handle.Where(_ => true).Values<int>("Id").Count);
    }

    // ── Concat ──

    [Fact]
    public void Concat_HasTheRowsOfBothInOrder()
    {
        var concat = Table.From(("Id", new[] { 1, 2 })).Concat(Table.From(("Id", new[] { 3, 4, 5 })));

        Assert.Equal(5L, concat.RowCount);
        Assert.Equal([1, 2, 3, 4, 5], concat.Values<int>("Id"));
        Assert.Equal(5L, concat.ToTable().RowCount);
        // Joined sources in blocks are shuffled as their blocks; one with a stream in it is a stream.
        Assert.Equal([1, 2, 3, 4, 5], concat.ToTable(new() { Order = Order.Shuffled(1, window: 5) }).Values<int>("Id").Order());
        Assert.NotEqual([1, 2, 3, 4, 5], concat.ToTable(new() { Order = Order.FullShuffle(1) }).Values<int>("Id"));
        var stream = concat.Concat(new Watched(Table.From(("Id", new[] { 6 })), _ => { }));
        Assert.Contains("ToTable", Assert.Throws<InvalidOperationException>(
            () => stream.Read(new() { Order = Order.Shuffled(1) })).Message);
    }

    [Fact]
    public void Concat_OfOtherColumns_OrNone_Throws()
    {
        var ids = Table.From(("Id", new[] { 1 }));

        Assert.Throws<InvalidOperationException>(() => ids.Concat(Table.From(("Name", new[] { "x" }))));
        Assert.Throws<ArgumentException>(() => new ConcatNode());
    }

    // ── A view ──

    [Fact]
    public void AView_OfATable_GivesItsRows_AndThePoolIsOnlyUsedForThePass()
    {
        var pool = new BatchPool(1 << 24, fillReturned: true);
        var table = Table.From(("Id", ColumnData.From<int>([.. Enumerable.Range(0, 10_000)], pool: pool)));
        var view = new TableView(table, [9_999, 0, 5_000]);

        var copy = view.ToTable(new() { Pool = pool });
        Assert.Equal([9_999, 0, 5_000], copy.Values<int>("Id"));
        Assert.Equal(0, pool.Used);
    }
}
