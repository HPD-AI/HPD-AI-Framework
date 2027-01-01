namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Muon against a reference worked out here, and which weights it leaves to Adam.</summary>
public class MuonTests
{
    /// <summary>
    /// Matrices and filters, on the wide and the tall side, with momentum, a schedule and decay. The gradient of the
    /// weight is the input of the step, so it is the same at every step.
    /// </summary>
    [Theory]
    [InlineData(new[] { 3, 4 }, 4.0 / 3)]       // 3 inputs, 4 outputs
    [InlineData(new[] { 4, 3 }, 1.0)]           // 4 inputs, 3 outputs
    [InlineData(new[] { 2, 3, 2, 2 }, 1.0)]     // 2 filters of 12 numbers
    [InlineData(new[] { 12, 1, 2, 2 }, 3.0)]    // 12 filters of 4 numbers
    public void MatchesAReferenceWorkedOutByHand(int[] shape, double outputsByInputs)
    {
        const float momentum = 0.8f, decay = 0.5f;
        var rate = Rate.Linear(0.1f, warmupSteps: 2, steps: 10);
        var table = new OneWeight(string.Join(',', shape));
        var muon = new Muon(rate, momentum, decay);
        int length = shape.Aggregate((a, b) => a * b), rows = shape[0], columns = length / rows;
        float[] gradient = [.. Enumerable.Range(0, length).Select(i => MathF.Sin(i * 1.7f + 0.3f))];
        var given = new Values(gradient, shape);
        var step = new Step(x => { muon.Update(Gradients.Of(Sum(table.Forward(x[0])))); return []; });
        var look = new Step(x => [table.Forward(x[0])]);
        var ones = new Values([.. Enumerable.Repeat(1f, length)], shape);

        step.Run(given);
        double[] expected = [.. look.Run(ones)[0].Data.Select(v => (double)v)];
        double[] buffer = [.. gradient.Select(g => g * (1.0 - momentum))];
        for (int t = 2; t <= 5; t++)
        {
            step.Run(given);
            double now = t < 2 ? 0.1 * t / 2 : 0.1 * (1 - (t - 2) / 8.0);
            var direction = new double[rows, columns];
            for (int i = 0; i < length; i++)
            {
                buffer[i] = buffer[i] * momentum + gradient[i] * (1.0 - momentum);
                direction[i / columns, i % columns] = gradient[i] * (1.0 - momentum) + buffer[i] * momentum;
            }
            var turned = Turned(direction);
            double larger = Math.Sqrt(Math.Max(1, outputsByInputs));
            for (int i = 0; i < length; i++)
                expected[i] = expected[i] * (1 - now * decay) - now * larger * turned[i / columns, i % columns];
        }

        var actual = look.Run(ones)[0].Data;
        for (int i = 0; i < length; i++)
            Assert.Equal(expected[i], actual[i], 1e-5);
    }

    [Fact]
    public void WithOnlyUsedRows_AMatrixThatItWorksOnIsStillChangedAsAWhole()
    {
        Assert.Equal(AfterSteps(onlyUsedRows: false), AfterSteps(onlyUsedRows: true));

        static float[] AfterSteps(bool onlyUsedRows)
        {
            // A table of one's own that is only looked into, but is not the table of an Embedding, so Muon works on it.
            var table = new Weight();
            var muon = new Muon(0.1f) { OnlyUsedRows = onlyUsedRows };
            var numbers = new Values([1, 3], [2]);
            var step = new Step(x => { muon.Update(Gradients.Of(Sum(Take(table.Of(5, 3), x[0])))); return []; }, seed: 1);
            var look = new Step(x => [Take(table.Of(5, 3), x[0])], seed: 1);
            for (int i = 0; i < 3; i++)
                step.Run(numbers);
            return look.Run(new Values([0, 1, 2, 3, 4], [5]))[0].Data.ToArray();
        }
    }

    [Fact]
    public void OnlyUsedRows_IsSetOnMuonItself()
        => Assert.Throws<ArgumentException>(() => new Muon(others: new Adam { OnlyUsedRows = true }));

    private static double[,] Turned(double[,] x)
    {
        double size = Math.Sqrt(x.Cast<double>().Sum(v => v * v)) + 1e-7;
        x = Each(x, x, (v, _) => v / size);
        for (int i = 0; i < 5; i++)
        {
            var square = Times(x, Across(x));
            var more = Each(square, Times(square, square), (a, b) => -4.775 * a + 2.0315 * b);
            x = Each(x, Times(more, x), (a, b) => 3.4445 * a + b);
        }
        return x;
    }

    private static double[,] Each(double[,] a, double[,] b, Func<double, double, double> change)
    {
        var result = new double[a.GetLength(0), a.GetLength(1)];
        for (int i = 0; i < a.GetLength(0); i++)
            for (int j = 0; j < a.GetLength(1); j++)
                result[i, j] = change(a[i, j], b[i, j]);
        return result;
    }

    private static double[,] Across(double[,] a)
    {
        var result = new double[a.GetLength(1), a.GetLength(0)];
        for (int i = 0; i < a.GetLength(0); i++)
            for (int j = 0; j < a.GetLength(1); j++)
                result[j, i] = a[i, j];
        return result;
    }

    private static double[,] Times(double[,] a, double[,] b)
    {
        var result = new double[a.GetLength(0), b.GetLength(1)];
        for (int i = 0; i < a.GetLength(0); i++)
            for (int j = 0; j < b.GetLength(1); j++)
                for (int k = 0; k < a.GetLength(1); k++)
                    result[i, j] += a[i, k] * b[k, j];
        return result;
    }

    /// <summary>One update of two equal networks: Adam alone, and Muon that hands the other weights to Adam.</summary>
    [Fact]
    public void LookedUpTablesAndBiases_GetAdam_AndMatricesDoNot()
    {
        var (words, bias, matrix) = After(() => new Adam(0.1f, decay: 0.3f));
        var (muonWords, muonBias, muonMatrix) = After(() => new Muon(0.1f, others: new Adam(0.1f, decay: 0.3f)));

        Assert.Equal(words, muonWords);
        Assert.Equal(bias, muonBias);
        Assert.NotEqual(matrix, muonMatrix);
    }

    private static (float[] Words, float[] Bias, float[] Matrix) After(Func<Optimizer> make)
    {
        var network = new WordsAndMatrix();
        var optimizer = make();
        var step = new Step(x =>
        {
            optimizer.Update(Gradients.Of(Sum(network.Forward(x[0]) * x[1])));
            return [];
        });
        step.Run(new Values([0, 1, 4], 3), new Values([1, -2, 3, 0.5f, -1, 2], 3, 2));
        var given = new Step(_ => [.. network.Look()]).Run();
        return (given[0].Data, given[1].Data, given[2].Data);
    }

    [Fact]
    public void SettingsThatCannotBe_AreRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Muon(momentum: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Muon(momentum: -0.1f));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Muon(decay: -1));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Muon(decay: float.NaN));

        // A loop of your own must give the number of steps.
        var network = new OneWeight("2,2");
        var step = new Step(x => { new Muon(Rate.Cosine(0.1f)).Update(Gradients.Of(Sum(network.Forward(x[0])))); return []; });
        Assert.Contains("number of steps",
            Assert.Throws<InvalidOperationException>(() => step.Run(new Values([1, 2, 3, 4], 2, 2))).Message);
    }
}

/// <summary>A weight of any shape, times the input, so that the gradient of its sum is the input.</summary>
internal sealed partial class OneWeight(string shape) : Module
{
    private readonly Weight weights = new();

    protected override Tensor Compute(Tensor x) => x * weights.Of([.. shape.Split(',').Select(int.Parse)]);
}

internal sealed partial class WordsAndMatrix : Module
{
    private readonly Embedding words = new(5, 3);
    private readonly Dense output = new(2);

    protected override Tensor Compute(Tensor x) => x | words | output;

    /// <summary>The table, the bias and the matrix of the output.</summary>
    public Tensor[] Look()
    {
        var bias = output.Forward(Constant(new float[3], 1, 3));
        var matrix = output.Forward(Constant([1, 0, 0, 0, 1, 0, 0, 0, 1], 3, 3)) - bias;
        return [words.Forward(Range(5)), bias, matrix];
    }
}
