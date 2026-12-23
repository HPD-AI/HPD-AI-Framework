namespace HPD.ML.NeuralNetworks;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Real numbers, in contrast to a Tensor, which only describes a computation. An ordinary 'if' works on these.</summary>
public sealed record Values(float[] Data, params int[] Shape)
{
    public static implicit operator float(Values v) => v.Data.Length == 1 ? v.Data[0] : throw new InvalidOperationException($"This is {v.Data.Length} numbers, not one.");
    public static implicit operator Values(float v) => new([v]);
}

/// <summary>Something you do again and again with a network. It is recorded and compiled once for every new input shape.</summary>
public sealed class Step(Func<Tensor[], Tensor[]> body, bool training = true, int seed = 0)
{
    private sealed record Compiled(ICompiled Run, (Tensor Leaf, bool Normal)[] Randoms, Stored[] Used, Stored[] Changed, string[] Prints, int[][] Shapes);
    private readonly Dictionary<string, Compiled> _compiled = []; private readonly Random _random = new(seed);

    public Values[] Run(params Values[] inputs)
    {
        string key = string.Join(";", inputs.Select(v => string.Join(",", v.Shape)));
        if (!_compiled.TryGetValue(key, out var c)) _compiled[key] = c = Record(inputs);
        var result = c.Run.Run([.. inputs.Select(v => v.Data), .. c.Randoms.Select(r => Draw(r.Leaf.Length, r.Normal)), .. c.Used.Select(s => s.Data!)]);
        int n = c.Shapes.Length - c.Prints.Length;
        for (int i = 0; i < c.Prints.Length; i++) { var v = result[n + i]; Console.WriteLine($"{c.Prints[i]} [{string.Join(", ", c.Shapes[n + i])}]: lowest {v.Min():G3}, average {v.Average():G3}, highest {v.Max():G3}; {string.Join(" ", v.Take(6).Select(x => x.ToString("G3")))}{(v.Length > 6 ? " ..." : "")}"); }
        for (int i = 0; i < c.Changed.Length; i++) c.Changed[i].Data = result[c.Shapes.Length + i];
        return [.. result.Take(n).Select((v, i) => new Values(v, c.Shapes[i]))];
    }

    private Compiled Record(Values[] inputs)
    {
        using var r = new Recording(training);
        Tensor[] x = [.. inputs.Select(v => new Tensor(Op.Input, v.Shape))];
        Tensor[] outputs = [.. body(x), .. r.Prints.Select(p => p.Value)];
        foreach (var s in r.Now.Keys) if (s.Data is null) s.Initialize(_random);
        Stored[] used = [.. r.Now.Keys], changed = [.. used.Where(s => r.Now[s] != s.Leaf)];
        var graph = new Graph([.. x, .. r.Randoms.Select(v => v.Leaf), .. used.Select(s => s.Leaf!)], [.. outputs, .. changed.Select(s => r.Now[s])]);
        return new(Engine.Current.Compile(graph), [.. r.Randoms], used, changed, [.. r.Prints.Select(p => p.Name)], [.. outputs.Select(o => o.Sizes)]);
    }
    private float[] Draw(int n, bool normal)
    {
        var v = new float[n];
        for (int i = 0; i < n; i++) v[i] = normal ? MathF.Sqrt(-2 * MathF.Log(1 - _random.NextSingle())) * MathF.Cos(MathF.Tau * _random.NextSingle()) : _random.NextSingle();
        return v;
    }
}

/// <summary>How a gradient changes a weight. Write your own by overriding Next.</summary>
public abstract class Optimizer
{
    private readonly Dictionary<Weight, Memory> _memory = [];
    public void Update(Gradients gradients)
    {
        var r = Recording.Need("Update"); if (!r.Training) throw new InvalidOperationException("This step was made with training: false.");
        foreach (var (w, g) in gradients.ByWeight)
        {
            if (!_memory.TryGetValue(w, out var m)) _memory[w] = m = new([.. w.Leaf!.Sizes]);
            m.CountUp(); r.Write(w, Next(r.Read(w), g, m));
        }
    }
    protected abstract Tensor Next(Tensor weight, Tensor gradient, Memory memory);

    /// <summary>What the optimizer remembers about one weight. It starts at 0 and has the shape of the weight.</summary>
    public sealed class Memory
    {
        private readonly int[] _shape; private readonly Dictionary<string, State> _states = []; private readonly State _count = new();
        internal Memory(int[] shape) => _shape = shape;
        private State Get(string name) { if (!_states.TryGetValue(name, out var s)) _states[name] = s = new(); return s; }
        public Tensor this[string name] { get => Get(name).Of(_shape); set { Get(name).Of(_shape); Get(name).Set(value); } }
        /// <summary>1 at the first update, then 2, and so on.</summary>
        public Tensor Count => _count.Of();
        internal void CountUp() => _count.Set(_count.Of() + 1f);
    }
}
public sealed class Adam(float rate = 0.01f, float slow = 0.9f) : Optimizer
{
    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
    {
        var mean = memory["mean"] = memory["mean"] * slow + gradient * (1 - slow);
        var size = memory["size"] = memory["size"] * 0.999f + gradient * gradient * 0.001f;
        Tensor Fair(Tensor x, float keep) => x / (1f - Tensor.Exp(memory.Count * MathF.Log(keep)));
        return weight - Fair(mean, slow == 0 ? 1e-30f : slow) / (Tensor.Sqrt(Fair(size, 0.999f)) + 1e-8f) * rate;
    }
}

/// <summary>The training rows, for your own loop.</summary>
public sealed class TrainingData
{
    private readonly Feature[] _features; private readonly List<float[][]> _rows; private readonly List<float[]> _targets; private readonly Random _random; private readonly int[] _order;
    internal Action<ProgressEvent>? OnReport;
    internal TrainingData(Feature[] features, List<float[][]> rows, List<float[]> targets, int seed) => (_features, _rows, _targets, _random, _order) = (features, rows, targets, new(seed), [.. Enumerable.Range(0, rows.Count)]);
    public int Rows => _rows.Count;
    /// <summary>All rows once, in a new random order each time.</summary>
    public IEnumerable<Batch> Batches(int size)
    {
        _random.Shuffle(_order);
        foreach (var part in _order.Chunk(size))
            yield return new(_features.Select((f, i) => { var (shape, data) = f.Batch([.. part.Select(r => _rows[r][i])]); return (f.Name, new Values(data, shape)); }).ToDictionary(),
                new([.. part.SelectMany(r => _targets[r])], part.Length, _targets[0].Length));
    }
    public void Report(int epoch, double loss) => OnReport?.Invoke(new ProgressEvent { Epoch = epoch, MetricName = "Loss", MetricValue = loss });
}
public sealed class Batch
{
    private readonly Dictionary<string, Values> _columns;
    internal Batch(Dictionary<string, Values> columns, Values target) => (_columns, Target) = (columns, target);
    public Values Target { get; }
    public Values this[string column] => _columns.TryGetValue(column, out var v) ? v : throw new ArgumentException($"There is no column '{column}' here, only: {string.Join(", ", _columns.Keys)}.");
}
