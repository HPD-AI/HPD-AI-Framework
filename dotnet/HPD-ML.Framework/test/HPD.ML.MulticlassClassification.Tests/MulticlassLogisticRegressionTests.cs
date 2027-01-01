namespace HPD.ML.MulticlassClassification.Tests;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;
using static Samples;

public class MulticlassLogisticRegressionTests
{
    private static IModel Fit(IDataHandle data, MulticlassLogisticRegressionOptions? options = null)
        => ILearner.MulticlassLogisticRegression(options: options).Fit(data);

    private static MulticlassLinearParameters Learned(IModel model) => Assert.IsType<MulticlassLinearParameters>(model.Parameters);

    // The expected numbers of this class are those of scikit-learn 1.10.0:
    // LogisticRegression(C=1 / L2, tol=1e-12, max_iter=100000).fit(X, Y), with X as float64.

    [Theory]
    [InlineData(1f,
        new[] { -0.20348816851202325, -1.0777871599668245, 0.2751019856854748, 0.5540729997669388, 0.48492405264289373, 0.7329743997570015, -0.3505848312549153, 0.5928631073239314, -1.0080763854424764 },
        new[] { 0.8349657125225185, -0.29173960161475926, -0.5432261109077592 },
        new[] { 0.6344641559955524, 0.2056293918204077, 0.1599064521840398, 0.7106614019132327, 0.27612070449677084, 0.013217893589996527, 0.025478277126435526, 0.6648528787387015, 0.309668844134863 })]
    [InlineData(0.1f,
        new[] { -0.17529976070835307, -1.8173353664870995, 0.39451794613904884, 0.8806241544227579, 0.7124184014246829, 1.3204782455150923, -0.7053243937144043, 1.1049169650624155, -1.714996191654143 },
        new[] { 1.3909773692766194, -0.4762305107445185, -0.9147468585321009 },
        new[] { 0.7972948273745382, 0.12322557905992146, 0.07947959356554046, 0.8603426012216331, 0.13910054478890788, 0.0005568539894589299, 0.0024929593709610847, 0.6688503313338623, 0.3286567092951766 })]
    [InlineData(10f,
        new[] { -0.10748530235479146, -0.4299843535097423, 0.1760275237045127, 0.24488275633030168, 0.19259595219735917, 0.2265841303991559, -0.13739745397551026, 0.23738840131238298, -0.4026116541036686 },
        new[] { 0.33782223480027707, -0.11766836560280079, -0.2201538691974763 },
        new[] { 0.4532058016555788, 0.28739446948819114, 0.25939972885622997, 0.5226922729480479, 0.36905157992239196, 0.1082561471295602, 0.15422477964449058, 0.4681786767722464, 0.3775965435832631 })]
    public void EqualsScikitLearn(float l2, double[] weights, double[] biases, double[] probabilities)
    {
        var model = Fit(Rows(X, Y), new() { L2Regularization = l2 });

        Near(weights, Learned(model).Weights, 3e-6); // 0.1f is not 0.1
        Near(biases, Learned(model).Biases, 3e-6);
        Near(probabilities, Probabilities(model, Asked), 1e-6);
    }

    [Fact]
    public void WithTwoClasses_EqualsScikitLearn_AndLogisticRegression()
    {
        var data = Of([0, 1]);
        var model = Fit(data);

        double[] weights = [0.5638540150012111, 1.1685765535044252, 0.09101219280840209];
        Near([.. weights.Select(w => -w / 2), .. weights.Select(w => w / 2)], Learned(model).Weights, 1e-6);
        Near([0.7194184942782247 / 2, -0.7194184942782247 / 2], Learned(model).Biases, 1e-6);
        Near([0.6724789526928532, 0.32752104730714676, 0.6714567067273477, 0.3285432932726523, 0.09001356234354929, 0.9099864376564507],
            Probabilities(model, Asked), 1e-6);
    }

    /// <summary>The same words mean the same for the learner of yes or no, also for L1.</summary>
    [Theory]
    [InlineData(1f, 0f)]
    [InlineData(0.2f, 0.3f)]
    public void WithTwoClasses_TheOptionsMeanTheSameAsInLogisticRegression(float l2, float l1)
    {
        var data = Of([0, 1]);
        var both = Fit(data, new() { L1Regularization = l1, L2Regularization = l2 });
        var one = (LinearModelParameters)ILearner.LogisticRegression(options: new() { L1Regularization = l1, L2Regularization = l2 }).Fit(data).Parameters;

        Near([.. one.Weights.Select(w => w / 2)], Learned(both).WeightsOf(1).ToArray(), 1e-6);
        Near([one.Bias / 2], Learned(both).Biases.Skip(1), 1e-6);
    }

    [Fact]
    public void OneNumberColumn_EqualsScikitLearn()
    {
        double[] weights = [-0.3745349242614942, 0.6755730093106418, -0.30103808504914736];
        double[] biases = [0.1007042109498781, -0.2075003920799321, 0.10679618113005399];
        foreach (Array x in new Array[] { X.Select(r => r[0]).ToArray(), X.Select(r => (double)r[0]).ToArray(), X.Select(r => new[] { r[0] }).ToArray() })
        {
            var learned = Learned(Fit(Rows(x, Y)));
            Near(weights, learned.Weights, 1e-6);
            Near(biases, learned.Biases, 1e-6);
        }
    }

    /// <summary>Enough rows for several blocks, and sizes that are and are not a multiple of four.</summary>
    [Theory]
    [InlineData(10, 1)]
    [InlineData(5000, 4)]
    [InlineData(70_000, 7)]
    public void TheLoss_IsTheSameAsOneRowAtATime(int count, int features)
    {
        var data = Many(count, features, 3);
        var random = new Random(2);
        double[] parameters = [.. Enumerable.Range(0, 3 * (features + 1)).Select(_ => random.NextDouble() * 2 - 1)];
        double loss = 0;
        var gradient = new double[parameters.Length];
        foreach (var (x, right) in Column<float[]>(data, "Features").Zip(Column<int>(data, "Label")))
        {
            double[] likely = [.. Enumerable.Range(0, 3).Select(c =>
                Math.Exp(parameters[3 * features + c] + x.Select((v, f) => v * parameters[c * features + f]).Sum()))];
            loss -= Math.Log(likely[right] / likely.Sum()) / count;
            for (int c = 0; c < 3; c++)
            {
                double slope = (likely[c] / likely.Sum() - (c == right ? 1 : 0)) / count;
                gradient[3 * features + c] += slope;
                for (int f = 0; f < features; f++)
                    gradient[c * features + f] += slope * x[f];
            }
        }

        var found = new SoftmaxLoss(ClassRows.Load(data, "Features", "Label", null, default), () => { }).At(parameters);

        Assert.Equal(loss, found.Loss, 1e-10);
        Near(gradient, found.Gradient, 1e-10);
    }

    /// <summary>The label is the only thing to learn, so the probabilities are the shares of the classes.</summary>
    [Fact]
    public void WhenNoFeatureChanges_TheProbabilitiesAreTheSharesOfTheClasses()
    {
        var model = Fit(Rows(Enumerable.Repeat(new[] { 3f, 0f }, 10).ToArray(), new[] { 0, 1, 1, 2, 2, 2, 2, 2, 2, 2 }));
        Near([0.1, 0.2, 0.7], Probabilities(model, new[] { new[] { 3f, 0f } }), 1e-5);
    }

    [Fact]
    public void AConstantColumn_GetsNoWeight()
    {
        float[][] x = [.. X.Select(r => new[] { r[0], 7f, r[2] })];
        var model = Fit(Rows(x, Y), new() { MaxIterations = 1000 });

        Near([0, 0, 0], new[] { 0, 1, 2 }.Select(c => Learned(model).WeightsOf(c)[1]), 1e-4);
        // From scikit-learn, as above.
        Near([0.41542602266441897, 0.30559690419439967, 0.2789770731411814, 0.1103381519429491, 0.8454141858394209, 0.0442476622176299, 0.7650555942075196, 0.1640071198266366, 0.07093728596584391],
            Probabilities(model, Asked.Select(r => new[] { r[0], 7f, r[2] }).ToArray()), 1e-5);
    }

    [Fact]
    public void L1_MovesWeightsToZero()
    {
        var learned = Learned(Fit(Rows(X, Y), new() { L1Regularization = 0.5f }));
        Near([0, -0.5777871599668245, 0, 0.0540729997669388, 0, 0.2329743997570015, 0, 0.0928631073239314, -0.5080763854424764], learned.Weights, 1e-6);
    }

    [Fact]
    public void WellSeparatedClasses_StayFinite_WithoutPenalty()
    {
        var x = Enumerable.Range(0, 30).Select(i => new[] { i % 3 * 1000f }).ToArray();
        var y = Enumerable.Range(0, 30).Select(i => i % 3).ToArray();
        var scored = Fit(Rows(x, y), new() { L2Regularization = 0 }).Apply(Rows(x, y));

        Assert.Equal(y, Column<uint>(scored, "PredictedLabel").Select(c => (int)c));
        Assert.All(Column<float[]>(scored, "Score"), p => Assert.Equal(1, p.Sum(), 1e-6));
    }

    [Fact]
    public void Progress_TellsASmallerLossEveryTime_AndCompletes()
    {
        var losses = new List<double>();
        bool completed = false;
        var learner = ILearner.MulticlassLogisticRegression();
        using (learner.Progress.Subscribe(new Watcher(e => losses.Add(e.MetricValue ?? double.NaN), () => completed = true)))
            learner.Fit(Rows(X, Y));

        Assert.Equal(Math.Log(3), losses[0], 1e-12); // all classes are as probable at the start
        Assert.True(losses.Count > 3);
        Assert.Equal(losses.OrderDescending(), losses);
        Assert.True(completed);
    }

    [Fact]
    public async Task CancellingWhileItTrains_StopsIt()
    {
        using var cancel = new CancellationTokenSource();
        var learner = ILearner.MulticlassLogisticRegression(options: new() { MaxIterations = int.MaxValue, OptimizationTolerance = 0, L2Regularization = 0 });
        int steps = 0;
        using (learner.Progress.Subscribe(new Watcher(_ => { if (++steps == 3) cancel.Cancel(); }, () => { })))
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => learner.FitAsync(new LearnerInput(Rows(X, Y)), cancel.Token));
        Assert.Equal(3, steps);
    }

    [Theory]
    [InlineData("L1Regularization")]
    [InlineData("L2Regularization")]
    [InlineData("OptimizationTolerance")]
    [InlineData("MemorySize")]
    [InlineData("MaxIterations")]
    [InlineData("NumberOfClasses")]
    public void ImpossibleOptions_AreRefused(string option)
    {
        MulticlassLogisticRegressionOptions options = option switch
        {
            "L1Regularization" => new() { L1Regularization = -1 },
            "L2Regularization" => new() { L2Regularization = float.NaN },
            "OptimizationTolerance" => new() { OptimizationTolerance = -1 },
            "MemorySize" => new() { MemorySize = 0 },
            "MaxIterations" => new() { MaxIterations = 0 },
            _ => new() { NumberOfClasses = 1 }
        };
        Assert.Contains(option, Assert.Throws<ArgumentException>(() => ILearner.MulticlassLogisticRegression(options: options)).Message);
    }

    private sealed class Watcher(Action<ProgressEvent> next, Action completed) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value) => next(value);
        public void OnCompleted() => completed();
        public void OnError(Exception error) => Assert.Fail(error.Message);
    }
}
