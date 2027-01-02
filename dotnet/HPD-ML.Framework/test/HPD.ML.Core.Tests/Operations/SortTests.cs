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
    [InlineData(100_000, 150, 1L << 22)]    // many runs
    [InlineData(100_000, 150, 9L << 18)]     // more runs than one merge takes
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

    // One column of each shape that a key is made from in its own way: few and many different values, the whole range of
    // a type, every kind of float, texts that are short, long, begin alike or hold a zero, and 128-bit numbers.
    private static ColumnData Random_(string kind, int rows, Random random)
    {
        T?[] Some<T>(Func<T> make) where T : struct => [.. Enumerable.Range(0, rows).Select(_ => random.Next(12) == 0 ? (T?)null : make())];
        T[] All<T>(Func<T> make) => [.. Enumerable.Range(0, rows).Select(_ => make())];
        string Word(int letters) => new([.. Enumerable.Range(0, random.Next(letters)).Select(_ => (char)('a' + random.Next(3)))]);
        double Real() => random.Next(12) switch
        {
            0 => double.NaN, 1 => -0.0, 2 => 0.0, 3 => double.PositiveInfinity, 4 => double.NegativeInfinity, 5 => double.Epsilon,
            6 => -double.Epsilon, 7 => -double.NaN, _ => random.Next(-3, 3) * random.NextDouble()
        };
        decimal Wide() => random.Next(-4, 4) * (random.Next(3) == 0 ? 0.25m : 1_000_000_000_000_000_000_000m);
        return kind switch
        {
            "bool" => ColumnData.FromArray(Some(() => random.Next(2) == 0)),
            "sbyte" => ColumnData.FromArray(Some(() => (sbyte)random.Next(-128, 128))),
            "few" => ColumnData.FromArray(All(() => (long)random.Next(-3, 3))),
            "long" => ColumnData.FromArray(Some(() => random.Next(5) switch { 0 => long.MinValue, 1 => long.MaxValue, _ => random.NextInt64(-5, 5) << random.Next(60) })),
            "ulong" => ColumnData.FromArray(Some(() => random.Next(4) == 0 ? ulong.MaxValue : (ulong)random.Next(3) << random.Next(62))),
            "half" => ColumnData.FromArray(Some(() => (Half)Real())),
            "float" => ColumnData.FromArray(Some(() => (float)Real())),
            "double" => ColumnData.FromArray(Some(Real)),
            "decimal" => ColumnData.FromArray(Enumerable.Range(0, rows).Select(_ => random.Next(9) == 0 ? null : (object?)Wide()).ToArray(), DataType.Decimal(38, 2)),
            "uuid" => ColumnData.FromArray(Some(() => random.Next(3) == 0 ? random.Next(2) == 0 ? Guid.Empty : Guid.AllBitsSet : new Guid(random.Next(3), 0, (short)random.Next(2), 0, 0, 0, 0, 0, 0, 0, (byte)random.Next(3)))),
            "word" => ColumnData.FromArray(All(() => random.Next(10) == 0 ? null : Word(4))),
            "prefixed" => ColumnData.FromArray(All(() => "https://example.org/items/" + Word(6))),
            "long text" => ColumnData.FromArray(All(() => random.Next(10) == 0 ? null : new string('x', random.Next(3) * 40) + Word(5))),
            "zeros" => ColumnData.FromArray(All(() => Word(3) + (random.Next(3) == 0 ? "\0" : "") + Word(2))),
            "absent" => ColumnData.FromArray(new long?[rows]),
            _ => throw new ArgumentException(kind)
        };
    }

    [Theory]
    [InlineData("bool,sbyte,few")]
    [InlineData("long,double")]
    [InlineData("ulong,float,half")]
    [InlineData("decimal,uuid")]
    [InlineData("uuid,few,decimal")]
    [InlineData("double")]
    [InlineData("word,double,few")]
    [InlineData("few,word,long")]
    [InlineData("prefixed,few")]
    [InlineData("long text,double")]
    [InlineData("zeros,few")]
    [InlineData("absent,long,absent,word")]
    [InlineData("long,long,long,long,long,few")]    // a key longer than the words
    public void Every_kind_of_key_sorts_as_its_bytes_do_whatever_the_batches_and_memory(string kinds)
    {
        var random = new Random(11);
        var names = kinds.Split(',').Select((kind, i) => (Kind: kind, Name: $"k{i}", Descending: random.Next(2) == 0)).ToList();
        const int rows = 60_000;
        var columns = names.Select(n => Random_(n.Kind, rows, random)).ToList();
        var schema = new DataSchema([.. names.Select((n, i) => new DataField(n.Name, columns[i].Type)),
            new DataField("place", DataType.Int32)]);
        var keys = Keys.SortKeys([.. names.Select((n, i) => (columns[i], n.Descending))]);
        var bytes = Enumerable.Range(0, rows).Select(r => keys.Text()[r].ToArray()).ToArray();
        var expected = Enumerable.Range(0, rows).ToList();
        expected.Sort((x, y) => bytes[x].AsSpan().SequenceCompareTo(bytes[y]) is var order and not 0 ? order : x - y);
        var all = new ColumnBatch(schema, [.. columns, ColumnData.FromArray(Enumerable.Range(0, rows).ToArray())]);
        var by = names.Select(n => new SortColumn(n.Name, n.Descending)).ToArray();

        foreach (var (batchRows, budget) in new[] { (rows, 1L << 30), (1_000, 1L << 30), (137, 1L << 23), (4_096, 1L << 22) })
        {
            var batches = Enumerable.Range(0, (rows + batchRows - 1) / batchRows)
                .Select(b => all.Slice(b * batchRows, Math.Min(batchRows, rows - b * batchRows)));
            var data = Table.From(schema, batches, batchRows);

            foreach (int wanted in new[] { 1, 100, 25_000, rows })
            {
                var pool = new BatchPool(budget, fillReturned: true);
                var sorted = wanted == rows ? data.Sort(by) : data.Top(wanted, by);

                var (places, _) = Read(sorted, pool);

                Assert.Equal(expected.Take(wanted), places);
            }
        }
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
