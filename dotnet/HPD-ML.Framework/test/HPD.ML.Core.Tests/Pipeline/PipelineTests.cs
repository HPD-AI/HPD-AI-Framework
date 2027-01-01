using HPD.ML.Abstractions;
using HPD.ML.Core;

namespace HPD.ML.Core.Tests;

public class PipelineTests
{
    [Fact]
    public void Pipeline_FromColumns_Select_Rename_Read()
    {
        var source = TestHelpers.CreateThreeColumnHandle(3);

        var pipeline = new ComposedTransform([
            ColumnSelectTransform.Keep("A", "B"),
            new ColumnRenameTransform("A", "X"),
        ]);

        var result = pipeline.Apply(source);

        Assert.Equal(2, result.Schema.Count);
        Assert.NotNull(result.Schema.Find("X"));
        Assert.NotNull(result.Schema.Find("B"));

        var xs = TestHelpers.CollectIntColumn(result, "X");
        Assert.Equal([0, 1, 2], xs);
    }

    [Fact]
    public void Pipeline_FromColumns_Filter_Materialize()
    {
        var source = TestHelpers.CreateSimpleHandle(10);
        var filtered = source.Where(new ColumnName<int>("Id") < 5);
        var materialized = filtered.ToTable();

        Assert.Equal(5L, materialized.RowCount);
        var ids = TestHelpers.CollectIntColumn(materialized, "Id");
        Assert.Equal([0, 1, 2, 3, 4], ids);
    }

    [Fact]
    public void Pipeline_Split_TrainTransform_Score()
    {
        var source = TestHelpers.CreateSimpleHandle(100);
        var (train, test) = source.Split(0.2, seed: 42);

        // Apply a transform only to the test set
        var transform = ColumnSelectTransform.Keep("Id");
        var scored = transform.Apply(test);

        Assert.Single(scored.Schema.Fields);
        Assert.Equal("Id", scored.Schema[0].Name);
        Assert.Equal(20L, scored.RowCount);
    }

    [Fact]
    public void Pipeline_Concatenate_Shuffle_Read()
    {
        var a = Table.From(("Id", new[] { 0, 1, 2, 3, 4 }));
        var b = Table.From(("Id", new[] { 5, 6, 7, 8, 9 }));

        using var all = a.Concat(b).ToTable();
        var ids = TestHelpers.CollectIntColumn(all.ToTable(new() { Order = Order.FullShuffle(42) }), "Id");

        Assert.Equal(10, ids.Count);
        Assert.Equal(Enumerable.Range(0, 10).ToHashSet(), ids.ToHashSet());
    }

    [Fact]
    public void Pipeline_Cached_DoesNotReadAgain()
    {
        int reads = 0;
        var cached = new CachedTable(new Watched(TestHelpers.CreateSimpleHandle(5), _ => reads++));

        cached.ReadValues("Id");
        cached.ReadValues("Id");

        Assert.Equal(1, reads);
    }

    [Fact]
    public void Pipeline_Schema_Table_ColumnCopy()
    {
        var schema = new DataSchema(new DataField("Id", DataType.Int32), new DataField("Score", DataType.Float32));
        var handle = Table.From(schema, [new ColumnBatch(schema,
            [ColumnData.From<int>([1, 2, 3]), ColumnData.From<float>([10f, 20f, 30f])])]);

        var transform = new ColumnCopyTransform("Score", "Score_backup");
        var result = transform.Apply(handle);

        var scores = TestHelpers.CollectFloatColumn(result, "Score");
        var backups = TestHelpers.CollectFloatColumn(result, "Score_backup");
        Assert.Equal(scores, backups);
    }
}
