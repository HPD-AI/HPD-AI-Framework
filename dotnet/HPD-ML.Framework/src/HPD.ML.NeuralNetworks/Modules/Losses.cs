namespace HPD.ML.NeuralNetworks;

/// <summary>The ordinary losses. Each is one number, the average over the rows.</summary>
public static class Losses
{
    /// <summary>For yes/no: the target is 1 or 0, and above 0 the prediction means yes.</summary>
    public static Tensor YesNo(Tensor predicted, Tensor target)
    {
        Check(predicted, target, "Reshape the target, for example with Reshape(target, -1, 1)");
        return Tensor.Mean(Tensor.Softplus(predicted) - predicted * target);
    }

    /// <summary>For classes: the target is 1 for the right one and 0 for the others.</summary>
    public static Tensor Classes(Tensor predicted, Tensor target)
    {
        Check(predicted, target, "Give a 1 in the place of the right class and 0 for the others, not the number of the class");
        return -Tensor.Sum(target * Tensor.LogSoftmax(predicted)) * (1f / predicted.Shape[0]);
    }

    /// <summary>For amounts: the squared error.</summary>
    public static Tensor Amount(Tensor predicted, Tensor target)
    {
        Check(predicted, target, "Reshape the target, for example with Reshape(target, -1, 1)");
        return Tensor.Mean((predicted - target) * (predicted - target));
    }

    // Otherwise [4, 1] and [4] would be compared as 4 times 4 numbers.
    private static void Check(Tensor predicted, Tensor target, string advice)
    {
        if (!predicted.Sizes.SequenceEqual(target.Sizes))
            throw new ArgumentException($"The prediction is {predicted}, but the target {target}. They must have the same shape. {advice}.");
    }
}
