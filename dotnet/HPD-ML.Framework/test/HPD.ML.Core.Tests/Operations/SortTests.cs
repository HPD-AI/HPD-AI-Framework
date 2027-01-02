namespace HPD.ML.Core.Tests.Operations;

using HPD.ML.Abstractions;

public class SortTests
{
    private sealed record Row(long? Group, double? Score, string? Name, int Place);

    private static (List<Row> Rows, IDataHandle Data) Make(int count, int seed, int wide = 0)
    {
        var random = new Random(seed);
        var rows = Enumerable.Range(0, count).Select(i => new Row(
            random.Next(20) == 0 ? null : random.Next(-5, 5),
            random.Next(15) switch { 0 => null, 1 => double.NaN, 2 => -0.0, 3 => 0.0, _ => random.Next(-40, 40) / 4.0 },
            random.Next(25) == 0 ? null : new string('a', random.Next(4)) + (char)('a' + random.Next(3)) + new string('.', wide),
            i)).ToList();
        return (rows, Table.From(
            ("group", rows.Select(r => r.Group).ToArray()), ("score", rows.Select(r => r.Score).ToArray()),
            ("name", rows.Select(r => r.Name).ToArray()), ("place", rows.Select(r => r.Place).ToArray())));
    }

    // Numbers, then NaN, then missing, in both directions; equal rows as they were.
    private static List<Row> Expected(List<Row> rows) => rows
        .OrderBy(r => r.Group is null).ThenByDescending(r => r.Group)
        .ThenBy(r => r.Score is null ? 2 : double.IsNaN(r.Score.Value) ? 1 : 0).ThenBy(r => r.Score is { } s && !double.IsNaN(s) ? s + 0.0 : 0)
        .ThenBy(r => r.Name is null).ThenBy(r => r.Name, StringComparer.Ordinal)
        .ToList();

    private static readonly SortColumn[] By = [SortColumn.Desc("group"), "score", "name"];

    private static (List<int> Places, List<int> Blocks) Read(IDataHandle data, BatchPool pool)
    {
        // The sort itself works within the pool; what reads it afterwards reads blocks ahead, which this does not measure.
        ((SortNode)data).PreparedAsync(pool, default).AsTask().GetAwaiter().GetResult();
        var places = new List<int>();
        var blocks = new List<int>();
        foreach (var batch in data.Batches())
            using (batch)
            {
                blocks.Add(batch.Rows);
                var at = batch["place"];
                for (int row = 0; row < batch.Rows; row++)
                {
                    places.Add((int)at.GetValue(row)!);
                    Assert.Equal(places[^1], batch.Sources[row].Row);
                }
            }
        return (places, blocks);
    }

    [Theory]
    [InlineData(1, 0, 1L << 30)]
    [InlineData(5_000, 0, 1L << 30)]
    [InlineData(100_000, 0, 1L << 30)]
    [InlineData(100_000, 0, 1L << 22)]      // a few runs
    [InlineData(100_000, 150, 1L << 22)]    // many runs, merged in two passes
    public void Rows_come_sorted_and_equal_ones_keep_their_order_whatever_the_memory(int count, int wide, long budget)
    {
        var (rows, data) = Make(count, 3, wide);
        var pool = new BatchPool(budget, fillReturned: true);

        var (places, blocks) = Read(data.Sort(By), pool);

        Assert.Equal(Expected(rows).Select(r => r.Place), places);
        Assert.All(blocks.SkipLast(1), size => Assert.Equal(4096, size));
    }

    [Theory]
    [InlineData(0, 1L << 30)]
    [InlineData(1, 1L << 30)]
    [InlineData(10, 1L << 22)]
    [InlineData(5_000, 1L << 30)]
    [InlineData(60_000, 1L << 22)]          // the wanted rows do not fit either
    [InlineData(200_000, 1L << 22)]
    public void The_first_rows_of_the_order_are_the_start_of_the_sort(int wanted, long budget)
    {
        var (rows, data) = Make(100_000, 4, 40);
        var pool = new BatchPool(budget, fillReturned: true);

        var (places, _) = Read(data.Top(wanted, By), pool);

        Assert.Equal(Expected(rows).Take(wanted).Select(r => r.Place), places);
        Assert.Equal(Math.Min(wanted, 100_000), data.Top(wanted, By).RowCount ?? Math.Min(wanted, 100_000));
    }

    [Fact]
    public void No_rows_and_categories_sort_too()
    {
        var empty = Table.From(("k", Array.Empty<int>()));
        Assert.Equal(0, empty.Sort("k").ToTable().RowCount);
        var categories = new CategoryMap("b", "a");
        var table = Table.From(("k", ColumnData.FromArray(new[] { "b", "a", "b" }, DataType.Categorical(categories))));
        var sorted = table.Sort("k").ToTable().Batches[0]["k"];
        Assert.Equal(["a", "b", "b"], Enumerable.Range(0, 3).Select(i => (string)sorted.GetValue(i)!.ToString()!));
    }

    [Fact]
    public void What_has_no_order_or_no_column_is_an_error_when_the_sort_is_made()
    {
        var table = Table.From(("v", ColumnData.FromArray(new[] { new float[] { 1 } }, DataType.Vector(DataType.Float32, 1))));
        Assert.Throws<InvalidOperationException>(() => table.Sort("v"));
        Assert.ThrowsAny<Exception>(() => table.Sort("nobody"));
        Assert.Throws<ArgumentException>(() => table.Sort());
        Assert.Throws<ArgumentOutOfRangeException>(() => table.Top(-1, "v"));
    }
}
