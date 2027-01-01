using HPD.ML.Abstractions;
using HPD.ML.Core.Tests.Batches;
using HPD.ML.Tests.Shared;

namespace HPD.ML.Core.Tests.Reading;

/// <summary>Operators with several inputs, their answers as blocks, and batches on disk.</summary>
public class OperatorTests
{
    private const int Rows = 2000;

    private static Table Numbers(int first, int rows) => Table.From(("id", Enumerable.Range(first, rows).Select(i => (long)i).ToArray()));

    /// <summary>
    /// The rows of all inputs from the last to the first, in blocks of 100: it must see every row before it gives one.
    /// </summary>
    private class Backwards(params IReadOnlyList<IDataHandle> inputs) : OperatorNode(inputs)
    {
        public int Prepared;

        public override DataSchema Schema => Inputs[0].Schema;

        protected override async ValueTask<ScanNode> PrepareAsync(BatchPool pool, CancellationToken ct)
        {
            Prepared++;
            var ids = new List<long>();
            foreach (var input in Inputs)
            {
                await using var reader = input.Read(new() { Pool = pool });
                while (await reader.NextAsync(ct) is { } batch)
                    using (batch)
                        ids.AddRange(batch.Column<long>("id").Values);
            }
            ids.Reverse();
            var result = new SpillTable(Schema, pool: pool);
            foreach (var block in ids.Chunk(100))
                result.Add(new ColumnBatch(Schema, [Make.Numbers(pool, block.Select(i => (long?)i).ToArray())]));
            return result;
        }
    }

    /// <summary>A source that gives nothing until it is let, without blocking the caller.</summary>
    private sealed class Gated(Table rows, Task gate) : StreamNode
    {
        public override DataSchema Schema => rows.Schema;

        public override async IAsyncEnumerable<ColumnBatch> ReadBatchesAsync(
            IReadOnlyList<int> columns, BatchPool pool, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await gate.WaitAsync(ct);
            foreach (var batch in rows.Batches)
                yield return batch.Retain();
        }
    }

    private static readonly long[] Expected = [.. Enumerable.Range(0, Rows).Select(i => (long)(Rows - 1 - i))];

    [Fact]
    public void ItHasTwoInputs_AndNothingIsReadBeforeTheFirstBatch()
    {
        var node = new Backwards(Numbers(0, 1200), Numbers(1200, Rows - 1200));

        Assert.Equal(2, node.Inputs.Count);
        Assert.Null(node.Input);
        Assert.Single(new FilterNode(node, new ColumnName<long>("id") > 0L).Inputs);
        Assert.Null(node.RowCount);
        using (var _ = node.Batches().GetEnumerator())
            Assert.Equal(0, node.Prepared);
        Assert.Equal(Expected, Passes.Ids(node, new()).SelectMany(b => b));
        Assert.Equal(Rows, node.RowCount);
        Assert.Equal(1, node.Prepared);
    }

    [Fact]
    public async Task PreparingDoesNotHoldTheCallersThread_AndIsDoneOnceForAllThatWait()
    {
        var gate = new TaskCompletionSource();
        var node = new Backwards(new Gated(Numbers(0, 500), gate.Task), Numbers(500, Rows - 500));

        await using var first = node.Read(new());
        await using var second = node.Read(new());
        await using var third = node.Read(new());
        using var stop = new CancellationTokenSource();
        var one = first.NextAsync();
        var other = second.NextAsync();
        var given_up = third.NextAsync(stop.Token);
        Assert.False(one.IsCompleted || other.IsCompleted || given_up.IsCompleted);

        // One that only waits for another's preparation stops at once.
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await given_up);

        gate.SetResult();
        using var a = (await one)!;
        using var b = (await other)!;
        Assert.Equal(a.Column<long>("id").Values.ToArray(), b.Column<long>("id").Values.ToArray());
        Assert.Equal(1, node.Prepared);
    }

    [Fact]
    public async Task ACancelledPreparationStartsAgain()
    {
        var gate = new TaskCompletionSource();
        var node = new Backwards(new Gated(Numbers(0, 500), gate.Task), Numbers(500, Rows - 500));
        using var stop = new CancellationTokenSource();
        await using var cancelled = node.Read(new());
        var waiting = cancelled.NextAsync(stop.Token);

        stop.Cancel();
        gate.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await waiting);

        Assert.Equal(Expected, Passes.Ids(node, new()).SelectMany(b => b));
        Assert.Equal(2, node.Prepared);
    }

    [Fact]
    public async Task TheAnswerCanBeShuffled_AndAPassResumed_AlsoByAnotherNode()
    {
        var shuffled = new ReadOptions { Order = Order.Shuffled(seed: 3, window: 300), BatchRows = 70 };
        IDataHandle Node() => new Backwards(Numbers(0, 1200), Numbers(1200, Rows - 1200));

        var node = Node();
        var whole = Passes.Ids(node, shuffled).ToList();
        Assert.NotEqual(Expected, whole.SelectMany(b => b));
        Assert.Equal(Expected.Order(), whole.SelectMany(b => b).Order());
        Assert.Equal(whole.SelectMany(b => b), Passes.Ids(Node(), shuffled).SelectMany(b => b));
        await Passes.ResumesAsUninterrupted(node, shuffled);

        // Saved over one node and taken up by another over equal inputs, as another process would.
        ReadPosition saved;
        await using (var reader = node.Read(shuffled))
        {
            Assert.Equal(default, reader.Position);
            (await reader.NextAsync())!.Dispose();
            (await reader.NextAsync())!.Dispose();
            saved = ReadPosition.Parse(reader.Position.ToString());
        }
        Assert.Equal(whole.Skip(2).SelectMany(b => b), Passes.Ids(Node(), shuffled with { From = saved }).SelectMany(b => b));

        // The position that a reader gives before its first batch is the start.
        Assert.Equal(whole.SelectMany(b => b), Passes.Ids(Node(), shuffled with { From = default(ReadPosition) }).SelectMany(b => b));

        var other = new Backwards(Numbers(0, 1200));
        Assert.Throws<InvalidOperationException>(() => Passes.Ids(other, shuffled with { From = saved }).ToList());
    }

    [Fact]
    public void StepsOverItAndNamesWork_AsOverAnyPlan()
    {
        var node = new Backwards(Numbers(0, 300));
        var plan = node.Where(new ColumnName<long>("id") < 3L);

        Assert.Throws<KeyNotFoundException>(() => plan.Read(new() { Columns = ["none"] }));
        Assert.Equal(0, node.Prepared);
        Assert.Equal([2L, 1L, 0L], Passes.Ids(plan, new()).SelectMany(b => b));
        Assert.Equal(Enumerable.Range(0, 300).Select(i => (long)(i)), Passes.Ids(new Backwards(node), new()).SelectMany(b => b));
    }

    [Fact]
    public async Task WhenTheBudgetIsShort_BlocksGoToDisk_AndReadTheSame()
    {
        var pool = new BatchPool(1 << 18, fillReturned: true);
        var schema = new DataSchema(new DataField("id", DataType.Int64));
        var directory = Directory.CreateTempSubdirectory("spill-test").FullName;
        using (var table = new SpillTable(schema, identity: 7, pool, directory))
        {
            for (int block = 0; block < 100; block++)
                table.Add(new ColumnBatch(schema,
                    [Make.Numbers(pool, Enumerable.Range(block * 500, 500).Select(i => (long?)i).ToArray())]));

            Assert.True(table.SpilledBytes > 0);
            Assert.True(pool.Used <= pool.Budget);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                    File.GetUnixFileMode(Assert.Single(Directory.GetFiles(directory))));

            var options = new ReadOptions { Pool = pool, Order = Order.Shuffled(1, window: 1000), BatchRows = 400, Threads = 4 };
            var ids = Passes.Ids(table, options).SelectMany(b => b).ToList();
            Assert.Equal(Enumerable.Range(0, 50_000).Select(i => (long)i), ids.Order());
            await Passes.ResumesAsUninterrupted(table, options with { BatchRows = 4000 });
            Assert.Throws<InvalidOperationException>(() => table.Add(new ColumnBatch(schema, [Make.Numbers<long>(pool, 1)])));
        }
        Assert.Empty(Directory.GetFiles(directory));
        Directory.Delete(directory);
        Assert.Equal(0, pool.Used);
    }

    /// <summary>Every kind of column comes back from disk with the values and positions that it had.</summary>
    [Fact]
    public void EveryKindOfColumnComesBackFromDisk()
    {
        var pool = Make.Pool(1 << 24);
        var categories = new CategoryMap("low", "high");
        var large = new Value();
        var sparse = new SparseBuilder<float>(5, pool);
        sparse.Append([1, 4], [2f, 3f]);
        sparse.AppendMissing();
        sparse.Append([0, 2], [5f, 0f], [1]);
        sparse.Append([], []);
        using var dictionaryCodes = Make.Numbers<int>(pool, 1, 0, null, 1);
        using var dictionaryValues = Make.Text(pool, "x", "a text too long to be held inline");
        var lists = Make.Lists(pool, [1, 2], null, [], [3]);
        var columns = new (string, ColumnData)[]
        {
            ("number", Make.Numbers<double>(pool, 1, null, double.NaN, -0d)),
            ("bool", Make.Numbers<bool>(pool, true, false, null, true)),
            ("decimal", ColumnData.FromArray(new object?[] { 1.5m, null, -2m, 0m }, DataType.Decimal(10, 2), pool)),
            ("text", Make.Text(pool, "short", null, "a text too long to be held inline", "")),
            ("dictionary", ColumnData.Dictionary(dictionaryCodes.Retain(), dictionaryValues.Retain())),
            ("category", ColumnData.Categorical(Make.Numbers<int>(pool, 1, null, 0, 1), categories)),
            ("vector", ColumnData.FromArray(new object?[] { new float?[] { 1, null }, null, new float?[] { 3, 4 }, new float?[] { 5, 6 } },
                DataType.Vector(DataType.Float32, 2), pool)),
            ("list", lists),
            ("struct", ColumnData.Struct([("n", Make.Numbers<int>(pool, 1, 2, 3, null)), ("t", Make.Text(pool, "a", "b", null, "d"))], [1], pool)),
            ("sparse", sparse.Finish()),
            ("large", ColumnData.Large(DataType.Bytes, [large, null, large, large], pool))
        };
        var rows = RowPositions.From(new(2, 10), new(2, 10, 1), new(2, 10, 2), new(-1, -1));
        using var given = new ColumnBatch(
            new DataSchema(columns.Select(c => new DataField(c.Item1, c.Item2.Type))), columns.Select(c => c.Item2).ToArray(), sources: rows);
        // A slice, so that no column starts at the beginning of its memory.
        using var batch = given.Slice(1, 3);
        using var table = new SpillTable(batch.Schema, pool: pool);
        table.Add(batch.Retain());

        table.Spill();

        Assert.True(table.SpilledBytes > 0);
        var read = Assert.Single(table.Batches(new() { Pool = pool }).ToList());
        using (read)
        {
            for (int c = 0; c < batch.Schema.Count; c++)
                for (int row = 0; row < batch.Rows; row++)
                    Assert.Equal(batch[c].GetValue(row), read[c].GetValue(row));
            for (int row = 0; row < batch.Rows; row++)
                Assert.Equal(batch.Sources[row], read.Sources[row]);
            Assert.Equal(1, read.Sources[0].Output);
            Assert.Same(large, read["large"].Large()[1]);
        }
    }

    private sealed class Value : LargeValue
    {
        public override object Read() => new byte[] { 1, 2, 3 };
    }

    [Fact]
    public void WhoCanGiveMemoryBackIsAsked_UntilItFits_AndNotAfterItsRegistrationEnds()
    {
        var pool = new BatchPool(1000);
        var held = pool.Reserve(900);
        int asked = 0;
        var registration = pool.WhenShort(wanted =>
        {
            asked++;
            Assert.Equal(100, wanted);
            held.Dispose();
            return 900;
        });

        using (pool.Reserve(200))
            Assert.Equal((1, 200L), (asked, pool.Used));

        using var again = pool.Reserve(900);
        registration.Dispose();
        Assert.Throws<MemoryBudgetException>(() => pool.Reserve(200));
        Assert.Equal(1, asked);
    }

    [Fact]
    public void RowsMadeFromOneSourceRowKeepWhichTheyAre()
    {
        using var batch = new ColumnBatch(new DataSchema(new DataField("id", DataType.Int64)),
            [Make.Numbers<long>(BatchPool.Shared, 1, 2, 3)], sources: RowPositions.From(new(0, 5), new(0, 5, 1), new(0, 6)));

        using var gathered = batch.Gather([1, 2, -1]);

        Assert.Equal([new(0, 5, 1), new(0, 6, 0), new SourceRow(-1, -1)], Enumerable.Range(0, 3).Select(i => gathered.Sources[i]));
        Assert.Equal(new SourceRow(0, 5, 1), batch.Slice(1, 1).Sources[0]);
    }

    [Fact]
    public void AggregatorsWriteColumns_AndCanBeSavedAndLoaded()
    {
        var pool = Make.Pool(1 << 24);
        using var batch = Make.Batch(("x", Make.Numbers<int>(pool, 1, 5, null, 3)), ("w", Make.Text(pool, "b", "a", "b", null)));
        int[] groups = [0, 0, 1, 0];
        var numbers = new NumberStatistics("x");
        var words = new Vocabulary("w");
        long empty = numbers.Bytes + words.Bytes;
        numbers.Update(batch, groups);
        words.Update(batch, groups);

        Assert.Equal(2, numbers.Groups);
        Assert.True(numbers.Bytes + words.Bytes > empty);
        var columns = numbers.Finish(3, pool);
        Assert.Equal(numbers.Outputs.Select(o => o.Type), columns.Select(c => c.Type));
        Assert.Equal([3L, 0L, 0L], columns[0].Column<long>().Values.ToArray());
        Assert.Equal([0L, 1L, 0L], columns[1].Column<long>().Values.ToArray());
        Assert.Equal(3, columns[2].Column<double>()[0]);
        Assert.True(columns[2].IsMissing(1) && columns[2].IsMissing(2));
        var lists = words.Finish(3, pool);
        Assert.Equal(new[] { "b", "a" }, (string?[])lists[0].GetValue(0)!);
        Assert.Equal(new[] { "b" }, (string?[])lists[0].GetValue(1)!);
        Assert.Empty((Array)lists[0].GetValue(2)!);
        foreach (var column in columns.Concat(lists))
            column.Dispose();

        var loadedNumbers = Loaded(numbers, new NumberStatistics("x"));
        var loadedWords = Loaded(words, new Vocabulary("w"));
        Assert.Equal([numbers.Result(0), numbers.Result(1)], new[] { loadedNumbers.Result(0), loadedNumbers.Result(1) });
        Assert.Equal(words.Bytes, loadedWords.Bytes);
        loadedWords.Update(batch, groups);
        Assert.Equal(["b", "a"], new[] { loadedWords.Result(0)[0], loadedWords.Result(0)[1] });
        Assert.Throws<InvalidDataException>(() => Loaded(words, new NumberStatistics("x")));

        static T Loaded<T>(IAggregator from, T into) where T : IAggregator
        {
            var bytes = new MemoryStream();
            from.Save(new BinaryWriter(bytes));
            bytes.Position = 0;
            into.Load(new BinaryReader(bytes));
            return into;
        }
    }
}
