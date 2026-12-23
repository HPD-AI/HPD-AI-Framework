namespace HPD.ML.NeuralNetworks;

/// <summary>The only thing to write for a new engine.</summary>
internal interface IEngine { ICompiled Compile(Graph graph); }
/// <summary>Takes a value for each graph input and returns one for each output. Safe to call from several threads.</summary>
internal interface ICompiled { float[][] Run(IReadOnlyList<float[]> inputs); }
internal static class Engine { public static IEngine Current { get; set; } = new SimpleEngine(); }

/// <summary>Slow and plain. It says what every operation means, and other engines are checked against it.</summary>
internal class SimpleEngine : IEngine
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Loop, (ICompiled, ICompiled)> _loops = new();
    public ICompiled Compile(Graph graph) => new Compiled(graph, Compute);

    private sealed class Compiled : ICompiled
    {
        private readonly Graph _g; private readonly Func<Tensor, float[][], float[]> _compute; private readonly Dictionary<Tensor, int> _index = []; private readonly List<int>[] _free;
        public Compiled(Graph g, Func<Tensor, float[][], float[]> compute)
        {
            (_g, _compute) = (g, compute); var given = g.Inputs.ToHashSet(); var last = new Dictionary<Tensor, int>();
            for (int i = 0; i < g.Steps.Length; i++) { _index[g.Steps[i]] = i; if (!given.Contains(g.Steps[i])) foreach (var x in g.Steps[i].Inputs) last[x] = i; }
            _free = [.. g.Steps.Select(_ => new List<int>())];
            foreach (var (t, i) in last) if (!g.Outputs.Contains(t)) _free[i].Add(_index[t]);
        }
        public float[][] Run(IReadOnlyList<float[]> inputs)
        {
            var v = new float[_g.Steps.Length][];
            for (int i = 0; i < _g.Inputs.Length; i++)
            {
                if (inputs[i].Length != _g.Inputs[i].Length) throw new ArgumentException($"Input {i} is {_g.Inputs[i]}, but got {inputs[i].Length} numbers.");
                if (_index.TryGetValue(_g.Inputs[i], out int at)) v[at] = inputs[i];
            }
            for (int i = 0; i < v.Length; i++) { var t = _g.Steps[i]; v[i] ??= _compute(t, [.. t.Inputs.Select(x => v[_index[x]])]); foreach (int f in _free[i]) v[f] = null!; }
            return [.. _g.Outputs.Select(o => v[_index[o]])];
        }
    }

    internal static int[] Strides(int[] s) { var o = new int[s.Length]; int n = 1; for (int i = s.Length - 1; i >= 0; i--) { o[i] = n; n *= s[i]; } return o; }
    /// <summary>For each place in a tensor of these sizes, base + the sum of index times step.</summary>
    private static void Walk(int[] sizes, int[] steps, int start, Action<int, int> at)
    {
        int n = sizes.Aggregate(1, (a, b) => a * b); var index = new int[sizes.Length]; int other = start;
        for (int i = 0; i < n; i++)
        {
            at(i, other);
            for (int d = sizes.Length - 1; d >= 0; d--) { other += steps[d]; if (++index[d] < sizes[d]) break; other -= steps[d] * sizes[d]; index[d] = 0; }
        }
    }

    protected virtual float[] Compute(Tensor t, float[][] x)
    {
        var o = new float[t.Length]; float[] a = x.Length > 0 ? x[0] : [], b = x.Length > 1 ? x[1] : []; int[] s = t.Sizes, i0 = x.Length > 0 ? t.Inputs[0].Sizes : [];
        void Each(Func<float, float> f) { for (int i = 0; i < o.Length; i++) o[i] = f(a[i]); }
        switch (t.Op)
        {
            case Op.Fill: Array.Fill(o, t.Value); break;
            case Op.Constant: return t.Data!;
            case Op.Add: for (int i = 0; i < o.Length; i++) o[i] = a[i] + b[i]; break;
            case Op.Subtract: for (int i = 0; i < o.Length; i++) o[i] = a[i] - b[i]; break;
            case Op.Multiply: for (int i = 0; i < o.Length; i++) o[i] = a[i] * b[i]; break;
            case Op.Divide: for (int i = 0; i < o.Length; i++) o[i] = a[i] / b[i]; break;
            case Op.Scale: for (int i = 0; i < o.Length; i++) o[i] = a[i] * t.Value; break;
            case Op.Exp: Each(MathF.Exp); break;
            case Op.Log: Each(MathF.Log); break;
            case Op.Sqrt: Each(MathF.Sqrt); break;
            case Op.Sigmoid: Each(v => 1 / (1 + MathF.Exp(-v))); break;
            case Op.Tanh: Each(MathF.Tanh); break;
            case Op.IsPositive: Each(v => v > 0 ? 1 : 0); break;
            case Op.Reshape: return a;
            case Op.Sum or Op.Max:
                bool max = t.Op == Op.Max; if (max) Array.Fill(o, float.NegativeInfinity);
                int[] st = Strides(s); Walk(i0, [.. st.Select((v, d) => t.Args.Contains(d) ? 0 : v)], 0, (i, j) => o[j] = max ? MathF.Max(o[j], a[i]) : o[j] + a[i]); break;
            case Op.Broadcast: Walk(s, [.. Strides(i0).Select((v, d) => i0[d] == 1 ? 0 : v)], 0, (i, j) => o[i] = a[j]); break;
            case Op.Permute: var from = Strides(i0); Walk(s, [.. t.Args.Select(d => from[d])], 0, (i, j) => o[i] = a[j]); break;
            case Op.Slice: Walk(s, Strides(i0), t.Args[1] * Strides(i0)[t.Args[0]], (i, j) => o[i] = a[j]); break;
            case Op.Pad: Walk(i0, Strides(s), t.Args[1] * Strides(s)[t.Args[0]], (i, j) => o[j] = a[i]); break;
            case Op.MatMul:
                int rows = s[^2], cols = s[^1], inner = i0[^1];
                for (int m = 0; m < o.Length / (rows * cols); m++) for (int r = 0; r < rows; r++) for (int k = 0; k < inner; k++)
                { float v = a[(m * rows + r) * inner + k]; int q = (m * inner + k) * cols, p = (m * rows + r) * cols; for (int c = 0; c < cols; c++) o[p + c] += v * b[q + c]; }
                break;
            case Op.Select: for (int i = 0; i < o.Length; i++) o[i] = a[i] > 0 ? b[i] : x[2][i]; break;
            case Op.While:
                var (going, body) = _loops.GetOrAdd(t.Loop!, l => (Compile(l.Going), Compile(l.Body))); var now = (float[][])[.. x];
                while (going.Run(now)[0][0] > 0) now[0] = body.Run(now)[0];
                return now[0];
            case Op.Take: int w = s[^1]; for (int i = 0; i < b.Length; i++) Array.Copy(a, Id(b[i], i0[0]) * w, o, i * w, w); break;
            case Op.AddAt: int u = s[1]; for (int i = 0; i < b.Length; i++) for (int c = 0; c < u; c++) o[Id(b[i], s[0]) * u + c] += a[i * u + c]; break;
            case Op.Conv: Conv(i0, t.Inputs[1].Sizes, s, t.Args, (xi, wi, yi) => o[yi] += a[xi] * b[wi]); break;
            case Op.ConvInput: Conv(s, t.Inputs[1].Sizes, i0, t.Args, (xi, wi, yi) => o[xi] += a[yi] * b[wi]); break;
            case Op.ConvWeight: Conv(i0, s, t.Inputs[1].Sizes, t.Args, (xi, wi, yi) => o[wi] += a[xi] * b[yi]); break;
            default: throw new NotSupportedException(t.Op.ToString());
        }
        return o;
    }
    private static int Id(float id, int count) => id >= 0 && id < count ? (int)id : throw new ArgumentOutOfRangeException(null, $"Number {id} is not in the table, which has {count} lines.");
    private static void Conv(int[] x, int[] w, int[] y, int[] args, Action<int, int, int> at)
    {
        int stride = args[0], pad = args[1];
        for (int n = 0; n < y[0]; n++) for (int c = 0; c < y[1]; c++) for (int i = 0; i < y[2]; i++) for (int j = 0; j < y[3]; j++)
            for (int k = 0; k < w[1]; k++) for (int p = 0; p < w[2]; p++) for (int q = 0; q < w[3]; q++)
            { int h = i * stride + p - pad, v = j * stride + q - pad; if (h >= 0 && v >= 0 && h < x[2] && v < x[3]) at(((n * x[1] + k) * x[2] + h) * x[3] + v, ((c * w[1] + k) * w[2] + p) * w[3] + q, ((n * y[1] + c) * y[2] + i) * y[3] + j); }
    }
}
