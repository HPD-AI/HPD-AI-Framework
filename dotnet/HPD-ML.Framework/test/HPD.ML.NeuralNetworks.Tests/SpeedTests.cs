namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>What makes the engine fast changes no result, not even its last bit.</summary>
public class SpeedTests
{
    [Fact]
    public void MatMul_GivesTheBitsOfThePlainLoop()
    {
        using var builtIn = Engine.Use(new CpuEngine()); // the bits of the plain loop are the built-in kernels' promise
        var random = new Random(1);
        for (int run = 0; run < 400; run++)
        {
            int matrices = random.Next(1, 4), rows = random.Next(1, 14), inner = random.Next(1, 40), columns = random.Next(1, 80);
            float[] a = Numbers(random, matrices * rows * inner), b = Numbers(random, matrices * inner * columns);
            var expected = new float[matrices * rows * columns];
            for (int m = 0; m < matrices; m++)
            for (int r = 0; r < rows; r++)
            for (int c = 0; c < columns; c++)
            for (int k = 0; k < inner; k++)
                Add(ref expected[(m * rows + r) * columns + c], a[(m * rows + r) * inner + k], b[(m * inner + k) * columns + c]);
            Tensor x = new(Op.Input, [matrices, rows, inner]), y = new(Op.Input, [matrices, inner, columns]);
            Assert.Equal(expected, Run(MatMul(x, y), (x, a), (y, b)));
        }
    }

    [Fact]
    public void Convolutions_GiveTheBitsOfThePlainLoop()
    {
        using var builtIn = Engine.Use(new CpuEngine()); // the bits of the plain loop are the built-in kernels' promise
        var random = new Random(2);
        for (int run = 0; run < 400; run++)
        {
            int stride = random.Next(1, 4), padding = random.Next(0, 4);
            int[] x = [random.Next(1, 4), random.Next(1, 5), random.Next(1, 20), random.Next(1, 20)];
            int[] w = [random.Next(1, 10), x[1], random.Next(1, Math.Min(6, x[2] + 2 * padding + 1)), random.Next(1, Math.Min(6, x[3] + 2 * padding + 1))];
            int[] y = [x[0], w[0], (x[2] + 2 * padding - w[2]) / stride + 1, (x[3] + 2 * padding - w[3]) / stride + 1];
            float[] images = Numbers(random, Count(x)), filters = Numbers(random, Count(w)), back = Numbers(random, Count(y));
            float[] result = new float[back.Length], toImages = new float[images.Length], toFilters = new float[filters.Length];

            for (int n = 0; n < x[0]; n++)
            for (int c = 0; c < y[1]; c++)
            for (int k = 0; k < x[1]; k++)
            for (int i = 0; i < y[2]; i++)
            for (int p = 0; p < w[2]; p++)
            for (int q = 0; q < w[3]; q++)
            for (int j = 0; j < y[3]; j++)
            {
                int h = i * stride + p - padding, v = j * stride + q - padding;
                if (h < 0 || h >= x[2] || v < 0 || v >= x[3])
                    continue;
                int pixel = ((n * x[1] + k) * x[2] + h) * x[3] + v, weight = ((c * w[1] + k) * w[2] + p) * w[3] + q, place = ((n * y[1] + c) * y[2] + i) * y[3] + j;
                Add(ref result[place], images[pixel], filters[weight]);
                Add(ref toImages[pixel], back[place], filters[weight]);
                Add(ref toFilters[weight], images[pixel], back[place]);
            }

            Tensor xs = new(Op.Input, x), ws = new(Op.Input, w), ys = new(Op.Input, y);
            Assert.Equal(result, Run(new(Op.Conv, y, [xs, ws], [stride, padding, 1, 1]), (xs, images), (ws, filters)));
            Assert.Equal(toImages, Run(new(Op.ConvInput, x, [ys, ws], [stride, padding, 1, 1]), (ys, back), (ws, filters)));
            Assert.Equal(toFilters, Run(new(Op.ConvWeight, w, [xs, ys], [stride, padding, 1, 1]), (xs, images), (ys, back)));
        }
    }

    [Fact]
    public void ConvolutionsInGroupsAndSpreadOut_GiveTheBitsOfThePlainLoop()
    {
        using var builtIn = Engine.Use(new CpuEngine()); // the bits of the plain loop are the built-in kernels' promise
        var random = new Random(3);
        for (int run = 0; run < 400; run++)
        {
            int stride = random.Next(1, 4), padding = random.Next(0, 4), dilation = random.Next(1, 4);
            // Now and then enough filters and images for several panels and groups of images.
            bool many = run % 20 == 0;
            int groups = random.Next(1, 5), channels = random.Next(1, 4), filters = many ? random.Next(33, 80) : random.Next(1, 4);
            int tall = random.Next(1, 4), wide = random.Next(1, 4);
            int[] x = [many ? 9 : random.Next(1, 4), groups * channels, random.Next((tall - 1) * dilation + 1, 20), random.Next((wide - 1) * dilation + 1, 40)];
            int[] w = [groups * filters, channels, tall, wide];
            int[] y = [x[0], w[0], (x[2] + 2 * padding - (tall - 1) * dilation - 1) / stride + 1, (x[3] + 2 * padding - (wide - 1) * dilation - 1) / stride + 1];
            float[] images = Numbers(random, Count(x)), weights = Numbers(random, Count(w)), back = Numbers(random, Count(y));
            float[] result = new float[back.Length], toImages = new float[images.Length], toFilters = new float[weights.Length];

            // In groups of images, each added up on its own, as the gradient of the filters is.
            int imageGroups = FilterGradientPlan.Groups(x[0], weights.Length);
            for (int group = 0; group < imageGroups; group++)
            {
                var sums = new float[toFilters.Length];
                for (int n = x[0] * group / imageGroups; n < x[0] * (group + 1) / imageGroups; n++)
                for (int c = 0; c < y[1]; c++)
                for (int k = 0; k < channels; k++)
                for (int i = 0; i < y[2]; i++)
                for (int p = 0; p < tall; p++)
                for (int q = 0; q < wide; q++)
                for (int j = 0; j < y[3]; j++)
                {
                    int h = i * stride + p * dilation - padding, v = j * stride + q * dilation - padding;
                    bool there = h >= 0 && h < x[2] && v >= 0 && v < x[3];
                    int pixel = ((n * x[1] + c / filters * channels + k) * x[2] + h) * x[3] + v;
                    int weight = ((c * channels + k) * tall + p) * wide + q, place = ((n * y[1] + c) * y[2] + i) * y[3] + j;
                    if (!there)
                        continue;
                    Add(ref result[place], images[pixel], weights[weight]);
                    Add(ref toImages[pixel], back[place], weights[weight]);
                    Add(ref sums[weight], images[pixel], back[place]);
                }
                for (int i = 0; i < sums.Length; i++)
                    toFilters[i] = group == 0 ? sums[i] : toFilters[i] + sums[i];
            }

            Tensor xs = new(Op.Input, x), ws = new(Op.Input, w), ys = new(Op.Input, y);
            int[] args = [stride, padding, dilation, groups];
            Assert.Equal(result, Run(new(Op.Conv, y, [xs, ws], args), (xs, images), (ws, weights)));
            Assert.Equal(toImages, Run(new(Op.ConvInput, x, [ys, ws], args), (ys, back), (ws, weights)));
            Assert.Equal(toFilters, Run(new(Op.ConvWeight, w, [xs, ys], args), (xs, images), (ys, back)));
        }
    }

    [Fact]
    public void Pools_GiveTheBitsOfThePlainLoop()
    {
        var random = new Random(6);
        for (int run = 0; run < 400; run++)
        {
            int size = random.Next(1, 6);
            int[] y = [random.Next(1, 4), random.Next(1, 5), random.Next(1, 6), random.Next(1, 20)], x = [y[0], y[1], y[2] * size, y[3] * size];
            // Few different numbers, so that some squares have several that are the largest. And sometimes one is not a number.
            float[] images = [.. Enumerable.Range(0, Count(x)).Select(_ => random.Next(50) == 0 ? float.NaN : random.Next(-3, 4))], back = Numbers(random, Count(y));
            float[] result = new float[back.Length], toImages = new float[images.Length];
            for (int map = 0; map < y[0] * y[1]; map++)
            for (int i = 0; i < y[2]; i++)
            for (int j = 0; j < y[3]; j++)
            {
                int place = (map * y[2] + i) * y[3] + j;
                int[] square = [.. Enumerable.Range(0, size * size).Select(s => ((map * y[2] + i) * size + s / size) * x[3] + j * size + s % size)];
                float largest = result[place] = square.Select(s => images[s]).Aggregate(MathF.Max);
                int[] top = [.. square.Where(s => !(images[s] < largest))];
                foreach (int s in top)
                    toImages[s] = 1f / top.Length * back[place];
            }

            Tensor xs = new(Op.Input, x), ys = new(Op.Input, y);
            Assert.Equal(result, Run(MaxPool(xs, size), (xs, images)));
            Assert.Equal(toImages, Run(new(Op.MaxPoolBack, x, [xs, MaxPool(xs, size), ys], [size]), (xs, images), (ys, back)));
        }
    }

    /// <summary>Few images are added up in order. Many are in groups, and the groups are the same for any number of cores.</summary>
    [Theory]
    [InlineData(7, 1)]
    [InlineData(9, 9)]
    [InlineData(35, 16)]
    public void TheGradientOfFilters_AddsUpGroupsOfImages(int images, int groups)
    {
        using var builtIn = Engine.Use(new CpuEngine()); // the bits of the plain loop are the built-in kernels' promise
        const int filters = 37, height = 21, width = 22;
        var random = new Random(images);
        float[] pixels = Numbers(random, images * 2 * height * width), back = Numbers(random, images * filters * height * width), expected = new float[filters * 18];
        for (int group = 0; group < groups; group++)
        {
            var sums = new float[expected.Length];
            for (int n = images * group / groups; n < images * (group + 1) / groups; n++)
            for (int c = 0; c < filters; c++)
            for (int weight = 0; weight < 18; weight++)
            for (int i = 0; i < height; i++)
            for (int j = 0; j < width; j++)
            {
                int h = i + weight / 3 % 3 - 1, v = j + weight % 3 - 1;
                if (h is >= 0 and < height && v is >= 0 and < width)
                    Add(ref sums[c * 18 + weight], pixels[((n * 2 + weight / 9) * height + h) * width + v], back[((n * filters + c) * height + i) * width + j]);
            }
            for (int i = 0; i < sums.Length; i++)
                expected[i] += sums[i];
        }
        Tensor xs = new(Op.Input, [images, 2, height, width]), ys = new(Op.Input, [images, filters, height, width]);
        Assert.Equal(expected, Run(new(Op.ConvWeight, [filters, 2, 3, 3], [xs, ys], [1, 1, 1, 1]), (xs, pixels), (ys, back)));
    }

    /// <summary>Steps that go through a few rows at a time, in all kinds of orders, with steps between them that need all rows.</summary>
    [Fact]
    public void Chains_GiveTheSameAsOneOperationAtATime()
    {
        using var builtIn = Engine.Use(new CpuEngine()); // about the built-in engine's chains and cores
        const int rows = 11;
        int[] sizes = [rows, 3, 24, 24];
        int before = Cores.Count, chains = 0;
        try
        {
            for (int seed = 0; seed < 60; seed++)
            {
                Cores.Count = 1 + seed % 4;
                var random = new Random(seed);
                Tensor[] inputs = [new(Op.Input, sizes), new(Op.Input, sizes), new(Op.Weight, [3, 3, 3, 3]), new(Op.Weight, [rows, rows])];
                var all = new List<Tensor>(inputs[..2]);
                for (int i = 0; i < 20; i++)
                    all.Add(Next(random, () => all[Math.Max(0, all.Count - 1 - random.Next(random.Next(1, all.Count + 1)))], inputs));
                Tensor[] outputs = [all[^1], all[random.Next(all.Count)], all[random.Next(all.Count)], Reshape(all[^2], rows, -1)];
                float[][] numbers = [.. inputs.Select(x => Numbers(random, x.Length))];

                var graph = new Graph(inputs, outputs);
                var index = graph.Steps.Index().ToDictionary(s => s.Item, s => s.Index);
                int[] work = [.. Enumerable.Range(0, index.Count).Where(i => graph.Steps[i].Inputs.Length > 0)];
                var order = Chain.Find(work, graph.Steps, [.. graph.Steps.Select(s => s.Inputs.Select(x => index[x]).ToArray())]);
                Assert.Equal(work, order.SelectMany(o => o.Steps).Order());
                chains += order.Count(o => o.Chain is not null);

                var known = inputs.Zip(numbers).ToDictionary(p => p.First, p => p.Second);
                foreach (var tensor in graph.Steps.Where(t => !known.ContainsKey(t)))
                {
                    Tensor[] from = [.. tensor.Inputs.Distinct()];
                    known[tensor] = Engine.Current.Prepared(new(from, [tensor])).Run([.. from.Select(x => known[x])])[0];
                }
                var program = Engine.Current.Prepared(graph);
                for (int run = 0; run < 2; run++)
                    foreach (var (output, result) in outputs.Zip(program.Run(numbers)))
                        Assert.True(known[output].AsSpan().SequenceEqual(result), $"Seed {seed}, {output}");
            }
        }
        finally
        {
            Cores.Count = before;
        }
        Assert.InRange(chains, 60, int.MaxValue);

        static Tensor Next(Random random, Func<Tensor> any, Tensor[] inputs) => random.Next(14) switch
        {
            0 => any() + any(),
            1 => any() * any() * 0.5f,
            2 => Relu(any()),
            3 => Where(any(), any(), 0f),
            4 => Where(any(), 0.5f, any()),
            5 => Tanh(Conv(any(), inputs[2], 1, 1)),
            6 => Tanh(new(Op.ConvInput, any().Sizes, [any(), inputs[2]], [1, 1, 1, 1])),
            7 => Expand(Reshape(MaxPool(any(), 2), rows, 3, 12, 1, 12, 1), [rows, 3, 12, 2, 12, 2]) is var large ? Reshape(large, any().Sizes) : null!,
            8 => any() is var x ? new(Op.MaxPoolBack, x.Sizes, [x, MaxPool(x, 4), MaxPool(any(), 4)], [4]) : null!,
            9 => any() - Mean(any(), 0, 2, 3),
            10 => any() * Sum(any(), 1, 3) * 0.02f,
            // These two mix the rows, and the second needs the first of its inputs as a whole.
            11 => Reshape(MatMul(Tanh(inputs[3]), Reshape(any(), rows, -1)), any().Sizes) * 0.3f,
            12 => Concat(0, any()[4..], any()[..4]),
            _ => Permute(any(), 0, 1, 3, 2)
        };
    }

    /// <summary>These are large enough to be shared.</summary>
    [Fact]
    public void Results_DoNotDependOnTheNumberOfCores()
    {
        var random = new Random(3);
        Tensor x = new(Op.Input, [37, 5, 41, 43]), y = new(Op.Input, [37, 5, 41, 43]), w = new(Op.Input, [23, 5, 3, 3]), g = new(Op.Input, [37, 23, 41, 43]);
        Tensor a = new(Op.Input, [3, 131, 97]), b = new(Op.Input, [3, 97, 101]);
        Tensor[] inputs = [x, y, w, g, a, b];
        float[][] numbers = [.. inputs.Select(i => Numbers(random, i.Length))];
        Tensor[] outputs =
        [
            x + y, x - y, x * y, x / y, x * 0.3f, Exp(x), Log(x * x), Sqrt(x * x), Sigmoid(x), Tanh(x), Relu(x), Where(x, x, y),
            Sum(x, 0), Sum(x, 1), Sum(x, 2), Sum(x, 3), Sum(x, 0, 2, 3), Sum(x, 1, 3), Sum(x), Max(x, 0), Max(x, 1, 2), Max(x, 3), Max(x),
            Expand(Sum(x, 0), x.Sizes), Expand(Reshape(Sum(x, 2), 37, 5, 1, 43), x.Sizes), Expand(Reshape(Sum(x, 1, 3), 37, 1, 41, 1), x.Sizes),
            Permute(x, 3, 2, 1, 0), Permute(x, 0, 2, 3, 1), Permute(x, 1, 0, 2, 3), Permute(x, 0, 1, 3, 2), MaxPool(x, 4), new(Op.MaxPoolBack, [37, 5, 40, 40], [x[.., .., ..40, ..40], MaxPool(x, 4), MaxPool(y, 4)], [4]),
            Slice(x, 0, 3, 30), Slice(x, 2, 5, 31), Slice(x, 3, 1, 40), Pad(x, 0, 2, 1), Pad(x, 2, 3, 4), Pad(x, 3, 0, 5),
            MatMul(a, b), Conv(x, w, 1, 1), Conv(x, w, 2, 1), new(Op.ConvInput, x.Sizes, [g, w], [1, 1, 1, 1]), new(Op.ConvWeight, w.Sizes, [x, g], [1, 1, 1, 1])
        ];

        int before = Cores.Count;
        try
        {
            var results = new[] { 1, 2, 3, 7, 64 }.Select(cores =>
            {
                Cores.Count = cores;
                return Engine.Current.Prepared(new(inputs, outputs)).Run(numbers);
            }).ToArray();
            for (int i = 0; i < outputs.Length; i++)
                foreach (var result in results)
                    Assert.True(results[0][i].AsSpan().SequenceEqual(result[i]), $"Output {i}, {outputs[i].Op}");
        }
        finally
        {
            Cores.Count = before;
        }
    }

    [Fact]
    public void EveryPart_IsDoneOnce_AlsoWhenAllThreadsAreBusy()
    {
        Parallel.For(0, 64, new() { MaxDegreeOfParallelism = 16 }, _ =>
        {
            for (int run = 0; run < 300; run++)
            {
                var work = new Counted(new int[run % 23 + 1]);
                Cores.Run(work, work.Done.Length, default);
                Assert.All(work.Done, count => Assert.Equal(1, count));
            }
        });
    }

    [Fact]
    public void AnErrorInAPart_ComesBack_AndTheNextWorkIsFine()
    {
        for (int run = 0; run < 200; run++)
        {
            Assert.Equal("part 5", Assert.Throws<InvalidOperationException>(() => Cores.Run(new Counted(new int[9], fails: 5), 9, default)).Message);
            var work = new Counted(new int[9]);
            Cores.Run(work, 9, default);
            Assert.All(work.Done, count => Assert.Equal(1, count));
        }
    }

    [Fact]
    public void WorkInsideWork_LeavesTheOuterOneAlone()
    {
        for (int run = 0; run < 50; run++)
        {
            var work = new Nested(Environment.CurrentManagedThreadId);
            Cores.Run(work, 6, new(default, default, default, (ArraySegment<float>)new float[7], default));
            Assert.Equal((6, 24), (work.Right, work.Inner));
        }
    }

    private sealed class Nested(int caller) : IParts
    {
        public int Right, Inner;

        public void Run(in KernelCall call, int tile)
        {
            // The thread that shares the work is the last one to finish.
            if (Environment.CurrentManagedThreadId == caller)
                Thread.Sleep(5);
            for (int i = 0; i < 4; i++)
            {
                var inside = new Counted(new int[3]);
                Cores.Run(inside, 3, default);
                if (inside.Done.All(count => count == 1))
                    Interlocked.Increment(ref Inner);
            }
            if (call.Output.Floats.Count == 7)
                Interlocked.Increment(ref Right);
        }
    }

    /// <summary>Only the first place of the filter fits, so every result is a single product or sum.</summary>
    [Fact]
    public void AHugeStride_IsNoProblem()
    {
        var random = new Random(4);
        float[] image = Numbers(random, 25), filter = Numbers(random, 9);
        Tensor x = new(Op.Input, [1, 1, 5, 5]), w = new(Op.Input, [1, 1, 3, 3]), one = new(Op.Input, [1, 1, 1, 1]);
        float sum = 0;
        for (int i = 0; i < 9; i++)
            Add(ref sum, image[i / 3 * 5 + i % 3], filter[i]);
        int[] args = [int.MaxValue, 0, 1, 1];
        Assert.Equal([sum], Run(new(Op.Conv, one.Sizes, [x, w], args), (x, image), (w, filter)));
        Assert.Equal(Enumerable.Range(0, 9).Select(i => image[i / 3 * 5 + i % 3]), Run(new(Op.ConvWeight, w.Sizes, [x, one], args), (x, image), (one, [1f])));
        Assert.Equal(filter, Run(new(Op.ConvInput, x.Sizes, [one, w], args), (one, [1f]), (w, filter)).Where((_, i) => i / 5 < 3 && i % 5 < 3));
    }

    [Fact]
    public void AVeryLongColumn_TakesNoExtraMemory()
    {
        using var builtIn = Engine.Use(new CpuEngine()); // about the built-in kernels' memory and bits
        int length = 200_000;
        var product = MatMul(new Tensor(Op.Input, [8, length]), new Tensor(Op.Input, [length, 1]));
        Assert.Equal(0, new PanelKernel().Plan(product, mostTiles: 8, prepared: false).Sizes.Scratch);
        Assert.Equal(-1, new PanelKernel().Prepares(product));

        var random = new Random(5);
        float[] a = Numbers(random, 8 * length), b = Numbers(random, length);
        var expected = new float[8];
        for (int r = 0; r < 8; r++)
        for (int k = 0; k < length; k++)
            Add(ref expected[r], a[r * length + k], b[k]);
        Tensor x = new(Op.Input, [8, length]), y = new(Op.Input, [length, 1]);
        Assert.Equal(expected, Run(MatMul(x, y), (x, a), (y, b)));
    }

    private sealed class Counted(int[] done, int fails = -1) : IParts
    {
        public int[] Done => done;

        public void Run(in KernelCall call, int tile)
        {
            Interlocked.Increment(ref done[tile]);
            if (tile == fails)
                throw new InvalidOperationException($"part {tile}");
        }
    }

    // One rounding, as the engine does it.
    private static void Add(ref float sum, float a, float b) => sum = MathF.FusedMultiplyAdd(a, b, sum);

    private static float[] Run(Tensor output, params (Tensor Leaf, float[] Numbers)[] inputs)
        => Engine.Current.Prepared(new([.. inputs.Select(i => i.Leaf)], [output])).Run([.. inputs.Select(i => i.Numbers)])[0];

    private static float[] Numbers(Random random, int count) => [.. Enumerable.Range(0, count).Select(_ => random.NextSingle() * 2 - 1)];
}
