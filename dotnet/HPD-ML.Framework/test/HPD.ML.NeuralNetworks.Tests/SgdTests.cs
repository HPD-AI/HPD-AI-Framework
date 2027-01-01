namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Sgd against PyTorch and against the formula worked out here, and optimizers of one's own.</summary>
public sealed class SgdTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-sgd-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static readonly float[] Begin = [1, -2, 0.5f, 3], Pull = [0.25f, -1, 2, 0.5f];

    /// <summary>
    /// The numbers of torch.optim.SGD(lr=0.1) after 4 steps, from the same start, with the gradient w + pull.
    /// </summary>
    [Theory]
    [InlineData(0f, false, new[] { 0.5701249837875366f, -0.9683000445365906f, -0.3597500026226044f, 1.796350121498108f })]
    [InlineData(0.9f, false, new[] { 0.033500004559755325f, 0.31959983706474304f, -1.4329999685287476f, 0.2937997877597809f })]
    [InlineData(0.9f, true, new[] { -0.13264012336730957f, 0.718336284160614f, -1.7652802467346191f, -0.17139212787151337f })]
    public void WithoutDecay_GivesTheNumbersOfPyTorch(float momentum, bool nesterov, float[] expected)
    {
        var table = new Given();
        var sgd = new Sgd(0.1f, momentum, nesterov: nesterov);
        var step = new Step(x =>
        {
            var w = table.Forward(x[0]);
            sgd.Update(Gradients.Of(Sum(w * w) * 0.5f + Sum(w * x[1])));
            return [];
        });
        for (int t = 0; t < 4; t++)
            step.Run(new Values([1, 1, 1, 1], [2, 2]), new Values(Pull, [2, 2]));

        var actual = table.Weights.Data!;
        for (int i = 0; i < 4; i++)
            Assert.Equal(expected[i], actual[i], 1e-6f);
    }

    /// <summary>A matrix, which decays, and a bias, which does not, with a schedule.</summary>
    [Theory]
    [InlineData(0f, false)]
    [InlineData(0.8f, false)]
    [InlineData(0.8f, true)]
    public void MatchesTheFormulaWorkedOutByHand(float momentum, bool nesterov)
    {
        const float decay = 0.25f;
        var net = new Line();
        var sgd = new Sgd(Rate.Linear(0.1f, warmupSteps: 2, steps: 8), momentum, decay, nesterov);
        var step = new Step(x => { sgd.Update(Gradients.Of(Sum(net.Forward(x[0])))); return []; });

        // The gradient of each weight is the sum of the inputs, and of the bias the number of rows.
        double[] weights = [1, -2], gradient = [3, 5], speed = [0, 0];
        double bias = 0.5, speedOfBias = 0;
        for (int t = 1; t <= 6; t++)
        {
            step.Run(new Values([1, 2, 2, 3], [2, 2]));
            double rate = t < 2 ? 0.1 * t / 2 : 0.1 * (1 - (t - 2) / 6.0);
            for (int i = 0; i < 2; i++)
            {
                speed[i] = momentum * speed[i] + gradient[i];
                double along = momentum == 0 ? gradient[i] : nesterov ? gradient[i] + momentum * speed[i] : speed[i];
                weights[i] -= rate * (along + decay * weights[i]);
            }
            speedOfBias = momentum * speedOfBias + 2;
            bias -= rate * (momentum == 0 ? 2 : nesterov ? 2 + momentum * speedOfBias : speedOfBias);

            Assert.Equal(weights[0], net.Weights.Data![0], 1e-5);
            Assert.Equal(weights[1], net.Weights.Data![1], 1e-5);
            Assert.Equal(bias, net.Bias.Data![0], 1e-5);
        }
    }

    [Fact]
    public void WithoutMomentum_NothingIsRememberedPerWeight()
    {
        var net = new Line();
        var sgd = new Sgd(0.1f, decay: 0.1f);
        new Step(x => { sgd.Update(Gradients.Of(Sum(net.Forward(x[0])))); return []; }).Run(new Values([1, 2], [1, 2]));

        // Only the count, which has no name.
        Assert.All(sgd.Remembered, m => Assert.Equal("", Assert.Single(m.Memory.Save()).Name));
        Assert.Equal(2, sgd.Remembered.Count());
    }

    [Fact]
    public void WrongSettings_SayWhatToDo()
    {
        foreach (float momentum in new[] { 1f, -0.1f, float.NaN })
            Assert.Contains("from 0 to below 1", Assert.Throws<ArgumentOutOfRangeException>(() => new Sgd(momentum: momentum)).Message);
        foreach (float decay in new[] { -1f, float.NaN, float.PositiveInfinity })
            Assert.Contains("cannot be negative", Assert.Throws<ArgumentOutOfRangeException>(() => new Sgd(decay: decay)).Message);
        Assert.Contains("give a momentum above 0", Assert.Throws<ArgumentException>(() => new Sgd(nesterov: true)).Message);
        Assert.Equal("Sgd with rate 0.01, momentum 0, decay 0, nesterov False", new Sgd().ToString());
    }

    [Fact]
    public void BatchesThatAreAddedUp_AreOneUpdate()
    {
        float[] Train(bool parts)
        {
            var net = new Line();
            var sgd = new Sgd(0.1f, momentum: 0.5f, decay: 0.1f);
            var step = new Step(x =>
            {
                sgd.Update(Gradients.Of(Mean(net.Forward(x[0]) * net.Forward(x[0]))), apply: x[1], rows: x[0].Shape[0]);
                return [];
            });
            for (int update = 0; update < 3; update++)
                if (parts)
                {
                    step.Run(new Values([1, 2], [1, 2]), 0f);
                    step.Run(new Values([2, -1, 0, 1], [2, 2]), 1f);
                }
                else
                    step.Run(new Values([1, 2, 2, -1, 0, 1], [3, 2]), 1f);
            return [.. net.Weights.Data!, .. net.Bias.Data!];
        }

        float[] whole = Train(parts: false), added = Train(parts: true);
        for (int i = 0; i < whole.Length; i++)
            Assert.Equal(whole[i], added[i], 1e-5f);
    }

    [Fact]
    public void WithOnlyUsedRows_TheOtherRowsAndTheirMomentumStay()
    {
        var table = new Weight(Start.From(_ => [1, 2, 3]));
        var sgd = new Sgd(0.1f, momentum: 0.5f) { OnlyUsedRows = true };
        var step = new Step(x => { sgd.Update(Gradients.Of(Sum(Take(table.Of(3, 1), x[0])))); return []; }, seed: 1);
        foreach (float row in new float[] { 0, 2, 0 })
            step.Run(new Values([row], [1]));

        // Row 0 moved by 1 and then by 1.5 times the rate, the others only when they were used.
        Assert.Equal(1 - 0.1f - 0.15f, table.Data![0], 1e-6f);
        Assert.Equal(2, table.Data![1]);
        Assert.Equal(3 - 0.1f, table.Data![2], 1e-6f);
    }

    [Fact]
    public void InRules_AndInsideMuon_EachWeightGetsTheStepsOfSgd()
    {
        var input = new Values([1, 2, 2, 3], [2, 2]);
        float[] After(Func<Line, Optimizer> make)
        {
            var net = new Line();
            var optimizer = make(net);
            var step = new Step(x => { optimizer.Update(Gradients.Of(Sum(net.Forward(x[0])))); return []; });
            for (int i = 0; i < 3; i++)
                step.Run(input);
            return [.. net.Weights.Data!, .. net.Bias.Data!];
        }

        static Sgd Fast() => new(0.1f, momentum: 0.9f);
        float[] sgd = After(_ => Fast()), muon = After(_ => new Muon(0.02f));
        Assert.Equal(sgd, After(net => Optimizer.For<Line>(Fast(), (_, _) => { }).Of(net)));
        // Muon works on the matrix, and Sgd on the bias.
        Assert.Equal([muon[0], muon[1], sgd[2]], After(_ => new Muon(0.02f, others: Fast())));
        Assert.Contains("inside it (Sgd with rate 0.1, momentum 0.9", new Muon(others: Fast()).ToString());
        Assert.Contains("Optimizer.For", Assert.Throws<ArgumentException>(
            () => new Muon(others: Optimizer.For<Line>(Fast(), (_, _) => { }))).Message);
        Assert.Contains("inside", Assert.Throws<ArgumentException>(() => new Muon(others: new Sgd { OnlyUsedRows = true })).Message);
    }

    [Fact]
    public void MuonWithSgdForTheOtherWeights_Trains()
    {
        var learner = Fits.Customers(ILearner.NeuralNetwork("Left", () => new ChurnNet(16), options: new()
        {
            Epochs = 60,
            Seed = 1,
            Optimizer = () => new Muon(Rate.Cosine(0.02f), others: new Sgd(Rate.Cosine(0.1f), momentum: 0.9f))
        }));
        Assert.InRange(Fits.PartRight(learner.Fit(Made.Customers(300, 1)), Made.Customers(200, 2), "Left"), 0.85, 1);
    }

    /// <summary>One of another library, with a schedule: its settings are recorded, and it goes on to the same bits.</summary>
    [Fact]
    public void AnOptimizerOfYourOwn_TakesASchedule_AndGoesOnToTheSameBits()
    {
        string path = Path.Combine(_folder, "state");
        static Optimizer Mine(float keep = 0.8f)
            => new HalfGradient(new Momentum(Rate.Cosine(0.1f, warmupSteps: 2, steps: 10), keep));
        (Line, Step, TrainingState) Make(Optimizer optimizer)
        {
            var net = new Line();
            var step = new Step(x => { optimizer.Update(Gradients.Of(Sum(net.Forward(x[0])))); return []; });
            return (net, step, new TrainingState(net) { Optimizers = [optimizer], Steps = [step] });
        }
        static void Run(Step step, int times)
        {
            for (int i = 0; i < times; i++)
                step.Run(new Values([1, 2], [1, 2]));
        }
        static float[] Numbers(Line net) => [.. net.Weights.Data!, .. net.Bias.Data!];

        var (whole, wholeStep, _) = Make(Mine());
        Run(wholeStep, 8);
        var (_, firstStep, first) = Make(Mine());
        Run(firstStep, 3);
        first.Save(path);
        var (again, againStep, state) = Make(Mine());
        state.Load(path);
        Run(againStep, 5);
        Assert.Equal(Numbers(whole), Numbers(again));

        string record = Mine().ToString()!;
        Assert.Equal(
            "CustomerNet.HalfGradient with rate 1, inside it (CustomerNet.Momentum with rate 0.1 cosine, warmup 2, steps 10, keep 0.8)",
            record);
        var error = Assert.Throws<InvalidDataException>(() => Make(Mine(keep: 0.9f)).Item3.Load(path));
        Assert.Contains("keep 0.8", error.Message);
        Assert.Contains("keep 0.9", error.Message);
    }

    [Fact]
    public void AnInnerOptimizer_GetsTheStepsOfTheRun_AndMustBeGivenToTheBase()
    {
        // The rate of the inner one falls over the whole run, so a fit must tell it how long that is.
        Fits.Customers(ILearner.NeuralNetwork("Left", () => new ChurnNet(8), options: new()
        {
            Epochs = 3,
            Seed = 1,
            Optimizer = () => new HalfGradient(new Momentum(Rate.Cosine(0.05f)))
        })).Fit(Made.Customers(100, 1));

        var net = new Line();
        var stranger = new Stranger();
        var step = new Step(x => { stranger.Update(Gradients.Of(Sum(net.Forward(x[0])))); return []; });
        var error = Assert.Throws<ArgumentException>(() => step.Run(new Values([1, 2], [1, 2])));
        Assert.Contains("base constructor", error.Message);
    }
}

internal sealed partial class Stranger() : Optimizer(0.1f)
{
    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory) => Next(new Sgd(), weight, gradient, memory);
}

internal sealed partial class Given : Module
{
    private readonly Weight weights = new(Start.From(_ => [1, -2, 0.5f, 3]));

    public Weight Weights => weights;

    protected override Tensor Compute(Tensor x) => x * weights.Of(2, 2);
}

/// <summary>A matrix of two weights and a bias, with given numbers.</summary>
internal sealed partial class Line : Module
{
    private readonly Weight weights = new(Start.From(_ => [1, -2]));
    private readonly Weight bias = new(Start.From(_ => [0.5f]));

    public Weight Weights => weights;

    public Weight Bias => bias;

    protected override Tensor Compute(Tensor x) => MatMul(x, weights.Of(2, 1)) + bias.Of(1);
}
