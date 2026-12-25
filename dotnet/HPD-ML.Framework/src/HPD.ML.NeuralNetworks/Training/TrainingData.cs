namespace HPD.ML.NeuralNetworks;

using HPD.ML.Abstractions;

/// <summary>The rows of a fit, for your own training loop.</summary>
/// <remarks>Every batch, Report and KeepBest first checks whether the fit was cancelled.</remarks>
public sealed class TrainingData
{
    private readonly RowTable _rows;
    private readonly RowTable? _validation;
    private readonly Module _network;
    private readonly int _patience;
    private readonly Random _random;
    private readonly Action<ProgressEvent> _report;
    private readonly Action _throwIfCancelled;

    private double _bestLoss = double.PositiveInfinity;
    private int _roundsWithoutBetter;
    private (Stored Stored, float[] Data)[] _best = [];

    internal TrainingData(
        RowTable rows, RowTable? validation, Module network, int patience, int seed,
        Action<ProgressEvent> report, Action throwIfCancelled)
    {
        _rows = rows;
        _validation = validation;
        _network = network;
        _patience = patience;
        _random = new(seed);
        _report = report;
        _throwIfCancelled = throwIfCancelled;
    }

    /// <summary>How many rows there are to train on.</summary>
    public int Rows => _rows.Count;

    /// <summary>Whether the fit was given validation data.</summary>
    public bool HasValidation => _validation is not null;

    /// <summary>All rows to train on once, in a new random order each time. The last batch may be smaller.</summary>
    public IEnumerable<Batch> Batches(int size) => Batches(size, reuse: false);

    /// <summary>All validation rows once, in their own order. The last batch may be smaller.</summary>
    /// <exception cref="InvalidOperationException">There is no validation data.</exception>
    public IEnumerable<Batch> Validation(int size) => Validation(size, reuse: false);

    /// <param name="size">How many rows in a batch.</param>
    /// <param name="reuse">Whether a batch may use the arrays of an earlier one. Not for the loops of others, who may keep it.</param>
    internal IEnumerable<Batch> Batches(int size, bool reuse)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        int[] order = [.. Enumerable.Range(0, _rows.Count)];
        _random.Shuffle(order);
        return Batches(_rows, order, size, reuse);
    }

    internal IEnumerable<Batch> Validation(int size, bool reuse)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        var validation = NeedValidation(nameof(Validation));
        return Batches(validation, [.. Enumerable.Range(0, validation.Count)], size, reuse);
    }

    /// <summary>
    /// Call it after every epoch with the validation loss. It remembers the best weights, and the fit ends with them.
    /// Call it before the first epoch too if you continue with <c>from:</c>, so that the old weights may stay the best.
    /// If <see cref="NetworkOptions.EarlyStoppingRounds"/> is 0, it does nothing.
    /// </summary>
    /// <returns>True when it is time to stop, because the loss has not improved for that many calls.</returns>
    /// <exception cref="InvalidOperationException">There is no validation data, or the loss is not a number.</exception>
    public bool KeepBest(double loss)
    {
        _throwIfCancelled();
        NeedValidation(nameof(KeepBest));
        if (!double.IsFinite(loss))
            throw new InvalidOperationException(
                "Training broke down: the validation loss is no longer a number. Try a lower LearningRate.");
        if (_patience == 0)
            return false;

        if (loss < _bestLoss)
        {
            _bestLoss = loss;
            _roundsWithoutBetter = 0;
            _best = [.. _network.Numbers().Where(n => n.Stored.Data is not null).Select(n => (n.Stored, n.Stored.Keep()!))];
            return false;
        }
        return ++_roundsWithoutBetter >= _patience;
    }

    /// <summary>Tells everyone who follows the progress how it goes.</summary>
    /// <param name="epoch">Counted from 0.</param>
    /// <param name="loss">The training loss.</param>
    /// <param name="validationLoss">The loss on the validation data, if there is any.</param>
    public void Report(int epoch, double loss, double? validationLoss = null)
    {
        _throwIfCancelled();
        _report(new ProgressEvent { Epoch = epoch, MetricName = "Loss", MetricValue = loss });
        if (validationLoss is not null)
            _report(new ProgressEvent { Epoch = epoch, MetricName = "ValidationLoss", MetricValue = validationLoss });
    }

    /// <summary>Goes back to the best weights, if KeepBest remembered any.</summary>
    internal void RestoreBest()
    {
        foreach (var (stored, data) in _best)
            stored.Restore(data);
    }

    private IEnumerable<Batch> Batches(RowTable rows, int[] order, int size, bool reuse)
    {
        for (int at = 0; at < order.Length; at += size)
        {
            _throwIfCancelled();
            yield return rows.Batch(new(order, at, Math.Min(size, order.Length - at)), reuse);
        }
        _throwIfCancelled();
    }

    private RowTable NeedValidation(string what)
        => _validation ?? throw new InvalidOperationException(
            $"{what} needs validation data, and this fit has none. Give it to Fit, or ask HasValidation first.");
}
