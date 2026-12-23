namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Every operation's gradient against a measured slope, and the gradient of that gradient.</summary>
public class GradientTests
{
    /// <summary>Something that uses the operation, and where to measure it.</summary>
    private sealed record Case(Func<Tensor[], Tensor> Use, params (int[] Sizes, float[] Numbers)[] At);

    // Far enough from 0, and from each other, that a nudge does not change which is larger.
    private static (int[], float[]) Apart(params int[] sizes)
    {
        int count = Count(sizes);
        float[] numbers = [.. Enumerable.Range(0, count).Select(i => (i - count / 2 + 0.5f) * 0.25f)];
        new Random(5).Shuffle(numbers);
        return (sizes, numbers);
    }

    private static (int[], float[]) Between(float low, float high, params int[] sizes)
    {
        var random = new Random(Count(sizes));
        return (sizes, [.. Enumerable.Range(0, Count(sizes)).Select(_ => low + random.NextSingle() * (high - low))]);
    }

    private static (int[], float[]) Around0(params int[] sizes) => Between(-1, 1, sizes);

    private static readonly Tensor Ids = Constant([2, 0, 2, 1, 1, 2], 3, 2);

    private static readonly Dictionary<Op, Case> Cases = new()
    {
        [Op.Fill] = new(x => x[0] * Fill(1.5f, 2, 3), Around0(2, 3)),
        [Op.Constant] = new(x => x[0] * Constant([1, -2, 3, -4, 5, -6], 2, 3), Around0(2, 3)),
        [Op.Add] = new(x => x[0] + x[1], Around0(2, 3), Around0(3)),
        [Op.Subtract] = new(x => x[0] - x[1], Around0(2, 3), Around0(3)),
        [Op.Multiply] = new(x => x[0] * x[1], Around0(2, 3), Around0(3)),
        [Op.Divide] = new(x => x[0] / x[1], Around0(2, 3), Between(0.8f, 1.8f, 3)),
        [Op.Scale] = new(x => x[0] * 0.7f, Around0(2, 3)),
        [Op.Exp] = new(x => Exp(x[0]), Around0(2, 3)),
        [Op.Log] = new(x => Log(x[0]), Between(0.8f, 1.8f, 2, 3)),
        [Op.Sqrt] = new(x => Sqrt(x[0]), Between(0.8f, 1.8f, 2, 3)),
        [Op.Sigmoid] = new(x => Sigmoid(x[0]), Around0(2, 3)),
        [Op.Tanh] = new(x => Tanh(x[0]), Around0(2, 3)),
        [Op.IsPositive] = new(x => x[0] * (x[0] > 0f), Apart(2, 3)),
        [Op.Sum] = new(x => Sum(x[0], 0, 2), Around0(2, 3, 2)),
        [Op.Max] = new(x => Max(x[0], 0, 2), Apart(2, 3, 2)),
        [Op.Broadcast] = new(x => Expand(x[0], [2, 3, 2]), Around0(3, 1)),
        [Op.Reshape] = new(x => Reshape(x[0], 3, 2), Around0(2, 3)),
        [Op.Permute] = new(x => Permute(x[0], 2, 0, 1), Around0(2, 3, 2)),
        [Op.Slice] = new(x => Slice(x[0], 1, 1, 2), Around0(2, 4, 2)),
        [Op.Pad] = new(x => Pad(x[0], 1, 1, 2), Around0(2, 2, 2)),
        [Op.MatMul] = new(x => MatMul(x[0], x[1]), Around0(2, 2, 3), Around0(2, 3, 2)),
        [Op.Conv] = new(x => Conv(x[0], x[1], stride: 2, padding: 1), Around0(2, 2, 4, 5), Around0(3, 2, 3, 3)),
        [Op.ConvInput] = new(x => new(Op.ConvInput, [2, 2, 4, 5], [x[0], x[1]], [2, 1]), Around0(2, 3, 2, 3), Around0(3, 2, 3, 3)),
        [Op.ConvWeight] = new(x => new(Op.ConvWeight, [3, 2, 3, 3], [x[0], x[1]], [2, 1]), Around0(2, 2, 4, 5), Around0(2, 3, 2, 3)),
        [Op.Take] = new(x => Take(x[0], Ids), Around0(3, 2)),
        [Op.AddAt] = new(x => new(Op.AddAt, [3, 2], [x[0], Ids]), Around0(3, 2, 2)),
        [Op.Select] = new(x => Where(x[0], x[1], x[2]), Apart(2, 3), Around0(2, 3), Around0(3)),
        [Op.While] = new(
            x => While([x[0]], _ => 1f, s => [Tanh(MatMul(s[0], x[1])) + x[2]], max: 3)[0], Around0(2, 3), Around0(3, 3), Around0(3)),
    };

    private static readonly Op[] Operations = [.. Enum.GetValues<Op>().Except([Op.Input, Op.Weight])];

    public static TheoryData<string> OperationNames => [.. Operations.Select(o => o.ToString())];

    [Fact]
    public void EveryOperation_HasACase_ThatUsesIt()
    {
        Assert.Equal(28, Operations.Length);
        Assert.Equal(Operations, Cases.Keys.Order());
        Assert.All(Cases, c =>
        {
            Tensor[] x = [.. c.Value.At.Select(a => new Tensor(Op.Weight, a.Sizes))];
            Assert.Contains(Graph.Order([], t => t.Inputs, c.Value.Use(x)), t => t.Op == c.Key);
        });
    }

    [Theory]
    [MemberData(nameof(OperationNames))]
    public void Gradient_IsTheMeasuredSlope(string operation)
    {
        var (use, at) = Cases[Enum.Parse<Op>(operation)];
        CheckSlopes(x => Mixed(use(x)), at);
    }

    [Theory]
    [MemberData(nameof(OperationNames))]
    public void GradientOfTheGradient_IsTheMeasuredSlope(string operation)
    {
        var (use, at) = Cases[Enum.Parse<Op>(operation)];
        CheckSlopes(x => Slopes(Mixed(use(x)), x), at);
    }

    /// <summary>One number that depends on every number of y in its own way, and not on a straight line.</summary>
    private static Tensor Mixed(Tensor y)
    {
        var factors = Constant([.. Enumerable.Range(0, y.Length).Select(i => 0.5f + i * 7 % 5 * 0.3f)], y.Sizes);
        return Sum(y * y * factors + y * factors);
    }

    /// <summary>One number that depends on all gradients of the loss.</summary>
    private static Tensor Slopes(Tensor loss, Tensor[] x)
    {
        var gradients = Gradients.Core(loss, [.. x]);
        return x.Where(gradients.ContainsKey).Select(v => Mixed(gradients[v])).Aggregate((a, b) => a + b) * 0.1f;
    }

    /// <param name="rounds">A number that says how long the loops ran. Where a nudge changes it, there is no slope.</param>
    private static void CheckSlopes(
        Func<Tensor[], Tensor> loss, (int[] Sizes, float[] Numbers)[] at, Func<Tensor[], Tensor>? rounds = null, int mostSkipped = 0)
    {
        Tensor[] x = [.. at.Select(a => new Tensor(Op.Weight, a.Sizes))];
        var result = loss(x);
        var gradients = Gradients.Core(result, [.. x]);

        var program = Engine.Current.Compile(new(x, [result, rounds?.Invoke(x) ?? 0f, .. x.Select(v => gradients.GetValueOrDefault(v) ?? Fill(0, v.Sizes))]));
        float[][] numbers = [.. at.Select(a => (float[])[.. a.Numbers])];
        float[][] computed = program.Run(numbers)[2..];
        float largest = computed.Max(g => g.Max(MathF.Abs));
        Assert.True(largest > 0.05, "The slopes are too small to tell anything.");

        int skipped = 0;
        for (int k = 0; k < x.Length; k++)
        for (int i = 0; i < numbers[k].Length; i++)
        {
            float here = numbers[k][i];
            bool jumped = false;
            double Slope(float nudge)
            {
                numbers[k][i] = here + nudge;
                var up = program.Run(numbers);
                numbers[k][i] = here - nudge;
                var down = program.Run(numbers);
                numbers[k][i] = here;
                jumped |= up[1][0] != down[1][0];
                return ((double)up[0][0] - down[0][0]) / (2 * nudge);
            }

            // Two nudges together cancel most of what the curve adds to the slope.
            double measured = (4 * Slope(0.01f) - Slope(0.02f)) / 3;
            if (jumped)
                skipped++;
            else
                Assert.True(Math.Abs(measured - computed[k][i]) < 0.01 * Math.Max(1, largest),
                    $"Input {k}, number {i}: measured {measured}, computed {computed[k][i]}.");
        }
        Assert.InRange(skipped, 0, mostSkipped);
    }

    [Fact]
    public void ManyOperationsTogether()
        => CheckSlopes(v =>
            {
                Tensor x = v[0], filters = v[1], table = v[2], weights = v[3];
                var c = Conv(x * Mean(filters), filters, 2, 1);
                var q = MatMul(Tanh(Take(table, Ids)), weights);
                return Mean(c * c) + Mean(Tanh(c)) + Mean(Concat(1, q, q * q)) + Mean(MaxPool(Conv(x, filters, 1, 1), 2))
                    + Mean(Softmax(q) * LogSoftmax(q) + Sigmoid(q) * Softplus(q) / Sqrt(q * q + 1f))
                    + Mean(Exp(q * 0.2f) * Range(4)) + Sum(Transpose(weights) * Transpose(weights)) * 0.1f;
            },
            [Around0(2, 2, 5, 4), Around0(3, 2, 3, 3), Around0(3, 6), Around0(3, 6, 4)]);

    [Fact]
    public void ALoopWhoseLengthDependsOnTheData()
    {
        Tensor[] Loop(Tensor[] v) => While(
            [v[0], Sum(v[0]) * 0f, Fill(0)],
            s => 2.5f - s[1],
            s =>
            {
                var h = Tanh(MatMul(s[0], v[1]) + v[2]);
                return [h + s[0] * 0.5f, s[1] + Mean(h * h), s[2] + 1f];
            },
            max: 40);
        Tensor Loss(Tensor[] v)
        {
            var end = Loop(v);
            return Mean(end[0] * end[0]) + Sum(end[1]);
        }
        (int[], float[])[] at = [Around0(3, 4), Around0(4, 4), Around0(4)];

        Tensor[] x = [.. at.Select(a => new Tensor(Op.Weight, a.Item1))];
        float ran = Engine.Current.Compile(new(x, [Loop(x)[2]])).Run([.. at.Select(a => a.Item2)])[0][0];
        Assert.InRange(ran, 3, 39);

        CheckSlopes(Loss, at, v => Loop(v)[2], mostSkipped: 8);
        CheckSlopes(v => Slopes(Loss(v), v), at, v => Loop(v)[2], mostSkipped: 8);
    }

    [Fact]
    public void ALoopInsideALoop()
        => CheckSlopes(
            v => Mixed(While([v[0]], _ => 1f, s => [While([s[0]], _ => 1f, r => [Tanh(MatMul(r[0], v[1]))], max: 2)[0] + s[0] * 0.5f], max: 2)[0]),
            [Around0(2, 3), Around0(3, 3)]);

    [Fact]
    public void YourOwnGradient_AndNone()
    {
        var results = new Step(x =>
        {
            var rounded = WithGradient(x[0] > 0.5f, x[0], g => g * 2f);
            return
            [
                rounded,
                Gradients.Of(Sum(rounded * 3f), x[0]),
                Gradients.Of(Sum(StopGradient(x[0]) * x[0]), x[0])
            ];
        }).Run(new Values([0.2f, 0.9f], 2));

        Assert.Equal([0, 1], results[0].Data);
        Assert.Equal([6, 6], results[1].Data);
        Assert.Equal([0.2f, 0.9f], results[2].Data);
    }

    [Fact]
    public void AVeryLongComputation_DoesNotOverflowTheStack()
    {
        var results = new Step(x =>
        {
            var sum = x[0];
            for (int i = 0; i < 20_000; i++)
                sum += x[0];
            return [sum, Gradients.Of(sum, x[0])];
        }).Run(1f);
        Assert.Equal([20_001, 20_001], results.Select(r => (float)r));
    }
}
