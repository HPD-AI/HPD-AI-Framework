namespace HPD.ML.NeuralNetworks;

/// <summary>The ordinary losses. Each is one number, the average over the rows.</summary>
public static class Losses
{
    /// <summary>For yes/no: the target is 1 or 0, and above 0 the prediction means yes.</summary>
    public static Tensor YesNo(Tensor predicted, Tensor target)
        => Tensor.Mean(Tensor.Softplus(predicted) - predicted * target);

    /// <summary>For classes: the target is 1 for the right one and 0 for the others.</summary>
    public static Tensor Classes(Tensor predicted, Tensor target)
        => -Tensor.Sum(target * Tensor.LogSoftmax(predicted)) * (1f / predicted.Shape[0]);

    /// <summary>For amounts: the squared error.</summary>
    public static Tensor Amount(Tensor predicted, Tensor target)
        => Tensor.Mean((predicted - target) * (predicted - target));
}
