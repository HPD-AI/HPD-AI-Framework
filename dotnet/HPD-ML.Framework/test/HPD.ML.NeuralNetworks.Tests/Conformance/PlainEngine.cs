namespace HPD.ML.NeuralNetworks.Tests.Conformance;

/// <summary>
/// What every operation means, written as plainly as it can be: one number at a time, found by its index, on one core.
/// Sums are added up in double. The built-in engine is compared with this, so it must share no code with it.
/// </summary>
internal sealed class PlainEngine : IEngine
{
    public int Devices => 1;

    public ICompiled Compile(Plan plan) => new Program(plan.Alone(), Weights.None);

    public IHeldValue Hold(ElementType type, int length) => new Value(type, length);

    private sealed class Value(ElementType type, int length) : IHeldValue
    {
        public float[] Numbers { get; } = new float[length];
        public ElementType Type => type;
        public int Length => length;
        public void Write(StoredWeight numbers) => numbers.Floats().CopyTo(Numbers, 0);
        public StoredWeight Read(bool keep) => StoredWeight.Of([.. Numbers]);
        public void Clear() => Array.Clear(Numbers);
    }

    private sealed class Program(Graph graph, Weights frozen) : ICompiled, IPrepared
    {
        public Graph Graph { get; } = graph;

        public IReadOnlyList<(Tensor Node, string Kernel)> Kernels => [];

        public IPrepared Prepare(Weights weights) => new Program(Graph, weights);

        public Held Hold() => new(Graph.Weights.Length);

        public void Dispose() { }

        public void Run(IReadOnlyList<float[]> inputs, Held held, float[][] outputs)
        {
            float[] Given(Tensor weight, int i) => frozen.TryGet(weight, out var stored) ? stored.Floats() : ((Value)held[i]!).Numbers;
            Tensor[] leaves = [.. Graph.Inputs, .. Graph.Weights];
            float[][] numbers = [.. inputs, .. Graph.Weights.Select(Given)];
            Dictionary<Tensor, float[]> values;
            try
            {
                values = Evaluate(Graph, leaves, numbers);
                // Everything is known to be right before anything held changes.
                var updates = Graph.Updates
                    .Where(u => u.Guard < 0 || float.IsFinite(values[Graph.Outputs[u.Guard]][0]))
                    .Select(u => (
                    u.Weight,
                    Numbers: (float[])[.. values[u.Value]],
                    Rows: u.Rows is { } rows ? values[rows].Select(r => Line(r, Graph.Weights[u.Weight].Sizes[0])).ToArray() : null)).ToArray();
                for (int i = 0; i < outputs.Length; i++)
                    values[Graph.Outputs[i]].CopyTo(outputs[i], 0);
                foreach (var (weight, after, rows) in updates)
                {
                    var target = ((Value)held[weight]!).Numbers;
                    if (rows is null)
                        after.CopyTo(target, 0);
                    else
                        for (int r = 0, width = target.Length / Graph.Weights[weight].Sizes[0]; r < rows.Length; r++)
                            after.AsSpan(r * width, width).CopyTo(target.AsSpan(rows[r] * width));
                }
            }
            catch
            {
                foreach (var update in Graph.Updates.Where(u => u.InPlace))
                    Array.Clear(((Value)held[update.Weight]!).Numbers);
                throw;
            }
        }
    }

    /// <summary>The numbers of every step.</summary>
    public static Dictionary<Tensor, float[]> Evaluate(Graph graph, IReadOnlyList<float[]> inputs) => Evaluate(graph, graph.Inputs, inputs);

    private static Dictionary<Tensor, float[]> Evaluate(Graph graph, IReadOnlyList<Tensor> leaves, IReadOnlyList<float[]> inputs)
    {
        var values = new Dictionary<Tensor, float[]>();
        for (int i = 0; i < leaves.Count; i++)
            values[leaves[i]] = inputs[i];
        foreach (var step in graph.Steps)
            if (!values.ContainsKey(step))
                values[step] = One(step, [.. step.Inputs.Select(x => values[x])]);
        return values;
    }

    private static float[] One(Tensor t, float[][] x)
    {
        int[] sizes = t.Sizes, args = t.Args;
        int[] from = t.Inputs.Length > 0 ? t.Inputs[0].Sizes : [];
        var o = new float[t.Length];
        float[] Each(Func<int, float> number)
        {
            for (int i = 0; i < o.Length; i++)
                o[i] = number(i);
            return o;
        }

        switch (t.Op)
        {
            case Op.Fill: return Each(_ => t.Value);
            case Op.Constant: return Each(i => t.Data![i]);
            case Op.Add: return Each(i => x[0][i] + x[1][i]);
            case Op.Subtract: return Each(i => x[0][i] - x[1][i]);
            case Op.Multiply: return Each(i => x[0][i] * x[1][i]);
            case Op.Divide: return Each(i => x[0][i] / x[1][i]);
            case Op.Scale: return Each(i => x[0][i] * t.Value);
            case Op.Exp: return Each(i => MathF.Exp(x[0][i]));
            case Op.Log: return Each(i => MathF.Log(x[0][i]));
            case Op.Sqrt: return Each(i => MathF.Sqrt(x[0][i]));
            case Op.Sigmoid: return Each(i => 1 / (1 + MathF.Exp(-x[0][i])));
            case Op.Tanh: return Each(i => MathF.Tanh(x[0][i]));
            case Op.Cos: return Each(i => MathF.Cos(x[0][i]));
            case Op.Sin: return Each(i => MathF.Sin(x[0][i]));
            case Op.Power: return Each(i => MathF.Pow(x[0][i], x[1][i]));
            case Op.IsEqual: return Each(i => x[0][i] == x[1][i] ? 1 : 0);
            case Op.Attend:
            {
                int queries = sizes[^2], size = sizes[^1], keys = t.Inputs[1].Sizes[^2], length = t.Inputs[0].Sizes[^1];
                var result = new float[t.Length];
                for (int row = 0; row < t.Length / size; row++)
                {
                    int batch = row / queries, i = row % queries, seen = t.Args[0] == 1 ? Math.Min(i + 1 + (x.Length > 3 ? (int)x[3][0] : 0), keys) : keys;
                    var scores = new float[seen];
                    for (int j = 0; j < seen; j++)
                    {
                        float sum = 0;
                        for (int d = 0; d < length; d++)
                            sum = MathF.FusedMultiplyAdd(x[0][row * length + d], x[1][(batch * keys + j) * length + d], sum);
                        scores[j] = sum * (1 / MathF.Sqrt(length));
                    }
                    float largest = scores.Aggregate(float.NegativeInfinity, MathF.Max), total = 0;
                    for (int j = 0; j < seen; j++)
                        total += scores[j] = MathF.Exp(scores[j] - largest);
                    for (int j = 0; j < seen; j++)
                    {
                        float share = scores[j] / total;
                        for (int e = 0; e < size; e++)
                            result[row * size + e] = MathF.FusedMultiplyAdd(share, x[2][(batch * keys + j) * size + e], result[row * size + e]);
                    }
                }
                return result;
            }
            case Op.Order:
            {
                int length = sizes[^1];
                return [.. x[0].Chunk(length).SelectMany(line => Enumerable.Range(0, length)
                    .OrderBy(i => float.IsNaN(line[i])).ThenBy(i => line[i]).Select(i => (float)i))];
            }
            case Op.Relu: return Each(i => x[0][i] < 0 ? 0 : x[0][i]);
            case Op.IsPositive: return Each(i => x[0][i] > 0 ? 1 : 0);
            case Op.Round: return Each(i => MathF.Round(x[0][i], MidpointRounding.ToEven));
            case Op.ByteMatMul:
            {
                int columns = sizes[1], inner = from[1];
                return Each(i =>
                {
                    float[] row = x[0][(i / columns * inner)..((i / columns + 1) * inner)];
                    float largest = row.Max(MathF.Abs);
                    if (row.Any(n => !float.IsFinite(n)))
                        return float.NaN;
                    float step = largest * (1f / 127) >= 1.17549435e-38f ? largest * (1f / 127) : 1;
                    double sum = 0;
                    for (int k = 0; k < inner; k++)
                        sum += (double)Math.Clamp(MathF.Round(row[k] * (1 / step)), -127, 127) * x[1][k * columns + i % columns];
                    return (float)sum * step;
                });
            }
            case Op.Select: return Each(i => x[0][i] > 0 ? x[1][i] : x[2][i]);
            case Op.Reshape or Op.Widen: return Each(i => x[0][i]);

            case Op.Sum or Op.Max:
            {
                var sums = new double[o.Length];
                if (t.Op == Op.Max)
                    Array.Fill(sums, double.NegativeInfinity);
                for (int i = 0; i < x[0].Length; i++)
                {
                    int[] index = IndexOf(from, i);
                    int to = At(sizes, [.. index.Select((n, d) => sizes[d] == 1 ? 0 : n)]);
                    sums[to] = t.Op == Op.Sum ? sums[to] + x[0][i] : Math.Max(sums[to], x[0][i]);
                }
                return Each(i => (float)sums[i]);
            }
            case Op.CumSum:
            {
                int axis = args[0], step = sizes.Skip(axis + 1).Aggregate(1, (all, size) => all * size);
                bool backwards = args[1] == 1;
                var sums = new double[o.Length];
                for (int n = 0; n < o.Length; n++)
                {
                    int i = backwards ? o.Length - 1 - n : n, place = IndexOf(sizes, i)[axis];
                    bool first = place == (backwards ? sizes[axis] - 1 : 0);
                    sums[i] = first ? x[0][i] : sums[backwards ? i + step : i - step] + x[0][i];
                    o[i] = (float)sums[i];
                }
                return o;
            }
            case Op.Broadcast:
                return Each(i => x[0][At(from, [.. IndexOf(sizes, i).Select((n, d) => from[d] == 1 ? 0 : n)])]);
            case Op.Permute:
                return Each(i =>
                {
                    int[] index = IndexOf(sizes, i), there = new int[sizes.Length];
                    for (int d = 0; d < sizes.Length; d++)
                        there[args[d]] = index[d];
                    return x[0][At(from, there)];
                });
            case Op.Slice:
                return Each(i => x[0][At(from, [.. IndexOf(sizes, i).Select((n, d) => d == args[0] ? n + args[1] : n)])]);
            case Op.Pad:
                return Each(i =>
                {
                    int[] there = [.. IndexOf(sizes, i).Select((n, d) => d == args[0] ? n - args[1] : n)];
                    return there[args[0]] >= 0 && there[args[0]] < from[args[0]] ? x[0][At(from, there)] : 0;
                });

            case Op.MatMulTransposed:
            {
                int lines = sizes[^1], width = from[^1];
                return Each(i =>
                {
                    double sum = 0;
                    for (int d = 0; d < width; d++)
                        sum += (double)x[0][i / lines * width + d] * x[1][i % lines * width + d];
                    return (float)sum;
                });
            }
            case Op.MatMul:
            {
                int rows = sizes[^2], columns = sizes[^1], inner = from[^1];
                return Each(i =>
                {
                    int matrix = i / (rows * columns), row = i / columns % rows, column = i % columns;
                    double sum = 0;
                    for (int k = 0; k < inner; k++)
                        sum += (double)x[0][(matrix * rows + row) * inner + k] * x[1][(matrix * inner + k) * columns + column];
                    return (float)sum;
                });
            }

            case Op.Conv or Op.ConvInput or Op.ConvWeight:
                return Convolution(t, x);

            case Op.MaxPool:
            {
                int size = args[0];
                return Each(i =>
                {
                    int[] index = IndexOf(sizes, i);
                    float most = float.NegativeInfinity;
                    for (int y = 0; y < size; y++)
                    for (int z = 0; z < size; z++)
                        most = MathF.Max(most, x[0][At(from, [index[0], index[1], index[2] * size + y, index[3] * size + z])]);
                    return most;
                });
            }
            case Op.MaxPoolBack:
            {
                int size = args[0];
                int[] squares = t.Inputs[1].Sizes;
                for (int s = 0; s < x[1].Length; s++)
                {
                    int[] index = IndexOf(squares, s);
                    int[] places =
                    [
                        .. Enumerable.Range(0, size * size).Select(p
                            => At(sizes, [index[0], index[1], index[2] * size + p / size, index[3] * size + p % size]))
                    ];
                    // "Not below", so that a square with NaN gives its gradient to all.
                    float count = places.Count(p => !(x[0][p] < x[1][s]));
                    foreach (int p in places)
                        o[p] = x[0][p] < x[1][s] ? 0 : 1 / count * x[2][s];
                }
                return o;
            }

            case Op.Take:
            {
                int lines = from[0], width = sizes[^1];
                for (int i = 0; i < x[1].Length; i++)
                    Array.Copy(x[0], Line(x[1][i], lines) * width, o, i * width, width);
                return o;
            }
            case Op.AddAt:
            {
                // In float and in order, which is what it means to add one line after another.
                int columns = sizes[1];
                for (int i = 0; i < x[1].Length; i++)
                {
                    int line = Line(x[1][i], sizes[0]);
                    for (int c = 0; c < columns; c++)
                        o[line * columns + c] += x[0][i * columns + c];
                }
                return o;
            }

            case Op.ClassLoss or Op.ClassLossBack:
            {
                int width = from[^1];
                var result = new float[o.Length];
                for (int place = 0; place < x[1].Length; place++)
                {
                    float number = x[1][place];
                    if (!(number >= -1 && number < width && number == MathF.Floor(number)))
                        throw new ArgumentOutOfRangeException(nameof(number), number, "Not a class.");
                    if (number == -1)
                        continue;
                    var line = x[0].AsSpan(place * width, width).ToArray();
                    float largest = line.Max();
                    double sum = line.Sum(s => (double)MathF.Exp(s - largest));
                    if (t.Op == Op.ClassLoss)
                        result[place] = (float)(Math.Log(sum) - ((double)line[(int)number] - largest));
                    else
                        for (int c = 0; c < width; c++)
                            result[place * width + c] = (MathF.Exp(line[c] - largest) / (float)sum - (c == (int)number ? 1 : 0)) * x[2][place];
                }
                return result;
            }

            case Op.FirstAt: return Each(i => Array.IndexOf(x[0], x[0][i]));

            case Op.Put:
            {
                int axis = args[0], length = t.Inputs[1].Sizes[axis];
                float at = x[2][0];
                if (!(at >= 0 && at <= sizes[axis] - length && at == MathF.Floor(at)))
                    throw new ArgumentOutOfRangeException(nameof(at), at, $"{length} places do not fit there.");
                return Each(i =>
                {
                    int[] index = IndexOf(sizes, i);
                    int place = index[axis] - (int)at;
                    if (place < 0 || place >= length)
                        return x[0][i];
                    index[axis] = place;
                    return x[1][At(t.Inputs[1].Sizes, index)];
                });
            }

            case Op.While:
            {
                var (going, body, _) = t.Loop!;
                float[] list = [.. x[0]];
                float[][] outside = x[1..];
                while (Evaluate(going, [list, .. outside])[going.Outputs[0]][0] > 0)
                    list = [.. Evaluate(body, [list, .. outside])[body.Outputs[0]]];
                return list;
            }

            default:
                throw new NotSupportedException($"The plain definitions have nothing for {t.Op}. Write what it means here.");
        }
    }

    /// <summary>Every place of every filter, and what meets there. Which of the three it is says where the product goes.</summary>
    private static float[] Convolution(Tensor t, float[][] x)
    {
        int[] images = (t.Op == Op.ConvInput ? t.Sizes : t.Inputs[0].Sizes);
        int[] filters = (t.Op == Op.ConvWeight ? t.Sizes : t.Inputs[1].Sizes);
        int[] results = t.Op == Op.Conv ? t.Sizes : t.Op == Op.ConvInput ? t.Inputs[0].Sizes : t.Inputs[1].Sizes;
        int stride = t.Args[0], padding = t.Args[1], dilation = t.Args[2], groups = t.Args[3];
        var sums = new double[t.Length];

        for (int n = 0; n < images[0]; n++)
        for (int f = 0; f < filters[0]; f++)
        for (int y = 0; y < results[2]; y++)
        for (int z = 0; z < results[3]; z++)
        for (int k = 0; k < filters[1]; k++)
        for (int p = 0; p < filters[2]; p++)
        for (int q = 0; q < filters[3]; q++)
        {
            int down = y * stride + p * dilation - padding, across = z * stride + q * dilation - padding;
            if (down < 0 || down >= images[2] || across < 0 || across >= images[3])
                continue;
            // A filter meets the channels of its group.
            int channel = f / (filters[0] / groups) * filters[1] + k;
            int image = ((n * images[1] + channel) * images[2] + down) * images[3] + across;
            int weight = ((f * filters[1] + k) * filters[2] + p) * filters[3] + q;
            int result = ((n * results[1] + f) * results[2] + y) * results[3] + z;
            if (t.Op == Op.Conv)
                sums[result] += (double)x[0][image] * x[1][weight];
            else if (t.Op == Op.ConvInput)
                sums[image] += (double)x[0][result] * x[1][weight];
            else
                sums[weight] += (double)x[0][image] * x[1][result];
        }
        return [.. sums.Select(s => (float)s)];
    }

    private static int Line(float id, int lines)
        => id >= 0 && id < lines && float.IsInteger(id)
            ? (int)id
            : throw new ArgumentOutOfRangeException(nameof(id), id, $"A table of {lines} lines has no such line.");

    private static int[] IndexOf(int[] sizes, int at)
    {
        var index = new int[sizes.Length];
        for (int d = sizes.Length - 1; d >= 0; at /= sizes[d--])
            index[d] = at % sizes[d];
        return index;
    }

    private static int At(int[] sizes, int[] index)
    {
        int at = 0;
        for (int d = 0; d < sizes.Length; d++)
            at = at * sizes[d] + index[d];
        return at;
    }
}
