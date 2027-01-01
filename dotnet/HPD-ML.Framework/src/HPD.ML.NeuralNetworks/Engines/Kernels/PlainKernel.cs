namespace HPD.ML.NeuralNetworks;

using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;

/// <summary>
/// What every operation means, one row after another, in plain C#. It accepts everything, and every faster kernel must
/// give its bits. A number never depends on where it is or on how many there are, so a row gives the same bits alone and
/// among others. That is why numbers are added up in order. Exp and its like use MathF, because the vector forms are less
/// exact: they round differently at the end of a list, and Exp(0) is not 1.
/// </summary>
internal sealed class PlainKernel : IKernel
{
    public string Name => "plain";

    public bool Accepts(Tensor node, Processor processor) => Kernels.IsFloat(node) || Ternary.IsProduct(node);

    public int Prepares(Tensor node) => Ternary.IsProduct(node) ? 1 : -1;

    public IKernelPlan Plan(Tensor node, int mostTiles, bool prepared)
        => node.Op == Op.ByteMatMul ? new PlainByteMatMulPlan(node, prepared) : new PlainPlan(node, mostTiles);

    /// <summary>The one number that all of these are, if that is known.</summary>
    public static float? Same(Tensor x) => x.Op switch
    {
        Op.Fill => x.Value,
        Op.Broadcast or Op.Reshape => Same(x.Inputs[0]),
        _ => null
    };
}

internal sealed class PlainPlan : IKernelPlan
{
    private readonly Tensor _tensor;
    private readonly Axis[] _axes = []; // for the operations that Walk, and at least two
    private readonly int _start;
    private readonly int _shared = -1; // the axis that the parts divide
    private readonly float?[] _same = []; // for a Select, the one number that all of the first or the second are
    private readonly int _parts = 1; // for all cores together

    // Below this many simple steps, telling another core costs more than it saves.
    private const long LeastWork = 50_000;

    public PlainPlan(Tensor tensor, int mostTiles)
    {
        _tensor = tensor;
        if (tensor.Inputs.Length == 0 || PlainMatrices.Does(tensor.Op) || tensor.Op is Op.MaxPool or Op.MaxPoolBack or Op.Put or Op.FirstAt or Op.Order)
            return;
        if (tensor.Op == Op.CumSum)
        {
            // Each part does some of the lines.
            int lines = tensor.Length / tensor.Sizes[tensor.Args[0]];
            _parts = (int)Math.Clamp(tensor.Length * 2L / LeastWork, 1, Math.Min(lines, mostTiles));
            return;
        }
        if (tensor.Op == Op.Attend)
        {
            // Each part does some of the queries.
            int rows = tensor.Length / tensor.Sizes[^1];
            long steps = (long)rows * tensor.Inputs[1].Sizes[^2] * (tensor.Inputs[1].Sizes[^1] + tensor.Sizes[^1]);
            _parts = (int)Math.Clamp(steps / LeastWork, 1, Math.Min(rows, mostTiles));
            return;
        }
        if (tensor.Op is Op.ClassLoss or Op.ClassLossBack)
        {
            // Each part does some of the places.
            int places = tensor.Inputs[1].Length;
            _parts = (int)Math.Clamp(tensor.Inputs[0].Length * 20L / LeastWork, 1, Math.Min(places, mostTiles));
            return;
        }
        if (tensor.Op == Op.MatMulTransposed)
        {
            // Each part does some of the lines of the table.
            long steps = (long)tensor.Length * tensor.Inputs[1].Sizes[1];
            _parts = (int)Math.Clamp(steps / LeastWork, 1, Math.Min(tensor.Sizes[^1], mostTiles));
            return;
        }
        int[] sizes = tensor.Sizes, from = tensor.Inputs[0].Sizes, args = tensor.Args;
        switch (tensor.Op)
        {
            case Op.Select:
                _same = [PlainKernel.Same(tensor.Inputs[1]), PlainKernel.Same(tensor.Inputs[2])];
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
        int most = tensor.Operation.InPlace ? mostTiles : 1;
        for (int d = 0; d < _axes.Length; d++)
            if ((_axes[d].Step != 0 || tensor.Op is not (Op.Sum or Op.Max)) && _axes[d].Size > most && most < mostTiles)
                (_shared, most) = (d, Math.Min(_axes[d].Size, mostTiles));
        _parts = (int)Math.Clamp(Math.Max(tensor.Length, tensor.Inputs[0].Length) * Effort / LeastWork, 1, most);
    }

    // FirstAt and Order sort in their scratch: a place of 8 bytes for every number, or for every number of a line.
    public KernelSizes Sizes => new(0, _tensor.Op switch
    {
        Op.FirstAt => (long)_tensor.Length * sizeof(long),
        Op.Order => (long)_tensor.Sizes[^1] * sizeof(long),
        // The keys turned over, and the shares of one query for each part.
        Op.Attend => ((long)_tensor.Inputs[1].Length + (long)_parts * _tensor.Inputs[1].Sizes[^2] * 2) * sizeof(float),
        _ => 0
    }, _parts);

    public bool Adds => PlainMatrices.Does(_tensor.Op) && _tensor.Op != Op.ConvWeight;

    public bool WritesOver(int input) => _tensor.Operation.InPlace || (_tensor.Op is Op.Put or Op.CumSum && input == 0);

    /// <summary>It does not need an input of a Select if its numbers are all the same and it knows which.</summary>
    public bool Reads(int input) => _tensor.Op != Op.Select || input == 0 || _same[input - 1] is null;

    /// <summary>How many simple steps each number takes, roughly.</summary>
    private long Effort => _tensor.Op == Op.Tanh ? 80 // it takes one number at a time, and is the slowest
        : _tensor.Op is Op.Exp or Op.Log or Op.Sigmoid or Op.Cos or Op.Sin or Op.Power ? 20 : _axes.Length > 0 ? 2 : 1;

    public void Setup(in KernelCall call)
    {
        // Before anything is written, and on one core.
        if (_tensor.Op is Op.ClassLoss or Op.ClassLossBack)
            foreach (float number in call.B.Floats)
                CheckClass(number, _tensor.Inputs[0].Sizes[^1]);
        if (_tensor.Op == Op.Attend)
            PlainAttention.Turn(_tensor, call.B.Floats, call.D.Floats, call.Scratch);
        // What is not written by the parts must be 0, or lower than everything.
        if (_tensor.Op is Op.Sum or Op.Pad or Op.AddAt)
            call.Output.Floats.AsSpan().Clear();
        else if (_tensor.Op == Op.Max)
            call.Output.Floats.AsSpan().Fill(float.NegativeInfinity);
    }

    /// <summary>One part of the result. The parts share nothing, so it makes no difference how many there are.</summary>
    public void Run(in KernelCall call, int part)
    {
        ArraySegment<float> a = call.A.Floats, result = call.Output.Floats;
        if (PlainMatrices.Does(_tensor.Op))
            PlainMatrices.Compute(_tensor, a, call.B.Floats, result, call.Add);
        else if (_tensor.Op is Op.MaxPool or Op.MaxPoolBack)
            PlainPools.Compute(_tensor, a, call.B.Floats, call.C.Floats, result);
        else if (_tensor.Op == Op.Put)
            Put(a, call.B.Floats, call.C.Floats[0], result);
        else if (_tensor.Op == Op.FirstAt)
            FirstAt(a, MemoryMarshal.Cast<float, long>(call.Scratch.AsSpan())[..a.Count], result);
        else if (_tensor.Op == Op.Attend)
            PlainAttention.Compute(_tensor, call.A.Floats, call.C.Floats, call.D.Floats, call.Scratch, result, part, _parts);
        else if (_tensor.Op is Op.ClassLoss or Op.ClassLossBack)
            ClassLines(a, call.B.Floats, call.C.Floats, result, part);
        else if (_tensor.Op == Op.MatMulTransposed)
            Dots(a, call.B.Floats, result, part);
        else if (_tensor.Op == Op.CumSum)
            RunningSums(a, result, part);
        else if (_tensor.Op == Op.Order)
            Order(a, MemoryMarshal.Cast<float, long>(call.Scratch.AsSpan())[.._tensor.Sizes[^1]], result);
        else if (_axes.Length > 0)
            Walk(a, result, part);
        else if (_parts == 1)
            Compute(a, call.B.Floats, call.C.Floats, result);
        else
        {
            // In steps of 64, so that two cores never write to the same line of memory.
            int length = result.Count, first = At(part), count = At(part + 1) - first;
            Compute(Part(a, first, count), Part(call.B.Floats, first, count), Part(call.C.Floats, first, count), Part(result, first, count));

            int At(int part) => part == _parts ? length : (int)((long)length * part / _parts) & ~63;
        }

        static Span<float> Part(ArraySegment<float> all, int first, int count) => all.Array is null ? default : all.AsSpan(first, count);
    }

    /// <summary>
    /// Some lines of a CumSum, several side by side, because their numbers lie next to each other. Each is added up in
    /// double, and reads a number before it writes there, so the output may be the input.
    /// </summary>
    private void RunningSums(ReadOnlySpan<float> numbers, Span<float> result, int part)
    {
        int axis = _tensor.Args[0], length = _tensor.Sizes[axis], step = 1;
        for (int d = axis + 1; d < _tensor.Sizes.Length; d++)
            step *= _tensor.Sizes[d];
        int lines = _tensor.Length / length;
        int line = (int)((long)lines * part / _parts), end = (int)((long)lines * (part + 1) / _parts);
        bool backwards = _tensor.Args[1] == 1;
        const int most = 64;
        Span<double> sums = stackalloc double[most];
        while (line < end)
        {
            int count = Math.Min(Math.Min(most, end - line), step - line % step);
            int start = line / step * length * step + line % step;
            for (int i = 0; i < length; i++)
            {
                int at = start + (backwards ? length - 1 - i : i) * step;
                for (int c = 0; c < count; c++)
                {
                    // The first is taken as it is, so that -0 stays -0.
                    sums[c] = i == 0 ? numbers[at + c] : sums[c] + numbers[at + c];
                    result[at + c] = (float)sums[c];
                }
            }
            line += count;
        }
    }

    /// <summary>
    /// The lines of scores of some places. The largest is taken off before Exp, and the sum of those is added up in double.
    /// Nothing but the line that is read and, for the gradient, the one that is written: no 1s and 0s are made.
    /// </summary>
    private void ClassLines(ReadOnlySpan<float> scores, ReadOnlySpan<float> classes, ReadOnlySpan<float> g, Span<float> result, int part)
    {
        int width = _tensor.Inputs[0].Sizes[^1], places = classes.Length;
        bool back = _tensor.Op == Op.ClassLossBack;
        for (int place = (int)((long)places * part / _parts), end = (int)((long)places * (part + 1) / _parts); place < end; place++)
        {
            int right = (int)classes[place];
            if (right < 0)
            {
                if (back)
                    result.Slice(place * width, width).Clear();
                else
                    result[place] = 0;
                continue;
            }
            var line = scores.Slice(place * width, width);
            float largest = TensorPrimitives.Max(line);
            double sum = 0;
            for (int i = 0; i < line.Length; i++)
                sum += MathF.Exp(line[i] - largest);
            if (!back)
            {
                result[place] = (float)(Math.Log(sum) - ((double)line[right] - largest));
                continue;
            }
            var to = result.Slice(place * width, width);
            float total = (float)sum, weight = g[place];
            for (int i = 0; i < line.Length; i++)
                to[i] = MathF.Exp(line[i] - largest) / total * weight;
            to[right] = (MathF.Exp(line[right] - largest) / total - 1) * weight;
        }
    }

    /// <summary>A class number names one of the classes, or is -1 for none.</summary>
    private static void CheckClass(float number, int classes)
    {
        if (!(number >= -1 && number < classes && float.IsInteger(number)))
            throw new ArgumentOutOfRangeException(null, Tensor.NotAClass(classes));
    }

    private void Dots(ReadOnlySpan<float> left, ReadOnlySpan<float> table, Span<float> result, int part)
    {
        int lines = _tensor.Sizes[^1], width = _tensor.Inputs[1].Sizes[1], rows = _tensor.Length / lines;
        int first = (int)((long)lines * part / _parts), end = (int)((long)lines * (part + 1) / _parts);
        for (int line = first; line < end; line++)
        {
            var other = table.Slice(line * width, width);
            for (int row = 0; row < rows; row++)
                result[row * lines + line] = Dot.Of(left.Slice(row * width, width), other);
        }
    }

    /// <summary>Sorted by number and then by place, the first place of each number leads those of the same.</summary>
    private static void FirstAt(ReadOnlySpan<float> numbers, Span<long> sorted, Span<float> result)
    {
        for (int i = 0; i < numbers.Length; i++)
            sorted[i] = ((long)(int)numbers[i] << 32) + i;
        sorted.Sort();
        int first = 0;
        long number = long.MinValue;
        foreach (long one in sorted)
        {
            int at = (int)(one & uint.MaxValue);
            if (one >> 32 != number)
                (number, first) = (one >> 32, at);
            result[at] = first;
        }
    }

    /// <summary>Sorted by number and then by place: a whole number for each, which orders as the floats do.</summary>
    private static void Order(ReadOnlySpan<float> numbers, Span<long> sorted, Span<float> result)
    {
        for (int line = 0; line < numbers.Length; line += sorted.Length)
        {
            for (int i = 0; i < sorted.Length; i++)
            {
                float number = numbers[line + i];
                // -0 is as large as 0, and NaN is above everything.
                int bits = BitConverter.SingleToInt32Bits(number == 0 ? 0f : number);
                int key = float.IsNaN(number) ? int.MaxValue : bits >= 0 ? bits : bits ^ int.MaxValue;
                sorted[i] = ((long)key << 32) + i;
            }
            sorted.Sort();
            for (int i = 0; i < sorted.Length; i++)
                result[line + i] = (int)(sorted[i] & uint.MaxValue);
        }
    }

    /// <summary>The target with a slice replaced. The target itself may be the output, and then only the slice is written.</summary>
    private void Put(ArraySegment<float> target, ArraySegment<float> values, float at, ArraySegment<float> result)
    {
        int axis = _tensor.Args[0], size = _tensor.Sizes[axis], length = _tensor.Inputs[1].Sizes[axis];
        // Checked before anything is written.
        if (!(at >= 0 && at <= size - length && at == MathF.Floor(at)))
            throw new ArgumentOutOfRangeException(
                null, $"{length} places from {at} on do not fit into the {size} of {_tensor}. Start at a whole number from 0 to {size - length}.");

        if (target.Array != result.Array || target.Offset != result.Offset)
            target.AsSpan().CopyTo(result);
        int inner = 1;
        for (int d = axis + 1; d < _tensor.Sizes.Length; d++)
            inner *= _tensor.Sizes[d];
        int outer = _tensor.Length / (size * inner);
        for (int i = 0; i < outer; i++)
            values.AsSpan(i * length * inner, length * inner).CopyTo(result.AsSpan((i * size + (int)at) * inner));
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
            case Op.Cos:
                for (int i = 0; i < o.Length; i++) o[i] = MathF.Cos(a[i]);
                break;
            case Op.Sin:
                for (int i = 0; i < o.Length; i++) o[i] = MathF.Sin(a[i]);
                break;
            case Op.Power:
                for (int i = 0; i < o.Length; i++) o[i] = MathF.Pow(a[i], b[i]);
                break;
            case Op.IsEqual:
                for (int i = 0; i < o.Length; i++) o[i] = a[i] == b[i] ? 1 : 0;
                break;
            case Op.IsPositive:
                Choose(a, [], 1, [], 0, o);
                break;
            case Op.Round:
                // Many at once, to the same numbers as MathF.Round: the nearest, and of two as near the even one.
                TensorPrimitives.Round(a, o);
                break;
            case Op.Relu:
                CutBelow0(a, o);
                break;
            case Op.Select:
                Choose(a, _same[0] is null ? b : [], _same[0] ?? 0, _same[1] is null ? c : [], _same[1] ?? 0, o);
                break;

            case Op.Widen:
                a.CopyTo(o);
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
                Turning.Turn(source[(s.Other + row + column * s.Step)..], s.Step, Math.Min(block, s.Count - column), Math.Min(block, s.Lines.Size - row),
                    target[(s.At + row * s.Lines.At + column)..], s.Lines.At);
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

    /// <summary>The line of a table that a number names.</summary>
    public static int LineOf(float id, int lines)
        => Tensor.IsLine(id, lines)
            ? (int)id
            : throw new ArgumentOutOfRangeException(
                null, $"Number {id} is not in the table, which has {lines} lines, numbered from 0. Make the table larger or check the numbers.");
}
