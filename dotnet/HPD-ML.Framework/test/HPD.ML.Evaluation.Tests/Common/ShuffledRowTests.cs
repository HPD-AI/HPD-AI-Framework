namespace HPD.ML.Evaluation.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Tests.Shared;

public sealed class ShuffledRowTests : BoxedRowContractTests
{
    protected override IRow RowWith(object? value, Type columnType)
    {
        var array = Array.CreateInstance(columnType, 1);
        array.SetValue(value, 0);
        var data = new ShuffledColumnDataHandle(TestHelper.Data((ReadCase.Column, array)), ReadCase.Column, seed: 1);
        using var cursor = data.GetCursor([ReadCase.Column]);
        Assert.True(cursor.MoveNext());
        return cursor.Current;
    }

    [Fact]
    public void PhotosAreNotRead_WhenTheyAreOnlyMoved()
    {
        var data = new ShuffledColumnDataHandle(TestHelper.Data(("X", new LateValue[] { new Unreadable() })), "X", seed: 1);
        using var cursor = data.GetCursor(["X"]);
        Assert.True(cursor.MoveNext());
        Assert.True(cursor.Current.TryGetValue<LateValue>("X", out _));
    }

    private sealed class Unreadable : LateValue
    {
        public override object Read() => throw new InvalidOperationException("It was read.");
    }

    [Fact]
    public void ScalarColumn_ReadsTheShuffledValueAsAnyNumericType()
    {
        int n = 50;
        var source = TestHelper.Data(
            ("X", Enumerable.Range(0, n).Select(i => (float)i).ToArray()),
            ("Other", Enumerable.Range(0, n).ToArray()));
        var shuffled = new ShuffledColumnDataHandle(source, "X", seed: 3);

        var raw = new List<float>();
        using var cursor = shuffled.GetCursor(["X", "Other"]);
        for (int i = 0; cursor.MoveNext(); i++)
        {
            var row = cursor.Current;
            float expected = (float)row.GetValue<object>("X");
            raw.Add(expected);

            Assert.Equal(expected, row.GetValue<float>("X"));
            Assert.Equal(expected, row.GetValue<double>("X"));
            Assert.True(row.TryGetValue<float>("X", out var tried));
            Assert.Equal(expected, tried);
            Assert.Equal(i, row.GetValue<int>("Other"));
        }

        Assert.NotEqual(raw.Order(), raw);
        Assert.Equal(Enumerable.Range(0, n).Select(i => (float)i), raw.Order());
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
            public TransformProperties Properties => new();

            public ISchema GetOutputSchema(ISchema inputSchema)
                => inputSchema.MergeHorizontal(
                    new SchemaBuilder().AddColumn<float>("Score").Build(), ConflictPolicy.LastWriterWins);

            public IDataHandle Apply(IDataHandle input)
            {
                var schema = GetOutputSchema(input.Schema);
                return new CursorDataHandle(schema, _ => new MappedCursor(input.GetCursor(["X", "Label"]),
                    row => new DictionaryRow(schema, new Dictionary<string, object>
                    {
                        ["X"] = row.GetValue<object>("X"),
                        ["Label"] = row.GetValue<object>("Label"),
                        ["Score"] = 2f * row.GetValue<float>("X"),
                    })), input.RowCount, input.Ordering);
            }
        }
    }
}
