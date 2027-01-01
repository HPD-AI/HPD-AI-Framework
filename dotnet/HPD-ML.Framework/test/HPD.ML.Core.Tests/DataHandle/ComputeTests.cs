using System.Runtime.CompilerServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

namespace HPD.ML.Core.Tests;

/// <summary>A step names the columns it computes. The others are shared, and the results do not depend on how they are read.</summary>
public class ComputeTests
{
    private const int Rows = 20_000; // several blocks

    private static readonly int[] Ids = [.. Enumerable.Range(0, Rows)];
    private static readonly string[] Texts = [.. Ids.Select(i => $"t{i}")];
    private static Table Data() => Table.From(("Id", Ids), ("Text", Texts));

    private static IDataHandle Add(IDataHandle input, string name, string read, Func<int, int> compute)
        => input.Compute([new(name, DataType.Int32)], [read], batch =>
        {
            var values = batch.Column<int>(read).Values;
            var result = new int[values.Length];
            for (int i = 0; i < result.Length; i++)
                result[i] = compute(values[i]);
            return [ColumnData.From<int>(result)];
        });

    private static IDataHandle Twice(IDataHandle input) => Add(input, "Twice", "Id", id => id * 2);

    [Fact]
    public void ColumnsThatAStepDoesNotChange_AreShared()
    {
        using var source = Data();
        var twice = Twice(source);
        var renamed = new ColumnRenameTransform("Text", "Words").Apply(twice);
        var copied = new ColumnCopyTransform("Id", "Same").Apply(renamed);
        using var kept = ColumnSelectTransform.Drop("Twice").Apply(copied).ToTable();

        Assert.Equal(["Id", "Words", "Same"], kept.Schema.Fields.Select(c => c.Name));
        ref int original = ref Unsafe.AsRef(in source.Batches[0].Column<int>("Id").Values[0]);
        Assert.True(Unsafe.AreSame(ref original, ref Unsafe.AsRef(in kept.Batches[0].Column<int>("Id").Values[0])));
        Assert.True(Unsafe.AreSame(ref original, ref Unsafe.AsRef(in kept.Batches[0].Column<int>("Same").Values[0])));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(999)]
    [InlineData(4096)]
    public void AnyBatchSize_GivesTheSameValues(int rows)
    {
        var steps = Add(Twice(Data()), "Half", "Twice", twice => twice / 4);

        var given = new List<int>();
        foreach (var batch in steps.Batches(new() { BatchRows = rows, Columns = ["Half"] }))
            using (batch)
                given.AddRange(batch.Column<int>("Half").Values);

        Assert.Equal(Ids.Select(i => i * 2 / 4), given);
    }

    [Fact]
    public void AColumnCanBeReplacedByOneThatIsComputedFromIt()
    {
        var data = Add(Add(Data(), "Id", "Id", id => id + 1), "Id", "Id", id => id * 10);

        Assert.Equal(Ids.Select(i => (i + 1) * 10), data.Values<int>("Id"));
        Assert.Equal(["Id", "Text"], data.Schema.Fields.Select(c => c.Name));
        Assert.Equal(0, Ids[0]); // the caller's own array is not written to
    }

    [Fact]
    public void OnlyWhatIsAskedFor_IsReadAndComputed_AndOnlyWhenAsked()
    {
        var asked = new List<IReadOnlyList<string>>();
        int computed = 0;
        var data = Add(new Watched(Data(), o => asked.Add(o.Columns!)), "New", "Id", id => { Interlocked.Increment(ref computed); return id; });

        Assert.Equal((0, 0), (asked.Count, computed));
        data.Values<string>("Text");
        Assert.Equal(["Text"], asked.Single());
        Assert.Equal(0, computed);

        data.Values<int>("New");
        Assert.Equal(["Id"], asked[1]);
        Assert.Equal(Rows, computed);
    }

    [Fact]
    public void SeveralSteps_ReadTheirSourceOnce()
    {
        int reads = 0;
        var data = Add(Twice(new Watched(Data(), _ => reads++)), "Four", "Twice", twice => twice * 2).ToTable();

        Assert.Equal(1, reads);
        Assert.Equal(Rows, data.RowCount);
    }

    [Fact]
    public void SeveralColumns_AreComputedTogether()
    {
        int computed = 0;
        var data = Data().Compute([new("Sum", DataType.Int64), new("Even", DataType.Bool)], ["Id"], batch =>
        {
            Interlocked.Add(ref computed, batch.Rows);
            long[] sums = [.. batch.Column<int>("Id").Values.ToArray().Select(id => id + 1L)];
            return [ColumnData.From<long>(sums), ColumnData.From<bool>([.. sums.Select(sum => sum % 2 == 0)])];
        }).ToTable();

        Assert.Equal(Rows, computed);
        Assert.Equal(Ids.Select(i => i + 1L), data.Values<long>("Sum"));
        Assert.Equal(Ids.Select(i => i % 2 == 1), data.Values<bool>("Even"));
        Assert.Equal(["Id", "Text", "Sum", "Even"], data.Schema.Fields.Select(c => c.Name));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(700)]
    [InlineData(9000)]
    public void IfSeveralRowsFail_TheFirstIsReported_AfterTheBatchesBeforeIt(int first)
    {
        var data = Add(Data(), "New", "Id", id => id >= first ? throw new InvalidOperationException($"row {id}") : id);

        for (int again = 0; again < 20; again++)
        {
            int given = 0;
            var error = Assert.Throws<InvalidOperationException>(() =>
            {
                foreach (var batch in data.Batches(new() { BatchRows = 4096 }))
                    using (batch)
                        given += batch.Rows;
            });
            Assert.Equal($"row {first}", error.Message);
            Assert.Equal(first / 4096 * 4096, given);
        }
    }

    [Fact]
    public void ReadingCanBeCancelled_BetweenBatches()
    {
        using var cancel = new CancellationTokenSource();
        int batches = 0;
        Assert.ThrowsAny<OperationCanceledException>(() =>
        {
            foreach (var batch in Twice(Data()).Batches(ct: cancel.Token))
                using (batch)
                {
                    batches++;
                    cancel.Cancel();
                }
        });
        Assert.Equal(1, batches);
    }

    [Fact]
    public void WithOneThread_NothingIsComputedAhead()
    {
        int computed = 0;
        var data = Add(Data(), "New", "Id", id => { computed++; return id; });

        using var batch = data.Batches(new() { Threads = 1 }).First();

        Assert.Equal(4096, computed);
    }

    [Fact]
    public void AValueThatIsReadLate_IsPassedOnAndNotRead()
    {
        LargeValue[] photos = [new Unreadable(), new Unreadable()];
        using var table = Table.From(("Id", ColumnData.From<int>([1, 2])), ("Photo", ColumnData.Large(DataType.Bytes, photos)));

        using var passed = Twice(table).ToTable();

        Assert.Same(photos[0], passed.Batches[0]["Photo"].Large()[0]);
    }

    private sealed class Unreadable : LargeValue
    {
        public override object Read() => throw new InvalidOperationException("It was read.");
    }

    [Fact]
    public void LargeNumbers_AreReadWhereTheyAreFeatures()
    {
        var type = DataType.Vector(DataType.Float32, 2);
        using var table = Table.From(("Pixels", ColumnData.Large(type, [new Pixels(1, 2), new Pixels(3, 4)])));

        var features = table.ReadFeatures("Pixels");

        Assert.Equal((2, 2), (features.Rows, features.Width));
        Assert.Equal([1f, 2f, 3f, 4f], features.Values);
        Assert.Null(new ColumnRequirement("Pixels", ColumnKind.Features).FindProblem(table.Schema));
    }

    private sealed class Pixels(params float[] values) : LargeValue
    {
        public override object Read() => values.ToArray();
    }

    [Fact]
    public void RowsStay_WhenNoColumnIsLeft()
    {
        Assert.Equal(Rows, ColumnSelectTransform.Drop("Id", "Text").Apply(Data()).ToTable().RowCount);
        Assert.Equal(0, Twice(Table.From(("Id", Array.Empty<int>()))).ToTable().RowCount);
    }

    [Fact]
    public void ABatch_StaysAsItIs_AndHasNoColumnThatWasLeftOut()
    {
        var batches = ColumnSelectTransform.Keep("Twice").Apply(Twice(Data())).Batches().ToList();

        Assert.Equal(Ids.Select(i => 2 * i), batches.SelectMany(b => b.Column<int>("Twice").Values.ToArray()));
        Assert.Throws<KeyNotFoundException>(() => batches[0]["Id"]);
        batches.ForEach(b => b.Dispose());
    }

    [Fact]
    public void AStepThatGivesTheWrongColumns_IsRefused()
    {
        var wrongCount = Data().Compute([new("A", DataType.Int32), new("B", DataType.Int32)], ["Id"], b => [b["Id"].Retain()]);
        var wrongType = Data().Compute([new("A", DataType.Float32)], ["Id"], b => [b["Id"].Retain()]);

        Assert.Contains("computes 2 columns", Assert.Throws<InvalidOperationException>(() => wrongCount.ToTable()).Message);
        Assert.Contains("holds Int32", Assert.Throws<ArgumentException>(() => wrongType.ToTable()).Message);
    }
}
