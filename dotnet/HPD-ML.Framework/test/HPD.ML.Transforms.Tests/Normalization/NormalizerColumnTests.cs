namespace HPD.ML.Transforms.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>The kinds of column that every normalizer handles.</summary>
public class NormalizerColumnTests
{
    private static ILearner Learner(string kind, string column, string? output = null) => kind switch
    {
        "MinMax" => new MinMaxNormalizeLearner(column, outputColumnName: output),
        "MeanVariance" => new MeanVarianceNormalizeLearner(column, output),
        _ => new BinNormalizeLearner(column, 4, output)
    };

    private static List<T> Read<T>(IDataHandle data, string column)
    {
        var values = new List<T>();
        using var cursor = data.GetCursor([column]);
        while (cursor.MoveNext())
            values.Add(cursor.Current.GetValue<T>(column));
        return values;
    }

    public static TheoryData<string> Kinds => ["MinMax", "MeanVariance", "Bin"];

    private static readonly float[] A = [.. Enumerable.Range(0, 40).Select(i => i * 7 % 40 / 3f)];
    private static readonly float[] B = [.. Enumerable.Range(0, 40).Select(i => i * 11 % 40 * -100f)];
    private static readonly float[] OneHot = [.. Enumerable.Range(0, 40).Select(i => i % 5 == 0 ? 1f : 0f)];

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AVector_IsNormalizedLikeItsElementsAsColumns(string kind)
    {
        var vectors = A.Zip(B, OneHot).Select(x => new[] { x.First, x.Second, x.Third }).ToArray();
        var data = TestHelper.Data(("V", vectors), ("A", A), ("B", B), ("H", OneHot));

        List<float> Column(string name) => Read<float>(Learner(kind, name).Fit(data).Apply(data), name);
        var expected = Column("A").Zip(Column("B"), Column("H")).Select(x => new[] { x.First, x.Second, x.Third });

        Assert.Equal(expected, Read<float[]>(Learner(kind, "V").Fit(data).Apply(data), "V"));
        Assert.Equal(expected, Read<float[]>(Learner(kind, "V", "Out").Fit(data).Apply(data).Materialize(), "Out"));
        Assert.Equal([A[0], B[0], OneHot[0]], vectors[0]); // the input is not changed
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AnIntColumn_BecomesFloat_InPlace(string kind)
    {
        var data = TestHelper.Data(("Id", new[] { 7, 8, 9 }), ("V", new[] { 1, 2, 4 }), ("Last", new[] { 1f, 2f, 3f }));
        var learner = Learner(kind, "V");
        var output = learner.Fit(data).Apply(data);

        Assert.Equal(["Id", "V", "Last"], output.Schema.Columns.Select(c => c.Name));
        Assert.Equal(typeof(float), output.Schema.FindByName("V")!.Type.ClrType);
        Assert.Equal(typeof(float), learner.GetOutputSchema(data.Schema).FindByName("V")!.Type.ClrType);
        var copied = Assert.IsType<InMemoryDataHandle>(output.Materialize());
        Assert.Equal(Read<float>(output, "V"), Read<float>(copied, "V"));
        Assert.IsType<float>(Read<object>(copied, "V")[1]);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void NaN_IsIgnoredByFit_AndStaysNaN(string kind)
    {
        var clean = TestHelper.Data(("V", new[] { 3f, 1f, 2f, 9f }));
        var withGaps = TestHelper.Data(("V", new[] { float.NaN, 3f, 1f, float.NaN, 2f, 9f }));

        var expected = Read<float>(Learner(kind, "V").Fit(clean).Apply(clean), "V");
        var actual = Read<float>(Learner(kind, "V").Fit(withGaps).Apply(withGaps), "V");

        Assert.Equal([float.NaN, expected[0], expected[1], float.NaN, expected[2], expected[3]], actual);
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void OnlyNaN_CanBeFitted(string kind)
    {
        var data = TestHelper.Data(("V", new[] { float.NaN, float.NaN }));
        var model = Learner(kind, "V").Fit(data);

        Assert.All(Read<float>(model.Apply(data), "V"), v => Assert.Equal(float.NaN, v));
        Assert.All(Read<float>(model.Apply(TestHelper.Data(("V", new[] { 1f }))), "V"), v => Assert.True(float.IsFinite(v)));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void VectorsOfAnotherLength_AreAnError(string kind)
    {
        var data = TestHelper.Data(("V", new float[][] { [1, 2], [3, 4] }));
        var uneven = TestHelper.Data(("V", new float[][] { [1, 2], [3] }));

        Assert.Contains("'V'", Assert.Throws<InvalidOperationException>(() => Learner(kind, "V").Fit(uneven)).Message);
        var model = Learner(kind, "V").Fit(data);
        Assert.Contains("fitted on 2", Assert.Throws<InvalidOperationException>(() => Read<float[]>(model.Apply(uneven), "V")).Message);
        var scalar = TestHelper.Data(("V", new[] { 1f }));
        Assert.Throws<InvalidOperationException>(() => Read<object>(model.Apply(scalar), "V"));
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void NoRows_IsAnError(string kind)
        => Assert.Contains("no rows", Assert.Throws<InvalidOperationException>(
            () => Learner(kind, "V").Fit(TestHelper.Data(("V", Array.Empty<float>())))).Message);

    [Theory]
    [MemberData(nameof(Kinds))]
    public void AnExistingOutputColumn_IsReplaced(string kind)
    {
        var data = TestHelper.Data(("V", new[] { 1f, 2f }), ("Out", new[] { "a", "b" }));
        var output = Learner(kind, "V", "Out").Fit(data).Apply(data);

        Assert.Equal(["V", "Out"], output.Schema.Columns.Select(c => c.Name));
        Assert.Equal(2, Read<float>(output, "Out").Count);
        Assert.Equal([1f, 2f], Read<float>(output, "V"));
    }

    /// <summary>The variance used to come out negative or zero here, because it was a difference of two huge numbers.</summary>
    [Fact]
    public void MeanVariance_OfLargeCloseValues()
    {
        float[] values = [1e9f, 1e9f + 64, 1e9f + 128];
        var data = TestHelper.Data(("V", values));

        var p = (MeanVarianceParameters)new MeanVarianceNormalizeLearner("V").Fit(data).Parameters;

        Assert.Equal(1e9 + 64, p.Mean[0], 1e-3);
        Assert.Equal(64 * Math.Sqrt(2.0 / 3), p.StdDev[0], 1e-6);
    }

    [Fact]
    public void Bin_WithRepeatedEdges_CountsTheEdgesBelow()
    {
        var data = TestHelper.Data(("V", new[] { 0f, 0.5f, 1f, 2f }));
        var output = new BinNormalizeTransform("V", [[0f, 0f, 0f, 1f]]).Apply(data);

        Assert.Equal([0f, 0.75f, 0.75f, 1f], Read<float>(output, "V"));
    }
}
