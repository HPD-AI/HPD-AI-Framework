namespace HPD.ML.NeuralNetworks;

using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.Intrinsics;

/// <summary>
/// One operation, prepared to run many times. This class says what every operation means, one row after another. A
/// number never depends on where it is or on how many there are, so a row gives the same bits alone and among others.
/// That is why numbers are added up in order. Exp and its like use MathF, because the vector forms are less exact: they
/// round differently at the end of a list, and Exp(0) is not 1.
/// </summary>
internal sealed class CpuOperation : IParts
{
    private readonly Tensor _tensor;
    private readonly Axis[] _axes = []; // for the operations that Walk, and at least two
    private readonly int _start;
    private readonly int _shared = -1; // the axis that the parts divide
    private readonly Product? _product;
    private readonly FilterGradient? _filterGradient;
    private readonly Pool? _pool;
    private readonly float?[] _same = []; // for a Select, the one number that all of the first or the second are
    private readonly int _parts = 1; // for all cores together

    // Below this many simple steps, telling another core costs more than it saves.
    private const long LeastWork = 50_000;

    /// <param name="alone">Whether one core does all of it, because the others do the same for other rows.</param>
    public CpuOperation(Tensor tensor, bool alone = false)
    {
        int mostParts = alone ? 1 : Cores.Count * 2;
        _tensor = tensor;
        if (Product.Does(tensor.Op))
            _product = new(tensor, mostParts);
        else if (tensor.Op == Op.ConvWeight)
            _filterGradient = new(tensor);
        else if (Pool.Does(tensor.Op))
            _pool = new(tensor, mostParts);
        if (tensor.Inputs.Length == 0 || _product is not null || _filterGradient is not null || _pool is not null)
            return;
        int[] sizes = tensor.Sizes, from = tensor.Inputs[0].Sizes, args = tensor.Args;
        switch (tensor.Op)
        {
            case Op.Select:
                _same = [Same(tensor.Inputs[1]), Same(tensor.Inputs[2])];
                break;
            case Op.Sum or Op.Max:
                _axes = Axes(from, StepsOf(sizes, from));
                break;
            case Op.Broadcast:
                _axes = Axes(sizes, StepsOf(from, sizes));
                break;
            case Op.Permute:
                int[] steps = StepsOf(from);
                _axes = Axes(sizes, [.. args.Select(d => steps[d])]);
                break;
            case Op.Slice:
                _start = args[1] * StepsOf(from)[args[0]];
                _axes = Axes(sizes, StepsOf(from));
                break;
            case Op.Pad:
                _start = args[1] * StepsOf(sizes)[args[0]];
                _axes = Axes(from, StepsOf(sizes));
                break;
        }

        // Parts must not write the same number, so they cannot divide an axis that is summed away. The others can be.
        int most = WorksInPlace ? mostParts : 1;
        for (int d = 0; d < _axes.Length; d++)
            if ((_axes[d].Step != 0 || tensor.Op is not (Op.Sum or Op.Max)) && _axes[d].Size > most && most < mostParts)
                (_shared, most) = (d, Math.Min(_axes[d].Size, mostParts));
        _parts = (int)Math.Clamp(Math.Max(tensor.Length, tensor.Inputs[0].Length) * Effort / LeastWork, 1, most);
    }

    /// <summary>Whether the result may take the place of an input of the same length: each number only needs those at its own place.</summary>
    public bool WorksInPlace => IsInPlace(_tensor.Op);

    /// <inheritdoc cref="WorksInPlace"/>
    public static bool IsInPlace(Op op) => op is Op.Add or Op.Subtract or Op.Multiply or Op.Divide or Op.Scale
        or Op.Exp or Op.Log or Op.Sqrt or Op.Sigmoid or Op.Tanh or Op.Relu or Op.IsPositive or Op.Select;

    /// <summary>Whether it needs the numbers of this input. It does not if they are all the same and it knows which.</summary>
    public bool Reads(int input) => _tensor.Op != Op.Select || input == 0 || _same[input - 1] is null;

    /// <summary>The one number that all of these are, if that is known.</summary>
    public static float? Same(Tensor x) => x.Op switch
    {
        Op.Fill => x.Value,
        Op.Broadcast or Op.Reshape => Same(x.Inputs[0]),
        _ => null
    };

    /// <summary>How many simple steps each number takes, roughly.</summary>
    private long Effort => _tensor.Op is Op.Exp or Op.Log or Op.Sigmoid or Op.Tanh ? 20 : _axes.Length > 0 ? 2 : 1;

    /// <summary>How much room it needs to work in.</summary>
    public long Scratch => _product?.Scratch ?? _filterGradient?.Scratch ?? _pool?.Scratch ?? 0;

    public void Compute(in Places places)
    {
        if (_product is not null)
            _product.Compute(places);
        else if (_filterGradient is not null)
            _filterGradient.Compute(places);
        else if (_pool is not null)
            _pool.Compute(places);
        else
        {
            // What is not written below must be 0, or lower than everything.
            if (_tensor.Op is Op.Sum or Op.Pad or Op.AddAt)
                places.Result.AsSpan().Clear();
            else if (_tensor.Op == Op.Max)
                places.Result.AsSpan().Fill(float.NegativeInfinity);
            Cores.Run(this, _parts, places);
        }
    }

    /// <summary>One part of the result. The parts share nothing, so it makes no difference how many there are.</summary>
    void IParts.Do(in Places places, int part)
    {
        if (_axes.Length > 0)
        {
            Walk(places.A, places.Result, part);
            return;
        }
        if (_parts == 1)
        {
            Compute(places.A, places.B, places.C, places.Result);
            return;
        }

        // In steps of 64, so that two cores never write to the same line of memory.
        int length = places.Result.Count, first = At(part), count = At(part + 1) - first;
        Compute(Part(places.A), Part(places.B), Part(places.C), Part(places.Result));

        int At(int part) => part == _parts ? length : (int)((long)length * part / _parts) & ~63;
        Span<float> Part(ArraySegment<float> all) => all.Array is null ? default : all.AsSpan(first, count);
    }

    private void Compute(ReadOnlySpan<float> a, ReadOnlySpan<float> b, ReadOnlySpan<float> c, Span<float> o)
    {
        var t = _tensor;
        switch (t.Op)
        {
            case Op.Fill:
                o.Fill(t.Value);
                break;
            case Op.Add:
                TensorPrimitives.Add(a, b, o);
                break;
            case Op.Subtract:
                TensorPrimitives.Subtract(a, b, o);
                break;
            case Op.Multiply:
                TensorPrimitives.Multiply(a, b, o);
                break;
            case Op.Divide:
                TensorPrimitives.Divide(a, b, o);
                break;
            case Op.Scale:
                TensorPrimitives.Multiply(a, t.Value, o);
                break;
            case Op.Sqrt:
                TensorPrimitives.Sqrt(a, o);
                break;
            case Op.Exp:
                for (int i = 0; i < o.Length; i++) o[i] = MathF.Exp(a[i]);
                break;
            case Op.Log:
                for (int i = 0; i < o.Length; i++) o[i] = MathF.Log(a[i]);
                break;
            case Op.Sigmoid:
                for (int i = 0; i < o.Length; i++) o[i] = 1 / (1 + MathF.Exp(-a[i]));
                break;
            case Op.Tanh:
                for (int i = 0; i < o.Length; i++) o[i] = MathF.Tanh(a[i]);
                break;
            case Op.IsPositive:
                Choose(a, [], 1, [], 0, o);
                break;
            case Op.Relu:
                CutBelow0(a, o);
                break;
            case Op.Select:
                Choose(a, _same[0] is null ? b : [], _same[0] ?? 0, _same[1] is null ? c : [], _same[1] ?? 0, o);
                break;

            case Op.Take:
                int width = t.Sizes[^1];
                for (int i = 0; i < b.Length; i++)
                    a.Slice(LineOf(b[i], t.Inputs[0].Sizes[0]) * width, width).CopyTo(o[(i * width)..]);
                break;
            case Op.AddAt:
                int columns = t.Sizes[1];
                for (int i = 0; i < b.Length; i++)
                {
                    var line = o.Slice(LineOf(b[i], t.Sizes[0]) * columns, columns);
                    TensorPrimitives.Add(line, a.Slice(i * columns, columns), line);
                }
                break;

            default:
                throw new NotSupportedException($"The built-in engine does not know {t.Op}.");
        }
    }

    /// <summary>How far apart two neighbours on each axis are stored.</summary>
    private static int[] StepsOf(int[] sizes)
    {
        var steps = new int[sizes.Length];
        int step = 1;
        for (int i = sizes.Length - 1; i >= 0; i--)
        {
            steps[i] = step;
            step *= sizes[i];
        }
        return steps;
    }

    /// <summary>The same, but 0 on the axes where the small shape has 1 and the large one more.</summary>
    private static int[] StepsOf(int[] small, int[] large)
        => [.. StepsOf(small).Select((step, axis) => small[axis] == large[axis] ? step : 0)];

    /// <summary>
    /// How to go through a tensor of these sizes in order, in lines as long as possible. The partner of a number is at
    /// the start + the sum of its index times the step on every axis.
    /// </summary>
    private static Axis[] Axes(int[] sizes, int[] steps)
    {
        var axes = new List<Axis>();
        int at = 1;
        for (int d = sizes.Length - 1; d >= 0; at *= sizes[d--])
        {
            if (sizes[d] == 1)
                continue;
            // Axes that the partner also goes through without a jump are one axis.
            if (axes.Count > 0 && axes[^1] is var last && steps[d] == last.Step * last.Size)
                axes[^1] = last with { Size = last.Size * sizes[d] };
            else
                axes.Add(new(sizes[d], at, steps[d]));
        }
        while (axes.Count < 2)
            axes.Add(new(1, 0, 0));
        axes.Reverse();
        return [.. axes];
    }

    /// <param name="Size">How long it is.</param>
    /// <param name="At">How far apart two neighbours on it are in the larger tensor.</param>
    /// <param name="Step">And how far apart their partners are.</param>
    private readonly record struct Axis(int Size, int At, int Step);

    /// <summary>Goes through one part of the numbers, and gives the last two axes to one of the methods below.</summary>
    private void Walk(ReadOnlySpan<float> from, Span<float> to, int part)
    {
        Span<Axis> axes = stackalloc Axis[_axes.Length];
        _axes.CopyTo(axes);
        int at = 0, other = _start;
        if (_parts > 1)
        {
            var axis = axes[_shared];
            int first = (int)((long)axis.Size * part / _parts), end = (int)((long)axis.Size * (part + 1) / _parts);
            (at, other) = (first * axis.At, other + first * axis.Step);
            axes[_shared] = axis with { Size = end - first };
        }

        Span<int> index = stackalloc int[axes.Length];
        index.Clear();
        while (true)
        {
            var sheet = new Sheet(at, other, axes[^2], axes[^1]);
            if (_tensor.Op == Op.Max)
                MaxLines(from, to, sheet);
            else if (_tensor.Op == Op.Sum)
                AddLines(from, to, sheet);
            else if (_tensor.Op == Op.Pad)
                PutLines(from, to, sheet);
            else
                CopyLines(from, to, sheet);

            int d = axes.Length - 3;
            for (; d >= 0; d--)
            {
                at += axes[d].At;
                other += axes[d].Step;
                if (++index[d] < axes[d].Size)
                    break;
                at -= axes[d].At * axes[d].Size;
                other -= axes[d].Step * axes[d].Size;
                index[d] = 0;
            }
            if (d < 0)
                return;
        }
    }

    /// <summary>Some lines of the larger tensor. The first starts at At, and its partners in the other tensor at Other.</summary>
    private readonly record struct Sheet(int At, int Other, Axis Lines, Axis Line)
    {
        public int Count => Line.Size;
        public int Step => Line.Step;
    }

    // Shorter lines than this are not worth a call.
    private const int Long = 8;

    private static void CopyLines(ReadOnlySpan<float> source, Span<float> target, Sheet s)
    {
        if (s is { Step: > 1, Lines.Step: 1 })
        {
            // Rows become columns. In blocks, because each number of a line is in another part of the memory.
            const int block = 16;
            for (int row = 0; row < s.Lines.Size; row += block)
            for (int column = 0; column < s.Count; column += block)
            for (int r = row; r < Math.Min(row + block, s.Lines.Size); r++)
            {
                var line = target.Slice(s.At + r * s.Lines.At, s.Count);
                for (int c = column; c < Math.Min(column + block, s.Count); c++)
                    line[c] = source[s.Other + r + c * s.Step];
            }
            return;
        }

        for (int r = 0; r < s.Lines.Size; r++)
        {
            var line = target.Slice(s.At + r * s.Lines.At, s.Count);
            int other = s.Other + r * s.Lines.Step;
            if (s.Step == 0 && s.Count >= Long)
                line.Fill(source[other]);
            else if (s.Step == 1 && s.Count >= Long)
                source.Slice(other, s.Count).CopyTo(line);
            else
                for (int i = 0; i < line.Length; i++)
                    line[i] = source[other + i * s.Step];
        }
    }

    /// <summary>
    /// The other way around from <see cref="CopyLines"/>: each line goes to its place in the other tensor. Not by adding it
    /// to the zeros there, which would turn -0 into 0.
    /// </summary>
    private static void PutLines(ReadOnlySpan<float> source, Span<float> target, Sheet s)
    {
        for (int r = 0; r < s.Lines.Size; r++)
        {
            var line = source.Slice(s.At + r * s.Lines.At, s.Count);
            int other = s.Other + r * s.Lines.Step;
            if (s.Step == 1 && s.Count >= Long)
                line.CopyTo(target[other..]);
            else
                for (int i = 0; i < line.Length; i++)
                    target[other + i * s.Step] = line[i];
        }
    }

    /// <summary>The sums of 16 lines, which is as many as can be added up without waiting. In double, as below.</summary>
    private static void AddUp(ReadOnlySpan<float> source, int apart, int count, Span<float> sums)
    {
        Vector256<double> a = Widen(sums), b = Widen(sums[4..]), c = Widen(sums[8..]), d = Widen(sums[12..]);
        const int lines = 16, block = 64;
        Span<float> turned = stackalloc float[lines * block];
        for (int at = 0; at < count; at += block)
        {
            int n = Math.Min(block, count - at);
            Turning.Turn(source[at..], apart, lines, n, turned, lines);
            for (int i = 0; i < n; i++)
            {
                var line = turned.Slice(i * lines, lines);
                a += Widen(line);
                b += Widen(line[4..]);
                c += Widen(line[8..]);
                d += Widen(line[12..]);
            }
        }
        Vector256.Narrow(a, b).CopyTo(sums);
        Vector256.Narrow(c, d).CopyTo(sums[8..]);

        static Vector256<double> Widen(ReadOnlySpan<float> x)
        {
            var (low, high) = Vector128.Widen(Vector128.Create(x));
            return Vector256.Create(low, high);
        }
    }

    private static void AddLines(ReadOnlySpan<float> source, Span<float> target, Sheet s)
    {
        int r = 0;
        if (s is { Step: 0, Lines.Step: 1, Count: >= 16 })
            for (; r <= s.Lines.Size - 16; r += 16)
                AddUp(source[(s.At + r * s.Lines.At)..], s.Lines.At, s.Count, target.Slice(s.Other + r, 16));
        if (s is { Step: 0, Lines.Step: not 0 })
            for (; r <= s.Lines.Size - 4; r += 4)
            {
                // The same as below. An addition has to wait for the one before it, so four sums take no longer than one.
                int other = s.Other + r * s.Lines.Step, step = s.Lines.Step;
                var a = source.Slice(s.At + r * s.Lines.At, s.Count);
                var b = source.Slice(s.At + (r + 1) * s.Lines.At, a.Length);
                var c = source.Slice(s.At + (r + 2) * s.Lines.At, a.Length);
                var d = source.Slice(s.At + (r + 3) * s.Lines.At, a.Length);
                double sumA = target[other], sumB = target[other + step], sumC = target[other + 2 * step], sumD = target[other + 3 * step];
                for (int i = 0; i < a.Length; i++)
                {
                    sumA += a[i];
                    sumB += b[i];
                    sumC += c[i];
                    sumD += d[i];
                }
                target[other] = (float)sumA;
                target[other + step] = (float)sumB;
                target[other + 2 * step] = (float)sumC;
                target[other + 3 * step] = (float)sumD;
            }
        for (; r < s.Lines.Size; r++)
        {
            var line = source.Slice(s.At + r * s.Lines.At, s.Count);
            int other = s.Other + r * s.Lines.Step;
            if (s.Step == 0)
            {
                // In double, because a float that is already large loses most of what is added to it.
                double sum = target[other];
                for (int i = 0; i < line.Length; i++)
                    sum += line[i];
                target[other] = (float)sum;
            }
            else if (s.Step == 1 && s.Count >= Long)
                TensorPrimitives.Add(target.Slice(other, s.Count), line, target.Slice(other, s.Count));
            else
                for (int i = 0; i < line.Length; i++)
                    target[other + i * s.Step] += line[i];
        }
    }

    private static void MaxLines(ReadOnlySpan<float> source, Span<float> target, Sheet s)
    {
        for (int r = 0; r < s.Lines.Size; r++)
        {
            var line = source.Slice(s.At + r * s.Lines.At, s.Count);
            int other = s.Other + r * s.Lines.Step;
            if (s.Step == 0 && s.Count >= Long)
                target[other] = MathF.Max(target[other], TensorPrimitives.Max(line));
            else if (s.Step == 1 && s.Count >= Long)
                TensorPrimitives.Max(target.Slice(other, s.Count), line, target.Slice(other, s.Count));
            else
                for (int i = 0; i < line.Length; i++)
                    target[other + i * s.Step] = MathF.Max(target[other + i * s.Step], line[i]);
        }
    }

    /// <summary>Where the condition is above 0, the first, and elsewhere the second. For an empty one, the number after it.</summary>
    private static void Choose(ReadOnlySpan<float> condition, ReadOnlySpan<float> yes, float allYes, ReadOnlySpan<float> no, float allNo, Span<float> o)
    {
        int i = 0;
        for (; i <= o.Length - Vector<float>.Count; i += Vector<float>.Count)
            Vector.ConditionalSelect(
                Vector.GreaterThan(new Vector<float>(condition[i..]), Vector<float>.Zero),
                yes.IsEmpty ? new Vector<float>(allYes) : new Vector<float>(yes[i..]),
                no.IsEmpty ? new Vector<float>(allNo) : new Vector<float>(no[i..])).CopyTo(o[i..]);
        for (; i < o.Length; i++)
            o[i] = condition[i] > 0 ? yes.IsEmpty ? allYes : yes[i] : no.IsEmpty ? allNo : no[i];
    }

    /// <summary>0 where a number is below that. So NaN stays NaN.</summary>
    private static void CutBelow0(ReadOnlySpan<float> x, Span<float> o)
    {
        int i = 0;
        for (; i <= o.Length - Vector<float>.Count; i += Vector<float>.Count)
        {
            var numbers = new Vector<float>(x[i..]);
            Vector.ConditionalSelect(Vector.LessThan(numbers, Vector<float>.Zero), Vector<float>.Zero, numbers).CopyTo(o[i..]);
        }
        for (; i < o.Length; i++)
            o[i] = x[i] < 0 ? 0 : x[i];
    }

    private static int LineOf(float id, int lines)
        => Tensor.IsLine(id, lines)
            ? (int)id
            : throw new ArgumentOutOfRangeException(
                null, $"Number {id} is not in the table, which has {lines} lines, numbered from 0. Make the table larger or check the numbers.");
}
