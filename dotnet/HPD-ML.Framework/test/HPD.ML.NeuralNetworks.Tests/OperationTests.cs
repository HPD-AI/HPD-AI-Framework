namespace HPD.ML.NeuralNetworks.Tests;

/// <summary>The simple engine against the plainest way to write each operation: one number at a time, by its index.</summary>
public class OperationTests
{
    private static readonly Random Random = new(3);

    private static float[] Run(Tensor output, params (Tensor Leaf, float[] Numbers)[] inputs)
        => Engine.Current.Prepared(new([.. inputs.Select(i => i.Leaf)], [output])).Run([.. inputs.Select(i => i.Numbers)])[0];

    private static (Tensor Leaf, float[] Numbers) Leaf(params int[] sizes)
        => (new(Op.Input, sizes), Made.Numbers(Random, Tensor.Count(sizes)));

    /// <summary>Every index of a shape, in order.</summary>
    private static IEnumerable<int[]> Indexes(int[] sizes)
    {
        for (int i = 0; i < Tensor.Count(sizes); i++)
        {
            var index = new int[sizes.Length];
            for (int d = sizes.Length - 1, rest = i; d >= 0; rest /= sizes[d--])
                index[d] = rest % sizes[d];
            yield return index;
        }
    }

    private static int At(int[] sizes, int[] index)
    {
        int at = 0;
        for (int d = 0; d < sizes.Length; d++)
            at = at * sizes[d] + index[d];
        return at;
    }

    public static TheoryData<int[]> Shapes => [[2, 3, 4], [1, 3, 1, 4], [5, 1], [1], [3, 2, 1, 2, 2]];

    [Theory]
    [MemberData(nameof(Shapes))]
    public void SumAndMax_OverEveryChoiceOfAxes(int[] sizes)
    {
        for (int choice = 1; choice < 1 << sizes.Length; choice++)
        {
            int[] axes = [.. Enumerable.Range(0, sizes.Length).Where(d => (choice >> d & 1) == 1)];
            var (x, numbers) = Leaf(sizes);
            var groups = Indexes(sizes).GroupBy(
                i => string.Join(",", i.Select((n, d) => axes.Contains(d) ? 0 : n)), i => numbers[At(sizes, i)]).ToArray();

            Near(groups.Select(g => g.Sum()), Run(Tensor.Sum(x, axes), (x, numbers)));
            Assert.Equal(groups.Select(g => g.Max()), Run(Tensor.Max(x, axes), (x, numbers)));
        }
    }

    [Theory]
    [InlineData(new[] { 3, 1, 2 }, new[] { 3, 4, 2 })]
    [InlineData(new[] { 1, 4, 1 }, new[] { 3, 4, 2 })]
    [InlineData(new[] { 4, 1 }, new[] { 2, 3, 4, 5 })]
    [InlineData(new int[0], new[] { 2, 3 })]
    public void Broadcast_RepeatsAlongAxesOfSize1(int[] small, int[] large)
    {
        var (x, numbers) = Leaf(small);
        int[] full = [.. Enumerable.Repeat(1, large.Length - small.Length), .. small];
        Assert.Equal(
            Indexes(large).Select(i => numbers[At(full, [.. i.Select((n, d) => full[d] == 1 ? 0 : n)])]),
            Run(Tensor.Expand(x, large), (x, numbers)));
    }

    [Theory]
    [InlineData(new[] { 2, 0, 1 })]
    [InlineData(new[] { 0, 2, 1 })]
    [InlineData(new[] { 2, 1, 0 })]
    [InlineData(new[] { 0, 1, 2 })]
    public void Permute_ChangesTheOrderOfTheAxes(int[] axes)
    {
        int[] sizes = [2, 3, 4];
        var (x, numbers) = Leaf(sizes);
        var y = Tensor.Permute(x, axes);
        Assert.Equal(axes.Select(a => sizes[a]), y.Shape);
        Assert.Equal(
            Indexes(y.Sizes).Select(i => numbers[At(sizes, [.. Enumerable.Range(0, 3).Select(d => i[Array.IndexOf(axes, d)])])]),
            Run(y, (x, numbers)));
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(1, 1, 2)]
    [InlineData(2, 3, 1)]
    public void SliceAndPad_AreOpposites(int axis, int start, int length)
    {
        int[] sizes = [2, 3, 4];
        var (x, numbers) = Leaf(sizes);
        var part = Tensor.Slice(x, axis, start, length);
        Assert.Equal(Indexes(sizes).Where(i => i[axis] >= start && i[axis] < start + length).Select(i => numbers[At(sizes, i)]), Run(part, (x, numbers)));
        Assert.Equal(
            Indexes(sizes).Select(i => i[axis] >= start && i[axis] < start + length ? numbers[At(sizes, i)] : 0),
            Run(Tensor.Pad(part, axis, start, sizes[axis] - start - length), (x, numbers)));
    }

    [Theory]
    [InlineData(3)] // shorter than a vector
    [InlineData(20)]
    public void Pad_KeepsTheSignOfZero(int length)
    {
        var x = new Tensor(Op.Input, [2, length]);
        float[] zeros = [.. Enumerable.Repeat(-0f, 2 * length)];
        float[] padded = Run(Tensor.Pad(x, 1, 1, 0), (x, zeros));
        Assert.Equal(
            Enumerable.Range(0, padded.Length).Select(i => i % (length + 1) == 0 ? 0 : int.MinValue),
            padded.Select(BitConverter.SingleToInt32Bits));
    }

    [Theory]
    [InlineData(1, 5, 1)]
    [InlineData(3, 4, 1)]
    [InlineData(3, 4, 2)]
    [InlineData(2, 3, 17)] // wide enough for the vector way
    public void MatMul_AddsUpRowTimesColumn(int rows, int inner, int columns)
    {
        var (a, left) = Leaf(2, rows, inner);
        var (b, right) = Leaf(2, inner, columns);
        Near(
            Indexes([2, rows, columns]).Select(i => Enumerable.Range(0, inner)
                .Sum(k => left[At([2, rows, inner], [i[0], i[1], k])] * right[At([2, inner, columns], [i[0], k, i[2]])])),
            Run(Tensor.MatMul(a, b), (a, left), (b, right)));
    }

    [Theory]
    [InlineData(3, 1, 1)]
    [InlineData(3, 2, 1)]
    [InlineData(2, 1, 0)]
    [InlineData(5, 3, 2)]
    [InlineData(1, 1, 0)]
    [InlineData(6, 1, 5)] // a filter larger than the image, and more padding than image
    public void Conv_AndItsTwoGradients_AddUpEveryPlaceUnderTheFilter(int size, int stride, int padding)
    {
        int[] images = [2, 2, 5, 4], weights = [3, 2, size, size];
        var (x, pixels) = Leaf(images);
        var (f, filters) = Leaf(weights);
        var y = Tensor.Conv(x, f, stride, padding);
        var (g, back) = Leaf(y.Sizes);

        var result = new float[y.Length];
        var toImage = new float[x.Length];
        var toFilter = new float[f.Length];
        foreach (int[] i in Indexes([.. y.Sizes, 2, size, size]))
        {
            int[] place = [i[0], i[4], i[2] * stride + i[5] - padding, i[3] * stride + i[6] - padding];
            if (place[2] < 0 || place[2] >= images[2] || place[3] < 0 || place[3] >= images[3])
                continue;
            int at = At(images, place), weight = At(weights, [i[1], i[4], i[5], i[6]]), to = At(y.Sizes, i[..4]);
            result[to] += pixels[at] * filters[weight];
            toImage[at] += back[to] * filters[weight];
            toFilter[weight] += back[to] * pixels[at];
        }

        Near(result, Run(y, (x, pixels), (f, filters)));
        Near(toImage, Run(new(Op.ConvInput, images, [g, f], y.Args), (g, back), (f, filters)));
        Near(toFilter, Run(new(Op.ConvWeight, weights, [x, g], y.Args), (x, pixels), (g, back)));
    }

    [Fact]
    public void EachNumber_OnItsOwn()
    {
        using var builtIn = Engine.Use(new CpuEngine()); // XLA has functions of its own, close to MathF: EveryEngineTests
        var (a, x) = Leaf(20);
        var (b, y) = Leaf(20);
        var (c, z) = Leaf(20);
        void Same(Tensor output, Func<int, float> expected)
            => Assert.Equal(Enumerable.Range(0, 20).Select(expected), Run(output, (a, x), (b, y), (c, z)));

        Same(a + b, i => x[i] + y[i]);
        Same(a - b, i => x[i] - y[i]);
        Same(a * b, i => x[i] * y[i]);
        Same(a / b, i => x[i] / y[i]);
        Same(a * 3f, i => x[i] * 3);
        Same(Tensor.Exp(a), i => MathF.Exp(x[i]));
        Same(Tensor.Log(a), i => MathF.Log(x[i]));
        Same(Tensor.Sqrt(a), i => MathF.Sqrt(x[i]));
        Same(Tensor.Sigmoid(a), i => 1 / (1 + MathF.Exp(-x[i])));
        Same(Tensor.Tanh(a), i => MathF.Tanh(x[i]));
        Same(a > 0f, i => x[i] > 0 ? 1 : 0);
        Same(Tensor.Where(a, b, c), i => x[i] > 0 ? y[i] : z[i]);
        Same(a * 0f + 2f, _ => 2);
        Same(a * 0f + Tensor.Range(20), i => i);
        Same(Tensor.Clamp(a, 0.3f), i => Math.Clamp(x[i], -0.3f, 0.3f));
        Same(Tensor.Relu(a), i => MathF.Max(x[i], 0));
    }

    [Fact]
    public void TakeAndAddAt_PickAndAddToLines()
    {
        var table = new Tensor(Op.Input, [3, 2]);
        var ids = new Tensor(Op.Input, [2, 2]);
        float[] lines = [1, 2, 3, 4, 5, 6], picked = [2, 0, 2, 1];
        Assert.Equal([5, 6, 1, 2, 5, 6, 3, 4], Run(Tensor.Take(table, ids), (table, lines), (ids, picked)));

        var add = new Tensor(Op.Input, [2, 2, 2]);
        Assert.Equal(
            [3, 4, 7, 8, 6, 8],
            Run(new(Op.AddAt, [3, 2], [add, ids]), (add, [1, 2, 3, 4, 5, 6, 7, 8]), (ids, picked)));
    }

    [Fact]
    public void Results_ShareNothingWithInputsOrEachOther()
    {
        var x = new Tensor(Op.Input, [2]);
        var sum = x + 1f;
        var fixedNumbers = Tensor.Constant([5, 6], 2);
        var never = Tensor.While([x], _ => 0f, s => s, max: 3)[0];
        var program = Engine.Current.Prepared(new([x], [x, Tensor.Reshape(x, 2, 1), sum, Tensor.Reshape(sum, 1, 2), fixedNumbers, never]));
        float[] input = [1, 2];

        var first = program.Run([input]);
        foreach (float[] output in first)
            Array.Fill(output, 99);

        Assert.Equal([1, 2], input);
        Assert.Equal([[1, 2], [1, 2], [2, 3], [2, 3], [5, 6], [1, 2]], program.Run([input]));
    }

    [Fact]
    public void ARow_GivesTheSameBits_AloneAndAmongOthers()
    {
        using var builtIn = Engine.Use(new CpuEngine()); // XLA does not give these bits: EveryEngineTests
        // Lengths around those of a vector, where an engine is tempted to round the end of a list differently.
        foreach (int width in new[] { 1, 3, 7, 8, 9, 17, 33 })
        {
            Tensor Net(Tensor x, Tensor w)
            {
                var h = Tensor.MatMul(x, w);
                return Tensor.Softmax(Tensor.Tanh(h) + Tensor.Sigmoid(h) * Tensor.Exp(h) / Tensor.Sqrt(h * h + 1f)) + Tensor.Mean(h, 1);
            }
            var (w, weights) = Leaf(width, width);
            var (many, rows) = Leaf(13, width);
            var one = new Tensor(Op.Input, [1, width]);
            var together = Run(Net(many, w), (many, rows), (w, weights));
            var alone = Enumerable.Range(0, 13).SelectMany(r => Run(Net(one, w), (one, rows[(r * width)..((r + 1) * width)]), (w, weights)));
            Assert.Equal(alone, together);
        }
    }

    [Fact]
    public void ALongSum_DoesNotDrift()
    {
        var x = new Tensor(Op.Input, [10_000_000]);
        float[] tenths = new float[10_000_000];
        Array.Fill(tenths, 0.1f);
        Assert.Equal(0.1f, Run(Tensor.Mean(x), (x, tenths))[0], 1e-6f);
    }

    private static void Near(IEnumerable<float> expected, float[] actual)
    {
        float[] numbers = [.. expected];
        Assert.Equal(numbers.Length, actual.Length);
        Assert.All(numbers.Zip(actual), p => Assert.Equal(p.First, p.Second, 1e-5f));
    }
}
