namespace HPD.ML.NeuralNetworks;

/// <summary>One epoch of your own training loop, from <see cref="TrainingData.Epochs"/>.</summary>
public sealed class Epoch
{
    private readonly TrainingData _data;
    private int _passes;

    internal Epoch(TrainingData data, int number, int ordinal) => (_data, Number, Ordinal) = (data, number, ordinal);

    /// <summary>Counted from 0. A run that goes on from a checkpoint does not start at 0.</summary>
    public int Number { get; }

    /// <summary>Counted over all calls of Epochs, for the random numbers.</summary>
    internal int Ordinal { get; }

    /// <summary>
    /// All rows to train on once, in a random order. The order comes from the seed, the epoch and how many times this
    /// was asked in the epoch. The last batch may be smaller.
    /// </summary>
    public IEnumerable<Batch> Batches(int size) => Batches(size, reuse: false);

    /// <param name="size">How many rows in a batch.</param>
    /// <param name="reuse">Whether a batch may use the arrays of an earlier one. Not for the loops of others, who may keep it.</param>
    /// <param name="skip">How many batches were done before a checkpoint.</param>
    internal IEnumerable<Batch> Batches(int size, bool reuse, int skip = 0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        _data.NeedCurrent(this);
        return _data.Shuffled(Ordinal, _passes++, size, reuse, skip);
    }

    /// <summary>Tells everyone who follows the progress how it goes.</summary>
    /// <param name="loss">The training loss.</param>
    /// <param name="validationLoss">The loss on the validation data, if there is any.</param>
    public void Report(double loss, double? validationLoss = null)
    {
        _data.NeedCurrent(this);
        _data.Report(Number, loss, validationLoss);
    }

    /// <summary>
    /// Call it after every epoch with the validation loss. It remembers the best weights, and the fit ends with them.
    /// If you continue with <c>from:</c>, call it in epoch 0 before training too, so that the old weights may stay the
    /// best. If <see cref="NetworkOptions.EarlyStoppingRounds"/> is 0, it does nothing.
    /// </summary>
    /// <returns>True when it is time to stop, because the loss has not improved for that many calls.</returns>
    /// <exception cref="InvalidOperationException">There is no validation data, or the loss is not a number.</exception>
    public bool KeepBest(double loss)
    {
        _data.NeedCurrent(this);
        return _data.KeepBest(loss);
    }
}
