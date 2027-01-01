using HPD.ML.Core;

namespace HPD.ML.Core.Tests;

public class ColumnRenameTransformTests
{
    [Fact]
    public void GetOutputSchema_RenamesColumn()
    {
        var source = TestHelpers.CreateSimpleHandle();
        var transform = new ColumnRenameTransform("Id", "Identifier");
        var schema = transform.GetOutputSchema(source.Schema);

        Assert.NotNull(schema.Find("Identifier"));
        Assert.Null(schema.Find("Id"));
    }

    [Fact]
    public void Apply_DataAccessibleByNewName()
    {
        var source = Table.From(("Age", new int[] { 25, 30 }));
        var transform = new ColumnRenameTransform("Age", "Years");
        var result = transform.Apply(source);

        var values = TestHelpers.CollectIntColumn(result, "Years");
        Assert.Equal([25, 30], values);
    }

    [Fact]
    public void Apply_OldNameNotInSchema()
    {
        var source = Table.From(("Age", new int[] { 25 }));
        var transform = new ColumnRenameTransform("Age", "Years");
        var result = transform.Apply(source);

        // The schema no longer contains the old name
        Assert.Null(result.Schema.Find("Age"));
        Assert.NotNull(result.Schema.Find("Years"));
    }

    [Fact]
    public void MultipleRenames()
    {
        var source = TestHelpers.CreateThreeColumnHandle();
        var renames = new Dictionary<string, string> { ["A"] = "X", ["B"] = "Y" };
        var transform = new ColumnRenameTransform(renames);
        var schema = transform.GetOutputSchema(source.Schema);

        Assert.NotNull(schema.Find("X"));
        Assert.NotNull(schema.Find("Y"));
        Assert.NotNull(schema.Find("C")); // unchanged
        Assert.Null(schema.Find("A"));
        Assert.Null(schema.Find("B"));
    }

    [Fact]
    public void SingleArgConstructor()
    {
        var transform = new ColumnRenameTransform("old", "new_name");
        var source = Table.From(("old", new int[] { 1 }));
        var schema = transform.GetOutputSchema(source.Schema);

        Assert.NotNull(schema.Find("new_name"));
    }
}
