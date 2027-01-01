namespace HPD.ML.NeuralNetworks;

/// <summary>
/// The average and the spread of each number of a label. A network learns numbers near 1 much better than prices, so
/// it works in label minus average, divided by spread.
/// </summary>
internal sealed record Scaling(float[] Mean, float[] Spread)
{
    /// <summary>For a training loop of your own: nothing changes.</summary>
    public static Scaling None(int outputs) => new(new float[outputs], [.. Enumerable.Repeat(1f, outputs)]);

    public bool IsNone => Mean.All(m => m == 0) && Spread.All(s => s == 1);

    /// <param name="labels">One row after another.</param>
    public static Scaling Of(ReadOnlySpan<float> labels, int outputs)
    {
        var scaling = None(outputs);
        int rows = labels.Length / outputs;
        for (int i = 0; i < outputs; i++)
        {
            double sum = 0, squares = 0;
            bool differ = false;
            for (int at = i; at < labels.Length; at += outputs)
                sum += labels[at];
            double mean = sum / rows;
            for (int at = i; at < labels.Length; at += outputs)
            {
                squares += (labels[at] - mean) * (labels[at] - mean);
                differ |= labels[at] != labels[i];
            }
            scaling.Mean[i] = (float)mean;
            float spread = (float)Math.Sqrt(squares / rows);
            // The average of equal numbers may be a little off, which is not a spread.
            if (spread > 0 && differ)
                scaling.Spread[i] = spread;
        }
        return scaling;
    }

    public Tensor ToLabel(Tensor scaled) => scaled * Row(Spread) + Row(Mean);

    public Tensor FromLabel(Tensor label) => (label - Row(Mean)) / Row(Spread);

    private static Tensor Row(float[] numbers) => Tensor.Constant(numbers, 1, numbers.Length);
}
