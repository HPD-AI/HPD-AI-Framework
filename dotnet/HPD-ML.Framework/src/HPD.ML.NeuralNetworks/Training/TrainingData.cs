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
    public IEnumerable<Batch> Batches(int size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        int[] order = [.. Enumerable.Range(0, _rows.Count)];
        _random.Shuffle(order);
        return Batches(_rows, order, size);
    }

    /// <summary>All validation rows once, in their own order. The last batch may be smaller.</summary>
    /// <exception cref="InvalidOperationException">There is no validation data.</exception>
    public IEnumerable<Batch> Validation(int size)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        var validation = NeedValidation(nameof(Validation));
        return Batches(validation, [.. Enumerable.Range(0, validation.Count)], size);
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
            // Arrays of numbers are never changed, only replaced, so there is nothing to copy.
            _best = [.. _network.Numbers().Where(n => n.Stored.Data is not null).Select(n => (n.Stored, n.Stored.Data!))];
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
            stored.Data = data;
    }

    private IEnumerable<Batch> Batches(RowTable rows, int[] order, int size)
    {
        foreach (var part in order.Chunk(size))
        {
            _throwIfCancelled();
            yield return rows.Batch(part);
        }
        _throwIfCancelled();
    }

    private RowTable NeedValidation(string what)
        => _validation ?? throw new InvalidOperationException(
            $"{what} needs validation data, and this fit has none. Give it to Fit, or ask HasValidation first.");
}
