namespace HPD.ML.NeuralNetworks;

using System.Numerics.Tensors;

/// <summary>
/// What every operation means, one row after another. A number never depends on where it is or on how many there
/// are, so a row gives the same bits alone and among others. That is why Exp and its like use MathF, whose
/// vector forms round differently at the end of a list, and why numbers are added up in order.
/// </summary>
internal static class SimpleOperations
{
    public static float[] Compute(Tensor t, float[][] x)
    {
        // Two operations change nothing that is stored.
        if (t.Op == Op.Reshape)
            return x[0];
        if (t.Op == Op.Constant)
            return t.Data!;

        var o = new float[t.Length];
        if (t.Op == Op.Fill)
        {
            Array.Fill(o, t.Value);
            return o;
        }

        float[] a = x[0], b = x[^1];
        int[] sizes = t.Sizes, from = t.Inputs[0].Sizes;
        switch (t.Op)
        {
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
                for (int i = 0; i < o.Length; i++) o[i] = a[i] > 0 ? x[1][i] : b[i];
                break;

            case Op.Sum:
                Walk(from, StepsOf(sizes, from), 0, (at, other, step, count) => AddLine(a.AsSpan(at, count), o, other, step));
                break;
            case Op.Max:
                Array.Fill(o, float.NegativeInfinity);
                Walk(from, StepsOf(sizes, from), 0, (at, other, step, count) => MaxLine(a.AsSpan(at, count), o, other, step));
                break;
            case Op.Broadcast:
                Walk(sizes, StepsOf(from, sizes), 0, (at, other, step, count) => CopyLine(a, other, step, o.AsSpan(at, count)));
                break;
            case Op.Permute:
                int[] steps = StepsOf(from);
                Walk(sizes, [.. t.Args.Select(d => steps[d])], 0, (at, other, step, count) => CopyLine(a, other, step, o.AsSpan(at, count)));
                break;
            case Op.Slice:
                int skipped = t.Args[1] * StepsOf(from)[t.Args[0]];
                Walk(sizes, StepsOf(from), skipped, (at, other, step, count) => CopyLine(a, other, step, o.AsSpan(at, count)));
                break;
            case Op.Pad:
                // Everything else is 0, so adding is the same as writing.
                int before = t.Args[1] * StepsOf(sizes)[t.Args[0]];
                Walk(from, StepsOf(sizes), before, (at, other, step, count) => AddLine(a.AsSpan(at, count), o, other, step));
                break;

            case Op.MatMul:
                MatMul(a, b, o, rows: sizes[^2], inner: from[^1], columns: sizes[^1]);
                break;
            case Op.Conv:
                Conv(from, t.Inputs[1].Sizes, sizes, t.Args, (image, weight, result, count, stride) =>
                {
                    float w = b[weight];
                    if (stride == 1)
                        TensorPrimitives.MultiplyAdd(a.AsSpan(image, count), w, o.AsSpan(result, count), o.AsSpan(result, count));
                    else
                        for (int i = 0; i < count; i++) o[result + i] += a[image + i * stride] * w;
                });
                break;
            case Op.ConvInput:
                Conv(sizes, t.Inputs[1].Sizes, from, t.Args, (image, weight, result, count, stride) =>
                {
                    float w = b[weight];
                    if (stride == 1)
                        TensorPrimitives.MultiplyAdd(a.AsSpan(result, count), w, o.AsSpan(image, count), o.AsSpan(image, count));
                    else
                        for (int i = 0; i < count; i++) o[image + i * stride] += a[result + i] * w;
                });
                break;
            case Op.ConvWeight:
                Conv(from, sizes, t.Inputs[1].Sizes, t.Args, (image, weight, result, count, stride) =>
                {
                    float sum = o[weight];
                    for (int i = 0; i < count; i++) sum += a[image + i * stride] * b[result + i];
                    o[weight] = sum;
                });
                break;

            case Op.Take:
                int width = sizes[^1];
                for (int i = 0; i < b.Length; i++)
                    a.AsSpan(LineOf(b[i], from[0]) * width, width).CopyTo(o.AsSpan(i * width));
                break;
            case Op.AddAt:
                int columns = sizes[1];
                for (int i = 0; i < b.Length; i++)
                    AddLine(a.AsSpan(i * columns, columns), o, LineOf(b[i], sizes[0]) * columns, 1);
                break;

            default:
                throw new NotSupportedException($"The simple engine does not know {t.Op}.");
        }
        return o;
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

    /// <summary>A line of one tensor and its partners in another, which are other, other + step, and so on.</summary>
    private delegate void Line(int at, int other, int step, int count);

    /// <summary>
    /// Goes through a tensor of these sizes in order, in lines as long as possible. The partner of a number is at
    /// start + the sum of its index times the step on every axis.
    /// </summary>
    private static void Walk(int[] sizes, int[] steps, int start, Line line)
    {
        if (sizes.Contains(0))
            return;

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

        var (count, stepInLine) = axes[^1];
        var index = new int[axes.Count];
        int at = 0, other = start;
        while (true)
        {
            line(at, other, stepInLine, count);
            at += count;
            int d = axes.Count - 2;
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

    private static void CopyLine(float[] source, int at, int step, Span<float> line)
    {
        if (step == 0)
            line.Fill(source[at]);
        else if (step == 1)
            source.AsSpan(at, line.Length).CopyTo(line);
        else
            for (int i = 0; i < line.Length; i++)
                line[i] = source[at + i * step];
    }

    private static void AddLine(ReadOnlySpan<float> line, float[] target, int at, int step)
    {
        if (step == 1)
        {
            var sums = target.AsSpan(at, line.Length);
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

    private static void MaxLine(ReadOnlySpan<float> line, float[] target, int at, int step)
    {
        for (int i = 0; i < line.Length; i++)
            target[at + i * step] = MathF.Max(target[at + i * step], line[i]);
    }

    private static void MatMul(float[] a, float[] b, float[] o, int rows, int inner, int columns)
    {
        int matrices = o.Length / (rows * columns);
        for (int m = 0; m < matrices; m++)
        for (int r = 0; r < rows; r++)
        {
            var result = o.AsSpan((m * rows + r) * columns, columns);
            var left = a.AsSpan((m * rows + r) * inner, inner);
            if (columns == 1)
            {
                var column = b.AsSpan(m * inner, inner);
                float sum = 0;
                for (int k = 0; k < left.Length; k++) sum += left[k] * column[k];
                result[0] = sum;
                continue;
            }
            for (int k = 0; k < inner; k++)
            {
                var right = b.AsSpan((m * inner + k) * columns, columns);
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
    private delegate void ConvLine(int image, int weight, int result, int count, int stride);

    private static void Conv(int[] image, int[] filters, int[] result, int[] args, ConvLine line)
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
