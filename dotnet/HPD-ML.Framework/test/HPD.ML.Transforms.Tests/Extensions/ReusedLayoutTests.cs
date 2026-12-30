namespace HPD.ML.Transforms.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>A step keeps what it derives from a schema. Another schema must not be given what was kept.</summary>
public class ReusedLayoutTests
{
    private static object?[] Row(ITransform step, IDataHandle rows)
    {
        var given = step.Apply(rows);
        using var cursor = given.GetCursor(given.Schema.Columns.Select(c => c.Name));
        Assert.True(cursor.MoveNext());
        return [.. given.Schema.Columns.Select(c => (object?)(c.Name == "Both"
            ? string.Join(",", cursor.Current.GetValue<float[]>(c.Name))
            : c.Name == "Note" ? cursor.Current.GetValue<string>(c.Name) : cursor.Current.GetValue<float>(c.Name)))];
    }

    [Fact]
    public void AStepKeepsWhatItWasMadeWith_WhenTheListGivenToItChanges()
    {
        string[] kept = ["A"];
        var step = ColumnSelectTransform.Keep(kept);
        var rows = InMemoryDataHandle.FromColumns(("A", new[] { 1f }), ("B", new[] { 2f }));
        Assert.Equal([1f], Row(step, rows));

        kept[0] = "B";

        Assert.Equal([1f], Row(step, rows));
        Assert.Equal(["A"], step.Columns);
    }

    [Fact]
    public void OneStep_GivenRowsOfAnotherShape_FollowsThem()
    {
        var step = ITransform.Concatenate("Both", "A", "B");
        var plain = InMemoryDataHandle.FromColumns(("A", new[] { 1f }), ("B", new[] { 2f }));
        var noted = InMemoryDataHandle.FromColumns(
            ("Note", new[] { "x" }), ("B", new[] { 4f }), ("A", new[] { 3f }));

        for (int round = 0; round < 3; round++)
        {
            Assert.Equal([1f, 2f, "1,2"], Row(step, plain));
            Assert.Equal(["x", 4f, 3f, "3,4"], Row(step, noted));
        }
    }
}
