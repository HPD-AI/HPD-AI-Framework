namespace HPD.ML.Core.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Tests.Shared;

public class PredictOneTests
{
    private sealed record NoParameters : ILearnedParameters;

    private static Model ModelOf(ITransform transform) => new(transform, new NoParameters(), Contract: null);

    [Fact]
    public void GivesTheOutputRow_WithColumnTypesFromTheValues()
    {
        var model = ModelOf(new ColumnCopyTransform("Age", "Copy"));

        var row = model.PredictOne(("Age", 42f), ("City", "Paris"), ("Features", new[] { 1f, 2f })).ToTable().Batches[0];

        Assert.Equal(["Age:Float32", "City:Text", "Features:Vector(Float32, 2)", "Copy:Float32"],
            row.Schema.Fields.Select(c => $"{c.Name}:{c.Type}"));
        Assert.Equal(42f, row.Column<float>("Copy")[0]);
        Assert.Equal("Paris", row["City"].GetValue(0));
        Assert.Equal(new[] { 1f, 2f }, row["Features"].GetValue(0));
    }

    [Fact]
    public void TheRow_HasOnlyTheOutputColumns()
    {
        var row = ModelOf(ColumnSelectTransform.Drop("Age")).PredictOne(("Age", 42f), ("City", "Paris")).ToTable().Batches[0];

        Assert.False(row.Schema.TryGetIndex("Age", out _));
        Assert.Equal("Paris", row["City"].GetValue(0));
    }

    [Fact]
    public void TheRow_IsACopy_OfWhatWasGiven()
    {
        var features = new[] { 1f };
        var model = ModelOf(new LambdaTransform(b => b.Retain(), s => s));

        var result = model.PredictOne(("X", features)).ToTable().Batches[0];
        features[0] = 99;

        Assert.Equal(new[] { 1f }, result["X"].GetValue(0));
    }

    [Fact]
    public void ANullValue_IsAMissingValueOfTheTrainedColumn()
    {
        var trained = new DataSchema(new DataField("X", DataType.Int32));
        var model = new Model(new ColumnCopyTransform("X", "Y"), new NoParameters(), trained);

        var row = model.PredictOne(("X", null)).ToTable().Batches[0];

        Assert.Equal(DataType.Int32, row.Schema["Y"].Type);
        Assert.True(row["Y"].IsMissing(0));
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
        Assert.Contains("'X'", Assert.Throws<ArgumentException>(() => model.PredictOne(("X", null))).Message);
        Assert.Contains("'X'", Assert.Throws<ArgumentException>(() => model.PredictOne(("X", 1f), ("X", 2f))).Message);
        Assert.Contains("'X'", Assert.Throws<InvalidOperationException>(() => model.PredictOne(("Z", 1f))).Message);
    }

    private sealed class Stateful : ITransform
    {
        public TransformProperties Properties => new() { IsStateful = true };
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;
        public IDataHandle Apply(IDataHandle input) => input;
    }

    private sealed class DropAll : ITransform
    {
        public TransformProperties Properties => new() { PreservesRowCount = false };
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;
        public IDataHandle Apply(IDataHandle input) => input.Where(_ => false);
    }
}
