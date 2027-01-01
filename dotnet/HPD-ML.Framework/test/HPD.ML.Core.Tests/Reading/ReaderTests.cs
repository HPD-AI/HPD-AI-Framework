using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;
using HPD.ML.Core.Tests.Batches;
using HPD.ML.Tests.Shared;

namespace HPD.ML.Core.Tests.Reading;

public class ReaderTests
{
    private const int Rows = 10_000;

    private static readonly long[] All = [.. Enumerable.Range(0, Rows).Select(i => (long)i)];

    private static Table Numbers(BatchPool pool, int rows = Rows) => Table.From(
        ("id", ColumnData.From<long>([.. Enumerable.Range(0, rows).Select(i => (long)i)], pool: pool)),
        ("x", Make.Numbers(pool, [.. Enumerable.Range(0, rows).Select(i => i % 11 == 0 ? (float?)null : i % 13)])),
        ("s", ColumnData.FromText([.. Enumerable.Range(0, rows).Select(i => i % 5 == 0 ? new string('a', i % 300) : $"{i}")], pool)));

    private static readonly ColumnName<float> X = "x";

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(4096)]
    [InlineData(20_000)]
    public void AnyBatchSizeGivesTheSameRowsAndReturnsTheMemory(int batchRows)
    {
        using var pool = Make.Pool(1 << 28);
        using (var table = Numbers(pool))
        {
            long held = pool.Used;
            for (int pass = 0; pass < 2; pass++)
            {
                var ids = Passes.Ids(table, new() { BatchRows = batchRows, Pool = pool });
                Assert.All(ids.SkipLast(1), b => Assert.Equal(batchRows, b.Length));
                Assert.Equal(All, ids.SelectMany(b => b));
            }
            Assert.Equal(held, pool.Used);
        }
        Assert.Equal(0, pool.Used);
    }

    [Fact]
    public void APassOverMemoryAllocatesPerBatchNotPerRow()
    {
        using var table = Numbers(BatchPool.Shared, 40 * 4096);
        var id = new ColumnName<long>("id");
        long Pass()
        {
            long sum = 0;
            foreach (var row in table.Rows(id, X))
                sum += row.Get(id);
            return sum;
        }
        Pass();
        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(40L * 4096 * (40 * 4096 - 1) / 2, Pass());
        // A byte for each row would be 160 KB.
        Assert.InRange(GC.GetAllocatedBytesForCurrentThread() - before, 0, 150_000);
    }

    [Fact]
    public void ValuesAndSourcesSurviveEveryOrder()
    {
        using var pool = Make.Pool(1 << 28);
        using var table = Numbers(pool);
        foreach (var order in Passes.Orders)
            foreach (var batch in table.Batches(new() { Order = order, BatchRows = 999, Pool = pool }))
                using (batch)
                {
                    var id = batch.Column<long>("id");
                    var x = batch.Column(X);
                    var s = batch["s"].Text();
                    for (int i = 0; i < batch.Rows; i++)
                    {
                        int row = (int)id[i];
                        Assert.Equal(row, batch.Sources[i].Row - batch.Sources[0].Row + id[0]);
                        Assert.Equal(row % 11 != 0, x.Validity[i]);
                        Assert.Equal(row % 11 == 0 ? 0 : row % 13, x[i]);
                        Assert.Equal(row % 5 == 0 ? new string('a', row % 300) : $"{row}", s.GetString(i));
                    }
                    if (order == Order.Stored)
                        continue;
                    break;
                }
    }

    [Fact]
    public void EveryOrderCoversEachRowOnceAndIsAFunctionOfSeedAndEpoch()
    {
        using var table = Numbers(BatchPool.Shared);
        long[] Read(Order order, int threads = 1, int batchRows = 512)
            => [.. Passes.Ids(table, new() { Order = order, Threads = threads, BatchRows = batchRows }).SelectMany(b => b)];

        foreach (var order in Passes.Orders)
        {
            var given = Read(order);
            Assert.Equal(All, given.Order());
            // Neither the threads nor the size of the batches change the order.
            Assert.Equal(given, Read(order, threads: 8, batchRows: 100));
        }
        Assert.NotEqual(Read(Order.Shuffled(1)), Read(Order.Shuffled(2)));
        Assert.NotEqual(Read(Order.Shuffled(1)), Read(Order.Shuffled(1, epoch: 1)));
        // A table's window is one block: the rows of a block stay together, mixed.
        var blocks = Read(Order.Shuffled(1)).Chunk(4096).ToList();
        Assert.Contains(blocks, b => !b.SequenceEqual(b.Order()));
        Assert.Equal(blocks.Count, Read(Order.Shuffled(1)).Select(i => i / 4096).Aggregate((Runs: 0, Last: -1L),
            (a, block) => (a.Runs + (block == a.Last ? 0 : 1), block)).Runs);
    }

    [Fact]
    public void ASmallTableIsShuffled()
    {
        using var table = Numbers(BatchPool.Shared, 100);
        var given = Passes.Ids(table, new() { Order = Order.Shuffled(1) }).SelectMany(b => b).ToList();
        Assert.NotEqual(given.Order(), given);
    }

    [Fact]
    public async Task ResumingAtEveryBatchEqualsAnUninterruptedPass()
    {
        using var table = Numbers(BatchPool.Shared);
        var data = table.Where(X > 2);
        foreach (var order in Passes.Orders)
        {
            await Passes.ResumesAsUninterrupted(table, new() { Order = order, BatchRows = 333 });
            await Passes.ResumesAsUninterrupted(data, new() { Order = order, BatchRows = 333 });
            await Passes.ResumesAsUninterrupted(data, new() { Order = order, BatchRows = 250, Part = Part.Of(1, 3, PartEnd.Pad) });
            await Passes.ResumesAsUninterrupted(data, new() { Order = order, BatchRows = 250, Limit = 4321, Part = Part.Of(2, 3, PartEnd.Drop) });
            await Passes.ResumesAsUninterrupted(table, new() { Order = order, BatchBytes = 5000, Part = Part.Of(0, 2, PartEnd.Drop) });
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(7)]
    public void PartsCoverEveryRowOnce(int count)
    {
        using var table = Numbers(BatchPool.Shared);
        long[] filtered = [.. All.Where(i => i % 11 != 0 && i % 13 > 2)];
        foreach (var order in Passes.Orders)
        {
            Passes.PartsCover(table, new() { Order = order, BatchRows = 333 }, count, All);
            Passes.PartsCover(table, new() { Order = order, BatchRows = 333, Filters = [X > 2] }, count, filtered);
            Passes.PartsCover(table, new() { Order = order, BatchBytes = 10_000 }, count, All);
        }
    }

    [Fact]
    public async Task APositionGoesOnWithAnotherNumberOfParts()
    {
        using var table = Numbers(BatchPool.Shared);
        var options = new ReadOptions { Order = Order.Shuffled(4), BatchRows = 100 };
        var given = new List<long>();
        ReadPosition position = default;
        for (int rank = 0; rank < 2; rank++)
        {
            await using var reader = table.Read(options with { Part = Part.Of(rank, 2, PartEnd.Drop) });
            for (int step = 0; step < 13; step++)
                given.AddRange(Passes.Take((await reader.NextAsync())!));
            position = reader.Position;
        }
        for (int rank = 0; rank < 5; rank++)
            given.AddRange(Passes.Ids(table, options with { From = position, Part = Part.Of(rank, 5, PartEnd.Drop) }).SelectMany(b => b));
        Assert.Equal(All, given.Order());
    }

    [Fact]
    public async Task APositionOfOtherDataOrAnotherOrderIsRefused()
    {
        using var table = Numbers(BatchPool.Shared);
        using var other = Numbers(BatchPool.Shared, 50);
        await using var reader = table.Read(new() { Order = Order.Shuffled(1) });
        var position = reader.Position;
        Assert.Throws<InvalidOperationException>(() => other.Read(new() { Order = Order.Shuffled(1), From = position }));
        Assert.Throws<InvalidOperationException>(() => table.Read(new() { Order = Order.Shuffled(1, epoch: 1), From = position }));
        Assert.Throws<FormatException>(() => ReadPosition.Parse("1:2"));
    }

    [Fact]
    public async Task ACancelledReadCanBeAskedAgain()
    {
        using var table = Numbers(BatchPool.Shared);
        await using var reader = table.Read(new() { BatchRows = 100 });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await reader.NextAsync(new CancellationToken(true)));
        Assert.Equal(All[..100], Passes.Take((await reader.NextAsync())!));
    }

    [Fact]
    public void AFullShuffleThatDoesNotFitFailsAndSaysSo()
    {
        using var pool = Make.Pool(1 << 22);
        using var table = Numbers(pool);
        pool.Budget = pool.Used + 100_000;
        var error = Assert.Throws<MemoryBudgetException>(
            () => Passes.Ids(table, new() { Order = Order.FullShuffle(1), Pool = pool }));
        Assert.Contains("full shuffle", error.Message);
    }

    [Fact]
    public void ColumnsComeAsAskedAndAnUnknownOneIsRefused()
    {
        using var table = Numbers(BatchPool.Shared);
        using var batch = table.Batches(new() { Columns = ["s", "id", "s"] }).First();
        Assert.Equal(["s", "id", "s"], batch.Schema.Fields.Select(f => f.Name));
        Assert.Contains("There is no column 'y'", Assert.Throws<KeyNotFoundException>(() => table.Read(new() { Columns = ["y"] })).Message);
        Assert.Equal(Rows, table.Batches(new() { Columns = [] }).Sum(b => b.Rows));
    }

    [Fact]
    public void FiltersKeepToTheTableOfMissingAndNaN()
    {
        using var table = Table.From(("x", Make.Numbers<float>(BatchPool.Shared, null, float.NaN, 3, 7)));
        float?[] Kept(Expr<bool> condition)
        {
            using var result = table.Where(condition).ToTable();
            return [.. result.Batches.SelectMany(b => Enumerable.Range(0, b.Rows)
                .Select(i => b["x"].IsMissing(i) ? (float?)null : b.Column(X)[i]))];
        }
        Assert.Equal([7], Kept(X > 5));
        Assert.Equal([], Kept(X.Is(5)));
        Assert.Equal([float.NaN, 3, 7], Kept(X.IsNot(5)));
        Assert.Equal([float.NaN, 3], Kept(!(X > 5)));
        Assert.Equal([null], Kept(X.IsMissing));
    }

    [Fact]
    public void PlanNodesFilterSelectAndCompute()
    {
        using var table = Numbers(BatchPool.Shared, 20);
        int calls = 0;
        var doubled = table.Compute("double", X * 2f)
            .Compute("never", DataType.Float32, batch => { Interlocked.Increment(ref calls); return batch["x"].Retain(); })
            .Where(new ColumnName<float>("double") > 20)
            .Compute("x", DataType.Int64, batch => batch["id"].Retain())
            .Where(row => row.Get(new ColumnName<long>("x")) != 12)
            .Select("double", "x");

        Assert.Null(doubled.RowCount);
        Assert.Equal(["double", "x"], doubled.Schema.Fields.Select(f => f.Name));
        var rows = new List<(float, long)>();
        foreach (var row in doubled.Rows())
            rows.Add((row.Get(new ColumnName<float>("double")), row.Get(new ColumnName<long>("x"))));
        var expected = Enumerable.Range(0, 20).Where(i => i % 11 != 0 && i % 13 * 2 > 20 && i != 12).Select(i => ((float)(i % 13 * 2), (long)i));
        Assert.Equal(expected, rows);
        // The opaque filter reads every column, the one of the opaque step before it too.
        Assert.Equal(1, calls);

        calls = 0;
        var unused = table.Compute("never", DataType.Float32, batch => { calls++; return batch["x"].Retain(); }).Select("id");
        Assert.Equal(20, unused.Batches().Sum(b => { using (b) return b.Rows; }));
        Assert.Equal(0, calls);

        var node = Assert.IsType<SelectNode>(doubled);
        Assert.IsType<FilterNode>(node.Input);
    }

    [Fact]
    public void ColumnsAreRenamedAndSeveralComputedTogether()
    {
        using var table = Numbers(BatchPool.Shared, 20);
        var renamed = new SelectNode(table, ("id", "key"), ("id", "again"), ("x", "x"));
        int calls = 0;
        var computed = new ComputeNode(renamed, [new("twice", DataType.Float32), new("x", DataType.Int64)], ["x", "key"], batch =>
        {
            Interlocked.Increment(ref calls);
            // What is passed on is there too, but nothing is read just for the delegate that it does not name.
            Assert.DoesNotContain("s", batch.Schema.Fields.Select(f => f.Name));
            using var twice = (new ColumnName<float>("x") * 2f).Evaluate(batch);
            return [twice.Retain(), batch["key"].Retain()];
        });
        Assert.Equal(["key", "again", "x", "twice"], computed.Schema.Fields.Select(f => f.Name));
        using var result = computed.Where(new ColumnName<long>("key") > 2).ToTable();
        var first = result.Batches[0];
        Assert.Equal((3L, 3L, 3L, 6f), (first.Column<long>("key")[0], first.Column<long>("again")[0], first.Column<long>("x")[0], first.Column<float>("twice")[0]));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void RowsReadByName()
    {
        using var table = Numbers(BatchPool.Shared, 12);
        var id = new ColumnName<long>("id");
        var s = new ColumnName<string>("s");
        int count = 0;
        foreach (var row in table.Rows(id, X, s))
        {
            long i = row.Get(id);
            Assert.Equal(count++, i);
            Assert.Equal(i % 11 == 0, row.IsMissing(X));
            Assert.Equal(i % 11 != 0, row.TryGet(X, out _));
            Assert.Equal(i % 5 == 0 ? new string('a', (int)i % 300) : $"{i}", row.Get(s));
            if (i == 11)
                try
                {
                    row.Get(X);
                    Assert.Fail("A missing number has no value.");
                }
                catch (InvalidOperationException error)
                {
                    Assert.Contains("'x'", error.Message);
                }
        }
        Assert.Equal(12, count);
    }

    /// <summary>A handle of somebody else's, over a table.</summary>
    private sealed class Foreign(Table table) : IBatchHandle
    {
        public DataSchema Schema => table.Schema;
        public long? RowCount => null;
        public IBatchReader Read(ReadOptions options) => table.Read(options);
    }

    [Fact]
    public async Task AStreamCanBeFilteredPartedAndResumedButNotShuffled()
    {
        using var table = Numbers(BatchPool.Shared);
        var data = new Foreign(table).Where(X > 2);
        long[] filtered = [.. All.Where(i => i % 11 != 0 && i % 13 > 2)];
        Assert.Equal(filtered, Passes.Ids(data, new()).SelectMany(b => b));
        await Passes.ResumesAsUninterrupted(data, new() { BatchRows = 999 });
        Passes.PartsCover(data, new() { BatchRows = 500 }, 3, filtered);
        Assert.Throws<InvalidOperationException>(() => data.Read(new() { Order = Order.Shuffled(1) }));
    }

    /// <summary>The ids 0 to 9999 in blocks of 1000, which applies "id &lt; n" itself.</summary>
    private sealed class Pruning(FilterUse use) : ScanNode
    {
        public List<int> Filtered { get; } = [];
        public override DataSchema Schema { get; } = new(new DataField("id", DataType.Int64), new DataField("y", DataType.Int64));
        public override int BlockCount => 10;
        public override long BlockStart(int block) => block * 1000L;
        public override ulong Identity => 1;
        public override FilterUse Uses(Expr<bool> condition) => use;

        public override ValueTask<ColumnBatch> ReadBlockAsync(
            int block, IReadOnlyList<int> columns, IReadOnlyList<Expr<bool>> filters, BatchPool pool, CancellationToken ct)
        {
            lock (Filtered)
                Filtered.Add(filters.Count);
            var rows = Enumerable.Range(block * 1000, 1000).Select(i => (long)i);
            if (filters.Count > 0)
                rows = rows.Where(i => use == FilterUse.Exact ? i < 2500 : i / 1000 <= 2);
            long[] kept = [.. rows];
            return new(new ColumnBatch(new DataSchema(columns.Select(c => Schema[c])),
                [.. columns.Select(_ => ColumnData.From<long>(kept, pool: pool))], kept.Length, block,
                RowPositions.From([.. kept.Select(i => new SourceRow(0, i))])));
        }
    }

    [Theory]
    [InlineData(FilterUse.Ignored)]
    [InlineData(FilterUse.Skips)]
    [InlineData(FilterUse.Exact)]
    public async Task ASourceMayApplyAConditionOrSkipByIt(FilterUse use)
    {
        var source = new Pruning(use);
        var id = new ColumnName<long>("id");
        var data = source.Where(id < 2500);
        foreach (var order in Passes.Orders)
        {
            var options = new ReadOptions { Order = order, BatchRows = 300, Columns = ["id"] };
            Assert.Equal(Enumerable.Range(0, 2500).Select(i => (long)i), Passes.Ids(data, options).SelectMany(b => b).Order());
            await Passes.ResumesAsUninterrupted(data, options);
        }
        Assert.Equal(use == FilterUse.Ignored ? 0 : 1, source.Filtered.Max());
    }

    [Fact]
    public void AggregatorsGiveTheSameWhenMerged()
    {
        using var table = Numbers(BatchPool.Shared, 1000);
        var whole = table.Aggregate(new NumberStatistics("x"));
        var first = new NumberStatistics("x");
        var second = new NumberStatistics("x");
        foreach (var batch in table.Batches(new() { BatchRows = 300 }))
            using (batch)
                (batch.Sequence < 2 ? first : second).Update(batch);
        first.Merge(second);
        var merged = first.Finish()[0];

        double[] values = [.. Enumerable.Range(0, 1000).Where(i => i % 11 != 0).Select(i => (double)(i % 13))];
        Assert.Equal((values.Length, 1000 - values.Length), (merged.Count, merged.Missing));
        Assert.Equal(values.Average(), merged.Mean, 10);
        Assert.Equal(values.Average(v => (v - values.Average()) * (v - values.Average())), merged.Variance, 10);
        Assert.Equal((0, 12), (merged.Min, merged.Max));
        Assert.Equal(whole.Mean, merged.Mean, 10);

        var words = new Vocabulary("w");
        using var batchOfWords = Make.Batch(("w", Make.Text(BatchPool.Shared, "b", "a", null, "b", "c")));
        words.Update(batchOfWords, [0, 1, 0, 1, 0]);
        var groups = words.Finish();
        Assert.Equal(["b", "c"], new[] { groups[0][0], groups[0][1] });
        Assert.Equal(["a", "b"], new[] { groups[1][0], groups[1][1] });
    }

    [Fact]
    public void ATableGathersAnyRowsAndRechunksUnevenBatches()
    {
        using var pool = Make.Pool(1 << 28);
        using (var table = Numbers(pool, 100))
        {
            using var rows = table.Gather([99, -1, 0], pool);
            Assert.Equal((99L, true, 0L), (rows.Column<long>("id")[0], rows["id"].IsMissing(1), rows.Column<long>("id")[2]));
            var batches = table.Batches(new() { BatchRows = 7, Pool = pool }).Concat(table.Batches(new() { BatchRows = 5, Pool = pool }));
            using var uneven = Table.From(table.Schema, batches, 16, pool);
            Assert.All(uneven.Batches.SkipLast(1), b => Assert.Equal(16, b.Rows));
            var once = Passes.Ids(table, new() { Pool = pool }).SelectMany(b => b).ToList();
            Assert.Equal(once.Concat(once), Passes.Ids(uneven, new() { Pool = pool }).SelectMany(b => b));
        }
        Assert.Equal(0, pool.Used);
    }

    [Fact]
    public async Task SeveralThreadsReadOneTable()
    {
        using var table = Numbers(BatchPool.Shared);
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(
            () => Assert.Equal(All, Passes.Ids(table, new() { BatchRows = 77 }).SelectMany(b => b)))));
    }

    [Fact]
    public void ASchemaHidesMergesAndCompares()
    {
        var schema = new DataSchema(new DataField("a", DataType.Int32), new DataField("b", DataType.Text, IsHidden: true));
        Assert.Null(schema.Find("b"));
        Assert.False(schema.TryGetIndex("b", out _));
        var merged = schema.Merge(new DataSchema(new DataField("a", DataType.Float32)), ConflictPolicy.LastWriterWins);
        Assert.Equal(2, merged.Count);
        Assert.True(merged["a"].Annotations.TryGetValue<string>("schema:shadowed-type", out var shadowed));
        Assert.Equal("Int32", shadowed);
        Assert.Throws<InvalidOperationException>(() => schema.Merge(schema, ConflictPolicy.ErrorOnConflict));
        Assert.Throws<InvalidOperationException>(() => schema.CheckSameColumns(merged));
    }

    [Fact]
    public void AMissingSparsePositionOutsideTheRowIsRefused()
    {
        using var builder = new SparseBuilder<float>(10);
        builder.Append([1], [2f]);
        Assert.Throws<ArgumentOutOfRangeException>(() => builder.Append([3], [4f], [-1]));
        using var column = builder.Finish();
        Assert.Equal(1, column.Length);
        Assert.Equal(2f, column.Sparse<float>()[0].Values[0]);
    }
}
