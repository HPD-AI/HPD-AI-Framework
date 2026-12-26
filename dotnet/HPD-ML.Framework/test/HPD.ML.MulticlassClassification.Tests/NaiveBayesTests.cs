namespace HPD.ML.MulticlassClassification.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using static Samples;

public class NaiveBayesTests
{
    private static IModel Fit(IDataHandle data, NaiveBayesOptions? options = null) => ILearner.NaiveBayes(options: options).Fit(data);

    private static NaiveBayesParameters Learned(IModel model) => Assert.IsType<NaiveBayesParameters>(model.Parameters);

    // The expected numbers are those of scikit-learn 1.10.0: GaussianNB(var_smoothing=...).fit(X, Y).

    [Theory]
    [InlineData(1e-9,
        new[] { 0.6396484388971354, 0.6552734388971354, 0.9365234388971354, 0.5068359388971354, 0.8505859388971354, 0.2177734388971354, 0.8740234388971354, 0.4179687513971354, 0.5781250013971354 },
        new[] { 0.6720216404025667, 0.30502967690455274, 0.022948682692880754, 0.4892406451644894, 0.5106524615971869, 0.00010689323832369297, 0.010163800227478183, 0.7935922999399251, 0.19624389983259635 })]
    [InlineData(0.1,
        new[] { 0.7793619791666667, 0.7949869791666667, 1.0762369791666666, 0.6465494791666667, 0.9902994791666667, 0.3574869791666667, 1.0137369791666666, 0.5576822916666667, 0.7178385416666667 },
        new[] { 0.6243837743867092, 0.32653216494754783, 0.04908406066574306, 0.5163350466493233, 0.48283386063131584, 0.0008310927193613836, 0.01638523776373715, 0.7455962295919168, 0.23801853264434633 })]
    public void EqualsScikitLearn(double smoothing, double[] variances, double[] probabilities)
    {
        var model = Fit(Rows(X, Y), new() { VarianceSmoothing = smoothing });

        Near([-0.15625, -0.40625, 0.59375, 0.78125, 1.28125, 0.34375, -0.09375, 1.5625, -1.125], Learned(model).Means, 1e-14);
        Near(variances, Learned(model).Variances, 1e-14);
        Near([1 / 3.0, 1 / 3.0, 1 / 3.0], Learned(model).ClassProbabilities, 1e-15);
        Near(probabilities, Probabilities(model, Asked), 1e-7);
    }

    [Fact]
    public void AConstantColumn_EqualsScikitLearn()
    {
        static float[][] With7(float[][] x) => [.. x.Select(r => new[] { r[0], 7f, r[2] })];
        Near([0.37838069851924805, 0.45282562114287217, 0.1687936803378795, 0.048291633903750575, 0.9351018553099686, 0.01660651078628069, 0.9105042419694026, 0.06572491128412626, 0.023770846746471067],
            Probabilities(Fit(Rows(With7(X), Y)), With7(Asked)), 1e-7);
    }

    /// <summary>
    /// Class 0 is around 0 and class 1 around 4, both with variance 1. For equal variances the probability is the
    /// sigmoid of 4·x - 8 + log(share 1 / share 0).
    /// </summary>
    [Fact]
    public void KnownCase()
    {
        var model = Fit(Rows(new[] { -1f, 1f, 3f, 5f, 3f, 5f }, new[] { 0, 0, 1, 1, 1, 1 }), new() { VarianceSmoothing = 0 });
        double Sigmoid(double x) => 1 / (1 + Math.Exp(-(4 * x - 8 + Math.Log(2))));

        Near([Sigmoid(1.5), Sigmoid(2), Sigmoid(2.25)], Column<float[]>(model.Apply(Asking(new[] { 1.5f, 2f, 2.25f })), "Score").Select(p => p[1]), 1e-7);
    }

    /// <summary>The usual sum of squares loses all digits here.</summary>
    [Fact]
    public void LargeNumbersThatDifferLittle_KeepTheirVariance()
    {
        var y = Enumerable.Range(0, 5000).Select(i => i % 2).ToArray();
        var x = Enumerable.Range(0, 5000).Select(i => 8_000_000f + i % 4).ToArray(); // class 0 has 0 and 2, class 1 has 1 and 3
        var learned = Learned(Fit(Rows(x, y), new() { VarianceSmoothing = 0 }));

        Near([8_000_001, 8_000_002], learned.Means, 1e-6);
        Near([1, 1], learned.Variances, 1e-9);
    }

    /// <summary>Enough rows for several blocks, and sizes that are and are not a multiple of four.</summary>
    [Theory]
    [InlineData(5000, 4)]
    [InlineData(70_000, 7)]
    public void ManyRows_GiveTheSameAsTheFormula(int count, int features)
    {
        var data = Many(count, features, 3);
        var learned = Learned(Fit(data, new() { VarianceSmoothing = 0 }));
        var classes = Column<float[]>(data, "Features").Zip(Column<int>(data, "Label")).ToLookup(r => r.Second, r => r.First);
        for (int c = 0; c < 3; c++)
            for (int f = 0; f < features; f++)
            {
                double mean = classes[c].Average(r => (double)r[f]);
                Assert.Equal(mean, learned.MeansOf(c)[f], 1e-12);
                Assert.Equal(classes[c].Average(r => (r[f] - mean) * (r[f] - mean)), learned.VariancesOf(c)[f], 1e-12);
            }
    }

    [Fact]
    public void WhenNoFeatureChanges_TheProbabilitiesAreTheSharesOfTheClasses_ForEveryValue()
    {
        var model = Fit(Rows(Enumerable.Repeat(new[] { 3f, 0f }, 10).ToArray(), new[] { 0, 1, 1, 2, 2, 2, 2, 2, 2, 2 }));
        Near([0.1, 0.2, 0.7, 0.1, 0.2, 0.7], Probabilities(model, new[] { new[] { 3f, 0f }, [-8f, 100f] }), 1e-6);
    }

    [Fact]
    public void WithoutSmoothing_AConstantFeatureOfAClass_IsAnErrorThatNamesIt()
    {
        var data = Rows(new[] { new[] { 1f, 5f }, [2f, 5f], [3f, 6f], [4f, 7f] }, new[] { 0, 0, 1, 1 });
        string message = Assert.Throws<InvalidOperationException>(() => Fit(data, new() { VarianceSmoothing = 0 })).Message;

        Assert.StartsWith("In class 0, position 1 of 'Features' always has the same value", message);
        Assert.Contains("VarianceSmoothing above 0, such as 1E-09", message);
        Assert.NotNull(Fit(data));
    }

    [Fact]
    public void AValueFarFromEveryClass_StillHasProbabilities()
        => Assert.All(Probabilities(Fit(Rows(X, Y)), new[] { new[] { 3e38f, -3e38f, 1e30f } }), p => Assert.InRange(p, 0, 1));

    [Theory]
    [InlineData(-1e-9)]
    [InlineData(double.PositiveInfinity)]
    public void ImpossibleSmoothing_IsRefused(double smoothing)
        => Assert.Contains("VarianceSmoothing", Assert.Throws<ArgumentException>(
            () => ILearner.NaiveBayes(options: new() { VarianceSmoothing = smoothing })).Message);
}
