namespace HPD.ML.Core.Tests;

using HPD.ML.Abstractions;

public class PredictionTests
{
    private sealed record NoParameters : ILearnedParameters;

    private static Model Unchanged { get; } = new(new LambdaTransform(b => b.Retain(), s => s), new NoParameters(), Contract: null);

    private static readonly DateTime When = new(2025, 3, 4, 5, 6, 7);

    private static Prediction Row() => Unchanged.PredictOne(
        ("Score", 1.5f), ("Flag", true), ("Count", 3), ("When", When), ("Day", new DateOnly(2025, 1, 2)),
        ("Price", 1.25m), ("Text", "hi"), ("Bytes", new byte[] { 1, 2 }), ("Vector", new[] { 1f, 2f }));

    [Fact]
    public void Values_AreAskedWithTheirTypes()
    {
        var answer = Row();

        Assert.Equal(1.5f, answer.Get<float>("Score"));
        Assert.True(answer.Get<bool>("Flag"));
        Assert.Equal(3, answer.Get<int>("Count"));
        Assert.Equal(When, answer.Get<DateTime>("When"));
        Assert.Equal(new DateOnly(2025, 1, 2), answer.Get<DateOnly>("Day"));
        Assert.Equal(1.25m, answer.Get<decimal>("Price"));
        Assert.Equal("hi", answer.Get<string>("Text"));
        Assert.Equal([1, 2], answer.Get<byte[]>("Bytes"));
        Assert.Equal([1f, 2f], answer.Get<float[]>("Vector"));
        Assert.Equal([1f, 2f], answer.Get<float?[]>("Vector"));
        Assert.True(answer.TryGet("Score", out float score));
        Assert.Equal(1.5f, score);
        Assert.Equal(1, answer.ToTable().RowCount);
        Assert.Equal(9, answer.Schema.Count);
    }

    [Fact]
    public void TypedNames_AreAsked_WithoutSayingTheType()
    {
        var answer = Row();
        var score = new ColumnName<float>("Score");
        var vector = new ColumnName<float[]>("Vector");
        var text = new ColumnName<string>("Text");

        float number = answer.Get(score);
        Assert.Equal(1.5f, number);
        Assert.Equal(1.5f, answer.Get<float>(score));
        Assert.Equal([1f, 2f], answer.Get(vector));
        Assert.Equal("hi", answer.Get(text));
        Assert.True(answer.TryGet(score, out number));
        Assert.True(answer.TryGet(vector, out var values));
        Assert.Equal(2, values.Length);
        Assert.False(answer.IsMissing(score));
    }

    [Fact]
    public void AnArray_IsACopy()
    {
        var answer = Row();

        answer.Get<float[]>("Vector")[0] = 99;

        Assert.Equal(1f, answer.Get<float[]>("Vector")[0]);
    }

    [Fact]
    public void Categories_AreText()
    {
        var map = new CategoryMap(["no", "yes"]);
        var model = new Model(new LambdaTransform(b => b.Retain(), s => s), new NoParameters(),
            new DataSchema(new DataField("Label", DataType.Categorical(map))));
        var row = new Prediction(Table.From(("Label", ColumnData.FromArray(new[] { "yes" }, DataType.Categorical(map)))));

        Assert.Equal("yes", row.Get<string>("Label"));
        Assert.Equal("yes", row.Get(new ColumnName<Category>("Label")));
        Assert.True(row.TryGet(new ColumnName<Category>("Label"), out var value));
        Assert.Equal("yes", value);
    }

    [Fact]
    public void AnotherType_SaysWhichToAskFor()
    {
        var answer = Row();

        Assert.Contains("Get<float>", Assert.Throws<InvalidOperationException>(() => answer.Get<double>("Score")).Message);
        Assert.Contains("Get<float>", Assert.Throws<InvalidOperationException>(() => answer.Get<float?>("Score")).Message);
        Assert.Contains("Get<float[]>", Assert.Throws<InvalidOperationException>(() => answer.Get<int[]>("Vector")).Message);
        Assert.Contains("Get<int>", Assert.Throws<InvalidOperationException>(() => answer.TryGet("Count", out uint _)).Message);
        Assert.Contains("'Text'", Assert.Throws<InvalidOperationException>(() => answer.Get<float>("Text")).Message);
        Assert.Contains("Score", Assert.Throws<KeyNotFoundException>(() => answer.Get<float>("Nothing")).Message);
    }

    [Fact]
    public void AMissingValue_IsAskedAbout()
    {
        var answer = new Prediction(Table.From(("X", (Array)new float?[] { null })));

        Assert.True(answer.IsMissing("X"));
        Assert.False(answer.TryGet("X", out float _));
        Assert.Contains("IsMissing", Assert.Throws<InvalidOperationException>(() => answer.Get<float>("X")).Message);
        Assert.Throws<InvalidOperationException>(() => answer.TryGet("X", out int _));
    }

    [Fact]
    public void MissingValuesInAList_NeedNullableItems()
    {
        var answer = new Prediction(Table.From(
            ("Vector", ColumnData.FromArray(new[] { new float?[] { 1, null } }, DataType.Vector(DataType.Float32, 2))),
            ("List", ColumnData.FromArray(new[] { new uint[] { 7 } }, DataType.List(DataType.UInt32)))));

        Assert.Equal([1f, null], answer.Get<float?[]>("Vector"));
        Assert.False(answer.TryGet("Vector", out float[]? _));
        Assert.Contains("float?[]", Assert.Throws<InvalidOperationException>(() => answer.Get<float[]>("Vector")).Message);
        Assert.Equal([7u], answer.Get<uint[]>("List"));
        Assert.Throws<InvalidOperationException>(() => answer.Get<int[]>("List"));
    }

    [Fact]
    public void ARowOfData_IsAskedTheSameWay()
    {
        var score = new ColumnName<float>("Score");
        var vector = new ColumnName<float[]>("Vector");
        var text = new ColumnName<string>("Text");

        foreach (var row in Row().ToTable().Rows())
        {
            Assert.Equal(1.5f, row.Get<float>("Score"));
            Assert.Equal(1.5f, row.Get<float>(score));
            Assert.Equal(1.5f, row.Get(score));
            Assert.Equal("hi", row.Get<string>("Text"));
            Assert.Equal("hi", row.Get(text));
            Assert.Equal([1f, 2f], row.Get<float[]>("Vector"));
            Assert.Equal([1f, 2f], row.Get(vector).ToArray());
            Assert.Equal([1f, 2f], row.Get<float>(vector).ToArray());
            Assert.True(row.TryGet("Score", out float value));
            Assert.Equal(1.5f, value);
        }
    }
}
