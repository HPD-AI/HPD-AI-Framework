namespace HPD.ML.NeuralNetworks;

/// <summary>What the TrainStep of a <see cref="Module"/> works with.</summary>
public sealed class Trainer
{
    private readonly Signature _signature;
    private readonly Optimizer _optimizer;

    internal Trainer(Signature signature, Optimizer optimizer)
    {
        _signature = signature;
        _optimizer = optimizer;
    }

    /// <summary>The network's own loss if it has one, and otherwise the one that suits the label.</summary>
    /// <remarks>
    /// For amounts, a network works in scaled numbers: 0 is the average label, and 1 is one spread above it. This turns
    /// them into the units of the label for a loss of your own. The ordinary loss is in scaled numbers, where 1 is no
    /// better than always guessing the average.
    /// </remarks>
    /// <param name="network">The network that is trained.</param>
    /// <param name="predicted">What its Forward gives.</param>
    /// <param name="target">The labels, as TrainStep gets them.</param>
    public Tensor LossOf(Module network, Tensor predicted, Tensor target)
    {
        if (_signature.Scaling is not { } scaling)
            return network.CallLoss(predicted, target) ?? OrdinaryLoss(predicted, target);

        if (EndOf(predicted) is { } end)
            throw new InvalidOperationException(
                $"The network ends in {end}, which never gives less than 0. For amounts it works around 0, which stands for " +
                "the average label, so it could never predict less than the average. End it with a plain layer such as Dense(1).");
        return network.CallLoss(scaling.ToLabel(predicted), target) ?? Losses.Amount(predicted, scaling.FromLabel(target));
    }

    /// <summary>Changes the weights, with the optimizer from the options.</summary>
    public void Update(Gradients gradients) => _optimizer.Update(gradients);

    private Tensor OrdinaryLoss(Tensor predicted, Tensor target)
    {
        bool yesNo = _signature.Answer == Answer.YesNo;
        if (EndOf(predicted) is { } end && end == (yesNo ? nameof(Tensor.Sigmoid) : nameof(Tensor.Softmax)))
            throw new InvalidOperationException(
                $"The network ends in {end}. Leave it out, it is added for you: end with a plain layer such as Dense({_signature.Outputs}).");
        return yesNo ? Losses.YesNo(predicted, target) : Losses.Classes(predicted, target);
    }

    /// <summary>The last function of a network if it is one that never gives less than 0.</summary>
    private static string? EndOf(Tensor predicted)
    {
        while (predicted is { Op: Op.Reshape, Function: null })
            predicted = predicted.Inputs[0];
        return predicted.Function ?? (predicted.Op is Op.Sigmoid or Op.Exp ? predicted.Op.ToString() : null);
    }
}
