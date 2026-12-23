namespace HPD.ML.NeuralNetworks;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Trains a network. Created by <c>ILearner.NeuralNetwork(...)</c>, which documents it.</summary>
internal sealed class NeuralNetworkLearner : ILearner, IRequiresColumns
{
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

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [.. _features.Select(f => new ColumnRequirement(f)), new(_label)];

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        foreach (string feature in _features)
            Feature.CheckType(inputSchema, feature);
        var (answer, outputs) = Signature.Of(inputSchema, _label, _classes);
        return Signature.OutputSchema(inputSchema, answer, outputs);
    }

    public IModel Fit(LearnerInput input) => FitAndReport(input, CancellationToken.None);

    public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default)
        => Task.Run(() => FitAndReport(input, ct), ct);

    private IModel FitAndReport(LearnerInput input, CancellationToken ct)
    {
        IModel model;
        try
        {
            model = Fit(input, ct);
        }
        catch (Exception error)
        {
            _progress.OnError(error);
            throw;
        }
        _progress.OnCompleted();
        return model;
    }

    private Model Fit(LearnerInput input, CancellationToken ct)
    {
        if (_options.EarlyStoppingRounds > 0 && input.ValidationData is null)
            throw new InvalidOperationException(
                $"EarlyStoppingRounds is {_options.EarlyStoppingRounds}, but there is no validation data to decide when to stop. " +
                "Give some to Fit, or leave EarlyStoppingRounds out.");

        void ThrowIfCancelled()
        {
            ct.ThrowIfCancellationRequested();
            input.Environment?.CancellationToken.ThrowIfCancellationRequested();
        }

        ThrowIfCancelled();
        var signature = SignatureOf(input.TrainData);
        var network = _create() ?? throw new InvalidOperationException("The function that creates the network gave null. Write () => new MyNetwork().");
        if (network.Numbers().Any(n => n.Stored.Data is not null))
            throw new InvalidOperationException(
                $"The network was already trained. Create a new one for every fit: () => new {network.GetType().Name}(...). " +
                "To go on from an earlier model, use Fit(data, from: model).");
        signature.Settle(network);

        var rows = new RowTable(input.TrainData, _label, signature, "training", checkSize: _train is null, ThrowIfCancelled);
        var validation = input.ValidationData is { } data
            ? new RowTable(data, _label, signature, "validation", checkSize: false, ThrowIfCancelled)
            : null;

        int seed = _options.Seed ?? input.Environment?.Seed ?? Random.Shared.Next();
        var random = new Random(seed);
        foreach (var stored in network.Numbers().Select(n => n.Stored).Where(s => s.Leaf is not null))
            stored.Initialize(random);
        if (signature.Scaling is not null && _train is null)
            signature.Scaling = Scaling.Of(rows.Targets);
        if (input.InitialModel is not null)
            InitialNetwork.CopyTo(network, signature, input.InitialModel);
        if (_train is not null && signature.Scaling is { IsNone: false })
            throw new InvalidOperationException(
                "The model given as 'from:' was trained by the ordinary loop, which scales amounts, but your own loop gets them " +
                "unscaled. Continue it without 'train:', or fit without 'from:'.");

        var training = new TrainingData(
            rows, validation, network, _options.EarlyStoppingRounds ?? UsualEarlyStoppingRounds, seed, _progress.OnNext, ThrowIfCancelled);
        if (_train is not null)
            _train(network, training);
        else
            Train(network, training, signature, seed, continued: input.InitialModel is not null);
        ThrowIfCancelled();
        training.RestoreBest();

        foreach (var (name, stored) in network.Numbers())
            if (stored.Data is { } numbers && !numbers.All(float.IsFinite))
                throw new InvalidOperationException(
                    $"Training broke down: '{name}' holds numbers that are not finite. Try a lower LearningRate, or Clip the gradients.");

        var transform = new NetworkTransform(network, signature);
        return new Model(transform, transform.Parameters);
    }

    private Signature SignatureOf(IDataHandle data)
    {
        var (answer, outputs) = Signature.Of(data.Schema, _label, _classes);
        foreach (string feature in _features)
            Feature.CheckType(data.Schema, feature);

        using var cursor = data.GetCursor(_features);
        return cursor.MoveNext()
            ? new([.. _features.Select(f => Feature.From(data.Schema, f, cursor.Current))], answer, outputs)
            : throw RowTable.NoRows("training");
    }

    /// <summary>The ordinary loop. It uses nothing that your own loop could not.</summary>
    private void Train(Module network, TrainingData data, Signature signature, int seed, bool continued)
    {
        var trainer = new Trainer(signature, CreateOptimizer());
        var learn = new Step(
            x =>
            {
                var loss = network.CallTrainStep(signature.Columns(x), trainer.TargetOf(x[^1]), trainer);
                return Recording.Current!.ChangesWeights
                    ? [loss]
                    : throw new InvalidOperationException(
                        $"The TrainStep of {network.GetType().Name} changes no weight. Call trainer.Update(Gradients.Of(loss)) in it.");
            },
            seed: seed);
        var check = new Step(
            x => [trainer.LossOf(network, network.Forward(signature.Columns(x)), trainer.TargetOf(x[^1]))], training: false, seed: seed);

        // The average over the rows: a smaller last batch counts for less.
        double Run(Step step, IEnumerable<Batch> batches)
        {
            double sum = 0;
            int rows = 0;
            foreach (var batch in batches)
            {
                sum += (double)step.Run([.. _features.Select(f => batch[f]), batch.Target])[0] * batch.Rows;
                rows += batch.Rows;
            }
            return sum / rows;
        }

        // The model that training goes on from may stay the best one.
        if (continued && data.HasValidation && _options.EarlyStoppingRounds != 0)
            data.KeepBest(Run(check, data.Validation(_options.BatchSize, reuse: true)));

        for (int epoch = 0; epoch < _options.Epochs; epoch++)
        {
            double loss = Run(learn, data.Batches(_options.BatchSize, reuse: true));
            if (!double.IsFinite(loss))
                throw new InvalidOperationException(
                    $"Training broke down in epoch {epoch + 1}: the loss is no longer a number. Try a lower LearningRate.");

            double? validationLoss = data.HasValidation ? Run(check, data.Validation(_options.BatchSize, reuse: true)) : null;
            data.Report(epoch, loss, validationLoss);
            if (validationLoss is { } measured && data.KeepBest(measured))
                break;
        }
    }

    private Optimizer CreateOptimizer()
        => _options.Optimizer is not { } create
            ? new Adam(_options.LearningRate)
            : create() ?? throw new InvalidOperationException(
                "The Optimizer function in the options gave null. Write () => new MyOptimizer(), or leave it out for Adam.");
}
