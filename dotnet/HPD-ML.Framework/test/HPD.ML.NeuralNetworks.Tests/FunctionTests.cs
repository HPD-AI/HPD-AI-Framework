namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>The functions that are made of other operations, against the plain way to write each.</summary>
public class FunctionTests
{
    private static readonly float[] Odd = [float.NegativeInfinity, -2.5f, -1, -0.5f, 0, 0.5f, 1, 2.5f, float.PositiveInfinity, float.NaN];

    private static float[] Run(Func<Tensor, Tensor> function, float[] numbers, params int[] shape)
    {
        Tensor x = new(Op.Input, shape.Length == 0 ? [numbers.Length] : shape);
        return Engine.Current.Prepared(new([x], [function(x)])).Run([numbers])[0];
    }

    // Every pair of the odd numbers.
    private static void Pairs(Func<Tensor, Tensor, Tensor> function, Func<float, float, float> plain)
    {
        float[] a = [.. Odd.SelectMany(n => Odd.Select(_ => n))], b = [.. Odd.SelectMany(_ => Odd)];
        Tensor x = new(Op.Input, [a.Length]), y = new(Op.Input, [b.Length]);
        var result = Engine.Current.Prepared(new([x, y], [function(x, y)])).Run([a, b])[0];
        Assert.Equal(a.Zip(b, plain), result);
    }

    private static float Truth(bool it) => it ? 1 : 0;

    [Fact]
    public void Comparisons_HoldAsInCSharp()
    {
        Pairs(Equal, (a, b) => Truth(a == b));
        Pairs(NotEqual, (a, b) => Truth(a != b));
        Pairs(GreaterOrEqual, (a, b) => Truth(a >= b));
        Pairs(LessOrEqual, (a, b) => Truth(a <= b));
        Pairs(And, (a, b) => Truth(a > 0 && b > 0));
        Pairs(Or, (a, b) => Truth(a > 0 || b > 0));
        Assert.Equal(Odd.Select(n => Truth(!(n > 0))), Run(Not, Odd));
    }

    [Fact]
    public void MinimumAndMaximum_KeepNaN()
    {
        Pairs(Minimum, MathF.Min);
        Pairs(Maximum, MathF.Max);
    }

    [Fact]
    public void SmallMath_IsAsInMathF()
    {
        Assert.Equal(Odd.Select(MathF.Abs), Run(Abs, Odd));
        Assert.Equal(Odd.Select(n => float.IsNaN(n) ? n : MathF.Sign(n)), Run(Sign, Odd));
        Assert.Equal(Odd.Select(MathF.Floor), Run(Floor, Odd));
        Assert.Equal(Odd.Select(MathF.Ceiling), Run(Ceiling, Odd));
        Assert.Equal([4, 9, -8], Run(x => Pow(x, 2f), [-2, 3]).Append(Run(x => Pow(x, 3f), [-2])[0]));
    }

    [Fact]
    public void Gelu_AndSilu()
    {
        float[] at = [-3, -1, 0, 1, 3];
        // The exact GELU at these, which the close form is within 0.001 of.
        Assert.All(Run(Gelu, at).Zip([-0.00405f, -0.15866f, 0, 0.84134f, 2.99595f]), p => Assert.Equal(p.Second, p.First, 1e-3f));
        Assert.Equal(at.Select(n => n * (1 / (1 + MathF.Exp(-n)))), Run(Silu, at));
    }

    [Fact]
    public void Reductions()
    {
        float[] x = [1, 2, 3, 4, 10, 10, 10, 10];
        Assert.Equal([1, 10], Run(t => Min(t, 1), x, 2, 4));
        Assert.Equal([1.25f, 0], Run(t => Variance(t, 1), x, 2, 4));
        Assert.Equal([MathF.Sqrt(30), 20], Run(t => Norm(t, 1), x, 2, 4));
        Assert.Equal(10 + MathF.Log(4), Run(t => LogSumExp(t, 1), x, 2, 4)[1], 1e-5f);
        // Numbers whose Exp is too large.
        Assert.Equal(1000 + MathF.Log(2), Run(t => LogSumExp(t), [1000, 1000])[0], 1e-3f);
    }

    [Fact]
    public void OneHot_AndAveragePool()
    {
        Assert.Equal([0, 0, 1, 1, 0, 0], Run(t => OneHot(t, 3), [2, 0]));
        Assert.Equal([3.5f, 5.5f], Run(t => AveragePool(t, 2), [1, 2, 3, 4, 99, 5, 6, 7, 8, 99], 1, 1, 2, 5));
    }

    [Fact]
    public void Shapes()
    {
        float[] x = [1, 2, 3, 4, 5, 6];
        Assert.Equal([4, 5, 6], Run(t => Split(t, 0, 2)[1], x, 2, 3));
        Assert.Equal([1, 4, 2, 5, 3, 6], Run(t => Stack(-1, Split(t, 0, 2)), x, 2, 3));
        Assert.Equal([1, 1, 2, 2, 3, 3, 4, 4, 5, 5, 6, 6], Run(t => Repeat(t, 1, 2), x, 2, 3));
        Assert.Equal([1, 2, 3, 1, 2, 3, 4, 5, 6, 4, 5, 6], Run(t => Tile(t, 1, 2), x, 2, 3));
        Assert.Equal([3, 2, 1, 6, 5, 4], Run(t => Reverse(t, 1), x, 2, 3));
        Assert.Equal([4, 5, 6, 1, 2, 3], Run(t => Reverse(t, 0), x, 2, 3));
        Assert.Equal([6, 5, 4, 3, 2, 1], Run(t => Reverse(t, 0), x));
        Assert.Equal([3, 1, 2, 6, 4, 5], Run(t => Roll(t, 1, 1), x, 2, 3));
        Assert.Equal([2, 3, 1, 5, 6, 4], Run(t => Roll(t, 1, -1), x, 2, 3));
        Assert.Throws<ArgumentException>(() => Split(new Tensor(Op.Input, [5]), 0, 2));
    }

    [Fact]
    public void SortAndChoose()
    {
        float[] x = [3, float.NaN, -1, 3, 0, 5, 5, -2, 1, 1];
        Assert.Equal([2, 4, 0, 3, 1, 2, 3, 4, 0, 1], Run(t => ArgSort(t), x, 2, 5));
        Assert.Equal([-1, 0, 3, 3, float.NaN, -2, 1, 1, 5, 5], Run(t => Sort(t), x, 2, 5));
        Assert.Equal([5, 5], Run(t => TopK(t, 2).Values, x[5..], 1, 5));
        Assert.Equal([0, 1], Run(t => TopK(t, 2).Positions, x[5..], 1, 5));
        Assert.Equal([1, 0], Run(t => ArgMax(t, 1), x, 2, 5));
        Assert.Equal([2, 3], Run(t => ArgMin(t, 1), [3, 1, 0, 9, 9, 8, 4, 4, 1, 1], 2, 5));
        // Down the columns.
        Assert.Equal([1, 3, 2, 4], Run(t => Sort(t, axis: 0), [2, 4, 1, 3], 2, 2));
        // The gradient goes back to where each chosen number was.
        Assert.Equal([0, 0, 2, 1, 0], Run(t => Gradients.Of(Sum(TopK(t, 2).Values * Constant([1, 2], 2)), t), [1, 0, 7, 9, 2], 1, 5));
    }

    [Fact]
    public void Attention_MixesTheValuesByHowWellTheKeysFit()
    {
        // Two positions of width 2. The first query fits both keys alike; the second fits the second key far better.
        float[] q = [0, 0, 0, 20], k = [1, 0, 0, 1], v = [1, 2, 3, 4];
        Tensor Q = new(Op.Input, [2, 2]), K = new(Op.Input, [2, 2]), V = new(Op.Input, [2, 2]);
        float[] Of(bool causal) => Engine.Current.Prepared(new([Q, K, V], [Attend(Q, K, V, causal)])).Run([q, k, v])[0];

        Assert.All(Of(false).Zip([2f, 3, 3, 4]), p => Assert.Equal(p.Second, p.First, 1e-4f));
        // The first position may not look ahead.
        Assert.All(Of(true).Zip([1f, 2, 3, 4]), p => Assert.Equal(p.Second, p.First, 1e-4f));
    }

    [Fact]
    public void MultiHeadAttention_LearnsAndDoesNotLookAhead()
    {
        var layer = new MultiHeadAttention(heads: 2, causal: true);
        var step = new Step(v => [layer.Forward(v[0])], training: false, seed: 0);
        float[] numbers = [.. Enumerable.Range(0, 3 * 4).Select(i => MathF.Sin(i))];
        var before = step.Run(new Values(numbers, 1, 3, 4))[0].Data;

        numbers[^1] += 5; // only the last position
        var after = step.Run(new Values(numbers, 1, 3, 4))[0].Data;
        Assert.Equal(before[..8], after[..8]);
        Assert.NotEqual(before[8..], after[8..]);
        var three = new MultiHeadAttention(3);
        Assert.Throws<ArgumentException>(() => new Step(v => [three.Forward(v[0])], false, 0).Run(new Values(numbers, 1, 3, 4)));
    }

    [Fact]
    public void Fourier_FindsTheFrequency_AndResizeMixesPixels()
    {
        float[] wave = [.. Enumerable.Range(0, 8).Select(n => MathF.Cos(2 * MathF.PI * 2 * n / 8))];
        Assert.All(Run(t => Fourier(t).Real, wave).Zip([0f, 0, 4, 0, 0]), p => Assert.Equal(p.Second, p.First, 1e-4f));
        Assert.All(Run(t => Fourier(t).Imaginary, wave), n => Assert.Equal(0, n, 1e-4f));

        Assert.Equal([1, 1.5f, 2.5f, 3], Run(t => Resize(t, 1, 4), [1, 3], 1, 1, 1, 2));
        Assert.Equal([1, 1, 3, 3], Run(t => Resize(t, 1, 4, smooth: false), [1, 3], 1, 1, 1, 2));
        Assert.Equal([2, 4], Run(t => Resize(t, 1, 2), [1, 3, 3, 5], 1, 1, 1, 4));
    }

    [Fact]
    public void Gradients_GoThrough()
    {
        float[] x = [-1.5f, 0.3f, 0.7f, 2, -0.2f, 1.1f];
        // Back to front and back again, so the gradient of the sum of x * [0..5] comes out in place.
        Assert.Equal([0, 1, 2, 3, 4, 5], Run(t => Gradients.Of(Sum(Reverse(t, 0) * Reverse(Range(6), 0)), t), x));
        Assert.Equal(x.Select(n => (float)MathF.Sign(n)), Run(t => Gradients.Of(Sum(Abs(t)), t), x));
        Assert.Equal([0, 0, 0, 0, 0, 0], Run(t => Gradients.Of(Sum(Floor(t) * 0f + t * 0f), t), x));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void RmsNorm_AndGroupNorm(int groups)
    {
        var x = new Values([1, 2, 3, 4, 2, 4, 6, 8], 2, 4);
        var scaled = new RmsNorm();
        var rms = new Step(v => [scaled.Forward(v[0])], training: false, seed: 0).Run(x)[0].Data;
        Assert.Equal(1 / MathF.Sqrt(7.5f), rms[0], 1e-5f);

        var layer = new GroupNorm(groups);
        var even = new Step(v => [layer.Forward(v[0])], training: false, seed: 0).Run(x)[0].Data;
        // Each group of each row has the average 0 and the spread 1.
        foreach (var group in even.Chunk(4 / groups))
        {
            Assert.Equal(0, group.Average(), 1e-4f);
            Assert.Equal(1, group.Average(n => n * n), 1e-3f);
        }
    }
}
