namespace HPD.ML.NeuralNetworks;

/// <summary>
/// The matrix products and convolutions, one number after another. The products of every number are added in the order
/// in which they are written here, and rounded once for each: after the addition, not after the multiplication.
/// </summary>
internal static class PlainMatrices
{
    public static bool Does(Op op) => op is Op.MatMul or Op.Conv or Op.ConvInput or Op.ConvWeight;

    /// <param name="add">Whether to add to what the result holds. Not for ConvWeight.</param>
    public static void Compute(Tensor t, ReadOnlySpan<float> a, ReadOnlySpan<float> b, Span<float> result, bool add)
    {
        if (!add)
            result.Clear();
        if (t.Op == Op.MatMul)
        {
            int rows = t.Sizes[^2], columns = t.Sizes[^1], inner = t.Inputs[0].Sizes[^1];
            MultiplyInOrder(a, b, result, t.Length / (rows * columns), rows, inner, columns);
        }
        else if (t.Op == Op.ConvWeight)
            FilterGradient(t, a, b, result);
        else
            Convolve(t, a, b, result);
    }

    /// <summary>
    /// Adds left x right to the result, line after line of the right matrix, in all columns or in <paramref name="count"/>
    /// of them from <paramref name="first"/> on. Each column comes to the same bits either way.
    /// </summary>
    public static void MultiplyInOrder(
        ReadOnlySpan<float> left, ReadOnlySpan<float> right, Span<float> result, int matrices, int rows, int inner, int columns,
        int first = 0, int count = -1)
    {
        if (count < 0)
            count = columns - first;
        for (int m = 0; m < matrices; m++)
        for (int r = 0; r < rows; r++)
        {
            var row = result.Slice((m * rows + r) * columns + first, count);
            for (int k = 0; k < inner; k++)
            {
                float weight = left[(m * rows + r) * inner + k];
                var line = right.Slice((m * inner + k) * columns + first, count);
                // Short lines are not worth the call.
                if (count >= 8)
                    System.Numerics.Tensors.TensorPrimitives.FusedMultiplyAdd(line, weight, row, row);
                else
                    for (int c = 0; c < line.Length; c++) row[c] = MathF.FusedMultiplyAdd(weight, line[c], row[c]);
            }
        }
    }

    /// <summary>Conv and ConvInput. Where a filter reaches past the image there is a 0, which is multiplied too.</summary>
    private static void Convolve(Tensor t, ReadOnlySpan<float> a, ReadOnlySpan<float> filters, Span<float> result)
    {
        bool forward = t.Op == Op.Conv;
        int[] images = forward ? t.Inputs[0].Sizes : t.Sizes, shape = t.Inputs[1].Sizes, results = forward ? t.Sizes : t.Inputs[0].Sizes;
        int count = images[0], channels = images[1], height = images[2], width = images[3];
        int filtersCount = shape[0], tall = shape[2], wide = shape[3], lines = results[2], across = results[3];
        int stride = t.Args[0], padding = t.Args[1], dilation = t.Args[2], groups = t.Args[3];
        // Of one group.
        int taken = channels / groups, made = filtersCount / groups;
        for (int n = 0; n < count; n++)
            if (forward)
            {
                for (int f = 0; f < filtersCount; f++)
                for (int y = 0; y < lines; y++)
                for (int x = 0; x < across; x++)
                {
                    float sum = result[((n * filtersCount + f) * lines + y) * across + x];
                    for (int k = 0; k < taken; k++)
                    for (int p = 0; p < tall; p++)
                    for (int q = 0; q < wide; q++)
                    {
                        int down = y * stride + p * dilation - padding, right = x * stride + q * dilation - padding;
                        float pixel = down >= 0 && down < height && right >= 0 && right < width ? a[((n * channels + f / made * taken + k) * height + down) * width + right] : 0;
                        sum = MathF.FusedMultiplyAdd(pixel, filters[((f * taken + k) * tall + p) * wide + q], sum);
                    }
                    result[((n * filtersCount + f) * lines + y) * across + x] = sum;
                }
            }
            else
            {
                for (int k = 0; k < channels; k++)
                for (int h = 0; h < height; h++)
                for (int w = 0; w < width; w++)
                {
                    int at = ((n * channels + k) * height + h) * width + w;
                    float sum = result[at];
                    // The lines of a filter backwards, so that the places of the result come in their order.
                    for (int f = k / taken * made; f < (k / taken + 1) * made; f++)
                    for (int p = tall - 1; p >= 0; p--)
                    for (int q = 0; q < wide; q++)
                    {
                        int down = h + padding - p * dilation, right = w + padding - q * dilation;
                        bool there = down >= 0 && down % stride == 0 && down / stride < lines && right >= 0 && right % stride == 0 && right / stride < across;
                        float value = there ? a[((n * filtersCount + f) * lines + down / stride) * across + right / stride] : 0;
                        sum = MathF.FusedMultiplyAdd(value, filters[((f * taken + k % taken) * tall + p) * wide + q], sum);
                    }
                    result[at] = sum;
                }
            }
    }

    /// <summary>
    /// Many images are added up in groups, each in order, and then the groups are. The groups depend on the sizes alone.
    /// </summary>
    private static void FilterGradient(Tensor t, ReadOnlySpan<float> images, ReadOnlySpan<float> back, Span<float> result)
    {
        int[] x = t.Inputs[0].Sizes, y = t.Inputs[1].Sizes, filters = t.Sizes;
        int count = x[0], channels = x[1], height = x[2], width = x[3], stride = t.Args[0], padding = t.Args[1];
        int dilation = t.Args[2], taken = filters[1], made = filters[0] / t.Args[3];
        int groups = FilterGradientPlan.Groups(count, t.Length);
        var sums = new float[t.Length];
        for (int group = 0; group < groups; group++)
        {
            sums.AsSpan().Clear();
            for (int n = (int)((long)count * group / groups); n < (int)((long)count * (group + 1) / groups); n++)
            for (int f = 0; f < filters[0]; f++)
            for (int k = 0; k < taken; k++)
            for (int p = 0; p < filters[2]; p++)
            for (int q = 0; q < filters[3]; q++)
            {
                int weight = ((f * taken + k) * filters[2] + p) * filters[3] + q;
                float sum = sums[weight];
                for (int i = 0; i < y[2]; i++)
                for (int j = 0; j < y[3]; j++)
                {
                    int down = i * stride + p * dilation - padding, right = j * stride + q * dilation - padding;
                    float pixel = down >= 0 && down < height && right >= 0 && right < width ? images[((n * channels + f / made * taken + k) * height + down) * width + right] : 0;
                    sum = MathF.FusedMultiplyAdd(back[((n * y[1] + f) * y[2] + i) * y[3] + j], pixel, sum);
                }
                sums[weight] = sum;
            }
            if (group == 0)
                sums.CopyTo(result);
            else
                System.Numerics.Tensors.TensorPrimitives.Add(result, sums, result);
        }
    }
}

/// <summary>MaxPool and MaxPoolBack, one square after another.</summary>
internal static class PlainPools
{
    public static void Compute(Tensor t, ReadOnlySpan<float> images, ReadOnlySpan<float> largest, ReadOnlySpan<float> gradient, Span<float> result)
    {
        int size = t.Args[0];
        int[] x = t.Inputs[0].Sizes;
        int lines = x[2] / size, across = x[3] / size;
        for (int map = 0; map < x[0] * x[1]; map++)
        for (int i = 0; i < lines; i++)
        for (int j = 0; j < across; j++)
        {
            int square = (map * lines + i) * across + j, start = (map * x[2] + i * size) * x[3] + j * size;
            if (t.Op == Op.MaxPool)
            {
                float most = float.NegativeInfinity;
                for (int p = 0; p < size; p++)
                for (int q = 0; q < size; q++)
                    most = MathF.Max(most, images[start + p * x[3] + q]);
                result[square] = most;
                continue;
            }

            // "Not below", so that a square with NaN gives its gradient to all.
            float count = 0;
            for (int p = 0; p < size; p++)
            for (int q = 0; q < size; q++)
                count += images[start + p * x[3] + q] < largest[square] ? 0 : 1;
            float share = 1 / count * gradient[square];
            for (int p = 0; p < size; p++)
            for (int q = 0; q < size; q++)
                result[start + p * x[3] + q] = images[start + p * x[3] + q] < largest[square] ? 0 : share;
        }
    }
}
