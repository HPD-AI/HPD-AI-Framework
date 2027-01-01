using System.Buffers;
using System.Buffers.Binary;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

namespace HPD.ML.Core.Tests;

/// <summary>A step that carries state from row to row, as data and as a session.</summary>
public class ScanTests
{
    /// <summary>Adds to each X the sum of those before it.</summary>
    private sealed class RunningSum : IScanTransform<long>, IRequiresColumns, IStateSerializer<long>
    {
        public TransformProperties Properties => new() { IsStateful = true, RequiresOrdering = true };
        IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => [new("X", ColumnKind.Number)];
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(new DataField("Sum", DataType.Int64));
        public IDataHandle Apply(IDataHandle input) => input.Scan(this);
        public long InitializeState() => 0;
        public IStateSerializer<long> StateSerializer => this;

        public (long NextState, ColumnBatch Output) Process(long state, ColumnBatch rows)
        {
            var x = rows.Column<int>("X").Values;
            var sums = new long[rows.Rows];
            for (int i = 0; i < sums.Length; i++)
                sums[i] = state += x[i];
            return (state, rows.With((new DataField("Sum", DataType.Int64), ColumnData.From<long>(sums))));
        }

        public void Serialize(long state, IBufferWriter<byte> destination)
        {
            BinaryPrimitives.WriteInt64LittleEndian(destination.GetSpan(8), state);
            destination.Advance(8);
        }

        public long Deserialize(ReadOnlySequence<byte> source) => BinaryPrimitives.ReadInt64LittleEndian(source.FirstSpan);
    }

    private static Table Numbers(params int[] x) => Table.From(("X", x));

    private static Model Model() => new(new RunningSum(), new None(), Numbers(1).Schema);

    private sealed record None : ILearnedParameters;

    [Fact]
    public void Apply_CarriesTheStateAcrossBatches_AndStartsAfreshEachPass()
    {
        var data = new RunningSum().Apply(Numbers(1, 2, 3).Concat(Numbers(4, 5)));

        Assert.Equal([1L, 3L, 6L, 10L, 15L], data.Values<long>("Sum"));
        Assert.Equal([1L, 3L, 6L, 10L, 15L], data.Values<long>("Sum"));
        Assert.Equal([15L], data.Where(new ColumnName<long>("Sum") > 10).Values<long>("Sum"));
    }

    [Fact]
    public void ASession_GoesOnWhereItWas_AlsoAfterSaveAndRestore()
    {
        var session = Model().OpenSession();

        Assert.Equal([1L, 3L], session.Push(Numbers(1, 2)).Values<long>("Sum"));
        var saved = session.Save();
        Assert.Equal([6L], session.Push(Numbers(3)).Values<long>("Sum"));

        var other = Model().OpenSession();
        other.Restore(saved);
        Assert.Equal(2, other.Rows);
        var after = other.Push(Numbers(10));
        Assert.Equal([13L], after.Values<long>("Sum"));
        Assert.Equal(["Sum"], after.Schema.Fields.Select(f => f.Name));
    }

    [Fact]
    public void APushThatFails_LeavesTheSessionAsItWas()
    {
        var session = Model().OpenSession();
        session.Push(Numbers(1));

        Assert.ThrowsAny<InvalidOperationException>(() => session.Push(Numbers(2, 3).Where(
            row => throw new InvalidOperationException("broken"))));

        var next = session.Push(Numbers(5));
        Assert.Equal([6L], next.Values<long>("Sum"));
        Assert.Equal(2, session.Rows);
    }
}
