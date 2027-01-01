namespace HPD.ML.DataSources.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

public sealed class ParquetWriteTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-pq-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string File(string name = "t.parquet") => Path.Combine(_folder, name);

    // What reading gives for a type: everything as it was, but a categorical column is text.
    private static DataType AsRead(DataType type) => type.Kind switch
    {
        DataKind.Categorical => DataType.Text,
        DataKind.List => DataType.List(AsRead(type.Element!)),
        DataKind.Map => DataType.Map(AsRead(type.Element!.Fields[0].Type), AsRead(type.Element.Fields[1].Type)),
        DataKind.Struct => DataType.Struct([.. type.Fields.Select(f => new DataField(f.Name, AsRead(f.Type)))]),
        _ => type
    };

    private void RoundTrips(IDataHandle data, ParquetWriteOptions options)
    {
        var pool = new BatchPool(1L << 30, fillReturned: true);
        data.SaveParquet(File(), options with { Pool = pool });
        var read = IDataHandle.LoadParquet(File());
        var visible = data.Schema.Fields.Where(f => !f.IsHidden).ToList();
        Assert.Equal(visible.Select(f => f.Name), read.Schema.Fields.Select(f => f.Name));
        Assert.Equal(visible.Select(f => AsRead(f.Type)), read.Schema.Fields.Select(f => f.Type));
        Assert.Equal(data.RowCount, read.RowCount);
        var expected = RandomTables.Rows(data);
        Assert.Equal(expected, RandomTables.Rows(read, new() { Pool = pool, BatchRows = 100 }));
        Assert.Equal(0, pool.Used);
        Assert.Equal([File()], Directory.GetFiles(_folder));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void RandomTablesRoundTrip(int group)
    {
        for (int seed = group * 40; seed < group * 40 + 40; seed++)
        {
            var random = new Random(~seed);
            var options = new ParquetWriteOptions
            {
                Compression = (ParquetCompression)(seed % 5),
                RowGroupBytes = random.Next(3) == 0 ? random.Next(1, 20_000) : 64 << 20,
                RowGroupRows = random.Next(3) == 0 ? random.Next(1, 300) : 1 << 20,
                PageBytes = random.Next(2) == 0 ? random.Next(1, 500) : 1 << 20,
                PageRows = random.Next(2) == 0 ? random.Next(1, 100) : 20_000,
                DictionaryBytes = random.Next(4) switch { 0 => 0, 1 => 40, _ => 1 << 20 },
                PageIndex = seed % 3 != 0
            };
            try
            {
                RoundTrips(RandomTables.Make(seed, random.Next(0, 600), batchRows: random.Next(1, 250)), options);
            }
            catch (Exception error)
            {
                throw new Xunit.Sdk.XunitException($"seed {seed}: {error}");
            }
        }
    }

    // The reader skips row groups by what the writer says of them, so filtered rows show whether it says the truth.
    [Fact]
    public void FilteringTheFileGivesWhatFilteringTheDataGives()
    {
        var random = new Random(5);
        string[] words = ["", "a", new('b', 64), new string('b', 65) + "x", new string('b', 63) + "é", "c" + new string('é', 50), "\U0010FFFF" + new string('d', 80)];
        float[] reals = [float.NaN, -0f, 0f, float.NegativeInfinity, float.PositiveInfinity, -1.5f, 2f];
        const int rows = 600;
        var table = Table.From(
            ("t", ColumnData.FromText([.. Enumerable.Range(0, rows).Select(i => i % 11 == 0 ? null : words[i / 90])])),
            ("f", ColumnData.From<float>([.. Enumerable.Range(0, rows).Select(i => reals[(i / 40 + random.Next(2)) % reals.Length])])),
            ("u", ColumnData.From<uint>([.. Enumerable.Range(0, rows).Select(i => unchecked((uint)(i * 10_000_000)))])),
            ("d", ColumnData.FromArray(Enumerable.Range(0, rows).Select(i => (decimal)(i - 300) / 100).ToArray(), DataType.Decimal(30, 2))));
        table.SaveParquet(File(), new() { RowGroupRows = 25, PageRows = 10 });
        var read = IDataHandle.LoadParquet(File());

        var t = new ColumnName<string>("t");
        var f = new ColumnName<float>("f");
        var u = new ColumnName<uint>("u");
        var d = new ColumnName<decimal>("d");
        var conditions = new List<Expr<bool>>();
        foreach (var word in words)
            conditions.AddRange([t.Is(word), t.IsNot(word), !t.Is(word)]);
        foreach (var real in reals)
            conditions.AddRange([f.Is(real), f.IsNot(real), f < real, f <= real, f > real, !(f >= real)]);
        foreach (uint number in new uint[] { 0, 2_000_000_000, 3_000_000_000, uint.MaxValue })
            conditions.AddRange([u < number, u >= number, u.Is(number)]);
        foreach (decimal number in new[] { -3m, -0.01m, 0m, 1.5m })
            conditions.AddRange([d < number, d > number, d.Is(number)]);

        foreach (var condition in conditions)
            Assert.Equal(RandomTables.Rows(table.Where(condition)), RandomTables.Rows(read.Where(condition)));
    }

    [Fact]
    public void ANoteThatIsNotOursOrIsDamagedSaysNothing()
    {
        foreach (var text in new[] { "", "{", "{}", "[1]", "[{}]", "[{\"path\":[9]}]", "[{\"path\":[\"a\"]}]", "[{\"path\":[0],\"shape\":[-1]}]" })
            Note.Apply(text, []);
    }

    [Fact]
    public void WhatCannotBeWrittenIsRefusedAndNothingIsLeft()
    {
        void Refused(ColumnData column, string why)
        {
            var error = Assert.Throws<NotSupportedException>(() => Table.From(("x", column)).SaveParquet(File()));
            Assert.Contains("'x'", error.Message);
            Assert.Contains(why, error.Message);
        }

        using var sparse = new SparseBuilder<float>(8);
        sparse.Append([1], [2f]);
        Refused(sparse.Finish(), "sparse");
        Refused(ColumnData.From<long>([1], DataType.Time(TimeUnit.Second)), "seconds");
        Refused(ColumnData.From<long>([1], DataType.Timestamp(TimeUnit.Second)), "seconds");
        Refused(ColumnData.Large(DataType.Bytes, [null]), "references");
        var empty = new DataSchema(new DataField("x", DataType.Struct()));
        Assert.Contains("field", Assert.Throws<NotSupportedException>(() => new Typed(empty).SaveParquet(File())).Message);
        Assert.Contains("without columns", Assert.Throws<NotSupportedException>(() => new Typed(new()).SaveParquet(File())).Message);
        Assert.Empty(Directory.GetFiles(_folder));
    }

    [Fact]
    public void AFailedWriteLeavesTheOldFile()
    {
        Table.From(("n", new[] { 1 })).SaveParquet(File());
        var before = System.IO.File.ReadAllBytes(File());

        var failing = Table.From(("n", new[] { 1, 2 })).Where(row => throw new InvalidOperationException("no"));
        Assert.Throws<InvalidOperationException>(() => failing.SaveParquet(File()));
        var digits = Table.From(("d", ColumnData.From<Int128>([1000], DataType.Decimal(3, 0))));
        Assert.Contains("digits", Assert.Throws<InvalidOperationException>(() => digits.SaveParquet(File())).Message);

        Assert.Equal(before, System.IO.File.ReadAllBytes(File()));
        Assert.Equal([File()], Directory.GetFiles(_folder));
    }

    [Fact]
    public void AFileCanBeWrittenOverWhileItIsTheSource()
    {
        Table.From(("n", Enumerable.Range(0, 10_000).ToArray())).SaveParquet(File(), new() { RowGroupRows = 1000 });
        IDataHandle.LoadParquet(File()).Where(new ColumnName<int>("n") < 5000).SaveParquet(File());
        Assert.Equal(5000, IDataHandle.LoadParquet(File()).RowCount);
    }

    [Fact]
    public void RowGroupsAreSizedInBytes()
    {
        var table = Table.From(("n", Enumerable.Range(0, 100_000).Select(i => (long)i).ToArray()));
        table.SaveParquet(File(), new() { RowGroupBytes = 100_000 });
        var read = (ScanNode)IDataHandle.LoadParquet(File());
        // A value and two bytes of levels each.
        Assert.Equal(10, read.BlockCount);
        Assert.Equal(10_000, read.BlockStart(1));
    }

    // Columns are encoded at once, which must not show in the file.
    [Fact]
    public void TheNumberOfThreadsDoesNotChangeTheFile()
    {
        byte[] Written(IDataHandle data, ParquetWriteOptions options)
        {
            data.SaveParquet(File(), options);
            return System.IO.File.ReadAllBytes(File());
        }

        for (int seed = 0; seed < 60; seed++)
        {
            var data = RandomTables.Make(seed, 700, batchRows: 97);
            var options = new ParquetWriteOptions
            {
                Compression = (ParquetCompression)(seed % 5), RowGroupRows = seed % 2 == 0 ? 150 : 1 << 20, PageRows = 40
            };
            var one = Written(data, options with { Threads = 1 });
            foreach (int threads in new[] { 2, 8 })
                Assert.True(one.AsSpan().SequenceEqual(Written(data, options with { Threads = threads })), $"seed {seed}, {threads} threads");
        }
    }

    [Fact]
    public void MoreThreadsNeedNoLargerBudget()
    {
        var table = Table.From(
            ("a", Enumerable.Range(0, 200_000).Select(i => (long)i).ToArray()),
            ("b", Enumerable.Range(0, 200_000).Select(i => (double)(i % 100)).ToArray()),
            ("c", Enumerable.Range(0, 200_000).Select(i => "row " + i).ToArray()));
        foreach (long budget in new long[] { 12 << 20, 24 << 20, 48 << 20, 1L << 30 })
        {
            bool Fits(int threads)
            {
                var pool = new BatchPool(budget);
                try
                {
                    table.SaveParquet(File(), new() { RowGroupBytes = 2 << 20, Threads = threads, Pool = pool });
                    return true;
                }
                catch (MemoryBudgetException)
                {
                    return false;
                }
                finally
                {
                    Assert.Equal(0, pool.Used);
                }
            }
            if (Fits(1))
                Assert.True(Fits(8), $"a budget of {budget}");
        }
    }

    [Fact]
    public void DataLargerThanTheMemoryBudgetIsWritten()
    {
        var pool = new BatchPool(8 << 20);
        long rows = 4_000_000;
        var data = new Counting(rows);
        data.SaveParquet(File(), new() { RowGroupBytes = 1 << 20, Pool = pool });
        Assert.Equal(rows, IDataHandle.LoadParquet(File()).RowCount);
        Assert.Equal(0, pool.Used);
    }

    /// <summary>No rows, of any schema.</summary>
    private sealed class Typed(DataSchema schema) : IDataHandle
    {
        public DataSchema Schema => schema;
        public long? RowCount => 0;
        public IBatchReader Read(ReadOptions options) => throw new InvalidOperationException("The schema is refused before any reading.");
    }

    /// <summary>Rows that are made as they are read: 32 MB of longs in all.</summary>
    private sealed class Counting(long rows) : ScanNode
    {
        public override DataSchema Schema { get; } = new(new DataField("n", DataType.Int64));
        public override int BlockCount => (int)((rows + 9999) / 10_000);
        public override long BlockStart(int block) => Math.Min(block * 10_000L, rows);
        public override ulong Identity => 1;

        public override ValueTask<ColumnBatch> ReadBlockAsync(
            int block, IReadOnlyList<int> columns, IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
        {
            int count = (int)(BlockStart(block + 1) - BlockStart(block));
            using var writer = new ColumnWriter<long>(capacity: count, pool: pool);
            for (int i = 0; i < count; i++)
                writer.Append(BlockStart(block) + i);
            return new(new ColumnBatch(Schema, [writer.Finish()], count, block));
        }
    }
}
