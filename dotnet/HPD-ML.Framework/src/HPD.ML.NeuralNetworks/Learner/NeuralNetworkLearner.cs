namespace HPD.ML.NeuralNetworks;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

/// <summary>Trains a network. Created by <c>ILearner.NeuralNetwork(...)</c>, which documents it.</summary>
internal sealed class NeuralNetworkLearner : IContinuableLearner, IFoldAware, IRequiresColumns
{
    string? IFoldAware.ClassColumn(DataSchema inputSchema)
        => Signature.Of(inputSchema, _label, _classes).Answer is Answer.YesNo or Answer.Class ? _label : null;

    /// <summary>A fold neither reads nor writes the checkpoints of the fit on all rows.</summary>
    ILearner IFoldAware.ForFold() => _options.Checkpoints is null
        ? this
        : new NeuralNetworkLearner(_label, _create, _classes, _options with { Checkpoints = null }, _features, _train);

    private const int UsualEarlyStoppingRounds = 10;

    private readonly string _label;
    private readonly Func<Module> _create;
    private readonly int? _classes;
    private readonly NetworkOptions _options;
    private readonly string[] _features;
    private readonly Action<Module, TrainingData>? _train;
    private readonly ProgressSubject _progress = new();

    public NeuralNetworkLearner(
        string label, Func<Module> create, int? classes, NetworkOptions options, string[] features,
        Action<Module, TrainingData>? train = null)
    {
        ArgumentNullException.ThrowIfNull(label);
        ArgumentNullException.ThrowIfNull(create, "network");
        options.Check();
        if (classes < 2)
            throw new ArgumentException($"classes is {classes}, but there must be at least two. Leave it out for yes/no or an amount.");
        if (features.Distinct().Count() < features.Length)
            throw new ArgumentException($"The features name a column twice: {string.Join(", ", features)}. Name each one once.");

        _label = label;
        _create = create;
        _classes = classes;
        _options = options;
        _features = features;
        _train = train;
    }

    public IObservable<ProgressEvent> Progress => _progress;

    // Also with a loop of the caller's own: it is given the labels. Folds run one at a time (the default), because the
    // caller's network, loop and optimizer run inside the fit and may share state, and one fit uses all cores or the device.
    public bool LearnsFromLabels => true;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [.. _features.Select(f => new ColumnRequirement(f)), new(_label)];

    public DataSchema GetOutputSchema(DataSchema inputSchema)
    {
        foreach (string feature in _features)
            Feature.CheckType(inputSchema, feature);
        var (answer, outputs) = Signature.Of(inputSchema, _label, _classes);
        return Signature.OutputSchema(inputSchema, answer, outputs);
    }

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        IModel model;
        try
        {
            model = Train(input, ct);
        }
        catch (Exception error)
        {
            _progress.OnError(error);
            throw;
        }
        _progress.OnCompleted();
        return model;
    }

    private Model Train(LearnerInput input, CancellationToken ct)
    {
        if (_options.EarlyStoppingRounds > 0 && input.ValidationData is null)
            throw new InvalidOperationException(
                $"EarlyStoppingRounds is {_options.EarlyStoppingRounds}, but there is no validation data to decide when to stop. " +
                "Give some to Fit, or leave EarlyStoppingRounds out.");

        ct.ThrowIfCancellationRequested();
        var signature = SignatureOf(input.TrainData, ct);
        var network = _create() ?? throw new InvalidOperationException("The function that creates the network gave null. Write () => new MyNetwork().");
        if (network.Numbers().Any(n => n.Stored.HasNumbers))
            throw new InvalidOperationException(
                $"The network was already trained. Create a new one for every fit: () => new {network.GetType().Name}(...). " +
                "To go on from an earlier model, use Fit(data, from: model).");
        signature.Settle(network);
        // Made and checked before a row is read.
        var placement = _options.Placement?.Of(network);
        if (_train is not null && (placement is not null || _options.OnPlacement is not null))
            throw new InvalidOperationException(
                "With your own training loop, Placement and OnPlacement of the options would do nothing: give them to your steps, " +
                "as new Step(..., placement: yours.Of(network)), and ask a step for its Report.");
        // Rules that do not fit the network are refused before a row is read.
        if (_train is null)
            _options.Optimizer?.Invoke()?.Of(network);

        bool fingerprint = _options.Checkpoints is not null;
        using var rows = new NetworkRows(input.TrainData, _label, signature, "training", checkSize: _train is null, fingerprint, ct);
        using var validation = input.ValidationData is { } data
            ? new NetworkRows(data, _label, signature, "validation", checkSize: false, fingerprint, ct)
            : null;

        // Opened before anything is trained, so that two fits never share it.
        using var folder = _options.Checkpoints is { } wanted ? new CheckpointFolder(wanted.Folder) : null;
        var checkpoint = folder?.Read();

        // A run without a seed goes on with the one it started with.
        int seed = _options.Seed ?? input.Environment?.Seed ?? CheckpointRun.SeedOf(checkpoint) ?? Random.Shared.Next();
        if (signature.Scaling is not null && _train is null)
            signature.Scaling = rows.LabelScaling;
        if (input.InitialModel is not null)
            InitialNetwork.CopyTo(network, signature, input.InitialModel);
        if (_train is not null && signature.Scaling is { IsNone: false })
            throw new InvalidOperationException(
                "The model given as 'from:' was trained by the ordinary loop, which scales amounts, but your own loop gets them " +
                "unscaled. Continue it without 'train:', or fit without 'from:'.");

        var training = new TrainingData(
            rows, validation, network, _options.EarlyStoppingRounds ?? UsualEarlyStoppingRounds, seed, _progress.OnNext, ct.ThrowIfCancellationRequested,
            _options.ReportEverySteps);
        CheckpointRun? checkpoints = null;
        var outer = TrainingData.Running;
        try
        {
            if (folder is not null)
            {
                var run = Describe(network, signature, input.InitialModel is not null, rows, validation);
                checkpoints = new(
                    folder, _options.Checkpoints!.EveryMinutes, run, seed, () => training.Place, training.Write, training.Read,
                    () => Saved(training, signature, input.TrainData.Schema, training.NextEpoch));
                training.Attach(checkpoints);
                if (checkpoint is not null)
                    checkpoints.Load(checkpoint);
            }

            // Only what nothing was loaded into: from the model given as 'from:' or from the checkpoint.
            int loose = 0;
            Start.Give(
                network.Numbers().Select(n => n.Stored).Distinct().Where(s => s.Leaf is not null && !s.HasNumbers), seed,
                [network], ref loose);

            TrainingData.Running = training;
            if (_train is not null)
                _train(network, training);
            else
                Train(network, training, signature, placement, seed, continued: input.InitialModel is not null && checkpoint is null);
            ct.ThrowIfCancellationRequested();
            training.Leave();
            // Before the best weights come back, so that a run with more epochs can go on from here.
            checkpoints?.Save();
        }
        finally
        {
            TrainingData.Running = outer;
            training.Detach();
        }
        training.RestoreBest();

        foreach (var (name, stored) in network.Numbers())
            if (stored.Data is { } numbers && !numbers.All(float.IsFinite))
                throw new InvalidOperationException(
                    $"Training broke down: '{name}' holds numbers that are not finite. Try a lower Rate, or Clip the gradients.");

        var transform = new NetworkTransform(network, signature);
        return new Model(transform, transform.Parameters, input.TrainData.Schema);
    }

    /// <summary>What a checkpoint must have been made with to be gone on from. The seed is checked apart.</summary>
    private (string What, string Value)[] Describe(
        Module network, Signature signature, bool continued, NetworkRows rows, NetworkRows? validation)
    {
        List<(string, string)> run =
        [
            ("the network", network.GetType().FullName!),
            ("the settings of the network", Convert.ToHexString(network.Options())),
            ("its weights", string.Join(", ", network.Numbers().Select(n => $"{n.Name} {n.Stored.Leaf?.ToString() ?? "unused"}"))),
            ("the features", string.Join(", ", signature.Features.Select(f => $"{f.Name} {(f.IsWords ? "words" : Tensor.Describe(f.Shape))}"))),
            ("the label", $"{_label}: {signature.Answer}, {signature.Outputs}"),
            ("the training loop", _train is null ? "the ordinary one" : "your own"),
            ("EarlyStoppingRounds", $"{_options.EarlyStoppingRounds ?? UsualEarlyStoppingRounds}")
        ];
        // Your own loop decides these itself.
        if (_train is null)
        {
            run.Add(("BatchSize", $"{_options.BatchSize}"));
            run.Add(("BatchParts", $"{_options.BatchParts}"));
            run.Add(("Precision", $"{_options.Precision}"));
            run.Add(("ClipTotal", _options.ClipTotal is { } limit ? FormattableString.Invariant($"{limit:R}") : "none"));
            run.Add(("Rate", $"{_options.Rate}"));
            // With the number of steps, if the rate falls over them: then more epochs are another run.
            run.Add(("the Optimizer", CreateOptimizer(network, rows.Count).Description));
        }
        // The network has the numbers of that model now, and nothing has trained it yet.
        run.Add(("the model given as 'from:'", continued ? Hash(network, signature) : "none"));
        run.Add(("the training rows", rows.Values!));
        run.Add(("the validation rows", validation?.Values ?? "none"));
        // The steps that gave the rows, and what decides their shuffled order.
        run.Add(("the data or its pipeline", rows.Layout));
        return [.. run];

        static string Hash(Module network, Signature signature)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            foreach (float[] numbers in network.Numbers().Select(n => n.Stored.Data).OfType<float[]>()
                .Concat(signature.Scaling is { } scaling ? [scaling.Mean, scaling.Spread] : []))
                hash.AppendData(MemoryMarshal.AsBytes(numbers.AsSpan()));
            return Convert.ToHexString(hash.GetHashAndReset());
        }
    }

    /// <summary>Tells of a checkpoint, with the model that the fit would end with if it stopped there.</summary>
    private void Saved(TrainingData training, Signature signature, DataSchema trainedOn, int epoch)
    {
        var copy = _create();
        var numbers = copy.Numbers().ToDictionary(n => n.Name, n => n.Stored);
        foreach (var (name, shape, data) in training.Result())
            numbers[name].Load(name, shape, data);
        var transform = new NetworkTransform(copy, signature);
        _progress.OnNext(new ProgressEvent { Epoch = epoch, Step = training.Steps, Checkpoint = new Model(transform, transform.Parameters, trainedOn) });
    }

    private Signature SignatureOf(IDataHandle data, CancellationToken ct)
    {
        var (answer, outputs) = Signature.Of(data.Schema, _label, _classes);
        foreach (string feature in _features)
            Feature.CheckType(data.Schema, feature);

        // Only where the schema does not say how long a list is.
        string[] unsized = [.. _features.Where(f => Feature.NeedsFirstRow(data.Schema, f))];
        using var first = unsized.Length == 0 ? null
            : data.Batches(new() { Columns = unsized, Limit = 1 }, ct).FirstOrDefault() ?? throw NetworkRows.NoRows("training");
        return new([.. _features.Select(f => Feature.From(data.Schema, f, first))], answer, outputs);
    }

    /// <summary>The ordinary loop. It uses nothing that your own loop could not.</summary>
    private void Train(
        Module network, TrainingData data, Signature signature, PlacementMap? placement, int seed, bool continued)
    {
        var trainer = new Trainer(signature, CreateOptimizer(network, data.Rows), _options.ClipTotal);
        bool inParts = _options.BatchParts > 1;
        var learn = new Step(
            x =>
            {
                // With parts, the last input says whether this batch is the last of its update.
                var columns = inParts ? x[..^1] : x;
                var target = columns[^1];
                trainer.Part = (inParts ? x[^1] : null, target.Sizes[0]);
                trainer.Updated = false;
                var loss = network.CallTrainStep(signature.Columns(columns), trainer.TargetOf(target), trainer);
                if (!Recording.Current!.ChangesWeights)
                    throw new InvalidOperationException(
                        $"The TrainStep of {network.GetType().Name} changes no weight. Call trainer.Update(Gradients.Of(loss)) in it.");
                if (!trainer.Updated && (inParts || _options.ClipTotal is not null))
                    throw new InvalidOperationException(
                        $"BatchParts and ClipTotal work through trainer.Update, which the TrainStep of {network.GetType().Name} does " +
                        "not call. Call it, or leave them out.");
                return [loss];
            },
            seed: seed, precision: _options.Precision, placement: placement, repeatable: _options.Repeatable)
            { Planned = _options.OnPlacement };
        Values addUp = 0f, use = 1f;
        var check = new Step(
            x => [trainer.LossOf(network, network.Forward(signature.Columns(x)), trainer.TargetOf(x[^1]))], training: false, seed: seed, placement: placement,
            repeatable: _options.Repeatable);

        // The average over the rows: a smaller last batch counts for less.
        (double Loss, int Rows) Run(Step step, IEnumerable<Batch> batches, (int Batches, double Sum, int Rows) done = default)
        {
            var (count, sum, rows) = done;
            foreach (var batch in batches)
            {
                Values[] inputs = [.. _features.Select(f => batch[f]), batch.Target];
                if (step == learn && inParts)
                {
                    bool last = (count + 1) % _options.BatchParts == 0 || count + 1 == BatchesOf(data.Rows);
                    inputs = [.. inputs, last ? use : addUp];
                }
                double loss = step.Run(inputs)[0];
                // The loss of a batch that was left out says nothing about the network.
                if (!step.LastNotFinite)
                {
                    sum += loss * batch.Rows;
                    rows += batch.Rows;
                }
                if (step == learn)
                {
                    data.Done = (++count, sum, rows);
                    data.SaveIfDue();
                }
            }
            return (sum / rows, rows);
        }

        // The model that training goes on from may stay the best one.
        if (continued && data.HasValidation && _options.EarlyStoppingRounds != 0)
            data.KeepBest(Run(check, data.Validation(_options.BatchSize, reuse: true)).Loss);

        if (data.Checkpointing)
            data.CheckEpochs(_options.Epochs);
        for (int number = data.NextEpoch; number < _options.Epochs && !data.Stopped; number++)
        {
            var epoch = data.Begin(number);
            var done = data.Done;
            learn.Resume(data, done.Batches);
            var (loss, counted) = Run(learn, epoch.Batches(_options.BatchSize, reuse: true, skip: done.Batches), done);
            // With every batch left out there is no loss to judge: after 10 updates like that, the run stops.
            if (counted > 0 && !double.IsFinite(loss))
                throw new InvalidOperationException(
                    $"Training broke down in epoch {number + 1}: the loss is no longer a number. Try a lower Rate.");

            double? validationLoss = data.HasValidation ? Run(check, data.Validation(_options.BatchSize, reuse: true)).Loss : null;
            epoch.Report(loss, validationLoss);
            data.End(stop: validationLoss is { } measured && epoch.KeepBest(measured));
            data.SaveIfDue();
        }
    }

    private int BatchesOf(int rows) => (int)(((long)rows + _options.BatchSize - 1) / _options.BatchSize);

    private Optimizer CreateOptimizer(Module network, int rows)
    {
        var optimizer = _options.Optimizer is not { } create
            ? new Adam(_options.Rate)
            : create() ?? throw new InvalidOperationException(
                "The Optimizer function in the options gave null. Write () => new MyOptimizer(), or leave it out for Adam.");
        optimizer = optimizer.Of(network);
        optimizer.Plan((long)_options.Epochs * ((BatchesOf(rows) + _options.BatchParts - 1) / _options.BatchParts));
        return optimizer;
    }
}
