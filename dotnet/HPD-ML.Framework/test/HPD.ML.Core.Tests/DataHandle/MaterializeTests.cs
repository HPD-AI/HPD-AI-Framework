using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

namespace HPD.ML.Core.Tests;

/// <summary>Every way of copying rows keeps the schema and the exact values.</summary>
public class MaterializeTests
{
    private const int Count = 6;

    /// <summary>A vector with an annotation, text with a missing value, two whole numbers with one, and lists.</summary>
    private static readonly DataSchema Columns = new(
        new DataField("Id", DataType.Int32),
        new DataField("Vector", DataType.Vector(DataType.Float32, 2), AnnotationSet.Empty.With("role:KeyValues", new[] { "a", "b" })),
        new DataField("Text", DataType.Text),
        new DataField("Maybe", DataType.Int32),
        new DataField("Gap", DataType.Int64),
        new DataField("List", DataType.List(DataType.Float32)));

    private static object?[] Values(int id) =>
    [
        id,
        new float[] { id, -id },
        id == 1 ? null : $"t{id}",
        id == 2 ? null : (object)(id * 10),
        id == 3 ? null : (object)(id * 100L),
        Enumerable.Repeat((float)id, id % 3).ToArray()
    ];

    private static IDataHandle Lazy(int first = 0, int count = Count) => new Stream(Columns, first, count);

    private static readonly Dictionary<string, Func<Table>> Ways = new()
    {
        ["stream"] = () => Lazy().ToTable(),
        ["batches of one"] = () => Lazy().ToTable(new() { BatchRows = 1 }),
        ["filter"] = () => Lazy(count: 10).Where(new ColumnName<int>("Id") < Count).ToTable(),
        ["concatenate"] = () => Lazy(count: 2).Concat(Lazy(first: 2, count: 4)).ToTable(),
        ["cache"] = () => new CachedTable(Lazy()).ToTable(),
        ["transformed"] = () => new LambdaTransform(b => b.Retain(), s => s).Apply(Lazy()).ToTable(),
        ["split, train"] = () => Lazy().Split(0, seed: 1).Train.ToTable(),
        ["split, test"] = () => Lazy().Split(1, seed: 1).Test.ToTable(),
        ["shuffle"] = () => Lazy().ToTable().ToTable(new() { Order = Order.FullShuffle(1) }),
        ["shuffle twice"] = () => Lazy().ToTable().ToTable(new() { Order = Order.FullShuffle(1) })
            .ToTable(new() { Order = Order.FullShuffle(2) }),
    };

    public static TheoryData<string> Names => [.. Ways.Keys];

    [Theory]
    [MemberData(nameof(Names))]
    public void ATable_KeepsTheSchemaAndEveryValue(string name)
    {
        using var data = Ways[name]();

        Assert.Equal(Columns.Fields, data.Schema.Fields);
        Assert.Equal(Count, data.RowCount);
        var rows = data.AllRows();
        Assert.All(rows, row => Assert.Equal(Values((int)row[0]!), row));
        var ids = rows.Select(row => (int)row[0]!).ToList();
        Assert.Equal(Enumerable.Range(0, Count), ids.Order());
        Assert.True(name.StartsWith("shuffle") != ids.SequenceEqual(ids.Order()), "Unexpected row order.");
    }

    [Fact]
    public void ATableOfNoRows_KeepsTheColumnTypes()
    {
        using var data = Lazy(count: 0).ToTable();

        Assert.Equal(0, data.RowCount);
        Assert.Equal(Columns.Fields, data.Schema.Fields);
    }

    [Fact]
    public void CrossValidation_OfAStream_ReadsEveryRowOnce()
    {
        var folds = Lazy().Folds(3, seed: 1);

        Assert.Equal(Enumerable.Range(0, Count), folds.SelectMany(f => f.Test.Values<int>("Id")).Order());
    }

    /// <summary>A source of one's own, which gives batches of two rows.</summary>
    private sealed class Stream(DataSchema schema, int first, int count) : StreamNode
    {
        public override DataSchema Schema => schema;

        public override async IAsyncEnumerable<ColumnBatch> ReadBatchesAsync(
            IReadOnlyList<int> columns, BatchPool pool, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
        {
            await Task.Yield();
            for (int start = first; start < first + count; start += 2)
            {
                var rows = Enumerable.Range(start, Math.Min(2, first + count - start)).Select(Values).ToList();
                var data = columns.Select(c => ColumnData.FromArray(rows.Select(r => r[c]).ToArray(), schema[c].Type, pool)).ToArray();
                yield return new ColumnBatch(new(columns.Select(c => schema[c])), data, rows.Count);
            }
        }
    }
}
