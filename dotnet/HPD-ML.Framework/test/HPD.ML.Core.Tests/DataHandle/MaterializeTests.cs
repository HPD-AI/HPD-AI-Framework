namespace HPD.ML.Core.Tests;

using HPD.ML.Abstractions;

/// <summary>Every handle that copies its rows keeps the schema and the exact values.</summary>
public class MaterializeTests
{
    private const int Count = 6;

    /// <summary>
    /// A vector declared by its element type, as one-hot encoding does; text with a null; a nullable and a
    /// plain int column with a missing value; and ordinary numbers.
    /// </summary>
    private static readonly Schema TableSchema = new([
        new Column("Id", FieldType.Scalar<int>()),
        new Column("Vector", FieldType.Vector<float>(2), AnnotationSet.Empty.With("role:KeyValues", new[] { "a", "b" })),
        new Column("Text", FieldType.Scalar<string>()),
        new Column("Maybe", FieldType.Scalar<int?>()),
        new Column("Gap", FieldType.Scalar<int>()),
        new Column("Array", new FieldType(typeof(float[])))
    ]);

    private static Dictionary<string, object> Values(int id) => new()
    {
        ["Id"] = id,
        ["Vector"] = new float[] { id, -id },
        ["Text"] = id == 1 ? null! : $"t{id}",
        ["Maybe"] = id == 2 ? null! : id * 10,
        ["Gap"] = id == 3 ? null! : id * 100,
        ["Array"] = new float[] { id }
    };

    private static CursorDataHandle Lazy(int first = 0, int count = Count) => new(TableSchema, _ => new RowsCursor(
        Enumerable.Range(first, count).Select(i => (IRow)new DictionaryRow(TableSchema, Values(i)))), count);

    private static readonly Dictionary<string, Func<IDataHandle>> Handles = new()
    {
        ["cursor"] = () => Lazy(),
        ["filter"] = () => new FilteredDataHandle(Lazy(count: 10), r => r.GetValue<int>("Id") < Count),
        ["concatenate"] = () => new ConcatenatedDataHandle(Lazy(count: 2), Lazy(first: 2, count: 4)),
        ["cache"] = () => new CachedDataHandle(Lazy()),
        ["transformed"] = () => new TransformedDataHandle(Lazy(), new LambdaTransform(r => r, s => s)),
        ["split, train"] = () => DataHandleSplitter.TrainTestSplit(Lazy(), testFraction: 0, seed: 1).Train,
        ["split, test"] = () => DataHandleSplitter.TrainTestSplit(Lazy(), testFraction: 1, seed: 1).Test,
        ["shuffle"] = () => new ShuffledDataHandle(Lazy(), seed: 1),
        ["shuffle twice"] = () => new ShuffledDataHandle(new ShuffledDataHandle(Lazy(), seed: 1), seed: 2),
    };

    public static TheoryData<string> Names => [.. Handles.Keys];

    [Theory]
    [MemberData(nameof(Names))]
    public void Materialize_KeepsTheSchemaAndEveryValue(string name)
    {
        var data = Handles[name]().Materialize();

        Assert.Equal(TableSchema.Columns, data.Schema.Columns);
        Assert.Equal(Count, data.RowCount);
        var ids = new List<int>();
        using var cursor = data.GetCursor(TableSchema.Columns.Select(c => c.Name));
        while (cursor.MoveNext())
        {
            int id = cursor.Current.GetValue<int>("Id");
            ids.Add(id);
            foreach (var (column, expected) in Values(id))
                Assert.Equal(expected, cursor.Current.GetValue<object>(column));
        }
        Assert.Equal(Enumerable.Range(0, Count), ids.Order());
        Assert.True(name.StartsWith("shuffle") != ids.SequenceEqual(ids.Order()), "Unexpected row order.");
        Assert.True(data.TryGetColumnBatch<int>("Id", 0, Count, out _));
    }

    [Fact]
    public void Materialize_NoRows_KeepsTheColumnTypes()
    {
        var data = Lazy(count: 0).Materialize();
        Assert.Equal(0, data.RowCount);
        Assert.True(data.TryGetColumnBatch<int>("Id", 0, 0, out _));
    }

    [Fact]
    public void CrossValidation_AndShuffle_OfAMaterializedTable_ReadEveryRowOnce()
    {
        var folds = DataHandleSplitter.CrossValidationSplit(Lazy(), folds: 3, seed: 1);
        Assert.Equal(Enumerable.Range(0, Count),
            folds.SelectMany(f => TestHelpers.CollectIntColumn(f.Test.Materialize(), "Id")).Order());
    }

    [Fact]
    public void FromEnumerable_AcceptsAVectorColumn_AndStillConvertsToTheDeclaredType()
    {
        var schema = new SchemaBuilder().AddVectorColumn<float>("V", 2).AddColumn<double>("D").Build();
        var data = InMemoryDataHandle.FromEnumerable([1, 2], i => new() { ["V"] = new float[] { i, i }, ["D"] = i }, schema);

        using var cursor = data.GetCursor(["V", "D"]);
        Assert.True(cursor.MoveNext());
        Assert.Equal([1f, 1f], cursor.Current.GetValue<float[]>("V"));
        Assert.True(data.TryGetColumnBatch<double>("D", 0, 2, out _));
    }

    private sealed class RowsCursor(IEnumerable<IRow> rows) : IRowCursor
    {
        private readonly IEnumerator<IRow> _rows = rows.GetEnumerator();
        public IRow Current => _rows.Current;
        public bool MoveNext() => _rows.MoveNext();
        public void Dispose() => _rows.Dispose();
    }
}
