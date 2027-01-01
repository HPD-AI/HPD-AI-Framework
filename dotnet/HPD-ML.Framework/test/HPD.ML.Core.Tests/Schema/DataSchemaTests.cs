using HPD.ML.Abstractions;
using HPD.ML.Core;

namespace HPD.ML.Core.Tests;

public class DataSchemaTests
{
    private static DataSchema TwoColumns(string a = "A", string b = "B")
        => new(new DataField(a, DataType.Int32), new DataField(b, DataType.Float32));

    [Fact]
    public void HiddenColumns_AreNotFoundByName()
    {
        var schema = new DataSchema(
            new DataField("Visible", DataType.Int32),
            new DataField("Hidden", DataType.Int32, IsHidden: true),
            new DataField("Also Visible", DataType.Float32));

        Assert.NotNull(schema.Find("Visible"));
        Assert.Null(schema.Find("Hidden"));
        Assert.True(schema.TryGetIndex("Also Visible", out int at));
        Assert.Equal(2, at);
    }

    [Fact]
    public void ANameMeansTheLastColumnThatHasIt()
    {
        var schema = new DataSchema(new DataField("x", DataType.Int32), new DataField("x", DataType.Float32));

        Assert.Equal(DataType.Float32, schema["x"].Type);
    }

    [Fact]
    public void AMissingColumn_IsNullOrNamed()
    {
        Assert.Null(TwoColumns().Find("Missing"));
        Assert.Contains("'Missing'", Assert.Throws<KeyNotFoundException>(() => TwoColumns()["Missing"]).Message);
    }

    [Fact]
    public void Merge_OfDisjointSchemas_ConcatenatesColumns()
    {
        var merged = TwoColumns("A", "B").Merge(TwoColumns("C", "D"), ConflictPolicy.ErrorOnConflict);

        Assert.Equal(["A", "B", "C", "D"], merged.Fields.Select(f => f.Name));
    }

    [Fact]
    public void Merge_LastWriterWins_ReplacesAndAudits()
    {
        var left = new DataSchema(new DataField("X", DataType.Int32));

        var field = left.With(new DataField("X", DataType.Float32))["X"];

        Assert.Equal(DataType.Float32, field.Type);
        Assert.True(field.Annotations.TryGetValue<string>("schema:shadowed-type", out var shadowed));
        Assert.Equal("Int32", shadowed);
        Assert.Throws<InvalidOperationException>(
            () => left.Merge(new DataSchema(new DataField("X", DataType.Float32)), ConflictPolicy.ErrorOnConflict));
    }

    [Fact]
    public void Merge_TakesTheLowerLevel()
    {
        var left = new DataSchema(new DataField("A", DataType.Int32));
        var right = new DataSchema(new DataField("B", DataType.Int32)) { Level = RefinementLevel.Approximate };

        Assert.Equal(RefinementLevel.Approximate, left.Merge(right, ConflictPolicy.ErrorOnConflict).Level);
        Assert.Equal(RefinementLevel.Exact, left.Level);
    }

    [Fact]
    public void CheckSameColumns_TakesOnlyTheSameNamesAndTypesInOrder()
    {
        var left = TwoColumns();
        left.CheckSameColumns(TwoColumns());

        Assert.Throws<InvalidOperationException>(() => left.CheckSameColumns(new(new DataField("A", DataType.Int32))));
        Assert.Throws<InvalidOperationException>(() => left.CheckSameColumns(TwoColumns("A", "C")));
        Assert.Throws<InvalidOperationException>(() => left.CheckSameColumns(
            new(new DataField("A", DataType.Int32), new DataField("B", DataType.Float64))));
    }

    [Fact]
    public void IsRefinementOf_NeedsAHigherLevelAndTheColumns()
    {
        var exact = TwoColumns().With(new DataField("C", DataType.Float64));
        var approximate = new DataSchema(TwoColumns().Fields) { Level = RefinementLevel.Approximate };

        Assert.True(exact.IsRefinementOf(approximate));
        Assert.False(exact.IsRefinementOf(exact));
        Assert.False(new DataSchema(new DataField("A", DataType.Int32)).IsRefinementOf(approximate));
    }

    [Fact]
    public void AField_HasNoAnnotations_AndIsShown_UnlessSaid()
    {
        var field = new DataField("Name", DataType.Int32);

        Assert.Empty(field.Annotations.Keys);
        Assert.False(field.IsHidden);
        Assert.Equal(field, new DataField("Name", DataType.Int32));
        var said = new DataField("Label", DataType.Float32, AnnotationSet.Empty.With("role:Label", true), IsHidden: true);
        Assert.True(said.Annotations.TryGetValue<bool>("role:Label", out var role) && role);
        Assert.True(said.IsHidden);
    }

    [Fact]
    public void Types_AreComparedByValue_AndVectorsHaveShapes()
    {
        Assert.Equal(DataType.Vector(DataType.Float32, 3, 4), DataType.Vector(DataType.Float32, 3, 4));
        Assert.NotEqual(DataType.Vector(DataType.Float32, 12), DataType.Vector(DataType.Float32, 3, 4));
        Assert.Equal([3, 4], DataType.Vector(DataType.Float32, 3, 4).Shape);
        Assert.Equal(DataType.Float32, DataType.From(typeof(float?)));
        Assert.Equal(DataType.Timestamp(TimeUnit.Microsecond, "UTC"), DataType.From(typeof(DateTimeOffset)));
        Assert.Throws<NotSupportedException>(() => DataType.From(typeof(char)));
    }
}
