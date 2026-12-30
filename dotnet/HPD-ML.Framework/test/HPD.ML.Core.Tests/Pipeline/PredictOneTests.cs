namespace HPD.ML.Core.Tests;

using HPD.ML.Abstractions;

public class PredictOneTests
{
    private sealed record NoParameters : ILearnedParameters;

    private static Model ModelOf(ITransform transform) => new(transform, new NoParameters(), Contract: null);

    [Fact]
    public void GivesTheOutputRow_WithColumnTypesFromTheValues()
    {
        var model = ModelOf(new ColumnCopyTransform("Age", "Copy"));

        var row = model.PredictOne(("Age", 42f), ("City", "Paris"), ("Features", new[] { 1f, 2f }));

        Assert.Equal(["Age:Single", "City:String", "Features:Single[]", "Copy:Single"],
            row.Schema.Columns.Select(c => $"{c.Name}:{c.Type.ClrType.Name}"));
        Assert.Equal(42f, row.GetValue<float>("Copy"));
        Assert.Equal("Paris", row.GetValue<string>("City"));
        Assert.Equal([1f, 2f], row.GetValue<float[]>("Features"));
    }

    [Fact]
    public void TheRow_HasOnlyTheOutputColumns()
    {
        var row = ModelOf(ColumnSelectTransform.Drop("Age")).PredictOne(("Age", 42f), ("City", "Paris"));

        Assert.False(row.TryGetValue<float>("Age", out _));
        Assert.Equal("Paris", row.GetValue<string>("City"));
    }

    [Fact]
    public void TheRow_StaysUsable_WhenTheModelReusesItsBuffers()
    {
        var shared = new Dictionary<string, object>();
        var features = new[] { 1f };
        var model = ModelOf(new LambdaTransform(row =>
        {
            shared["X"] = row.GetValue<float[]>("X");
            return new DictionaryRow(row.Schema, shared);
        }, s => s));

        var result = model.PredictOne(("X", features));
        features[0] = 99;
        shared.Clear();

        Assert.Equal([1f], result.GetValue<float[]>("X"));
    }

    [Fact]
    public void AStatefulModel_IsRefused()
        => Assert.Throws<NotSupportedException>(() => ModelOf(
            new ComposedTransform([new ColumnCopyTransform("X", "Y"), new Stateful()])).PredictOne(("X", 1f)));

    [Fact]
    public void ATransformThatDropsTheRow_IsReported()
    {
        var error = Assert.Throws<InvalidOperationException>(() => ModelOf(new DropAll()).PredictOne(("X", 1f)));
        Assert.Contains("no output", error.Message);
    }

    [Fact]
    public void BadValues_AreRefused()
    {
        var model = ModelOf(new ColumnCopyTransform("X", "Y"));

        Assert.Throws<ArgumentException>(() => model.PredictOne());
        Assert.Contains("'X'", Assert.Throws<ArgumentException>(() => model.PredictOne(("X", null!))).Message);
        Assert.Contains("'X'", Assert.Throws<ArgumentException>(() => model.PredictOne(("X", 1f), ("X", 2f))).Message);
        Assert.Contains("'X'", Assert.Throws<InvalidOperationException>(() => model.PredictOne(("Z", 1f))).Message);
    }

    private sealed class Stateful : ITransform
    {
        public TransformProperties Properties => new() { IsStateful = true };
        public ISchema GetOutputSchema(ISchema inputSchema) => inputSchema;
        public IDataHandle Apply(IDataHandle input) => input;
    }

    private sealed class DropAll : ITransform
    {
        public TransformProperties Properties => new() { PreservesRowCount = false };
        public ISchema GetOutputSchema(ISchema inputSchema) => inputSchema;
        public IDataHandle Apply(IDataHandle input) => new FilteredDataHandle(input, _ => false);
    }
}
