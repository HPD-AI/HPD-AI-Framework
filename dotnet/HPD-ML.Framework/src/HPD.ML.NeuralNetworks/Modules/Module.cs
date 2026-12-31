namespace HPD.ML.NeuralNetworks;

using System.ComponentModel;

/// <summary>
/// A network, or a layer of one. Write it as a partial class: the build then finds its layers and can save it.
/// </summary>
/// <remarks>
/// What it computes is written in Compute, and it is called through Forward. Its settings are the parameters after the
/// class name. A model is predicted many rows at a time, so what it gives for a row should come from that row only.
/// </remarks>
public abstract class Module
{
    /// <summary>True while a training step is recorded. The library decides it.</summary>
    protected static bool Training => Recording.Current?.Training ?? false;

    /// <summary>
    /// Calls the layer: runs <see cref="Compute(Tensor)"/> as one call of this module, so that the library knows which
    /// module, and which call of it, made each value. It cannot be overridden: override Compute.
    /// </summary>
    public Tensor Forward(Tensor x)
    {
        using (ScopeExit.Enter(this))
            return Compute(x);
    }

    /// <summary>Calls the network with several columns, by name: runs <see cref="Compute(Columns)"/> as one call of this module.</summary>
    public Tensor Forward(Columns columns)
    {
        using (ScopeExit.Enter(this))
            return Compute(columns);
    }

    /// <summary>
    /// What it computes from one input. Rows come first in every shape. Call it through <see cref="Forward(Tensor)"/>.
    /// </summary>
    /// <remarks>
    /// A layer with other inputs declares a Compute with them, such as <c>private Tensor Compute(Tensor x, Tensor mask)</c>,
    /// and the build writes the Forward that calls it.
    /// </remarks>
    protected virtual Tensor Compute(Tensor x)
        => throw new NotSupportedException(
            $"{GetType().Name} has no Compute for one input. Override Compute(Tensor x), or call the Forward it has.");

    /// <summary>What it computes from several columns, by name. Call it through <see cref="Forward(Columns)"/>.</summary>
    protected virtual Tensor Compute(Columns columns) => Compute(columns.Only);

    /// <summary>
    /// Override to train on something else. The target has the shape of the prediction, except for classes: there it is
    /// the number of the right class of each row, [rows] for a prediction of [rows, classes], which is what
    /// <see cref="Losses.Classes"/> takes. If this gives null, as it does unless overridden, the loss is the one that suits
    /// the label: yes/no, classes or amounts. Amounts are in the units of the label, such as euros, in both.
    /// </summary>
    protected virtual Tensor? Loss(Tensor predicted, Tensor target) => null;

    /// <summary>One training step, which gives the loss. Override to change what happens to the gradients.</summary>
    /// <remarks>
    /// For amounts, both what Forward gives and the target are scaled numbers, in which 0 is the average label.
    /// trainer.LossOf turns them into the units of the label for a Loss of your own.
    /// </remarks>
    protected virtual Tensor TrainStep(Columns x, Tensor target, Trainer trainer)
    {
        var loss = trainer.LossOf(this, Forward(x), target);
        trainer.Update(Gradients.Of(loss));
        return loss;
    }

    /// <summary>
    /// Override to name ways in which this layer's weights can be split among devices, which a <see cref="Placement"/>
    /// then asks for by <see cref="Shard"/>, and to say which weights are added to which. Any weight can also be split
    /// by an axis, without this.
    /// </summary>
    protected virtual void Splits(SplitRules splits) { }

    internal SplitRules SplitRules()
    {
        var rules = new SplitRules();
        Splits(rules);
        return rules;
    }

    /// <summary>Written by the build: names the layers and the numbers of this module.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public virtual void Describe(ModuleParts parts)
        => throw new NotSupportedException(
            $"{GetType().Name} was not prepared by the build. Mark it partial, and reference the HPD-ML-NeuralNetworks package from its project.");

    /// <summary>Written by the build: saves the settings of this module.</summary>
    [EditorBrowsable(EditorBrowsableState.Never)]
    public virtual void WriteOptions(BinaryWriter writer) { }

    /// <summary>
    /// Changes the matrices of a trained network to <see cref="WeightFormat.Int8"/> or <see cref="WeightFormat.Int4"/>
    /// and drops their floats, so that it takes about a quarter or a sixth of the memory and predicts. It cannot be trained
    /// any more. Save keeps it small. Scales, biases and other numbers that are not matrices stay in floats.
    /// </summary>
    /// <remarks>
    /// The built-in engine multiplies with such a matrix as it is, rounding what it is multiplied with to 8 bits, and gives
    /// the same bits on every processor. What reads it in another way, and other engines, first make floats of it, which
    /// takes the time and the memory that floats take.
    /// </remarks>
    /// <param name="format">Int8 or Int4.</param>
    public void Shrink(WeightFormat format)
    {
        if (format is not (WeightFormat.Int8 or WeightFormat.Int4))
            throw new ArgumentException($"A network is shrunk to Int8 or Int4, not to {format}.", nameof(format));
        var weights = Numbers().Select(n => n.Stored).OfType<Weight>().Distinct().ToArray();
        if (!weights.Any(w => w.HasNumbers))
            throw new InvalidOperationException(
                $"This {GetType().Name} has no numbers to shrink yet. Train or load it first.");
        // Rounding what is already rounded again would lose more than rounding the floats does.
        if (weights.FirstOrDefault(w => w.Small is not null && w.SmallType(w.Leaf!.Sizes, format) is { } type
                && type != w.Leaf.Type) is { } other)
            throw new InvalidOperationException(
                $"This {GetType().Name} is already in {other.Leaf!.Type}. Load it in floats again, and shrink that.");
        foreach (var weight in weights)
            weight.Shrink(format);
        FreeMemory();
    }

    // The floats that were dropped are most of what the program holds, and nothing else would give them back soon.
    internal static void FreeMemory() => GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);

    internal Tensor? CallLoss(Tensor predicted, Tensor target) => Loss(predicted, target);

    internal Tensor CallTrainStep(Columns x, Tensor target, Trainer trainer)
    {
        // A training step may call one layer of the network by itself, which is still named as its weights are.
        if (Recording.Current is { } recording)
            recording.Network = this;
        return TrainStep(x, target, trainer);
    }

    /// <summary>Every weight and state with its name. One that two layers share is here twice.</summary>
    internal IReadOnlyList<(string Name, Stored Stored)> Numbers()
    {
        var parts = new ModuleParts();
        Describe(parts);
        return parts.Found;
    }

    /// <summary>The name of a layer inside this module, as its weights are saved under it, or null if it has none such.</summary>
    internal string? NameOf(Module layer)
    {
        var parts = new ModuleParts();
        Describe(parts);
        return parts.Layers.FirstOrDefault(p => p.Layer == layer).Name;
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
