using HPD.ML.Abstractions;
using HPD.ML.Core;

namespace HPD.ML.Core.Tests;

public class LambdaTransformTests
{
    [Fact]
    public void Apply_MapsTheRows()
    {
        var source = Table.From(("V", new[] { 1, 2, 3 }));

        // Double every value
        var transform = new LambdaTransform(
            batch => new(batch.Schema,
                [ColumnData.From<int>([.. batch.Column<int>("V").Values.ToArray().Select(v => v * 2)])]),
            schema => schema);

        var result = transform.Apply(source);

        Assert.Equal([2, 4, 6], TestHelpers.CollectIntColumn(result, "V"));
    }

    [Fact]
    public void AStepThatChangesTheRowCount_IsRefused()
    {
        var transform = new LambdaTransform(batch => batch.Slice(0, 1), s => s);

        Assert.Contains("gave 1 rows for 3", Assert.Throws<InvalidOperationException>(
            () => transform.Apply(Table.From(("V", new[] { 1, 2, 3 }))).ToTable()).Message);
    }

    [Fact]
    public void GetOutputSchema_DelegatesToSchemaMapper()
    {
        var source = TestHelpers.CreateSimpleHandle();
        var transform = new LambdaTransform(b => b.Retain(), schema => schema);

        var output = transform.GetOutputSchema(source.Schema);
        Assert.Equal(source.Schema.Count, output.Count);
    }

    [Fact]
    public void Properties_PreservesRowCount()
    {
        var transform = new LambdaTransform(b => b.Retain(), s => s);
        Assert.True(transform.Properties.PreservesRowCount);
    }
}
