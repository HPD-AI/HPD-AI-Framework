namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>What kind of numbers go into an input.</summary>
internal enum Kind
{
    Mixed,    // from -2 to 2, with some zeros
    Positive, // from 0.2 to 3
    Away,     // from 0.3 to 2 on either side of 0
    Lines     // numbers of lines of a table
}

/// <param name="PerRow">Whether its first size is the number of rows of the case.</param>
/// <param name="Slope">Whether the loss changes with it, so that it has a gradient.</param>
internal sealed record Leaf(int[] Sizes, Kind Kind = Kind.Mixed, bool PerRow = false, bool Slope = true, int Lines = 0);

internal sealed record Use(Leaf[] Leaves, Func<Tensor[], Tensor> Build);

/// <summary>One way to use an operation, for any number of rows.</summary>
/// <param name="Rows">With how many rows it is tried.</param>
/// <param name="Alone">Whether a row of the result comes from the same row of the inputs, so that it can be run alone.</param>
internal sealed record Variant(string Name, int[] Rows, Func<int, Use> At, bool Alone);

/// <summary>A case with its number of rows: what to compile and what to give it.</summary>
internal sealed class Built
{
    /// <param name="held">Which leaves are weights of the graph, not inputs. Null: none.</param>
    public Built(Variant variant, int rows, Func<int, bool>? held = null)
    {
        Name = $"{variant.Name}, {rows} rows";
        Rows = rows;
        Use = variant.At(rows);
        Inputs = [.. Use.Leaves.Select((l, i) => new Tensor(held?.Invoke(i) == true ? Op.Weight : Op.Input, l.Sizes))];
        Output = Use.Build(Inputs);
    }

    public string Name { get; }
    public int Rows { get; }
    public Use Use { get; }
    public Tensor[] Inputs { get; }
    public Tensor Output { get; }

    public Graph Forward => Of(Output);

    private Graph Of(params Tensor[] outputs)
        => new([.. Inputs.Where(x => x.Op == Op.Input)], outputs, [.. Inputs.Where(x => x.Op == Op.Weight)]);

    /// <summary>The result, and the gradient of one number made of it for every input that has one.</summary>
    public Graph WithGradients
    {
        get
        {
            // The same factors in every row, so that a row alone gets the same gradient.
            int length = Output.Length / Output.Sizes[0];
            var factors = Constant([.. Enumerable.Range(0, Output.Length).Select(i => 0.5f + i % length * 7 % 5 * 0.3f)], Output.Sizes);
            var loss = Sum(Output * Output * factors + Output * factors);
            var wanted = Inputs.Where((_, i) => Use.Leaves[i].Slope).ToArray();
            var gradients = Gradients.Core(loss, [.. wanted]);
            var lost = wanted.Where(x => !gradients.ContainsKey(x)).ToArray();
            Assert.True(lost.Length == 0 || Output.Op is Op.IsPositive or Op.Round or Op.ByteMatMul or Op.IsEqual or Op.Order, $"{Name}: there is no gradient for {lost.FirstOrDefault()}.");
            return Of([Output, .. wanted.Where(gradients.ContainsKey).Select(x => gradients[x])]);
        }
    }

    /// <summary>Which of the outputs of <see cref="WithGradients"/> has one row for every row of the case.</summary>
    public bool[] PerRow(Graph graph)
    {
        var wanted = Use.Leaves.Where(l => l.Slope).ToArray();
        return graph.Outputs.Length == 1 ? [true] : [true, .. wanted.Select(l => l.PerRow)];
    }

    /// <summary>The numbers. Row r is the same, however many rows there are.</summary>
    public float[][] Numbers(int seed = 0)
        => [.. Use.Leaves.Select((leaf, i) => Values(leaf, seed * 100 + i))];

    private static float[] Values(Leaf leaf, int seed)
    {
        var random = new Random(seed + 11);
        return
        [
            .. Enumerable.Range(0, Count(leaf.Sizes)).Select(_ => leaf.Kind switch
            {
                Kind.Positive => 0.2f + random.NextSingle() * 2.8f,
                Kind.Away => (0.3f + random.NextSingle() * 1.7f) * (random.Next(2) == 0 ? -1 : 1),
                Kind.Lines => random.Next(leaf.Lines),
                _ => random.Next(11) == 0 ? 0 : random.NextSingle() * 4 - 2
            })
        ];
    }
}

/// <summary>Ways to use every operation, with awkward shapes: one row, one column, and lengths that fit no vector.</summary>
internal static class Cases
{
    private static readonly int[] Few = [1, 3, 13];
    private static readonly int[] Widths = [1, 7, 17, 33];

    private static Leaf Rows(params int[] sizes) => new(sizes, PerRow: true);

    private static Leaf Shared(params int[] sizes) => new(sizes);

    /// <summary>For each place a whole number from 0 to this: one above the class, so that 0 stands for no answer.</summary>
    private static Leaf Classes(int[] places, int classes) => new(places, Kind.Lines, PerRow: true, Slope: false, Lines: classes + 1);

    private static Variant ClassLines(bool back, string name, int[] rows, int[] places, int classes)
        => Alone(name, rows, r =>
        {
            int[] at = [r, .. places];
            Func<Tensor[], Tensor> build = back
                ? x => new(Op.ClassLossBack, [.. at, classes], [x[0], x[1] - 1f, x[2]])
                : x => new(Op.ClassLoss, at, [x[0], x[1] - 1f]);
            Leaf[] leaves = [Rows([.. at, classes]), Classes(at, classes)];
            return Of(build, back ? [.. leaves, Rows(at) with { Slope = false }] : leaves);
        });

    private static IEnumerable<Variant> ClassCases(bool back)
    {
        string op = back ? "ClassLossBack" : "ClassLoss";
        return
        [
            .. Widths.Select(w => ClassLines(back, $"{op} of {w} classes", Few, [], w)),
            ClassLines(back, $"{op} of 60001 classes", [1], [], 60_001),
            ClassLines(back, $"{op} of 259 classes", [257], [], 259),
            ClassLines(back, $"{op} of rows and positions", Few, [5], 11)
        ];
    }

    /// <summary>One whole number from 0 to below this.</summary>
    private static Leaf Position(int places) => new([1], Kind.Lines, Slope: false, Lines: places);

    private static Variant Alone(string name, int[] rows, Func<int, Use> at) => new(name, rows, at, true);

    private static Variant Together(string name, int[] rows, Func<int, Use> at) => new(name, rows, at, false);

    private static Use Of(Func<Tensor[], Tensor> build, params Leaf[] leaves) => new(leaves, build);

    /// <summary>For small widths and a few rows, and two that are large enough to be shared between cores.</summary>
    private static IEnumerable<Variant> EachWidth(string name, Func<int, int, Use> at)
        => Widths.Select(w => Alone($"{name} of {w}", Few, r => at(r, w)))
            .Append(Alone($"{name} of 60001", [1], r => at(r, 60_001)))
            .Append(Alone($"{name} of 259", [257], r => at(r, 259)));

    private static IEnumerable<Variant> Unary(string name, Func<Tensor, Tensor> function, Kind kind = Kind.Mixed)
        => EachWidth(name, (r, w) => Of(x => function(x[0]), Rows(r, w) with { Kind = kind }));

    private static IEnumerable<Variant> Binary(string name, Func<Tensor, Tensor, Tensor> function, Kind second = Kind.Mixed)
        => EachWidth(name, (r, w) => Of(x => function(x[0], x[1]), Rows(r, w), Rows(r, w) with { Kind = second }))
            .Append(Alone($"{name} with a shared row", Few, r => Of(x => function(x[0], x[1]), Rows(r, 9), Shared(9) with { Kind = second })))
            .Append(Alone($"{name} with a column", Few, r => Of(x => function(x[0], x[1]), Rows(r, 9), Rows(r, 1) with { Kind = second })));

    private static IEnumerable<Variant> Reductions(Op op)
    {
        Variant Over(int[] rows, int[] rest, int[] axes)
        {
            Func<int, Use> at = r =>
            {
                int[] sizes = [r, .. rest];
                return Of(
                    x => new(op, [.. sizes.Select((size, d) => axes.Contains(d) ? 1 : size)], [x[0]], axes),
                    axes.Contains(0) ? Shared(sizes) : Rows(sizes));
            };
            return new($"{op} of {Tensor.Describe(rest)} over {Tensor.Describe(axes)}", rows, at, !axes.Contains(0));
        }

        return
        [
            .. Widths.SelectMany(w => new[] { Over(Few, [w], [1]), Over(Few, [w], [0]), Over(Few, [w], [0, 1]) }),
            .. new int[][] { [0], [1], [2], [0, 1], [0, 2], [1, 2], [0, 1, 2] }.Select(axes => Over([1, 19], [5, 23], axes)),
            Over([37], [1, 3, 1], [1, 3]),
            // Enough to be shared, and to add up many lines at once.
            Over([61], [1025], [0]), Over([61], [1025], [1]), Over([3], [40_000], [0, 1]), Over([9], [33, 65], [1]), Over([9], [33, 65], [0, 2])
        ];
    }

    private static Variant Matrices(int inner, int columns, int[] rows)
        => Alone($"MatMul {inner} by {columns}", rows, r => Of(x => MatMul(x[0], x[1]), Rows(r, inner), Shared(inner, columns)));

    /// <summary>Images of channels x height x width and filters of size k.</summary>
    private sealed record Images(int Channels, int Height, int Width, int Filters, int K, int Stride, int Padding, int Dilation = 1, int Groups = 1)
    {
        private int Out(int size) => (size + 2 * Padding - Dilation * (K - 1) - 1) / Stride + 1;
        public int[] Image(int rows) => [rows, Channels, Height, Width];
        public int[] Filter => [Filters, Channels / Groups, K, K];
        public int[] Result(int rows) => [rows, Filters, Out(Height), Out(Width)];
        public int[] Args => [Stride, Padding, Dilation, Groups];
        public override string ToString() => $"{Channels}x{Height}x{Width}, {Filters} filters of {K}, stride {Stride}, padding {Padding}"
            + (Dilation > 1 ? $", dilation {Dilation}" : "") + (Groups > 1 ? $", {Groups} groups" : "");
    }

    private static readonly (Images Shape, int[] Rows)[] Convolutions =
    [
        (new(1, 1, 1, 1, 1, 1, 0), [1, 3]),
        (new(2, 5, 4, 3, 3, 1, 1), [1, 3]),
        (new(2, 7, 9, 2, 3, 2, 1), [3]),
        (new(3, 3, 17, 5, 3, 1, 0), [3]),
        (new(2, 6, 1, 3, 1, 1, 0), [3]),
        (new(1, 1, 1, 2, 5, 1, 5), [2]), // a filter larger than the image, and more padding than image
        (new(3, 19, 23, 7, 3, 1, 1), [11]),
        (new(2, 21, 22, 37, 3, 1, 1), [1, 17]), // several panels of filters, and many images
        (new(4, 7, 6, 6, 3, 1, 1, Groups: 2), [1, 3]),
        (new(5, 6, 7, 5, 3, 1, 1, Groups: 5), [1, 3]), // depthwise
        (new(3, 9, 10, 6, 3, 2, 1, Groups: 3), [3]), // depthwise, two filters for each channel
        (new(2, 11, 12, 3, 3, 1, 2, Dilation: 2), [1, 3]),
        (new(2, 3, 4, 2, 2, 3, 4, Dilation: 3), [2]), // zeros only around a filter at the corners
        (new(8, 13, 15, 12, 3, 2, 3, Dilation: 3, Groups: 4), [3]),
        (new(4, 9, 11, 80, 3, 1, 1, Groups: 2), [1, 17]), // several panels of filters in each group
        (new(64, 12, 13, 64, 3, 1, 2, Dilation: 2, Groups: 64), [17]) // depthwise, large enough to be shared
    ];

    private static readonly (int Channels, int Height, int Width, int Size, int[] Rows)[] Pools =
    [
        (1, 1, 1, 1, [1, 3]), (2, 4, 6, 2, [1, 3]), (3, 9, 21, 3, [3]), (1, 2, 34, 2, [5]), (2, 3, 5, 1, [2]), (5, 64, 66, 2, [13])
    ];

    private static readonly Dictionary<Op, IReadOnlyList<Variant>> All = new()
    {
        [Op.Fill] = [.. EachWidth("Fill", (r, w) => Of(x => x[0] * Fill(1.5f, r, w), Rows(r, w)))],
        [Op.Constant] =
        [
            .. EachWidth("Constant", (r, w) => Of(x => x[0] * Constant([.. Enumerable.Range(0, r * w).Select(i => i % w * 0.25f - 1)], r, w), Rows(r, w)))
        ],
        [Op.Add] = [.. Binary("Add", (a, b) => a + b)],
        [Op.Subtract] = [.. Binary("Subtract", (a, b) => a - b)],
        [Op.Multiply] = [.. Binary("Multiply", (a, b) => a * b)],
        [Op.Divide] = [.. Binary("Divide", (a, b) => a / b, Kind.Away)],
        [Op.Scale] = [.. Unary("Scale", a => a * 0.7f)],
        [Op.Exp] = [.. Unary("Exp", Exp)],
        [Op.Log] = [.. Unary("Log", Log, Kind.Positive)],
        [Op.Sqrt] = [.. Unary("Sqrt", Sqrt, Kind.Positive)],
        [Op.Sigmoid] = [.. Unary("Sigmoid", Sigmoid)],
        [Op.Tanh] = [.. Unary("Tanh", Tanh)],
        [Op.Relu] = [.. Unary("Relu", Relu)],
        [Op.Cos] = [.. Unary("Cos", Cos)],
        [Op.Sin] = [.. Unary("Sin", Sin)],
        [Op.Power] =
        [
            .. EachWidth("Power", (r, w) => Of(x => Pow(x[0], x[1]), Rows(r, w) with { Kind = Kind.Positive }, Rows(r, w))),
            Alone("Power of a shared row", Few, r => Of(x => Pow(x[0], x[1]), Rows(r, 9) with { Kind = Kind.Positive }, Shared(9)))
        ],
        [Op.Order] =
        [
            .. EachWidth("Order", (r, w) => Of(x => new(Op.Order, x[0].Sizes, [x[0]]), Rows(r, w) with { Slope = false })),
            // Rounded, so that some are equal and must keep their order.
            .. EachWidth("Order of equal numbers", (r, w) => Of(
                x => new(Op.Order, x[0].Sizes, [RoundToWhole(x[0])]), Rows(r, w) with { Slope = false }))
        ],
        [Op.ClassLoss] = [.. ClassCases(back: false)],
        [Op.ClassLossBack] = [.. ClassCases(back: true)],
        [Op.MatMulTransposed] =
        [
            .. new (int Rows, int Lines, int Width)[] { (1, 1, 1), (1, 7, 5), (3, 4, 13), (1, 1001, 64), (9, 300, 33) }
                .Select(s => Alone($"MatMulTransposed {s.Rows} with {s.Lines} of {s.Width}", [1, 4], r => Of(
                    x => new(Op.MatMulTransposed, [r, s.Rows, s.Lines], [x[0], x[1]]),
                    Rows(r, s.Rows, s.Width), Shared(s.Lines, s.Width))))
        ],
        [Op.Attend] =
        [
            .. new (int Queries, int Keys, int Width, int Size, bool Causal)[]
                { (1, 1, 1, 1, false), (3, 5, 4, 2, false), (5, 5, 8, 8, true), (7, 3, 9, 1, true), (19, 33, 17, 6, false), (40, 40, 64, 64, true) }
                .Select(s => Alone($"Attend {s.Queries} to {s.Keys} of {s.Width}{(s.Causal ? ", causal" : "")}", [1, 4], r => Of(
                    x => new(Op.Attend, [r, s.Queries, s.Size], [x[0], x[1], x[2]], [s.Causal ? 1 : 0, 0]),
                    Rows(r, s.Queries, s.Width), Rows(r, s.Keys, s.Width), Rows(r, s.Keys, s.Size)))),
            // Keys kept from earlier: so many come before the first query. Those after a query's own are not looked at.
            .. new[] { (1, 0), (1, 6), (1, 19), (4, 9) }
                .Select(s => Alone($"Attend {s.Item1} after {s.Item2} of 20 kept", [1, 4], r => Of(
                    x => new(Op.Attend, [r, s.Item1, 8], [x[0], x[1], x[2], Constant([s.Item2], 1)], [1, 0]),
                    Rows(r, s.Item1, 8), Rows(r, 20, 8), Rows(r, 20, 8))))
        ],
        // Rounded, so that some are equal.
        [Op.IsEqual] =
        [
            .. EachWidth("IsEqual", (r, w) => Of(
                x => Equal(RoundToWhole(x[0]), RoundToWhole(x[1])), Rows(r, w) with { Slope = false }, Rows(r, w) with { Slope = false }))
        ],
        [Op.IsPositive] = [.. Unary("IsPositive", a => a > 0f)],
        [Op.Round] = [.. EachWidth("Round", (r, w) => Of(x => RoundToWhole(x[0] * 3f), Rows(r, w) with { Slope = false }))],
        // With a matrix of floats. A ternary one is never an input: see TernaryTests.
        [Op.ByteMatMul] =
        [
            .. new[] { (1, 1), (5, 17), (64, 33), (129, 3), (300, 65) }.Select(s => Alone($"ByteMatMul {s.Item1} by {s.Item2}", [1, 4, 13], r => Of(
                x => ByteMatMul(x[0], x[1]), Rows(r, s.Item1) with { Slope = false }, Shared(s.Item1, s.Item2) with { Slope = false })))
        ],
        [Op.Sum] = [.. Reductions(Op.Sum)],
        [Op.Max] = [.. Reductions(Op.Max)],
        [Op.Broadcast] =
        [
            // To the same size it would be no operation at all, so there is no width of 1 here.
            .. new[] { 2, 7, 17, 33, 60_001 }.Select(w => Alone($"Broadcast a column to {w}", [1, 3], r => Of(x => Expand(x[0], [r, w]), Rows(r, 1)))),
            .. new[] { 1, 7, 17, 33 }.Select(w => Together($"Broadcast a row of {w}", [3, 13], r => Of(x => Expand(x[0], [r, w]), Shared(1, w)))),
            Alone("Broadcast inside", Few, r => Of(x => Expand(x[0], [r, 5, 9]), Rows(r, 1, 9))),
            Together("Broadcast one number", [1, 257], r => Of(x => Expand(x[0], [r, 259]), Shared(1, 1)))
        ],
        [Op.Reshape] = [.. EachWidth("Reshape", (r, w) => Of(x => Reshape(x[0], r, 1, w), Rows(r, w)))],
        [Op.Permute] =
        [
            .. Widths.SelectMany(w => new[]
            {
                Alone($"Permute rows of 3x{w}", Few, r => Of(x => Permute(x[0], 0, 2, 1), Rows(r, 3, w))),
                Together($"Permute all of 3x{w}", Few, r => Of(x => Permute(x[0], 2, 1, 0), Shared(r, 3, w))),
                Together($"Permute first two of 3x{w}", Few, r => Of(x => Permute(x[0], 1, 0, 2), Shared(r, 3, w)))
            }),
            Together("Permute a large matrix", [257], r => Of(x => Transpose(x[0]), Shared(r, 263))),
            Alone("Permute large rows", [17], r => Of(x => Permute(x[0], 0, 3, 1, 2), Rows(r, 5, 33, 35)))
        ],
        [Op.Slice] =
        [
            .. EachWidth("Slice", (r, w) => Of(x => Slice(x[0], 1, 2, w), Rows(r, w + 3))),
            Together("Slice of rows", [3, 13], r => Of(x => Slice(x[0], 0, 1, r - 2), Shared(r, 17))),
            Alone("Slice inside", Few, r => Of(x => Slice(x[0], 2, 1, 7), Rows(r, 3, 11)))
        ],
        [Op.Pad] =
        [
            .. EachWidth("Pad", (r, w) => Of(x => Pad(x[0], 1, 2, 3), Rows(r, w))),
            Together("Pad rows", Few, r => Of(x => Pad(x[0], 0, 1, 2), Shared(r, 17))),
            Alone("Pad inside", Few, r => Of(x => Pad(x[0], 2, 0, 5), Rows(r, 3, 11)))
        ],
        [Op.MatMul] =
        [
            Matrices(1, 1, [1, 3, 4, 5, 13]), Matrices(5, 1, [1, 5, 13]), Matrices(1, 9, [1, 5, 13]), Matrices(7, 33, [1, 3, 4, 5, 13]),
            Matrices(33, 17, [4, 7]), Matrices(3, 129, [9]),
            // Large enough to be shared.
            Matrices(65, 67, [61]), Matrices(300, 1, [1001]),
            Alone("MatMul of batches", [1, 5], r => Of(x => MatMul(x[0], x[1]), Rows(r, 3, 4), Rows(r, 4, 35))),
            Alone("MatMul of rows with a shared matrix", [5], r => Of(x => MatMul(x[0], x[1]), Rows(r, 6, 8), Shared(8, 3)))
        ],
        [Op.Conv] =
        [
            .. Convolutions.Select(c => Alone($"Conv {c.Shape}", c.Rows, r => Of(
                x => Conv(x[0], x[1], c.Shape.Stride, c.Shape.Padding, c.Shape.Dilation, c.Shape.Groups), Rows(c.Shape.Image(r)), Shared(c.Shape.Filter))))
        ],
        [Op.ConvInput] =
        [
            .. Convolutions.Select(c => Alone($"ConvInput {c.Shape}", c.Rows, r => Of(
                x => new(Op.ConvInput, c.Shape.Image(r), [x[0], x[1]], c.Shape.Args), Rows(c.Shape.Result(r)), Shared(c.Shape.Filter))))
        ],
        [Op.ConvWeight] =
        [
            .. Convolutions.Select(c => Together($"ConvWeight {c.Shape}", c.Rows, r => Of(
                x => new(Op.ConvWeight, c.Shape.Filter, [x[0], x[1]], c.Shape.Args), Shared(c.Shape.Image(r)), Shared(c.Shape.Result(r)))))
        ],
        [Op.CumSum] =
        [
            .. EachWidth("CumSum", (r, w) => Of(x => CumSum(x[0]), Rows(r, w))),
            .. EachWidth("CumSum backwards", (r, w) => Of(x => new(Op.CumSum, x[0].Sizes, [x[0]], [1, 1]), Rows(r, w))),
            Alone("CumSum inside", Few, r => Of(x => CumSum(x[0], 1), Rows(r, 5, 11))),
            Alone("CumSum inside, long and many side by side", [1, 3], r => Of(x => CumSum(x[0], 1), Rows(r, 300, 71))),
            Alone("CumSum over two groups", [1, 3], r => Of(x => CumSum(x[0], 2), Rows(r, 3, 129))),
            Together("CumSum of rows", [3, 13, 257], r => Of(x => CumSum(x[0], 0), Shared(r, 17)))
        ],
        [Op.MaxPool] =
        [
            .. Pools.Select(p => Alone($"MaxPool {p.Channels}x{p.Height}x{p.Width} by {p.Size}", p.Rows, r => Of(
                x => MaxPool(x[0], p.Size), Rows(r, p.Channels, p.Height, p.Width)))),
            Alone("MaxPool with a rest", [3], r => Of(x => MaxPool(x[0], 2), Rows(r, 2, 5, 7)))
        ],
        [Op.MaxPoolBack] =
        [
            .. Pools.Select(p => Alone($"MaxPoolBack {p.Channels}x{p.Height}x{p.Width} by {p.Size}", p.Rows, r => Of(
                x => new(Op.MaxPoolBack, [r, p.Channels, p.Height, p.Width], [x[0], MaxPool(x[0], p.Size), x[1]], [p.Size]),
                Rows(r, p.Channels, p.Height, p.Width) with { Slope = false },
                Rows(r, p.Channels, p.Height / p.Size, p.Width / p.Size))))
        ],
        [Op.Take] =
        [
            .. Widths.Select(w => Alone($"Take lines of {w}", Few, r => Of(
                x => Take(x[0], x[1]), Shared(5, w), new Leaf([r, 3], Kind.Lines, PerRow: true, Slope: false, Lines: 5)))),
            Alone("Take one number", [1], r => Of(x => Take(x[0], x[1]), Shared(1, 1), new Leaf([r], Kind.Lines, true, false, 1))),
            Alone("Take many lines", [2001], r => Of(x => Take(x[0], x[1]), Shared(97, 65), new Leaf([r], Kind.Lines, true, false, 97)))
        ],
        [Op.AddAt] =
        [
            .. Widths.Select(w => Together($"AddAt lines of {w}", Few, r => Of(
                x => new(Op.AddAt, [5, w], [x[0], x[1]]), Shared(r, w), new Leaf([r], Kind.Lines, Slope: false, Lines: 5)))),
            Together("AddAt many lines", [2001], r => Of(
                x => new(Op.AddAt, [97, 65], [x[0], x[1]]), Shared(r, 65), new Leaf([r], Kind.Lines, Slope: false, Lines: 97)))
        ],
        [Op.FirstAt] =
        [
            // A network only asks for gradients through what is looked up with it, never through the places themselves.
            .. Widths.Select(w => Together($"FirstAt of {w} rows of lines", Few, r => Of(
                x => new(Op.FirstAt, [r * w], [Reshape(x[0], r * w)]), new Leaf([r, w], Kind.Lines, PerRow: true, Slope: false, Lines: 5)))),
            Together("FirstAt of many lines", [2001], r => Of(
                x => new(Op.FirstAt, [r], [x[0]]), new Leaf([r], Kind.Lines, Slope: false, Lines: 97))),
            Together("FirstAt of large numbers", [1, 257], r => Of(
                x => new(Op.FirstAt, [r], [x[0]]), new Leaf([r], Kind.Lines, Slope: false, Lines: 1 << 24)))
        ],
        [Op.Select] =
        [
            .. EachWidth("Select", (r, w) => Of(x => Where(x[0], x[1], x[2]), Rows(r, w) with { Slope = false }, Rows(r, w), Rows(r, w))),
            .. EachWidth("Select a number or", (r, w) => Of(x => Where(x[0], 0.5f, x[1]), Rows(r, w) with { Slope = false }, Rows(r, w))),
            .. EachWidth("Select or a number", (r, w) => Of(x => Where(x[0], x[1], -0.5f), Rows(r, w) with { Slope = false }, Rows(r, w)))
        ],
        [Op.Put] =
        [
            .. Widths.Select(w => Alone($"Put into rows of {w + 3}", Few, r => Of(
                x => Put(x[0], x[1], 1, x[2]), Rows(r, w + 3), Rows(r, w), Position(4)))),
            Alone("Put inside", Few, r => Of(x => Put(x[0], x[1], 1, x[2]), Rows(r, 5, 9), Rows(r, 1, 9), Position(5))),
            Alone("Put at the last axis", Few, r => Of(x => Put(x[0], x[1], -1, x[2]), Rows(r, 3, 11), Rows(r, 3, 11), Position(1))),
            Alone("Put large rows", [7], r => Of(x => Put(x[0], x[1], 1, x[2]), Rows(r, 3, 20_001), Rows(r, 1, 20_001), Position(3))),
            Together("Put rows", [3, 13], r => Of(x => Put(x[0], x[1], 0, x[2]), Shared(r, 17), Shared(2, 17), Position(2)))
        ],
        // Of floats here: of stored numbers in 8 and 4 bits in SmallWeightTests.
        [Op.Widen] = [.. EachWidth("Widen", (r, w) => Of(x => Widen(x[0]), Rows(r, w)))],
        [Op.While] =
        [
            .. Widths.Select(w => Alone($"While on rows of {w}", Few, r => Of(
                x => While([x[0]], _ => 1f, s => [Tanh(MatMul(s[0], x[1])) + s[0] * 0.5f], max: 3)[0], Rows(r, w), Shared(w, w)))),
            // How often it goes round depends on the numbers, so a row alone may go round another number of times.
            Together("While as long as needed", [1, 5], r => Of(
                x => While([x[0]], s => 3f - Max(s[0]), s => [s[0] + x[1]], max: 9)[0], Shared(r, 7), Shared(7) with { Kind = Kind.Positive }))
        ]
    };

    public static IEnumerable<Op> Operations => All.Keys;

    /// <summary>An operation without one is a gap, and that is a failure.</summary>
    public static IReadOnlyList<Variant> Of(Op op)
        => All.TryGetValue(op, out var variants) && variants.Count > 0
            ? variants
            : throw new InvalidOperationException($"The conformance suite has no case for {op}. Add one to Cases.");

    public static IEnumerable<Built> Every(Op op) => Of(op).SelectMany(v => v.Rows.Select(r => new Built(v, r)));
}
