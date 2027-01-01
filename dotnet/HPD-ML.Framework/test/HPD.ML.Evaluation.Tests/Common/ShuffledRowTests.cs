namespace HPD.ML.Evaluation.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

public sealed class ShuffledRowTests : RowContractTests
{
    protected override IDataHandle RowWith(object? value, DataType type)
    {
        using var data = Table.From((Column, ColumnData.FromArray(new[] { value }, type)));
        return PermutationFeatureImportance.Shuffled(data, Column, seed: 1);
    }

    [Fact]
    public void PhotosAreNotRead_WhenTheyAreOnlyMoved()
    {
        using var data = Table.From(("X", ColumnData.Large(DataType.Bytes, [new Unreadable()])));

        using var shuffled = PermutationFeatureImportance.Shuffled(data, "X", seed: 1);

        Assert.NotNull(shuffled.Batches[0]["X"].Large()[0]);
    }

    private sealed class Unreadable : LargeValue
    {
        public override object Read() => throw new InvalidOperationException("It was read.");
    }

    [Fact]
    public void ScalarColumn_ReadsTheShuffledValueAsAnyNumericType()
    {
        // More than one batch, so that values move between them.
        int n = 10_000;
        using var source = Table.From(
            ("X", Enumerable.Range(0, n).Select(i => (float)i).ToArray()),
            ("Other", Enumerable.Range(0, n).ToArray()));

        using var shuffled = PermutationFeatureImportance.Shuffled(source, "X", seed: 3);

        var raw = shuffled.Values<float>("X");
        Assert.Equal(raw.Select(x => (double)x), shuffled.ReadDoubles("X"));
        Assert.Equal(Enumerable.Range(0, n), shuffled.Values<int>("Other"));
        Assert.NotEqual(raw.Order(), raw);
        Assert.Equal(Enumerable.Range(0, n).Select(i => (float)i), raw.Order());
        // The source is left as it was.
        Assert.Equal(0f, source.Values<float>("X")[0]);
        Assert.Equal(Enumerable.Range(0, n).Select(i => (float)i), source.Values<float>("X"));
    }

    [Fact]
    public void Importance_OfAScalarFeatureTheModelUses_IsPositive()
    {
        var x = Enumerable.Range(0, 60).Select(i => i / 10f).ToArray();
        var data = TestHelper.Data(("X", x), ("Label", x.Select(v => 2f * v).ToArray()));

        var result = PermutationFeatureImportance.Compute(
            new ScalarModel(), data, new RegressionMetricsTransform(), "RSquared", ["X"], permutations: 2, seed: 42);

        Assert.True(TestHelper.ReadMetric(result, "Importance") > 0.5);
    }

    /// <summary>Score = 2·X, reading X as float the way the built-in scoring transforms do.</summary>
    private sealed class ScalarModel : IModel, ILearnedParameters
    {
        public ITransform Transform { get; } = new Scorer();
        public ILearnedParameters Parameters => this;
        public ModelContract? Contract => null;

        private sealed class Scorer : ITransform
        {
            private static readonly DataField[] Added = [new("Score", DataType.Float32)];

            public TransformProperties Properties => new();

            public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(Added);

            public IDataHandle Apply(IDataHandle input) => input.Compute(Added, ["X"],
                batch => [ColumnData.From<float>(Array.ConvertAll(batch.ReadSingles("X"), x => 2f * x))]);
        }
    }
}
