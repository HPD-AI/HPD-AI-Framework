namespace HPD.ML.Transforms.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>A missing value is not a number or a text of its own: steps keep it apart from NaN.</summary>
public class MissingStaysMissingTests
{
    private static readonly Dictionary<string, int> Mapping = new() { ["a"] = 0, [""] = 1 };

    private static Table Texts() => TestHelper.Data(("S", new[] { "a", null, "b" }));

    [Fact]
    public void Keys_AreMissingForMissingValues()
    {
        var data = Texts();
        Assert.Equal([0, null, -1], TestHelper.CollectObject(new ValueToKeyTransform("S", Mapping).Apply(data), "S"));
        Assert.Equal([[1f, 0], [0f, 0], [0f, 0]], TestHelper.CollectFloatArray(new OneHotEncodeTransform("S", Mapping).Apply(data), "S"));
        Assert.Null(TestHelper.CollectObject(new HashTransform("S").Apply(data), "S")[1]);

        var learned = (OneHotParameters)new OneHotEncodeLearner("S").Fit(data).Parameters;
        Assert.Equal(["a", "b"], learned.KeyMapping.Keys.Order());
    }

    [Fact]
    public void OneHot_TakesAnEmptyText_AsACategory()
    {
        var data = TestHelper.Data(("S", new[] { "a", "", null }));

        var learner = new OneHotEncodeLearner("S").Fit(data);

        Assert.Equal(["", "a"], ((OneHotParameters)learner.Parameters).KeyMapping.Keys.Order());
        Assert.Equal([[1f, 0], [0f, 1], [0f, 0]], TestHelper.CollectFloatArray(learner.Apply(data), "S"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Normalized_AndJoined_StaysMissing_AndNaNStaysNaN(bool join)
    {
        var data = TestHelper.Data(("V", new float?[] { 1, null, float.NaN, 3 }));
        var result = join
            ? ITransform.Concatenate("V", "V").Apply(data)
            : new MinMaxNormalizeTransform("V", [1], [3]).Apply(data);

        var values = TestHelper.CollectObject(result, "V")
            .Select(v => v switch { float?[] gaps => gaps[0], float[] whole => whole[0], _ => (float?)v }).ToList();

        Assert.Null(values[1]);
        Assert.Equal(float.NaN, values[2]!.Value);
    }

    [Fact]
    public void WholeNumbersWithGaps_BecomeDoubles_OnlyForAFraction()
    {
        var data = TestHelper.Data(("V", new int?[] { 1, null, 4 }));

        var mean = new MissingValueReplaceLearner("V").Fit(data).Apply(data);
        Assert.Equal(DataType.Float64, mean.Schema["V"].Type);
        Assert.Equal([1.0, 2.5, 4.0], TestHelper.CollectObject(mean, "V"));

        var zero = new MissingValueReplaceTransform("V", ReplacementValue.Zero).Apply(data);
        Assert.Equal(DataType.Int32, zero.Schema["V"].Type);
        Assert.Equal([1, 0, 4], TestHelper.CollectObject(zero, "V"));
    }

    [Fact]
    public void DropAndIndicate_SeeMissingValuesOfAnyType()
    {
        var data = TestHelper.Data(("N", new int?[] { 1, null, 3 }), ("S", new[] { "x", "y", null }));

        Assert.Equal([1], TestHelper.CollectObject(ITransform.DropMissing("N", "S").Apply(data), "N"));
        Assert.Equal([false, true, false], TestHelper.CollectBool(ITransform.IndicateMissing("N").Apply(data), "N_Missing"));
        Assert.Equal(["N", "S"], ITransform.DropMissing("N").Apply(data).Schema.Fields.Select(f => f.Name));
    }
}
