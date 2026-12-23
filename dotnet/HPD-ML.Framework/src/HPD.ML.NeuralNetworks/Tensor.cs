namespace HPD.ML.NeuralNetworks;

internal enum Op
{
    Input, Weight,
    Fill, Constant, Add, Subtract, Multiply, Divide, Scale, Exp, Log, Sqrt, Sigmoid, Tanh, IsPositive,
    Sum, Max, Broadcast, Reshape, Permute, Slice, Pad, MatMul, Conv, ConvInput, ConvWeight, Take, AddAt, Select, While
}

/// <summary>One step of a network. It records what to compute; an engine computes it later. The first size is the number of rows.</summary>
public sealed class Tensor
{
    internal Op Op { get; }
    internal Tensor[] Inputs { get; }
    internal float Value { get; }
    internal int[] Args { get; }
    internal int[] Sizes { get; }
    public IReadOnlyList<int> Shape => Sizes;
    internal int Length => Sizes.Aggregate(1, (a, b) => a * b);

    internal Tensor(Op op, int[] sizes, Tensor[]? inputs = null, int[]? args = null, float value = 0)
        => (Op, Sizes, Inputs, Args, Value) = (op, sizes, inputs ?? [], args ?? [], value);

    internal float[]? Data { get; private init; }
    internal Loop? Loop { get; init; }
    /// <summary>A gradient written by hand: what it belongs to, and how to get it.</summary>
    internal (Tensor[] Of, Func<Tensor, Tensor[]> Back)? Custom { get; init; }
    internal Tensor With(Tensor[] inputs, (Tensor[], Func<Tensor, Tensor[]>)? custom) => new(Op, Sizes, inputs, Args, Value) { Data = Data, Loop = Loop, Custom = custom };

    /// <summary>The first where the condition is above 0, and the second elsewhere. Both are computed.</summary>
    public static Tensor Where(Tensor condition, Tensor yes, Tensor no)
    {
        int[] s = Common(condition, yes, condition.Sizes, yes.Sizes); s = Common(condition, no, s, no.Sizes);
        return new(Op.Select, s, [Expand(condition, s), Expand(yes, s), Expand(no, s)]);
    }
    public static Tensor Concat(int axis, params Tensor[] parts)
    {
        axis = Axis(parts[0], axis); int total = parts.Sum(p => p.Sizes[axis]), at = 0; Tensor? all = null;
        foreach (var p in parts) { var padded = Pad(p, axis, at, total - at - p.Sizes[axis]); all = all is null ? padded : all + padded; at += p.Sizes[axis]; }
        return all!;
    }
    /// <summary>The value of x, with your own gradient.</summary>
    public static Tensor WithGradient(Tensor value, Tensor x, Func<Tensor, Tensor> gradient) => new(Op.Reshape, value.Sizes, [value]) { Custom = ([x], g => [gradient(g)]) };
    /// <summary>The same numbers, but training does not look behind them.</summary>
    public static Tensor StopGradient(Tensor x) => new(Op.Reshape, x.Sizes, [x]) { Custom = ([], _ => []) };
    /// <summary>Writes the numbers out at every run, and returns x.</summary>
    public static Tensor Print(Tensor x, string name) { Recording.Need("Print").Prints.Add((name, x)); return x; }

    /// <summary>Repeats as long as keepGoing gives a number above 0, at most max times. How often may depend on the data.</summary>
    public static Tensor[] While(Tensor[] start, Func<Tensor[], Tensor> keepGoing, Func<Tensor[], Tensor[]> body, int max)
    {
        int[][] shapes = [.. start.Select(x => x.Sizes)];
        Tensor[] Unpack(Tensor all) { int at = 0; return [.. shapes.Select(s => { int n = s.Aggregate(1, (a, b) => a * b); var part = Reshape(Slice(all, 0, at, n), s); at += n; return part; })]; }
        Tensor Pack(Tensor[] parts, Tensor count) => Concat(0, [.. parts.Select(p => Reshape(p, -1)), Reshape(count, 1)]);
        Tensor Count(Tensor all) => Slice(all, 0, all.Length - 1, 1);
        var end = Loop.Run(Pack(start, Fill(0)), max,
            all => { var go = keepGoing(Unpack(all)); if (go.Length != 1) throw new ArgumentException($"keepGoing must give one number, not {go}. Use Max to go on while any row needs it."); return (Reshape(go, 1) > 0f) * (Count(all) < max); },
            all =>
            {
                var next = body(Unpack(all));
                if (!next.Select(x => x.ToString()).SequenceEqual(start.Select(x => x.ToString()))) throw new ArgumentException($"The loop started with {string.Join(" ", start.AsEnumerable())}, but one round gives {string.Join(" ", next.AsEnumerable())}.");
                return Pack(next, Count(all) + 1f);
            });
        return Unpack(end);
    }
    /// <summary>Fixed numbers, which training leaves alone.</summary>
    public static Tensor Constant(float[] values, params int[] shape) => shape.Aggregate(1, (a, b) => a * b) == values.Length
        ? new(Op.Constant, shape) { Data = [.. values] } : throw new ArgumentException($"{values.Length} numbers do not fill [{string.Join(", ", shape)}].");
    /// <summary>0, 1, 2 and so on.</summary>
    public static Tensor Range(int count) => Constant([.. Enumerable.Range(0, count).Select(i => (float)i)], count);

    internal static Tensor Fill(float value, params int[] sizes) => new(Op.Fill, sizes, value: value);
    private static Tensor Each(Op op, Tensor x, float value = 0) => new(op, x.Sizes, [x], value: value);

    public static implicit operator Tensor(float value) => Fill(value);
    public static Tensor operator +(Tensor a, Tensor b) => Pair(Op.Add, a, b);
    public static Tensor operator -(Tensor a, Tensor b) => Pair(Op.Subtract, a, b);
    public static Tensor operator *(Tensor a, Tensor b) => Pair(Op.Multiply, a, b);
    public static Tensor operator /(Tensor a, Tensor b) => Pair(Op.Divide, a, b);
    public static Tensor operator *(Tensor a, float b) => Each(Op.Scale, a, b);
    public static Tensor operator *(float a, Tensor b) => b * a;
    public static Tensor operator -(Tensor a) => a * -1f;
    /// <summary>1 where it holds and 0 elsewhere.</summary>
    public static Tensor operator >(Tensor a, Tensor b) => Each(Op.IsPositive, a - b);
    public static Tensor operator <(Tensor a, Tensor b) => b > a;

    /// <summary>x | hidden | Relu reads from left to right.</summary>
    public static Tensor operator |(Tensor x, Module layer) => layer.Forward(x);
    public static Tensor operator |(Tensor x, Func<Tensor, Tensor> function) => function(x);
    /// <summary>x[.., ..1]: all rows, the first column.</summary>
    public Tensor this[params ReadOnlySpan<Range> parts]
    {
        get
        {
            if (parts.Length > Sizes.Length) throw new ArgumentException($"{this} has only {Sizes.Length} axes.");
            var x = this;
            for (int i = 0; i < parts.Length; i++) { var (start, length) = parts[i].GetOffsetAndLength(Sizes[i]); if (length != Sizes[i]) x = Slice(x, i, start, length); }
            return x;
        }
    }

    public static Tensor Exp(Tensor x) => Each(Op.Exp, x);
    public static Tensor Log(Tensor x) => Each(Op.Log, x);
    public static Tensor Sqrt(Tensor x) => Each(Op.Sqrt, x);
    public static Tensor Sigmoid(Tensor x) => Each(Op.Sigmoid, x);
    public static Tensor Tanh(Tensor x) => Each(Op.Tanh, x);
    public static Tensor Relu(Tensor x) => Where(x, x, 0f);
    public static Tensor Softplus(Tensor x) => Relu(x) + Log(1f + Exp(-(x * ((x > 0f) * 2f - 1f))));
    public static Tensor Clamp(Tensor x, float limit) { Tensor above = x > limit, below = x < -limit; return x * (1f - above - below) + (above - below) * limit; }

    /// <summary>Adds up over the given axes, or everything. The axes stay, with size 1.</summary>
    public static Tensor Sum(Tensor x, params int[] axes) => Reduce(Op.Sum, x, axes);
    public static Tensor Max(Tensor x, params int[] axes) => Reduce(Op.Max, x, axes);
    public static Tensor Mean(Tensor x, params int[] axes) { var sum = Sum(x, axes); return sum * ((float)sum.Length / x.Length); }
    private static Tensor Reduce(Op op, Tensor x, int[] axes)
    {
        int[] over = axes.Length == 0 ? [.. Enumerable.Range(0, x.Sizes.Length)] : [.. axes.Select(a => Axis(x, a)).Distinct().Order()];
        return new(op, [.. x.Sizes.Select((s, i) => over.Contains(i) ? 1 : s)], [x], over);
    }
    private static int Axis(Tensor x, int axis) => axis >= -x.Sizes.Length && axis < x.Sizes.Length ? (axis + x.Sizes.Length) % x.Sizes.Length
        : throw new ArgumentException($"There is no axis {axis} in {x}.");

    public static Tensor LogSoftmax(Tensor x) { var shifted = x - Max(x, -1); return shifted - Log(Sum(Exp(shifted), -1)); }
    public static Tensor Softmax(Tensor x) => Exp(LogSoftmax(x));

    /// <summary>The same numbers in another shape. One size may be -1: whatever is left.</summary>
    public static Tensor Reshape(Tensor x, params int[] sizes)
    {
        int known = sizes.Where(s => s != -1).Aggregate(1, (a, b) => a * b);
        int[] full = [.. sizes.Select(s => s == -1 && known > 0 ? x.Length / known : s)];
        return full.Aggregate(1, (a, b) => a * b) == x.Length && sizes.Count(s => s == -1) < 2 ? new(Op.Reshape, full, [x])
            : throw new ArgumentException($"Cannot reshape {x} to [{string.Join(", ", sizes)}].");
    }
    /// <summary>Everything about one row in one line.</summary>
    public static Tensor Flatten(Tensor x) => Reshape(x, x.Sizes[0], -1);
    public static Tensor Permute(Tensor x, params int[] axes) => axes.Order().SequenceEqual(Enumerable.Range(0, x.Sizes.Length))
        ? new(Op.Permute, [.. axes.Select(a => x.Sizes[a])], [x], axes) : throw new ArgumentException($"Name every axis of {x} once.");
    public static Tensor Transpose(Tensor x) { int n = x.Sizes.Length; return Permute(x, [.. Enumerable.Range(0, n - 2), n - 1, n - 2]); }
    public static Tensor Slice(Tensor x, int axis, int start, int length)
    {
        axis = Axis(x, axis);
        if (start < 0 || length < 1 || start + length > x.Sizes[axis]) throw new ArgumentException($"{x} has no {start}..{start + length} on axis {axis}.");
        return new(Op.Slice, Set(x.Sizes, axis, length), [x], [axis, start]);
    }
    public static Tensor Pad(Tensor x, int axis, int before, int after) { axis = Axis(x, axis); return new(Op.Pad, Set(x.Sizes, axis, x.Sizes[axis] + before + after), [x], [axis, before]); }
    private static int[] Set(int[] sizes, int axis, int size) { int[] copy = [.. sizes]; copy[axis] = size; return copy; }

    public static Tensor MatMul(Tensor a, Tensor b)
    {
        int n = a.Sizes.Length, m = b.Sizes.Length;
        if (n < 2 || m < 2 || a.Sizes[^1] != b.Sizes[^2]) throw new ArgumentException($"Cannot multiply {a} by {b}.");
        if (m == 2 && n > 2) return Reshape(MatMul(Reshape(a, -1, a.Sizes[^1]), b), [.. a.Sizes[..^1], b.Sizes[^1]]);
        int[] lead = Common(a, b, a.Sizes[..^2], b.Sizes[..^2]);
        return new(Op.MatMul, [.. lead, a.Sizes[^2], b.Sizes[^1]], [Expand(a, [.. lead, .. a.Sizes[^2..]]), Expand(b, [.. lead, .. b.Sizes[^2..]])]);
    }

    /// <summary>x: rows, channels, height, width. filters: out, in, height, width.</summary>
    public static Tensor Conv(Tensor x, Tensor filters, int stride = 1, int padding = 0)
    {
        if (x.Sizes.Length != 4) throw new ArgumentException($"An image is rows, channels, height and width, not {x}.");
        int Out(int i) => (x.Sizes[i] + 2 * padding - filters.Sizes[i]) / stride + 1;
        if (x.Sizes[1] != filters.Sizes[1] || Out(2) < 1 || Out(3) < 1) throw new ArgumentException($"Filters of {filters} do not fit {x}.");
        return new(Op.Conv, [x.Sizes[0], filters.Sizes[0], Out(2), Out(3)], [x, filters], [stride, padding]);
    }
    /// <summary>The largest value in every square. A rest at the right or bottom edge is dropped.</summary>
    public static Tensor MaxPool(Tensor x, int size)
    {
        int h = x.Sizes[2] / size, w = x.Sizes[3] / size;
        if (h * size != x.Sizes[2]) x = Slice(x, 2, 0, h * size);
        if (w * size != x.Sizes[3]) x = Slice(x, 3, 0, w * size);
        return Reshape(Max(Reshape(x, x.Sizes[0], x.Sizes[1], h, size, w, size), 3, 5), x.Sizes[0], x.Sizes[1], h, w);
    }
    /// <summary>For every number in ids, that line of the table.</summary>
    public static Tensor Take(Tensor table, Tensor ids) => new(Op.Take, [.. ids.Sizes, table.Sizes[1]], [table, ids]);

    /// <summary>New random numbers from 0 to 1 at every run. HPD-ML draws them, so all engines get the same ones.</summary>
    public static Tensor Random(IReadOnlyList<int> shape) => Draw(shape, false);
    /// <summary>New random numbers around 0, most between -1 and 1.</summary>
    public static Tensor RandomNormal(IReadOnlyList<int> shape) => Draw(shape, true);
    private static Tensor Draw(IReadOnlyList<int> shape, bool normal) { var t = new Tensor(Op.Input, [.. shape]); Recording.Need("Random").Randoms.Add((t, normal)); return t; }

    internal static Tensor Expand(Tensor x, int[] sizes)
    {
        if (x.Sizes.SequenceEqual(sizes)) return x;
        if (x.Sizes.Length < sizes.Length) x = Reshape(x, [.. Enumerable.Repeat(1, sizes.Length - x.Sizes.Length), .. x.Sizes]);
        return x.Sizes.SequenceEqual(sizes) ? x : new(Op.Broadcast, sizes, [x]);
    }
    private static Tensor Pair(Op op, Tensor a, Tensor b) { int[] s = Common(a, b, a.Sizes, b.Sizes); return new(op, s, [Expand(a, s), Expand(b, s)]); }
    private static int[] Common(Tensor a, Tensor b, int[] x, int[] y)
    {
        int n = Math.Max(x.Length, y.Length); var sizes = new int[n];
        for (int i = 1; i <= n; i++)
        {
            int p = i <= x.Length ? x[^i] : 1, q = i <= y.Length ? y[^i] : 1;
            if (p != q && p != 1 && q != 1) throw new ArgumentException($"Cannot combine {a} with {b}.");
            sizes[n - i] = Math.Max(p, q);
        }
        return sizes;
    }
    public override string ToString() => $"[{string.Join(", ", Sizes)}]";
}

/// <summary>What is going on while a network is recorded. Set by the library, so nobody can forget to switch to predicting.</summary>
internal sealed class Recording : IDisposable
{
    [ThreadStatic] public static Recording? Current;
    private readonly Recording? _outer = Current;
    public bool Training { get; }
    public List<(Tensor Leaf, bool Normal)> Randoms { get; } = [];
    public List<(string Name, Tensor Value)> Prints { get; } = [];
    /// <summary>What each stored value holds at this point of the step, in the order of first use.</summary>
    public Dictionary<Stored, Tensor> Now { get; } = [];
    /// <summary>Every value a stored one has had in this step, oldest first.</summary>
    public List<(Stored Owner, Tensor Value)> History { get; } = [];
    public Recording(bool training) { Training = training; Current = this; }
    public void Dispose() => Current = _outer;
    public static Recording Need(string what) => Current ?? throw new InvalidOperationException($"{what} only works inside a network or a Step.");
    public Tensor Read(Stored s) { if (!Now.TryGetValue(s, out var t)) { Now[s] = t = s.Leaf!; History.Add((s, t)); } return t; }
    public void Write(Stored s, Tensor value)
    {
        if (!value.Sizes.SequenceEqual(s.Leaf!.Sizes)) throw new ArgumentException($"This holds {s.Leaf}, not {value}.");
        Read(s); Now[s] = value; History.Add((s, value));
    }
    public int Marks => Randoms.Count + Prints.Count + History.Count(h => h.Value.Op != Op.Weight);
}

public enum Start { Zeros, Ones, Random }

/// <summary>Numbers that belong to a layer and are saved with it. Their shape is whatever the layer first asks for.</summary>
public abstract class Stored(Start start)
{
    internal Tensor? Leaf { get; private set; }
    internal float[]? Data { get; set; }

    public Tensor Of(params int[] shape)
    {
        Leaf ??= new Tensor(Op.Weight, shape);
        return Leaf.Sizes.SequenceEqual(shape) ? Recording.Current?.Read(this) ?? Leaf : throw new InvalidOperationException($"These numbers are {Leaf}, but the layer now asks for [{string.Join(", ", shape)}].");
    }
    internal void Initialize(Random random)
    {
        var s = Leaf!.Sizes; int rest = s.Skip(2).Aggregate(1, (a, b) => a * b);
        float limit = MathF.Sqrt(6f / (s.Length < 2 ? Leaf.Length + 1 : (s[0] + s[1]) * rest));
        Data = new float[Leaf.Length];
        for (int i = 0; i < Data.Length; i++) Data[i] = start switch { Start.Zeros => 0, Start.Ones => 1, _ => (random.NextSingle() * 2 - 1) * limit };
    }
}
/// <summary>Numbers that training improves.</summary>
public sealed class Weight(Start start = Start.Random) : Stored(start);
/// <summary>Numbers that a layer keeps itself, such as a running average.</summary>
public sealed class State(Start start = Start.Zeros) : Stored(start)
{
    /// <summary>What it holds from here on. Does nothing while predicting.</summary>
    public void Set(Tensor value) { if (Recording.Need("State.Set").Training) Recording.Current!.Write(this, value); }
}

/// <summary>What to compute, in an order where every step comes after its inputs.</summary>
internal sealed class Graph
{
    public Tensor[] Inputs { get; }
    public Tensor[] Outputs { get; }
    public Tensor[] Steps { get; }
    public Graph(Tensor[] inputs, Tensor[] outputs)
    {
        (Inputs, Outputs) = (inputs, outputs); var known = inputs.ToHashSet(); Steps = Order(known, t => t.Inputs, outputs);
        foreach (var step in Steps)
            if (step.Op is Op.Input or Op.Weight && !known.Contains(step))
                throw new InvalidOperationException($"The network uses numbers of {step} that are not known. Is a layer or weight kept somewhere other than in a field, or a value taken out of a loop or another step?");
    }
    public static Tensor[] Order(HashSet<Tensor> stop, Func<Tensor, IEnumerable<Tensor>> links, params Tensor[] outputs)
    {
        var order = new List<Tensor>(); var seen = new HashSet<Tensor>();
        void Visit(Tensor t) { if (!seen.Add(t)) return; if (!stop.Contains(t)) foreach (var x in links(t)) Visit(x); order.Add(t); }
        foreach (var output in outputs) Visit(output);
        return [.. order];
    }
    /// <summary>The same computation with some values replaced.</summary>
    public static Tensor[] Replace(Dictionary<Tensor, Tensor> map, params Tensor[] roots)
    {
        var done = new Dictionary<Tensor, Tensor>(map);
        Tensor Go(Tensor t)
        {
            if (done.TryGetValue(t, out var r)) return r;
            Tensor[] inputs = [.. t.Inputs.Select(Go)];
            return done[t] = inputs.SequenceEqual(t.Inputs) ? t : t.With(inputs, t.Custom is { } c ? ([.. c.Of.Select(Go)], c.Back) : null);
        }
        return [.. roots.Select(Go)];
    }
}

/// <summary>A loop on one list of numbers. Inputs of both graphs: that list, then everything used from outside.</summary>
internal sealed record Loop(Graph Going, Graph Body, int Max)
{
    public static Tensor Run(Tensor start, int max, Func<Tensor, Tensor> going, Func<Tensor, Tensor> body)
    {
        var leaf = new Tensor(Op.Input, start.Sizes); int marks = Recording.Current?.Marks ?? 0;
        Tensor go = going(leaf), next = body(leaf);
        if ((Recording.Current?.Marks ?? 0) != marks) throw new InvalidOperationException("Random, Print, Update and State.Set cannot be used inside While, because the loop is recorded once. Draw random numbers before it.");
        var inside = new HashSet<Tensor> { leaf }; var outside = new List<Tensor>();
        foreach (var t in Graph.Order([leaf], x => x.Inputs, go, next)) if (t.Inputs.Any(inside.Contains)) inside.Add(t);
        // Whatever does not depend on the round is computed once, before the loop.
        void Use(Tensor t) { if (!inside.Contains(t) && t.Op is not (Op.Fill or Op.Constant) && !outside.Contains(t)) outside.Add(t); }
        foreach (var t in inside) foreach (var x in t.Inputs) if (t != leaf) Use(x);
        Use(go); Use(next);
        return new(Op.While, start.Sizes, [start, .. outside]) { Loop = new(new([leaf, .. outside], [go]), new([leaf, .. outside], [next]), max) };
    }

    /// <summary>Goes through the rounds backwards. It is two more loops, so an engine needs nothing extra.</summary>
    public static IEnumerable<(Tensor To, Tensor Part)> Gradient(Tensor t, Tensor g, Func<Tensor, bool> needed)
    {
        var (going, body, max) = t.Loop!; int n = t.Length; var leaf = body.Inputs[0]; Tensor[] outside = t.Inputs[1..];
        Dictionary<Tensor, Tensor> At(Tensor state) { var map = new Dictionary<Tensor, Tensor> { [leaf] = state }; for (int i = 0; i < outside.Length; i++) map[body.Inputs[i + 1]] = outside[i]; map[going.Inputs[0]] = state; return map; }
        Tensor Part(Tensor x, int at, int length) => Tensor.Slice(x, 0, at, length);
        // Every loop ends its list of numbers with a count of its rounds, these two as well: they may need gradients themselves.
        // Again, but remembering every round.
        int kept = max * n;
        var all = Run(Tensor.Concat(0, Tensor.Fill(0, kept), t.Inputs[0]), max, z => Graph.Replace(At(Part(z, kept, n)), going.Outputs)[0], z =>
        {
            var state = Part(z, kept, n);
            var line = new Tensor(Op.AddAt, [max, n], [Tensor.Reshape(state, 1, n), Part(state, n - 1, 1)]);
            return Tensor.Concat(0, Part(z, 0, kept) + Tensor.Reshape(line, -1), Graph.Replace(At(state), body.Outputs)[0]);
        });
        var rounds = Tensor.Reshape(Part(all, 0, kept), max, n); var count = Part(all, kept + n - 1, 1);
        int[] used = [.. Enumerable.Range(0, outside.Length).Where(i => needed(outside[i]))]; int total = used.Sum(i => outside[i].Length);
        var gLeaf = new Tensor(Op.Input, [n]);
        var parts = Gradients.Core(Tensor.Sum(body.Outputs[0] * gLeaf), [leaf, .. used.Select(i => body.Inputs[i + 1])]);
        Tensor Of(Tensor x) => Tensor.Reshape(parts.GetValueOrDefault(x) ?? Tensor.Fill(0, x.Sizes), -1);
        Tensor[] pieces = [Of(leaf), .. used.Select(i => Of(body.Inputs[i + 1]))];
        var back = Run(Tensor.Concat(0, g, count, Tensor.Fill(0, Math.Max(1, total) + 1)), max, z => Part(z, n, 1), z =>
        {
            var i = Part(z, n, 1) - 1f; var map = At(Tensor.Reshape(Tensor.Take(rounds, i), n)); map[gLeaf] = Part(z, 0, n);
            var now = Graph.Replace(map, pieces);
            return Tensor.Concat(0, now[0], i, Part(z, n + 1, Math.Max(1, total)) + (total == 0 ? Tensor.Fill(0, 1) : Tensor.Concat(0, now[1..])), Part(z, z.Length - 1, 1) + 1f);
        });
        yield return (t.Inputs[0], Part(back, 0, n));
        int at = n + 1; foreach (int i in used) { yield return (outside[i], Tensor.Reshape(Part(back, at, outside[i].Length), outside[i].Sizes)); at += outside[i].Length; }
    }
}

/// <summary>How a loss changes with each weight. Itself only more recorded steps, so it can be used in further math.</summary>
public sealed class Gradients
{
    internal Dictionary<Weight, Tensor> ByWeight { get; }
    private Gradients(Dictionary<Weight, Tensor> byWeight) => ByWeight = byWeight;
    /// <summary>The same gradients with something done to each, such as clipping.</summary>
    public Gradients Each(Func<Tensor, Tensor> change) => new(ByWeight.ToDictionary(p => p.Key, p => change(p.Value)));
    public Gradients Clip(float limit) => Each(g => Tensor.Clamp(g, limit));

    /// <summary>For every weight the loss depends on.</summary>
    public static Gradients Of(Tensor loss) => Weights(loss, null);
    /// <summary>Only for the weights of this network, also when the loss uses others.</summary>
    public static Gradients Of(Tensor loss, Module network) => Weights(loss, network);
    /// <summary>For any value the loss was computed from.</summary>
    public static Tensor Of(Tensor loss, Tensor x) => Core(loss, [x]).TryGetValue(x, out var g) ? g : throw new ArgumentException($"The loss was not computed from this {x}.");

    private static Gradients Weights(Tensor loss, Module? network)
    {
        var recording = Recording.Need("Gradients.Of"); var only = network?.Stored().Select(s => s.Stored).ToHashSet();
        var inLoss = Graph.Order([], Links, loss).ToHashSet();
        // A weight that was updated inside this step: as the loss last saw it.
        var seen = new Dictionary<Weight, Tensor>();
        foreach (var (owner, value) in recording.History) if (owner is Weight w && (only?.Contains(w) ?? true) && inLoss.Contains(value)) seen[w] = value;
        if (seen.Count == 0) throw new InvalidOperationException($"The loss does not depend on any weight{(network is null ? "" : " of " + network.GetType().Name)}.");
        var all = Core(loss, [.. seen.Values]);
        return new(seen.Where(p => all.ContainsKey(p.Value)).ToDictionary(p => p.Key, p => all[p.Value]));
    }

    private static Tensor[] Links(Tensor t) => t.Custom is { } c ? c.Of : t.Inputs;

    internal static Dictionary<Tensor, Tensor> Core(Tensor loss, HashSet<Tensor> targets)
    {
        if (loss.Length != 1) throw new ArgumentException($"A loss is one number, not {loss}. Use Mean or Sum.");
        var steps = Graph.Order(targets, Links, loss);
        var needed = new HashSet<Tensor>();
        foreach (var t in steps) if (targets.Contains(t) || t.Op != Op.IsPositive && Links(t).Any(needed.Contains)) needed.Add(t);
        var totals = new Dictionary<Tensor, Tensor> { [loss] = Tensor.Fill(1, loss.Sizes) };
        foreach (var t in steps.Reverse())
        {
            if (targets.Contains(t) || !needed.Contains(t) || !totals.TryGetValue(t, out var g)) continue;
            void Add(Tensor to, Func<Tensor> part) { if (needed.Contains(to)) totals[to] = totals.TryGetValue(to, out var old) ? old + part() : part(); }
            if (t.Custom is { } c)
            {
                var own = c.Back(g);
                for (int i = 0; i < own.Length; i++) { var (to, part) = (c.Of[i], own[i]); Add(to, () => part.Sizes.SequenceEqual(to.Sizes) ? part : throw new ArgumentException($"Your gradient for {to} is {part}.")); }
                continue;
            }
            if (t.Op == Op.While) { foreach (var (to, part) in Loop.Gradient(t, g, needed.Contains)) Add(to, () => part); continue; }
            Tensor a = t.Inputs[0], b = t.Inputs[^1];
            switch (t.Op)
            {
                case Op.Add: Add(a, () => g); Add(b, () => g); break;
                case Op.Subtract: Add(a, () => g); Add(b, () => -g); break;
                case Op.Multiply: Add(a, () => g * b); Add(b, () => g * a); break;
                case Op.Divide: Add(a, () => g / b); Add(b, () => -(g * t / b)); break;
                case Op.Scale: Add(a, () => g * t.Value); break;
                case Op.Exp: Add(a, () => g * t); break;
                case Op.Log: Add(a, () => g / a); break;
                case Op.Sqrt: Add(a, () => g / t * 0.5f); break;
                case Op.Sigmoid: Add(a, () => g * (t - t * t)); break;
                case Op.Tanh: Add(a, () => g * (1f - t * t)); break;
                case Op.Sum: Add(a, () => Tensor.Expand(g, a.Sizes)); break;
                case Op.Max: Add(a, () => { var top = 1f - (t > a); return top / Tensor.Sum(top, t.Args) * g; }); break;
                case Op.Broadcast: Add(a, () => Tensor.Sum(g, [.. Enumerable.Range(0, a.Sizes.Length).Where(i => a.Sizes[i] != t.Sizes[i])])); break;
                case Op.Reshape: Add(a, () => Tensor.Reshape(g, a.Sizes)); break;
                case Op.Permute: Add(a, () => Tensor.Permute(g, [.. t.Args.Select((x, i) => (x, i)).OrderBy(p => p.x).Select(p => p.i)])); break;
                case Op.Slice: Add(a, () => Tensor.Pad(g, t.Args[0], t.Args[1], a.Sizes[t.Args[0]] - t.Args[1] - t.Sizes[t.Args[0]])); break;
                case Op.Pad: Add(a, () => Tensor.Slice(g, t.Args[0], t.Args[1], a.Sizes[t.Args[0]])); break;
                case Op.MatMul: Add(a, () => Tensor.MatMul(g, Tensor.Transpose(b))); Add(b, () => Tensor.MatMul(Tensor.Transpose(a), g)); break;
                case Op.Conv: Add(a, () => new(Op.ConvInput, a.Sizes, [g, b], t.Args)); Add(b, () => new(Op.ConvWeight, b.Sizes, [a, g], t.Args)); break;
                // Both are plain products, so their own gradients are the same three operations again.
                case Op.ConvInput: Add(a, () => new(Op.Conv, a.Sizes, [g, b], t.Args)); Add(b, () => new(Op.ConvWeight, b.Sizes, [g, a], t.Args)); break;
                case Op.ConvWeight: Add(a, () => new(Op.ConvInput, a.Sizes, [b, g], t.Args)); Add(b, () => new(Op.Conv, b.Sizes, [a, g], t.Args)); break;
                case Op.Take: Add(a, () => new(Op.AddAt, a.Sizes, [g, b])); break;
                case Op.AddAt: Add(a, () => Tensor.Take(g, b)); break;
                case Op.Select: Add(t.Inputs[1], () => Tensor.Where(a, g, 0f)); Add(b, () => Tensor.Where(a, 0f, g)); break;
                default: throw new NotSupportedException($"{t.Op} has no gradient.");
            }
        }
        return totals.Where(p => targets.Contains(p.Key)).ToDictionary();
    }
}
