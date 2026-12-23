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

    public static Scaling Of(IReadOnlyList<float[]> labels)
    {
        var scaling = None(labels[0].Length);
        for (int i = 0; i < scaling.Mean.Length; i++)
        {
            double mean = labels.Average(l => (double)l[i]);
            scaling.Mean[i] = (float)mean;
            float spread = (float)Math.Sqrt(labels.Average(l => (l[i] - mean) * (l[i] - mean)));
            // The average of equal numbers may be a little off, which is not a spread.
            if (spread > 0 && labels.Any(l => l[i] != labels[0][i]))
                scaling.Spread[i] = spread;
        }
        return scaling;
    }

    public Tensor ToLabel(Tensor scaled) => scaled * Row(Spread) + Row(Mean);

    public Tensor FromLabel(Tensor label) => (label - Row(Mean)) / Row(Spread);

    private static Tensor Row(float[] numbers) => Tensor.Constant(numbers, 1, numbers.Length);
}
