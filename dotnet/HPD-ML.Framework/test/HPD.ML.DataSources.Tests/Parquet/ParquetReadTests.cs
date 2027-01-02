namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

public class ParquetReadTests
{
    [Theory]
    [InlineData("flat_v1_snappy.parquet", "flat.json")]
    [InlineData("flat_v2_zstd.parquet", "flat.json")]
    [InlineData("flat_plain_gzip.parquet", "flat.json")]
    [InlineData("flat_v2_lz4.parquet", "flat.json")]
    [InlineData("encodings_v1.parquet", "flat.json")]
    [InlineData("encodings_v2.parquet", "flat.json")]
    [InlineData("fixed_delta.parquet", "flat.json")]
    [InlineData("fallback.parquet", "flat.json")]
    [InlineData("decimal_integers.parquet", "flat.json")]
    [InlineData("int96.parquet", "int96.json")]
    [InlineData("nested_v1_snappy.parquet", "nested.json")]
    [InlineData("nested_v2_zstd.parquet", "nested.json")]
    [InlineData("nested_plain_gzip.parquet", "nested.json")]
    [InlineData("nested_v2_lz4.parquet", "nested.json")]
    public void ReadsWhatPyarrowReads(string file, string expected)
    {
        var pool = new BatchPool(1L << 30, fillReturned: true);
        var data = Fixtures.Open(file);
        var values = Fixtures.Expected(expected);
        foreach (int rows in new[] { 1, 37, 4096 })
            Fixtures.Matches(data, values, new() { BatchRows = rows, Pool = pool });
        Assert.Equal(0, pool.Used);
    }

    [Fact]
    public void TypesAreThoseOfTheFile()
    {
        var schema = Fixtures.Open("flat_v1_snappy.parquet").Schema;
        Assert.Equal(DataType.Int8, schema["int8"].Type);
        Assert.Equal(DataType.UInt64, schema["uint64"].Type);
        Assert.Equal(DataType.Float16, schema["float16"].Type);
        Assert.Equal(DataType.Int32, schema["nothing"].Type);
        Assert.Equal(DataType.Date, schema["date"].Type);
        Assert.Equal(DataType.Time(TimeUnit.Millisecond), schema["time_ms"].Type);
        Assert.Equal(DataType.Time(TimeUnit.Nanosecond), schema["time_ns"].Type);
        Assert.Equal(DataType.Timestamp(TimeUnit.Millisecond), schema["ts_ms"].Type);
        Assert.Equal(DataType.Timestamp(TimeUnit.Microsecond, "UTC"), schema["ts_us_utc"].Type);
        Assert.Equal(DataType.Decimal(38, 10), schema["dec38"].Type);
        Assert.Equal(DataType.Text, schema["string"].Type);
        Assert.Equal(DataType.Bytes, schema["fixed"].Type);
        Assert.Equal(DataType.Uuid, schema["uuid"].Type);
        var nested = Fixtures.Open("nested_v1_snappy.parquet").Schema;
        Assert.Equal(DataType.List(DataType.List(DataType.Int32)), nested["list_list"].Type);
        Assert.Equal(DataType.Map(DataType.Text, DataType.Int32), nested["map"].Type);
        Assert.Equal(DataType.List(DataType.Float32), nested["vector"].Type);
    }

    [Fact]
    public void KeepsADictionaryWhileAChunkUsesOne()
    {
        var data = Fixtures.Open("flat_v1_snappy.parquet", new() { Columns = ["string"] });
        foreach (var batch in data.Batches(new() { BatchRows = 100 }))
            using (batch)
                Assert.True(batch["string"].Text().IsDictionary);
        // A chunk that falls back to plain pages part of the way has no one dictionary.
        foreach (var batch in Fixtures.Open("fallback.parquet", new() { Columns = ["unique"] }).Batches())
            using (batch)
                Assert.False(batch["unique"].Text().IsDictionary);
    }

    [Fact]
    public void ReadsADeclaredListAsAVector()
    {
        var options = new ParquetOptions { Columns = ["vector"], Vectors = new Dictionary<string, int> { ["vector"] = 4 } };
        var data = Fixtures.Open("nested_v2_zstd.parquet", options);
        Assert.Equal(DataType.Vector(DataType.Float32, 4), data.Schema["vector"].Type);
        Fixtures.Matches(data, Fixtures.Expected("nested.json"));

        var wrong = Fixtures.Open("nested_v2_zstd.parquet", options with { Vectors = new Dictionary<string, int> { ["vector"] = 3 } });
        var error = Assert.Throws<InvalidDataException>(() => wrong.ToTable());
        Assert.Contains("vectors of 3", error.Message);
        var text = Assert.Throws<NotSupportedException>(
            () => Fixtures.Open("nested_v2_zstd.parquet", new() { Vectors = new Dictionary<string, int> { ["list_string"] = 2 } }));
        Assert.Contains("list_string", text.Message);
    }

    [Fact]
    public void RefusesACodecThatIsNotReadByName()
    {
        var error = Assert.Throws<NotSupportedException>(() => Fixtures.Open("brotli.parquet").ToTable());
        Assert.Contains("Brotli", error.Message);
    }

    [Fact]
    public void ReadsTheChosenColumnsAndRowGroups()
    {
        var data = Fixtures.Open("flat_v1_snappy.parquet", new() { Columns = ["string", "id"], RowGroups = [2, 0] });
        Assert.Equal(["string", "id"], data.Schema.Fields.Select(f => f.Name));
        Assert.Equal(140, data.RowCount);
        long[] rows = [.. Enumerable.Range(200, 40).Concat(Enumerable.Range(0, 100))];
        Fixtures.Matches(data, Fixtures.Expected("flat.json"), rows: rows);
        Assert.Throws<KeyNotFoundException>(() => Fixtures.Open("flat_v1_snappy.parquet", new() { Columns = ["nope"] }));
        Assert.Throws<ArgumentOutOfRangeException>(() => Fixtures.Open("flat_v1_snappy.parquet", new() { RowGroups = [3] }));
    }

    public static TheoryData<int> Filtered => [.. Enumerable.Range(0, Conditions.Length)];

    private static readonly Expr<bool>[] Conditions =
    [
        new ColumnName<int>("x").Is(123),
        new ColumnName<int>("x").IsNot(123),
        new ColumnName<int>("x") < 100,
        new ColumnName<int>("x") <= 100,
        new ColumnName<int>("x") > 299,
        !(new ColumnName<int>("x") >= 100),
        new ColumnName<double>("y") > 150.0,
        new ColumnName<double>("y") < 100.0,
        new ColumnName<double>("y").Is(150.0),
        new ColumnName<double>("y").IsNot(150.0),
        !(new ColumnName<double>("y") < 1000.0),
        !(new ColumnName<double>("y") >= 0.0),
        new ColumnName<double>("y").Is(double.NaN),
        new ColumnName<double>("y").IsNot(double.NaN),
        new ColumnName<string>("s").Is("0250"),
        !new ColumnName<string>("s").IsNot("0000"),
        new ColumnName<long>("maybe").IsMissing,
        !new ColumnName<long>("maybe").IsMissing,
        new ColumnName<long>("maybe") < 150L,
        !(new ColumnName<long>("maybe") < 150L),
        new ColumnName<DateTime>("when") < new DateTime(2020, 1, 3),
        new ColumnName<DateTime>("when") >= new DateTime(2020, 1, 15),
        new ColumnName<int>("x") > 150 & new ColumnName<double>("y") < 300.0,
        new ColumnName<int>("x") < 50 | new ColumnName<string>("s").Is("0399"),
        new ColumnName<int>("x") > 1000,
    ];

    // The same condition over a table in memory, which skips nothing, is what is expected.
    [Theory]
    [MemberData(nameof(Filtered))]
    public void AFilterGivesWhatItGivesInMemory(int index)
    {
        var condition = Conditions[index];
        var data = Fixtures.Open("sorted.parquet");
        var expected = Ids(data.ToTable().Where(condition));
        Assert.Equal(expected, Ids(data.Where(condition)));
        // The columns of the condition need not be among those read.
        var only = data.Where(condition).Select("s");
        Assert.Equal(expected.Count, only.Batches().Sum(b => { using (b) return b.Rows; }));

        static List<int> Ids(IDataHandle handle)
        {
            var ids = new List<int>();
            foreach (var batch in handle.Batches(new() { BatchRows = 33 }))
                using (batch)
                    ids.AddRange(batch["x"].Column<int>().Values);
            return ids;
        }
    }

    // Every kind of column, against values that it holds, so that the bounds of row groups are met exactly.
    [Theory]
    [InlineData("flat_v1_snappy.parquet")]
    [InlineData("flat_v2_zstd.parquet")]
    public void SkippingAndLateDecodingChangeNoAnswer(string file)
    {
        var data = Fixtures.Open(file);
        var table = data.ToTable();
        var batch = table.Batches[0];
        var conditions = new List<Expr<bool>>();
        Add<sbyte>("int8");
        Add<short>("int16");
        Add<int>("int32");
        Add<long>("int64");
        Add<byte>("uint8");
        Add<ushort>("uint16");
        Add<uint>("uint32");
        Add<ulong>("uint64");
        Add<float>("float");
        Add<double>("double");
        AddTyped<DateOnly>("date", row => batch["date"].Typed<DateOnly>()[row]);
        AddTyped<TimeOnly>("time_ns", row => batch["time_ns"].Typed<TimeOnly>()[row]);
        AddTyped<DateTime>("ts_ns", row => batch["ts_ns"].Typed<DateTime>()[row]);
        AddTyped<DateTime>("ts_ms", row => batch["ts_ms"].Typed<DateTime>()[row]);
        AddTyped<decimal>("dec9", row => batch["dec9"].Typed<decimal>()[row]);
        AddTyped<decimal>("dec18", row => batch["dec18"].Typed<decimal>()[row]);
        foreach (int row in new[] { 3, 100, 239 })
        {
            if (!batch["string"].IsMissing(row))
                conditions.Add(new ColumnName<string>("string").Is(batch["string"].Text().GetString(row)!));
            conditions.Add(new ColumnName<bool>("bool").IsNot(row % 2 == 0));
        }

        var id = new ColumnName<long>("id");
        foreach (var condition in conditions)
        {
            var expected = Ids(table.Where(condition));
            var actual = Ids(data.Where(condition).Select("id"));
            Assert.True(expected.SequenceEqual(actual), $"{condition}: {expected.Count} rows in memory, {actual.Count} from the file");
        }

        void Add<T>(string name) where T : unmanaged, System.Numerics.INumber<T>
            => AddTyped<T>(name, row => batch[name].Column<T>()[row]);

        void AddTyped<T>(string name, Func<int, T> value) where T : unmanaged
        {
            var column = new ColumnName<T>(name);
            conditions.Add(column.IsMissing);
            foreach (int row in new[] { 0, 1, 57, 99, 100, 150, 239 })
            {
                if (batch[name].IsMissing(row))
                    continue;
                T v = value(row);
                conditions.Add(column.Is(v));
                conditions.Add(column.IsNot(v));
                foreach (var comparison in Ordered(column, v))
                {
                    conditions.Add(comparison);
                    conditions.Add(!comparison);
                }
            }
        }

        static IEnumerable<Expr<bool>> Ordered(object column, object value) => (column, value) switch
        {
            (ColumnName<sbyte> c, sbyte v) => [c < v, c >= v], (ColumnName<short> c, short v) => [c > v, c <= v],
            (ColumnName<int> c, int v) => [c < v, c > v], (ColumnName<long> c, long v) => [c <= v, c >= v],
            (ColumnName<byte> c, byte v) => [c < v, c > v], (ColumnName<ushort> c, ushort v) => [c < v, c > v],
            (ColumnName<uint> c, uint v) => [c < v, c > v], (ColumnName<ulong> c, ulong v) => [c < v, c > v],
            (ColumnName<float> c, float v) => [c < v, c > v, c <= v, c >= v], (ColumnName<double> c, double v) => [c < v, c > v, c <= v, c >= v],
            (ColumnName<DateOnly> c, DateOnly v) => [c < v, c >= v], (ColumnName<TimeOnly> c, TimeOnly v) => [c > v, c <= v],
            (ColumnName<DateTime> c, DateTime v) => [c < v, c >= v], (ColumnName<decimal> c, decimal v) => [c < v, c > v],
            _ => []
        };

        static List<long> Ids(IDataHandle handle)
        {
            var ids = new List<long>();
            foreach (var part in handle.Batches())
                using (part)
                    ids.AddRange(part["id"].Column<long>().Values);
            return ids;
        }
    }

    [Fact]
    public void FiltersOverNestedAndNullColumnsReadTheRowsThatRemain()
    {
        var data = Fixtures.Open("nested_v2_zstd.parquet");
        var expected = Fixtures.Expected("nested.json");
        var id = new ColumnName<long>("id");
        var condition = id > 17L & id < 31L | id.Is(239L);
        long[] rows = [.. Enumerable.Range(18, 13).Select(i => (long)i), 239];
        Fixtures.Matches(data.Where(condition), expected, rows: rows);
        var v1 = Fixtures.Open("nested_v1_snappy.parquet");
        Fixtures.Matches(v1.Where(condition), expected, rows: rows);
        var flat = Fixtures.Open("flat_v2_zstd.parquet");
        Fixtures.Matches(flat.Where(condition), Fixtures.Expected("flat.json"), rows: rows);
    }

    private sealed class Counting(string file) : IRandomAccessSource
    {
        private readonly MemoryRandomAccessSource _inner = new(File.ReadAllBytes(Fixtures.Path(file)), file);
        public long Fetched;
        public int Reads;
        public string Name => _inner.Name;
        public long Length => _inner.Length;
        public string? Version => _inner.Version;

        public ValueTask ReadAsync(IReadOnlyList<ByteRange> ranges, IReadOnlyList<Memory<byte>> into, CancellationToken ct)
        {
            Interlocked.Add(ref Fetched, ranges.Sum(r => (long)r.Length));
            Interlocked.Increment(ref Reads);
            return _inner.ReadAsync(ranges, into, ct);
        }
    }

    [Theory]
    [InlineData("x > 1000", 0)]
    [InlineData("x is 123", 1)]
    [InlineData("y is not 150", 4)]         // the group of 150s holds a NaN, which is not 150
    [InlineData("not y < 1000", 4)]         // without a count of NaNs no group of a floating column is left out
    [InlineData("s is 0250", 1)]
    [InlineData("maybe missing", 1)]
    public void SkipsOnlyWhatStatisticsProveEmpty(string which, int groups)
    {
        var x = new ColumnName<int>("x");
        var y = new ColumnName<double>("y");
        var condition = which switch
        {
            "x > 1000" => x > 1000,
            "x is 123" => x.Is(123),
            "y is not 150" => y.IsNot(150.0),
            "not y < 1000" => !(y < 1000.0),
            "s is 0250" => new ColumnName<string>("s").Is("0250"),
            _ => new ColumnName<long>("maybe").IsMissing
        };
        var source = new Counting("sorted.parquet");
        var data = ParquetDataHandle.Create([source]);
        var footer = source.Reads;
        data.Where(condition).ToTable();
        // Each group that is not skipped is read twice: the condition's column, then the others if rows remain.
        Assert.InRange(source.Reads - footer, groups, 2 * groups);
    }

    [Fact]
    public void FetchesOtherColumnsOnlyWhereRowsRemain()
    {
        var source = new Counting("sorted.parquet");
        var data = ParquetDataHandle.Create([source]);
        var footer = source.Reads;
        // Inside the bounds of the first group, and in no row of it.
        var none = new ColumnName<int>("x") < 100 & new ColumnName<double>("y").Is(0.5);
        Assert.Equal(0, data.Where(none).ToTable().RowCount);
        Assert.Equal(footer + 1, source.Reads);
    }

    [Fact]
    public async Task ResumesAndSplitsIntoParts()
    {
        var data = Fixtures.Open("flat_v1_snappy.parquet", new() { Columns = ["id", "string"] });
        long[] all = [.. Enumerable.Range(0, 240).Select(i => (long)i)];
        var x = new ColumnName<long>("id");
        foreach (var order in Passes.Orders)
        {
            var options = new ReadOptions { Order = order, BatchRows = 17 };
            await Passes.ResumesAsUninterrupted(data, options);
            Passes.PartsCover(data, options, 3, all);
            Assert.Equal(all, Passes.Ids(data, options).SelectMany(b => b).Order());
            await Passes.ResumesAsUninterrupted(data.Where(x > 30L), options);
        }
        Passes.Same(Passes.Ids(data, new() { Order = Order.Shuffled(3), Threads = 1 }),
            Passes.Ids(data, new() { Order = Order.Shuffled(3), Threads = 8 }));
    }

    [Fact]
    public async Task APositionIsRefusedForOtherData()
    {
        var data = Fixtures.Open("part-0.parquet");
        await using var reader = data.Read(new() { BatchRows = 10 });
        (await reader.NextAsync())!.Dispose();
        var other = Fixtures.Open("part-1.parquet");
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await using var resumed = other.Read(new() { From = reader.Position });
            await resumed.NextAsync();
        });
    }

    [Fact]
    public void ReadsManyFilesAsOneData()
    {
        var pattern = Fixtures.Path("part-*.parquet");
        var refused = Assert.Throws<InvalidOperationException>(() => ParquetDataHandle.Create(pattern));
        Assert.Contains("'tag'", refused.Message);

        var data = IDataHandle.LoadParquet(pattern, new() { Schema = new() { AllowMissingColumns = true } });
        Assert.Equal(["id", "x", "tag", "extra"], data.Schema.Fields.Select(f => f.Name));
        Assert.Equal(DataType.Int64, data.Schema["id"].Type);
        Assert.Equal(DataType.Float64, data.Schema["x"].Type);
        Assert.Equal(120, data.RowCount);
        var table = data.ToTable();
        var batch = table.Batches[0];
        for (int row = 0; row < 120; row++)
        {
            Assert.Equal(row, batch["id"].Column<long>()[row]);
            Assert.Equal(row < 50 ? (float)(row / 4.0) : (row - 50) / 3.0, batch["x"].Column<double>()[row]);
            Assert.Equal(row < 50 ? row % 2 == 0 ? "a" : "b" : null, batch["tag"].Text().GetString(row));
            Assert.Equal(row < 50 || (row - 50) % 5 == 0, batch["extra"].IsMissing(row));
        }
        // Conditions on a column that a file lacks, and on a widened one.
        Assert.Equal(50, data.Where(new ColumnName<byte>("extra").IsMissing & new ColumnName<long>("id") < 50L).ToTable().RowCount);
        Assert.Equal(1, data.Where(new ColumnName<double>("x").Is(12.25)).Where(new ColumnName<long>("id") < 50L).ToTable().RowCount);
        Assert.Equal(56, data.Where(new ColumnName<byte>("extra") >= (byte)0).ToTable().RowCount);

    }

    [Theory]
    [InlineData(DataKind.Int8, DataKind.Int64, DataKind.Int64)]
    [InlineData(DataKind.UInt8, DataKind.UInt32, DataKind.UInt32)]
    [InlineData(DataKind.UInt32, DataKind.Int8, DataKind.Int64)]
    [InlineData(DataKind.Int16, DataKind.Float32, DataKind.Float32)]
    [InlineData(DataKind.Int32, DataKind.Float32, DataKind.Float64)]
    [InlineData(DataKind.Float16, DataKind.Float64, DataKind.Float64)]
    [InlineData(DataKind.Int64, DataKind.Float64, null)]
    [InlineData(DataKind.UInt64, DataKind.Int8, null)]
    [InlineData(DataKind.Text, DataKind.Bytes, null)]
    public void TypesOnlyWiden(DataKind a, DataKind b, DataKind? both)
    {
        static DataType Type(DataKind kind) => (DataType)typeof(DataType).GetProperty(kind.ToString())!.GetValue(null)!;
        Assert.Equal(both, SchemaTree.Widen(Type(a), Type(b))?.Kind);
        Assert.Equal(both, SchemaTree.Widen(Type(b), Type(a))?.Kind);
    }

    [Fact]
    public void TwoTypesThatDoNotWidenAreAnError()
    {
        // "id" is a number in one and text in the other.
        var error = Assert.Throws<InvalidOperationException>(() => ParquetDataHandle.Create(
            [new FileRandomAccessSource(Fixtures.Path("part-0.parquet")), new FileRandomAccessSource(Fixtures.Path("clash.parquet"))]));
        Assert.Contains("neither widens", error.Message);
    }
}
