namespace HPD.ML.NeuralNetworks;

using HPD.ML.Core;

/// <summary>
/// The average and the spread of each number of a label. A network learns numbers near 1 much better than prices, so
/// it works in label minus average, divided by spread.
/// </summary>
internal sealed record Scaling(float[] Mean, float[] Spread)
{
    /// <summary>For a training loop of your own: nothing changes.</summary>
    public static Scaling None(int outputs) => new(new float[outputs], [.. Enumerable.Repeat(1f, outputs)]);

    public bool IsNone => Mean.All(m => m == 0) && Spread.All(s => s == 1);

    /// <param name="labels">What was found of each number of the labels.</param>
    public static Scaling Of(IReadOnlyList<NumberSummary> labels)
    {
        var scaling = None(labels.Count);
        for (int i = 0; i < labels.Count; i++)
        {
            scaling.Mean[i] = (float)labels[i].Mean;
            float spread = (float)Math.Sqrt(labels[i].Variance);
            // The average of equal numbers may be a little off, which is not a spread.
            if (spread > 0 && (float)labels[i].Min != (float)labels[i].Max)
                scaling.Spread[i] = spread;
        }
        return scaling;
    }

    public Tensor ToLabel(Tensor scaled) => scaled * Row(Spread) + Row(Mean);

    public Tensor FromLabel(Tensor label) => (label - Row(Mean)) / Row(Spread);

    private static Tensor Row(float[] numbers) => Tensor.Constant(numbers, 1, numbers.Length);
}
