namespace HPD.ML.NeuralNetworks;

/// <summary>What the TrainStep of a <see cref="Module"/> works with.</summary>
public sealed class Trainer
{
    private readonly Answer _answer;
    private readonly Optimizer _optimizer;

    internal Trainer(Answer answer, Optimizer optimizer)
    {
        _answer = answer;
        _optimizer = optimizer;
    }

    /// <summary>The network's own loss if it has one, and otherwise the one that suits the label.</summary>
    public Tensor LossOf(Module network, Tensor predicted, Tensor target)
        => network.CallLoss(predicted, target) ?? _answer switch
        {
            Answer.YesNo => Losses.YesNo(predicted, target),
            Answer.Class => Losses.Classes(predicted, target),
            _ => Losses.Amount(predicted, target)
        };

    /// <summary>Changes the weights, with the optimizer from the options.</summary>
    public void Update(Gradients gradients) => _optimizer.Update(gradients);
}
