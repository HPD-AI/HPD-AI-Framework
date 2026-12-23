namespace HPD.ML.NeuralNetworks;

using System.Numerics.Tensors;

/// <summary>
/// One operation, prepared to run many times. This class says what every operation means, one row after another. A
/// number never depends on where it is or on how many there are, so a row gives the same bits alone and among others.
/// That is why Exp and its like use MathF, whose vector forms round differently at the end of a list, and why numbers
/// are added up in order.
/// </summary>
internal sealed class SimpleOperation
{
    private readonly Tensor _tensor;
    private readonly (int Size, int Step)[] _axes = []; // for the operations that Walk
    private readonly int _start;

    public SimpleOperation(Tensor tensor)
    {
        _tensor = tensor;
        if (tensor.Inputs.Length == 0)
            return;
        int[] sizes = tensor.Sizes, from = tensor.Inputs[0].Sizes, args = tensor.Args;
        switch (tensor.Op)
        {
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
    }

    /// <summary>Whether the result may take the place of an input of the same length: each number only needs those at its own place.</summary>
    public bool WorksInPlace => _tensor.Op is Op.Add or Op.Subtract or Op.Multiply or Op.Divide or Op.Scale
        or Op.Exp or Op.Log or Op.Sqrt or Op.Sigmoid or Op.Tanh or Op.IsPositive or Op.Select;

    /// <param name="a">The first input, if there is one.</param>
    /// <param name="b">The second one.</param>
    /// <param name="c">The third one.</param>
    /// <param name="o">Where the result goes. Whatever is in it is written over.</param>
    public void Compute(ReadOnlySpan<float> a, ReadOnlySpan<float> b, ReadOnlySpan<float> c, Span<float> o)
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
                for (int i = 0; i < o.Length; i++) o[i] = a[i] > 0 ? 1 : 0;
                break;
            case Op.Select:
                for (int i = 0; i < o.Length; i++) o[i] = a[i] > 0 ? b[i] : c[i];
                break;

            case Op.Sum:
                o.Clear();
                Walk(a, o, static (from, to, at, other, step, count) => AddLine(from.Slice(at, count), to, other, step));
                break;
            case Op.Max:
                o.Fill(float.NegativeInfinity);
                Walk(a, o, static (from, to, at, other, step, count) => MaxLine(from.Slice(at, count), to, other, step));
                break;
            case Op.Broadcast or Op.Permute or Op.Slice:
                Walk(a, o, static (from, to, at, other, step, count) => CopyLine(from, other, step, to.Slice(at, count)));
                break;
            case Op.Pad:
                // Everything else is 0, so adding is the same as writing.
                o.Clear();
                Walk(a, o, static (from, to, at, other, step, count) => AddLine(from.Slice(at, count), to, other, step));
                break;

            case Op.MatMul:
                o.Clear();
                MatMul(a, b, o, rows: t.Sizes[^2], inner: t.Inputs[0].Sizes[^1], columns: t.Sizes[^1]);
                break;
            case Op.Conv:
                o.Clear();
                Conv(t.Inputs[0].Sizes, t.Inputs[1].Sizes, t.Sizes, t.Args, a, b, o, static (a, b, o, image, weight, result, count, stride) =>
                {
                    float w = b[weight];
                    if (stride == 1)
                        TensorPrimitives.MultiplyAdd(a.Slice(image, count), w, o.Slice(result, count), o.Slice(result, count));
                    else
                        for (int i = 0; i < count; i++) o[result + i] += a[image + i * stride] * w;
                });
                break;
            case Op.ConvInput:
                o.Clear();
                Conv(t.Sizes, t.Inputs[1].Sizes, t.Inputs[0].Sizes, t.Args, a, b, o, static (a, b, o, image, weight, result, count, stride) =>
                {
                    float w = b[weight];
                    if (stride == 1)
                        TensorPrimitives.MultiplyAdd(a.Slice(result, count), w, o.Slice(image, count), o.Slice(image, count));
                    else
                        for (int i = 0; i < count; i++) o[image + i * stride] += a[result + i] * w;
                });
                break;
            case Op.ConvWeight:
                o.Clear();
                Conv(t.Inputs[0].Sizes, t.Sizes, t.Inputs[1].Sizes, t.Args, a, b, o, static (a, b, o, image, weight, result, count, stride) =>
                {
                    float sum = o[weight];
                    for (int i = 0; i < count; i++) sum += a[image + i * stride] * b[result + i];
                    o[weight] = sum;
                });
                break;

            case Op.Take:
                int width = t.Sizes[^1];
                for (int i = 0; i < b.Length; i++)
                    a.Slice(LineOf(b[i], t.Inputs[0].Sizes[0]) * width, width).CopyTo(o[(i * width)..]);
                break;
            case Op.AddAt:
                o.Clear();
                int columns = t.Sizes[1];
                for (int i = 0; i < b.Length; i++)
                    AddLine(a.Slice(i * columns, columns), o, LineOf(b[i], t.Sizes[0]) * columns, 1);
                break;

            default:
                throw new NotSupportedException($"The simple engine does not know {t.Op}.");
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
    private static (int Size, int Step)[] Axes(int[] sizes, int[] steps)
    {
        // Axes that the partner also goes through without a jump are one axis.
        var axes = new List<(int Size, int Step)> { (1, 0) };
        for (int d = 0; d < sizes.Length; d++)
        {
            if (sizes[d] == 1)
                continue;
            var (size, step) = axes[^1];
            if (size > 1 && step == steps[d] * sizes[d])
                axes[^1] = (size * sizes[d], steps[d]);
            else
                axes.Add((sizes[d], steps[d]));
        }
        return [.. axes];
    }

    /// <summary>A line of the larger tensor from 'at', and its partners in the other one: other, other + step, and so on.</summary>
    private delegate void Line(ReadOnlySpan<float> from, Span<float> to, int at, int other, int step, int count);

    private void Walk(ReadOnlySpan<float> from, Span<float> to, Line line)
    {
        var axes = _axes;
        var (count, stepInLine) = axes[^1];
        Span<int> index = stackalloc int[axes.Length];
        index.Clear();
        int at = 0, other = _start;
        while (true)
        {
            line(from, to, at, other, stepInLine, count);
            at += count;
            int d = axes.Length - 2;
            for (; d >= 0; d--)
            {
                other += axes[d].Step;
                if (++index[d] < axes[d].Size)
                    break;
                other -= axes[d].Step * axes[d].Size;
                index[d] = 0;
            }
            if (d < 0)
                return;
        }
    }

    private static void CopyLine(ReadOnlySpan<float> source, int at, int step, Span<float> line)
    {
        if (step == 0)
            line.Fill(source[at]);
        else if (step == 1)
            source.Slice(at, line.Length).CopyTo(line);
        else
            for (int i = 0; i < line.Length; i++)
                line[i] = source[at + i * step];
    }

    private static void AddLine(ReadOnlySpan<float> line, Span<float> target, int at, int step)
    {
        if (step == 1)
        {
            var sums = target.Slice(at, line.Length);
            TensorPrimitives.Add(sums, line, sums);
            return;
        }
        if (step == 0)
        {
            // In double, because a float that is already large loses most of what is added to it.
            double sum = target[at];
            for (int i = 0; i < line.Length; i++) sum += line[i];
            target[at] = (float)sum;
            return;
        }
        for (int i = 0; i < line.Length; i++)
            target[at + i * step] += line[i];
    }

    private static void MaxLine(ReadOnlySpan<float> line, Span<float> target, int at, int step)
    {
        for (int i = 0; i < line.Length; i++)
            target[at + i * step] = MathF.Max(target[at + i * step], line[i]);
    }

    private static void MatMul(ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> o, int rows, int inner, int columns)
    {
        int matrices = o.Length / (rows * columns);
        for (int m = 0; m < matrices; m++)
        for (int r = 0; r < rows; r++)
        {
            var result = o.Slice((m * rows + r) * columns, columns);
            var left = a.Slice((m * rows + r) * inner, inner);
            if (columns == 1)
            {
                var column = b.Slice(m * inner, inner);
                float sum = 0;
                for (int k = 0; k < left.Length; k++) sum += left[k] * column[k];
                result[0] = sum;
                continue;
            }
            for (int k = 0; k < inner; k++)
            {
                var right = b.Slice((m * inner + k) * columns, columns);
                // Short lines are not worth the call.
                if (columns >= 8)
                    TensorPrimitives.MultiplyAdd(right, left[k], result, result);
                else
                    for (int c = 0; c < right.Length; c++) result[c] += left[k] * right[c];
            }
        }
    }

    /// <summary>
    /// One weight of a filter and everything it touches in one line of an image: count numbers of the result, side by
    /// side, and as many of the image, stride apart.
    /// </summary>
    private delegate void ConvLine(
        ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> o, int image, int weight, int result, int count, int stride);

    private static void Conv(
        int[] image, int[] filters, int[] result, int[] args,
        ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> o, ConvLine line)
    {
        int stride = args[0], padding = args[1];
        for (int n = 0; n < result[0]; n++)
        for (int c = 0; c < result[1]; c++)
        for (int k = 0; k < filters[1]; k++)
        for (int i = 0; i < result[2]; i++)
        for (int p = 0; p < filters[2]; p++)
        {
            int height = i * stride + p - padding;
            if (height < 0 || height >= image[2])
                continue;
            for (int q = 0; q < filters[3]; q++)
            {
                // Position j of the result meets position j * stride + shift of the image, if there is one.
                int shift = q - padding;
                int first = shift >= 0 ? 0 : (-shift + stride - 1) / stride;
                int end = shift >= image[3] ? 0 : Math.Min(result[3], (image[3] - 1 - shift) / stride + 1);
                if (first < end)
                    line(
                        a, b, o,
                        ((n * image[1] + k) * image[2] + height) * image[3] + first * stride + shift,
                        ((c * filters[1] + k) * filters[2] + p) * filters[3] + q,
                        ((n * result[1] + c) * result[2] + i) * result[3] + first,
                        end - first,
                        stride);
            }
        }
    }

    private static int LineOf(float id, int lines)
        => Tensor.IsLine(id, lines)
            ? (int)id
            : throw new ArgumentOutOfRangeException(
                null, $"Number {id} is not in the table, which has {lines} lines, numbered from 0. Make the table larger or check the numbers.");
}
