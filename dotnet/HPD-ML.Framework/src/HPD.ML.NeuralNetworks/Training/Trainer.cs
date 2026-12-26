namespace HPD.ML.NeuralNetworks;

/// <summary>What the TrainStep of a <see cref="Module"/> works with.</summary>
public sealed class Trainer
{
    private readonly Signature _signature;
    private readonly Optimizer _optimizer;
    private (Tensor Scaled, Tensor Label)? _target;

    private readonly float? _clipTotal;

    internal Trainer(Signature signature, Optimizer optimizer, float? clipTotal)
    {
        _clipTotal = clipTotal;
        _signature = signature;
        _optimizer = optimizer;
    }

    /// <summary>The labels as the network works with them: scaled for amounts, and otherwise as they are.</summary>
    internal Tensor TargetOf(Tensor label)
    {
        if (_signature.Scaling is not { } scaling)
            return label;
        var scaled = scaling.FromLabel(label);
        _target = (scaled, label);
        return scaled;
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
        // Scaled back and forth, a 0 would no longer be exactly 0, and a loss with a logarithm could fail on it.
        var label = _target is { } known && known.Scaled == target ? known.Label : scaling.ToLabel(target);
        return network.CallLoss(scaling.ToLabel(predicted), label) ?? Losses.Amount(predicted, target);
    }

    /// <summary>For the step that is being recorded: when to change the weights with added up gradients, and its rows.</summary>
    internal (Tensor? Apply, int Rows) Part { get; set; } = (null, 1);

    /// <summary>Whether <see cref="Update"/> was called.</summary>
    internal bool Updated { get; set; }

    /// <summary>
    /// Changes the weights, with the optimizer, ClipTotal and BatchParts from the options.
    /// </summary>
    public void Update(Gradients gradients)
    {
        Updated = true;
        _optimizer.Update(gradients, _clipTotal, Part.Apply, Part.Rows);
    }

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
