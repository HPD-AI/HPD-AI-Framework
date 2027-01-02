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
        [Op.Cos] = new(x => Cos(x[0]), Around0(2, 3)),
        [Op.Relu] = new(x => Relu(x[0]), Apart(2, 3)),
        [Op.Sin] = new(x => Sin(x[0]), Around0(2, 3)),
        [Op.Power] = new(x => Pow(x[0], x[1]), Between(0.8f, 1.8f, 2, 3), Around0(3)),
        [Op.Attend] = new(
            x => new(Op.Attend, [2, 3, 2], [x[0], x[1], x[2]], [1, 0]), Around0(2, 3, 4), Around0(2, 3, 4), Around0(2, 3, 2)),
        [Op.MatMulTransposed] = new(
            x => new(Op.MatMulTransposed, [2, 3, 5], [x[0], x[1]]), Around0(2, 3, 4), Around0(5, 4)),
        [Op.IsEqual] = new(x => x[0] * Equal(x[0], x[0]), Around0(2, 3)),
        [Op.Order] = new(x => x[0] * new Tensor(Op.Order, [2, 3], [x[0]]), Apart(2, 3)),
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
        [Op.ConvInput] = new(x => new(Op.ConvInput, [2, 2, 4, 5], [x[0], x[1]], [2, 1, 1, 1]), Around0(2, 3, 2, 3), Around0(3, 2, 3, 3)),
        [Op.ConvWeight] = new(x => new(Op.ConvWeight, [3, 2, 3, 3], [x[0], x[1]], [2, 1, 1, 1]), Around0(2, 2, 4, 5), Around0(2, 3, 2, 3)),
        [Op.CumSum] = new(x => CumSum(x[0], 1), Around0(2, 4, 3)),
        [Op.MaxPool] = new(x => MaxPool(x[0], 2), Apart(2, 2, 4, 5)),
        [Op.MaxPoolBack] = new(x => new(Op.MaxPoolBack, [2, 1, 4, 4], [Constant(Apart(2, 1, 4, 4).Item2, 2, 1, 4, 4), MaxPool(Constant(Apart(2, 1, 4, 4).Item2, 2, 1, 4, 4), 2), x[0]], [2]), Around0(2, 1, 2, 2)),
        [Op.Take] = new(x => Take(x[0], Ids), Around0(3, 2)),
        [Op.Widen] = new(x => Widen(x[0]), Around0(2, 3)),
        // The classes are whole numbers, one of them -1 for no answer, and the weight of each place is fixed.
        [Op.ClassLoss] = new(x => new(Op.ClassLoss, [3], [x[0], Constant([2, 0, -1], 3)]), Around0(3, 4)),
        [Op.ClassLossBack] = new(
            x => new(Op.ClassLossBack, [3, 4], [x[0], Constant([2, 0, -1], 3), Constant([0.5f, 1.5f, 1], 3)]), Around0(3, 4)),
        [Op.AddAt] = new(x => new(Op.AddAt, [3, 2], [x[0], Ids]), Around0(3, 2, 2)),
        // Neither rounding passes a gradient, so only what stands beside them has one.
        [Op.Round] = new(x => x[0] * RoundToWhole(x[0] * 3f), Apart(2, 3)),
        [Op.ByteMatMul] = new(x => x[0] * ByteMatMul(Constant([1, -2, 3, -4, 5, -6], 2, 3), Constant([1, 0, -1, 0, 1, 0, -1, 0, 1], 3, 3)), Around0(2, 3)),
        // The places are whole numbers and have no gradient, as with IsPositive.
        [Op.FirstAt] = new(x => x[0] * Reshape(new(Op.FirstAt, [6], [Reshape(Ids, 6)]), 2, 3), Around0(2, 3)),
        [Op.Select] = new(x => Where(x[0], x[1], x[2]), Apart(2, 3), Around0(2, 3), Around0(3)),
        // The second input is the values, and the position is a fixed number: it has no gradient.
        [Op.Put] = new(x => new(Op.Put, [3, 5], [x[0], x[1], 2f], [1]), Around0(3, 5), Around0(3, 2)),
        [Op.While] = new(
            x => While([x[0]], _ => 1f, s => [Tanh(MatMul(s[0], x[1])) + x[2]], max: 3)[0], Around0(2, 3), Around0(3, 3), Around0(3)),
    };

    private static readonly Op[] Operations = [.. Enum.GetValues<Op>().Except([Op.Input, Op.Weight, .. Ops.BetweenDevices, Op.User])];

    public static TheoryData<string> OperationNames => [.. Operations.Select(o => o.ToString())];

    [Fact]
    public void EveryOperation_HasACase_ThatUsesIt()
    {
        Assert.Equal(46, Operations.Length);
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

        var program = Engine.Current.Prepared(new(x, [result, rounds?.Invoke(x) ?? 0f, .. x.Select(v => gradients.GetValueOrDefault(v) ?? Fill(0, v.Sizes))]));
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
        float ran = Engine.Current.Prepared(new(x, [Loop(x)[2]])).Run([.. at.Select(a => a.Item2)])[0][0];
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
    public void YourOwnGradient_InALoop_ReachesValuesFromOutside()
    {
        var results = new Step(x =>
        {
            // One round, and then two rounds of two.
            var once = While([x[0]], _ => 1f, s => [WithGradient(s[0] * 2f, x[1], g => g * 5f)], max: 1)[0];
            var nested = While([x[0]], _ => 1f,
                s => [While([s[0]], _ => 1f, r => [WithGradient(r[0] * 1f, x[1], g => g * 5f) + r[0]], max: 2)[0]], max: 2)[0];
            // What the gradient goes to may be computed in the loop for that alone.
            var alone = While([x[0]], _ => 1f, s => [WithGradient(x[1], s[0] * x[0], g => g * 5f)], max: 1)[0];
            return [Gradients.Of(Sum(alone), x[0]), Gradients.Of(Sum(once) + x[1], x[1]), Gradients.Of(Sum(nested), x[1]), Gradients.Of(Sum(nested), x[0])];
        }).Run(3f, 4f);

        // In the nested loops x[1] gets 5 times 1 + 1 + 1 + 1, because the ways back through r count 1 each.
        Assert.Equal([30, 6, 20, 1], results.Select(r => (float)r));
    }

    /// <summary>Written by hand or not, the first and the second gradient must be the same.</summary>
    [Theory]
    [InlineData("the value itself", 2)]
    [InlineData("a value from outside", 2)]
    [InlineData("a value from outside that only the gradient uses", 2)]
    public void YourOwnGradient_InALoop_HasAGradientItself(string uses, int depth)
    {
        var results = new Step(x =>
        {
            Tensor w = x[1], two = x[2];
            (Func<Tensor, Tensor> ByHand, Func<Tensor, Tensor> Plain) = uses switch
            {
                "the value itself" => ((Func<Tensor, Tensor>)(s => WithGradient(s * s * s, s, g => g * s * s * 3f)), (Func<Tensor, Tensor>)(s => s * s * s)),
                "a value from outside" => (s => WithGradient(s * s * w, s, g => g * s * w * 2f), s => s * s * w),
                _ => (s => WithGradient(s * s, s, g => g * s * two), s => s * s)
            };
            Tensor Loss(Func<Tensor, Tensor> function)
            {
                Tensor Loop(Tensor start, int left) => While([start * 0.9f], _ => 1f, s => [left > 1 ? Loop(s[0], left - 1) : function(s[0]) + 0.1f], max: 2)[0];
                return Mixed(Loop(x[0], depth));
            }

            return [.. new[] { ByHand, Plain }.SelectMany(function =>
            {
                var first = Gradients.Of(Loss(function), x[0]);
                return new[] { first, Gradients.Of(Mixed(first), x[0]) };
            })];
        }).Run(new Values([0.7f, 0.8f, 0.9f, 1], 2, 2), 1.1f, 2f);

        for (int i = 0; i < 2; i++)
            Assert.All(results[i].Data.Zip(results[i + 2].Data), p => Assert.Equal(1, p.First / p.Second, 1e-4f));
    }

    [Fact]
    public void Relu_HasNoSlopeAtZero_AndKeepsNaN()
    {
        float[] numbers = [-1, 0, 2, float.NaN, float.NegativeInfinity, float.PositiveInfinity];
        var results = new Step(x => [Relu(x[0]), Gradients.Of(Sum(Relu(x[0][..3])), x[0])]).Run(new Values(numbers, 6));
        Assert.Equal([0, 0, 2, float.NaN, 0, float.PositiveInfinity], results[0].Data);
        Assert.Equal([0, 0, 1, 0, 0, 0], results[1].Data);
        CheckSlopes(v => Mixed(Relu(v[0])), [Apart(2, 3)]);
        CheckSlopes(v => Slopes(Mixed(Relu(v[0])), v), [Apart(2, 3)]);
    }

    [Fact]
    public void Clamp_RescuesInfinity_ButNotNaN()
    {
        var result = new Step(x => [Clamp(x[0], 1)]).Run(new Values([float.NegativeInfinity, -0.5f, float.PositiveInfinity, float.NaN, -7, 1], 6));
        Assert.Equal([-1, -0.5f, 1, float.NaN, -1, 1], result[0].Data);
        CheckSlopes(v => Mixed(Clamp(v[0], 0.45f)), [Apart(2, 3)]);
    }

    [Fact]
    public void Clip_CutsEveryNumber()
    {
        var network = new Linear();
        new Step(x =>
        {
            new Plain().Update(Gradients.Of(Sum(network.Forward(x[0]))).Clip(0.5f));
            return [];
        }).Run(new Values([3, -0.25f, -8], 1, 3));
        Assert.Equal([-0.5f, 0.25f, 0.5f], network.Numbers()[0].Stored.Data!);
    }

    [Fact]
    public void TheLargestNumbers_ShareTheGradient()
        => Assert.Equal([0.5f, 0, 0.5f, 0, 1, 0], new Step(x => [Gradients.Of(Sum(Max(x[0], 1)), x[0])]).Run(new Values([4, 1, 4, 1, 2, 0], 2, 3))[0].Data);

    [Fact]
    public void AfterAnUpdate_TheGradientIsForTheNewWeight()
    {
        var weight = new Weight(Start.Ones);
        var results = new Step(_ =>
        {
            var rule = new Plain(0.25f);
            for (int i = 0; i < 2; i++)
                rule.Update(Gradients.Of(Sum(weight.Of(1) * weight.Of(1))));
            return [weight.Of(1)];
        }).Run();
        // The gradient is twice the weight: 1 becomes 0.5, and that becomes 0.25.
        Assert.Equal(0.25f, (float)results[0]);
    }

    public static TheoryData<string> Layers => ["LayerNorm", "BatchNorm", "Dense"];

    /// <summary>For the inputs and the weights, in training, with the running averages of BatchNorm changing beside it.</summary>
    [Theory]
    [MemberData(nameof(Layers))]
    public void Layers_HaveTheMeasuredSlopes(string name)
    {
        Module layer = name switch { "LayerNorm" => new LayerNorm(), "BatchNorm" => new BatchNorm(), _ => new Dense(3) };
        var weights = new List<Weight>();
        var step = new Step(x =>
        {
            var loss = Mixed(layer.Forward(x[0]));
            var gradients = Gradients.Of(loss, layer).ByWeight;
            weights = [.. gradients.Keys];
            return [loss, Gradients.Of(loss, x[0]), .. gradients.Values];
        });
        var (sizes, numbers) = Around0(4, 3);
        float[][] computed = [.. step.Run(new Values(numbers, sizes)).Skip(1).Select(v => v.Data)];
        Assert.Equal(2, weights.Count);

        double Loss() => (float)step.Run(new Values(numbers, sizes))[0];
        // Copies, written back into the weights after each nudge: an engine need not look at an array it was once given.
        float[][] at = [numbers, .. weights.Select(w => (float[])w.Data!.Clone())];
        for (int k = 0; k < at.Length; k++)
        for (int i = 0; i < at[k].Length; i++)
        {
            float here = at[k][i];
            double Slope(float nudge)
            {
                void Set(float number)
                {
                    at[k][i] = number;
                    if (k > 0)
                        weights[k - 1].Restore((float[])at[k].Clone());
                }
                Set(here + nudge);
                double up = Loss();
                Set(here - nudge);
                double down = Loss();
                Set(here);
                return (up - down) / (2 * nudge);
            }
            Assert.Equal((4 * Slope(0.01f) - Slope(0.02f)) / 3, computed[k][i], 0.02 * Math.Max(1, computed.Max(c => c.Max(MathF.Abs))));
        }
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
