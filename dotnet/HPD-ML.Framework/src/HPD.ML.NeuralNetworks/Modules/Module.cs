namespace HPD.ML.NeuralNetworks;

using System.ComponentModel;

/// <summary>
/// A network, or a layer of one. Write it as a partial class: the build then finds its layers and can save it.
/// </summary>
/// <remarks>
/// Its settings are the parameters after the class name. A model is predicted many rows at a time, so what Forward
/// gives for a row should come from that row only.
/// </remarks>
public abstract class Module
{
    /// <summary>True while a training step is recorded. The library decides it.</summary>
    protected static bool Training => Recording.Current?.Training ?? false;

    /// <summary>What it computes from one input. Rows come first in every shape.</summary>
    public virtual Tensor Forward(Tensor x)
        => throw new NotSupportedException(
            $"{GetType().Name} has no Forward for one input. Override Forward(Tensor x), or call the one it has.");

    /// <summary>What it computes from several columns, by name.</summary>
    public virtual Tensor Forward(Columns columns) => Forward(columns.Only);

    /// <summary>
    /// Override to train on something else. The target always has the shape of the prediction. If this gives null, as
    /// it does unless overridden, the loss is the one that suits the label: yes/no, classes or amounts. Amounts are in
    /// the units of the label, such as euros, in both.
    /// </summary>
    protected virtual Tensor? Loss(Tensor predicted, Tensor target) => null;

    /// <summary>One training step, which gives the loss. Override to change what happens to the gradients.</summary>
    /// <remarks>
    /// Get the loss from trainer.LossOf. For amounts, Forward gives scaled numbers, in which 0 is the average label, and
    /// the target is in the units of the label, so the two cannot be compared directly.
    /// </remarks>
    protected virtual Tensor TrainStep(Columns x, Tensor target, Trainer trainer)
    {
        var loss = trainer.LossOf(this, Forward(x), target);
        trainer.Update(Gradients.Of(loss));
        return loss;
    }

    /// <summary>Written by the build: names the layers and the numbers of this module.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public virtual void Describe(ModuleParts parts)
        => throw new NotSupportedException(
            $"{GetType().Name} was not prepared by the build. Mark it partial, and reference the HPD-ML-NeuralNetworks package from its project.");

    /// <summary>Written by the build: saves the settings of this module.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public virtual void WriteOptions(BinaryWriter writer) { }

    internal Tensor? CallLoss(Tensor predicted, Tensor target) => Loss(predicted, target);

    internal Tensor CallTrainStep(Columns x, Tensor target, Trainer trainer) => TrainStep(x, target, trainer);

    /// <summary>Every weight and state with its name. One that two layers share is here twice.</summary>
    internal IReadOnlyList<(string Name, Stored Stored)> Numbers()
    {
        var parts = new ModuleParts();
        Describe(parts);
        return parts.Found;
    }

    /// <summary>The settings as they are saved.</summary>
    internal byte[] Options()
    {
        var options = new MemoryStream();
        using (var writer = new BinaryWriter(options))
            WriteOptions(writer);
        return options.ToArray();
    }
}
