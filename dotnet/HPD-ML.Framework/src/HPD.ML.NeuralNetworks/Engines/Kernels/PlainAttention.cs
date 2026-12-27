namespace HPD.ML.NeuralNetworks;

using System.Numerics.Tensors;

/// <summary>
/// Attention one query after another: its scores, its shares and then its row of the result. So the scores of all queries
/// are never held at once, as they are when attention is made of its parts.
/// </summary>
internal static class PlainAttention
{
    /// <summary>The keys with their last two axes exchanged, so that a query meets many of them at once.</summary>
    public static void Turn(Tensor t, ReadOnlySpan<float> keys, ReadOnlySpan<float> before, Span<float> scratch)
    {
        int[] sizes = t.Inputs[1].Sizes;
        int places = sizes[^2], width = sizes[^1], block = places * width;
        // Only those that a query looks at.
        int met = Seen(t, before, t.Sizes[^2] - 1, places);
        for (int start = 0; start < keys.Length; start += block)
        for (int j = 0; j < met; j++)
        for (int d = 0; d < width; d++)
            scratch[start + d * places + j] = keys[start + j * width + d];
    }

    // How many keys the query at this position looks at.
    private static int Seen(Tensor t, ReadOnlySpan<float> before, int position, int places)
        => t.Args[0] == 1 ? (int)Math.Clamp(position + 1 + (before.IsEmpty ? 0f : before[0]), 0, places) : places;

    public static void Compute(
        Tensor t, ReadOnlySpan<float> queries, ReadOnlySpan<float> values, ReadOnlySpan<float> before, Span<float> scratch,
        Span<float> result, int part, int parts)
    {
        int[] keys = t.Inputs[1].Sizes;
        int count = t.Sizes[^2], size = t.Sizes[^1], places = keys[^2], width = keys[^1], rows = t.Length / size;
        float scale = 1 / MathF.Sqrt(width);
        var turned = scratch[..t.Inputs[1].Length];
        var mine = scratch.Slice(turned.Length + part * places * 2, places);

        for (int row = (int)((long)rows * part / parts); row < (int)((long)rows * (part + 1) / parts); row++)
        {
            int batch = row / count, seen = Seen(t, before, row % count, places);
            var scores = mine[..seen];
            scores.Clear();
            for (int d = 0; d < width; d++)
                TensorPrimitives.FusedMultiplyAdd(
                    turned.Slice((batch * width + d) * places, seen), queries[row * width + d], scores, scores);

            float largest = float.NegativeInfinity, total = 0;
            for (int j = 0; j < seen; j++)
                largest = MathF.Max(largest, scores[j] *= scale);
            for (int j = 0; j < seen; j++)
                total += scores[j] = MathF.Exp(scores[j] - largest);

            var into = result.Slice(row * size, size);
            into.Clear();
            for (int j = 0; j < seen; j++)
                TensorPrimitives.FusedMultiplyAdd(values.Slice((batch * places + j) * size, size), scores[j] / total, into, into);
        }
    }
}
