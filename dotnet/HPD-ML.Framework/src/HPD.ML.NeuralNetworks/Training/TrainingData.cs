namespace HPD.ML.NeuralNetworks;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using System.Diagnostics;

/// <summary>The rows of a fit, for your own training loop.</summary>
/// <remarks>
/// Every batch, Report and KeepBest first checks whether the fit was cancelled. Every update of a step of your own counts
/// for the progress reports, and after 10 updates in a row that were not applied, the run stops.
/// </remarks>
public sealed class TrainingData
{
    private static readonly AsyncLocal<TrainingData?> Ambient = new();

    private readonly NetworkRows _rows;
    private readonly NetworkRows? _validation;
    private ReadPosition? _place; // where the last batch of the training rows left its pass
    private readonly int _patience;
    private readonly int _seed;
    private readonly Action<ProgressEvent> _report;
    private readonly Action _throwIfCancelled;
    private readonly (string Name, Stored Stored)[] _numbers;
    private readonly Dictionary<Stored, string> _names = [];

    // What the optimizers remember about the weights, and what a checkpoint held that none has asked for yet.
    private readonly Dictionary<string, (Optimizer Optimizer, Optimizer.Memory Memory)> _memory = [];
    private readonly Dictionary<string, (string Optimizer, List<Saved> Saved)> _remembered = [];
    private CheckpointRun? _checkpoints;
    private Epoch? _current;
    private int _epochs; // how many calls of Epochs gave, for the random numbers
    private bool _asked;

    private double _bestLoss = double.PositiveInfinity;
    private int _roundsWithoutBetter;
    private (Stored Stored, float[] Data)[] _best = [];

    // How the updates went. The counts and the recent loss are in checkpoints.
    private long _steps;
    private int _skippedInARow, _skipped;
    private (double Mean, double Variance, long Count) _level;
    private readonly int _reportEvery;
    private readonly Stopwatch _sinceReport = Stopwatch.StartNew();
    private long _handedOut; // rows to train on, since the last report

    internal TrainingData(
        NetworkRows rows, NetworkRows? validation, Module network, int patience, int seed,
        Action<ProgressEvent> report, Action throwIfCancelled, int reportEvery)
    {
        _reportEvery = reportEvery;
        _rows = rows;
        _validation = validation;
        _numbers = [.. network.Numbers()];
        foreach (var (name, stored) in _numbers)
            _names.TryAdd(stored, name);
        _patience = patience;
        _seed = seed;
        _report = report;
        _throwIfCancelled = throwIfCancelled;
    }

    /// <summary>How many rows there are to train on.</summary>
    public int Rows => _rows.Count;

    /// <summary>Whether the fit was given validation data.</summary>
    public bool HasValidation => _validation is not null;

    /// <summary>
    /// The epochs to train. Loop over it with <c>foreach</c>. With <see cref="NetworkOptions.Checkpoints"/>, it starts
    /// where the checkpoint was, checkpoints are written between two epochs, and your loop may only change weights
    /// inside it.
    /// </summary>
    /// <param name="count">How many epochs there are in all, also those from before a checkpoint.</param>
    public IEnumerable<Epoch> Epochs(int count)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(count, 1);
        if (_checkpoints is not null && _asked)
            throw new InvalidOperationException(
                "With Checkpoints, a training loop may call data.Epochs only once, because a checkpoint remembers one place in one " +
                "loop. Put the phases into one loop and choose by epoch.Number.");
        _asked = true;
        if (_checkpoints is not null)
            CheckEpochs(count);
        return Loop(count);
    }

    /// <summary>All validation rows once, in their own order. The last batch may be smaller.</summary>
    /// <exception cref="InvalidOperationException">There is no validation data.</exception>
    public IEnumerable<Batch> Validation(int size) => Validation(size, reuse: false);

    internal IEnumerable<Batch> Validation(int size, bool reuse)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(size, 1);
        var validation = NeedValidation(nameof(Validation));
        return Batches(validation, size, reuse, seed: null, from: null);
    }

    // ── Where the run is ─────────────────────────────

    /// <summary>The fit whose training loop is running, in this thread or one that it started.</summary>
    internal static TrainingData? Running
    {
        get => Ambient.Value;
        set => Ambient.Value = value;
    }

    /// <summary>A new object whenever an epoch starts or ends: steps then count their runs from 0 again.</summary>
    internal object Scope { get; private set; } = new();

    /// <summary>The epoch that steps draw random numbers for: 1 for the first one, and 0 outside epochs.</summary>
    internal int RandomEpoch => _current is null ? 0 : _current.Ordinal + 1;

    /// <summary>The next epoch, or the one that is running.</summary>
    internal int NextEpoch { get; private set; }

    /// <summary>How many batches of it are done, in the ordinary loop, and their loss.</summary>
    internal (int Batches, double Sum, int Rows) Done { get; set; }

    /// <summary>Whether the run has stopped early.</summary>
    internal bool Stopped { get; private set; }

    internal bool Checkpointing => _checkpoints is not null;

    /// <summary>Where the run is, as far as a checkpoint tells places apart.</summary>
    internal (int, int, bool) Place => (NextEpoch, Done.Batches, Stopped);

    internal Epoch Begin(int number)
    {
        _current = new(this, number, _epochs++);
        Scope = new();
        return _current;
    }

    /// <summary>The epoch is over: the next one is next, and nothing of it is done.</summary>
    internal void End(bool stop)
    {
        NextEpoch = _current!.Number + 1;
        Done = default;
        Stopped = stop;
        _current = null;
        Scope = new();
    }

    /// <summary>Ends an epoch that a loop left without asking for the next one.</summary>
    internal void Leave()
    {
        if (_current is not null)
            End(stop: true);
    }

    internal void SaveIfDue() => _checkpoints?.SaveIfDue();

    /// <summary>How many updates there have been, those that were not applied too.</summary>
    internal long Steps => _steps;

    // ── Watching ─────────────────────────────

    /// <summary>A step with an update has run.</summary>
    /// <param name="notFinite">Whether a gradient of it was not finite.</param>
    /// <param name="due">Whether it was to change the weights, and did not only add up gradients.</param>
    /// <param name="skipped">Whether it was to, and did not.</param>
    /// <param name="squares">The sum of the squares of the gradients of the update.</param>
    internal void Observe(bool notFinite, bool due, bool skipped, float loss, float squares, float rate)
    {
        if (!notFinite && float.IsFinite(loss))
            Follow(loss);
        if (!due)
            return;

        _steps++;
        if (skipped)
        {
            _skippedInARow++;
            _skipped++;
            Tell("SkippedStep", _skipped);
            if (_skippedInARow >= Step.MostSkippedInARow)
                throw Step.StoppedFor($" at step {_steps}" + (_current is null ? "" : $", in epoch {_current.Number + 1}"));
        }
        else
            _skippedInARow = 0;

        if (_reportEvery == 0 || _steps % _reportEvery != 0)
            return;
        Tell("StepLoss", loss);
        Tell("GradientSize", Math.Sqrt(squares));
        if (!float.IsNaN(rate))
            Tell("Rate", rate);
        if (_handedOut > 0)
            Tell("RowsPerSecond", _handedOut / _sinceReport.Elapsed.TotalSeconds);
        _handedOut = 0;
        _sinceReport.Restart();
    }

    /// <summary>Tells of a loss far above the recent ones, and counts it to them.</summary>
    private void Follow(float loss)
    {
        var (mean, variance, count) = _level;
        double above = loss - mean;
        // Far above both what the losses have scattered by, and the size of the loss itself.
        if (count >= 20 && above > 5 * Math.Sqrt(variance) && above > Math.Abs(mean))
            Tell("LossSpike", loss, _steps + 1); // of the update that this batch is for
        double weight = Math.Max(0.05, 1.0 / (count + 1));
        _level = (mean + weight * above, (1 - weight) * (variance + weight * above * above), count + 1);
    }

    private void Tell(string name, double value, long? step = null)
        => _report(new ProgressEvent { Epoch = _current?.Number, Step = step ?? _steps, MetricName = name, MetricValue = value });

    internal void NeedCurrent(Epoch epoch)
    {
        _throwIfCancelled();
        if (epoch != _current)
            throw new InvalidOperationException(
                $"Epoch {epoch.Number} is over. Use an epoch only inside its round of 'foreach (var epoch in data.Epochs(...))', " +
                "and do not collect the epochs in a list first.");
    }

    internal IEnumerable<Batch> Shuffled(int epoch, int pass, int size, bool reuse, int skip)
        // A pass that goes on from a checkpoint starts where the batch before the first one left off.
        => Batches(_rows, size, reuse, unchecked((int)SeededRandom.Draw(_seed, (ulong)epoch, (ulong)pass)), skip > 0 ? _place : null);

    internal bool KeepBest(double loss)
    {
        NeedValidation(nameof(KeepBest));
        if (!double.IsFinite(loss))
            throw new InvalidOperationException(
                "Training broke down: the validation loss is no longer a number. Try a lower Rate.");
        if (_patience == 0)
            return false;

        if (loss < _bestLoss)
        {
            _bestLoss = loss;
            _roundsWithoutBetter = 0;
            _best = [.. _numbers.Where(n => n.Stored.Data is not null).Select(n => (n.Stored, n.Stored.Keep()!))];
            return false;
        }
        return ++_roundsWithoutBetter >= _patience;
    }

    internal void Report(int epoch, double loss, double? validationLoss)
    {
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

    // ── Checkpoints ─────────────────────────────

    /// <summary>From here on, checkpoints are written, and only what they hold may change.</summary>
    internal void Attach(CheckpointRun checkpoints)
    {
        _checkpoints = checkpoints;
        foreach (var (_, stored) in _numbers)
            stored.Run = this;
    }

    internal void Detach()
    {
        foreach (var (_, stored) in _numbers)
            if (stored.Run == this)
                stored.Run = null;
    }

    // In a checkpoint, beside what an optimizer remembers of a weight: which weights it added up together with it.
    private const string Together = "hpd:together";

    /// <summary>An optimizer starts to remember something about a weight of the network.</summary>
    /// <returns>
    /// The weights whose gradients it was adding up together with those of this one, when the checkpoint was written.
    /// </returns>
    internal IEnumerable<Weight> Adopt(Weight weight, Optimizer.Memory memory, Optimizer by)
    {
        if (!_names.TryGetValue(weight, out var name))
            return [];
        string optimizer = by.DescriptionOf(weight);
        float? together = null;
        if (_memory.TryGetValue(name, out var other) && other.Memory != memory)
            throw new InvalidOperationException(
                $"Two optimizers change '{name}'. With Checkpoints, each weight must have one optimizer, or it could not be told " +
                "which numbers belong to which.");
        if (_remembered.TryGetValue(name, out var saved))
        {
            if (saved.Optimizer != optimizer)
                throw new InvalidOperationException(
                    $"The checkpoint is from another run: '{name}' was changed by {saved.Optimizer}, and now by {optimizer}. " +
                    "Change that back to go on, or delete the folder of the checkpoints to train from the start.");
            _remembered.Remove(name);
            foreach (var one in saved.Saved)
                if (one.Name == Together)
                    together = one.Data[0];
                else
                    memory.Restore(one.Name, one.Shape, one.Data);
        }
        _memory[name] = (by, memory);
        return together is null ? [] :
        [
            .. _numbers
                .Where(n => _remembered.TryGetValue(n.Name, out var other)
                            && other.Saved.Any(s => s.Name == Together && s.Data[0] == together))
                .Select(n => (Weight)n.Stored)
        ];
    }

    /// <summary>Called before a step that changes something: throws if a checkpoint would not hold it.</summary>
    internal void CheckChanged(Stored[] changed)
    {
        if (_current is null)
            throw new InvalidOperationException(
                "With Checkpoints, a training loop may change weights only inside 'foreach (var epoch in data.Epochs(...))', because " +
                "a run that goes on from a checkpoint would do anything before or after it a second time.");
        foreach (var stored in changed)
            if (!stored.IsMemory && stored.Run != this)
                throw new InvalidOperationException(
                    $"With Checkpoints, a training loop may change only the network it was given and what optimizers remember, but " +
                    $"this step changes other numbers of {stored.Leaf}. They would not be saved. Make them part of the network, or " +
                    "leave out Checkpoints.");
    }

    /// <summary>Everything that changes during the run.</summary>
    internal void Write(BinaryWriter writer)
    {
        writer.Write(NextEpoch);
        writer.Write(Done.Batches);
        writer.Write(Done.Sum);
        writer.Write(Done.Rows);
        writer.Write(Done.Batches > 0 ? _place!.Value.ToString() : "");
        writer.Write(Stopped);
        writer.Write(_steps);
        writer.Write(_skippedInARow);
        writer.Write(_skipped);
        writer.Write(_level.Mean);
        writer.Write(_level.Variance);
        writer.Write(_level.Count);

        writer.Write(_numbers.Length);
        foreach (var (name, stored) in _numbers)
            new Saved(name, stored.Data is null ? [] : stored.Leaf!.Sizes, stored.Data ?? []).Write(writer);

        writer.Write(_bestLoss);
        writer.Write(_roundsWithoutBetter);
        writer.Write(_best.Length);
        foreach (var (stored, data) in _best)
            new Saved(_names[stored], stored.Leaf!.Sizes, data).Write(writer);

        // One number for each optimizer, and others for those of the checkpoint that no optimizer has asked for yet.
        var groups = new Dictionary<object, int>();
        Saved InGroup(object of)
        {
            if (!groups.TryGetValue(of, out int group))
                groups[of] = group = groups.Count;
            return new(Together, [1], [group]);
        }

        var memory = _memory.OrderBy(m => m.Key, StringComparer.Ordinal)
            .Select(m =>
            {
                var saved = m.Value.Memory.Save();
                if (m.Value.Memory.AddsUpBatches)
                    saved.Add(InGroup(m.Value.Optimizer));
                return new Remembered(m.Key, m.Value.Optimizer.DescriptionOf(m.Value.Memory.Weight), saved);
            })
            .Concat(_remembered.OrderBy(r => r.Key, StringComparer.Ordinal).Select(r => new Remembered(
                r.Key, r.Value.Optimizer,
                [.. r.Value.Saved.Select(s => s.Name == Together ? InGroup(("saved", s.Data[0])) : s)])))
            .OrderBy(m => m.Weight, StringComparer.Ordinal).ToList();
        writer.Write(memory.Count);
        foreach (var one in memory)
            one.Write(writer);
    }

    /// <summary>Takes what <see cref="Write"/> wrote, for a network with the same weights.</summary>
    internal void Read(BinaryReader reader)
    {
        NextEpoch = reader.ReadInt32();
        Done = (reader.ReadInt32(), reader.ReadDouble(), reader.ReadInt32());
        _place = reader.ReadString() is { Length: > 0 } place ? ReadPosition.Parse(place) : null;
        Stopped = reader.ReadBoolean();
        _steps = reader.ReadInt64();
        _skippedInARow = reader.ReadInt32();
        _skipped = reader.ReadInt32();
        _level = (reader.ReadDouble(), reader.ReadDouble(), reader.ReadInt64());
        _epochs = NextEpoch; // with checkpoints there is one loop, so the two counts are the same

        var byName = _numbers.ToDictionary(n => n.Name, n => n.Stored);
        for (int i = reader.ReadInt32(); i > 0; i--)
        {
            var saved = Saved.Read(reader);
            if (saved.Data.Length > 0)
                byName[saved.Name].Load(saved.Name, saved.Shape, saved.Data);
        }

        _bestLoss = reader.ReadDouble();
        _roundsWithoutBetter = reader.ReadInt32();
        _best = new (Stored, float[])[reader.ReadInt32()];
        for (int i = 0; i < _best.Length; i++)
        {
            var saved = Saved.Read(reader);
            _best[i] = (byName[saved.Name], saved.Data);
        }

        for (int i = reader.ReadInt32(); i > 0; i--)
        {
            var one = Remembered.Read(reader);
            _remembered[one.Weight] = (one.Optimizer, one.Saved);
        }
    }

    /// <summary>The numbers that the fit would end with if it stopped here.</summary>
    internal IEnumerable<(string Name, int[] Shape, float[] Data)> Result()
    {
        var best = _best.ToDictionary(b => b.Stored, b => b.Data);
        foreach (var (name, stored) in _numbers)
            if (stored.Data is { } data)
                yield return (name, stored.Leaf!.Sizes, [.. best.GetValueOrDefault(stored, data)]);
    }

    // ── Inside ─────────────────────────────

    private IEnumerable<Epoch> Loop(int count)
    {
        for (int number = _checkpoints is null ? 0 : NextEpoch; number < count && !(_checkpoints is not null && Stopped); number++)
        {
            _throwIfCancelled();
            var epoch = Begin(number);
            bool left = true;
            try
            {
                yield return epoch;
                left = false;
            }
            finally
            {
                if (_current == epoch)
                    End(stop: left);
            }
            SaveIfDue();
        }
    }

    /// <summary>Fewer epochs than a checkpoint has trained cannot be given back.</summary>
    internal void CheckEpochs(int count)
    {
        int started = Done.Batches > 0 ? NextEpoch + 1 : NextEpoch;
        if (count < started)
            throw new InvalidOperationException(
                $"The checkpoint is from a run that has trained {started} epochs, but now there are only {count}. Ask for at least " +
                $"{started}, or delete the folder of the checkpoints to train again.");
    }

    private IEnumerable<Batch> Batches(NetworkRows rows, int size, bool reuse, int? seed, ReadPosition? from)
    {
        var pass = seed is { } random ? rows.Shuffled(random, size, from) : rows.Stored(size);
        try
        {
            while (true)
            {
                _throwIfCancelled();
                if (rows.Next(pass) is not { } placed)
                    break;
                var batch = rows.Batch(placed, reuse);
                if (rows == _rows)
                {
                    _handedOut += placed.Count;
                    _place = pass.Position;
                }
                yield return batch;
            }
        }
        finally
        {
            pass.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        _throwIfCancelled();
    }

    private NetworkRows NeedValidation(string what)
        => _validation ?? throw new InvalidOperationException(
            $"{what} needs validation data, and this fit has none. Give it to Fit, or ask HasValidation first.");
}
