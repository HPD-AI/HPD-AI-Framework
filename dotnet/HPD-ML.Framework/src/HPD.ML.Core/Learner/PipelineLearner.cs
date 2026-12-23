namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Fits an ordered list of learners and transforms as one learner. Created by <c>ILearner.Pipeline(...)</c>,
/// which documents the rules.
/// </summary>
internal sealed class PipelineLearner : ILearner
{
    private readonly object[] _steps; // each an ILearner or an ITransform
    private readonly ProgressSubject _progress = new();

    public PipelineLearner(PipelineSteps steps)
    {
        ArgumentNullException.ThrowIfNull(steps);
        _steps = [.. steps];
        if (_steps.Length == 0)
            throw new ArgumentException("A pipeline needs at least one step.", nameof(steps));
    }

    public IObservable<ProgressEvent> Progress => _progress;

    public ISchema GetOutputSchema(ISchema inputSchema) => CheckSteps(_steps, inputSchema, "input data", "");

    public IModel Fit(LearnerInput input)
        // Nothing is awaited here that has not already completed.
        => FitAndReport(input, async: false, CancellationToken.None).GetAwaiter().GetResult();

    // On the thread pool, because many learners' FitAsync does its work before it returns.
    public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default)
        => Task.Run(() => FitAndReport(input, async: true, ct));

    private async Task<IModel> FitAndReport(LearnerInput input, bool async, CancellationToken ct)
    {
        IModel model;
        try
        {
            model = await FitSteps(input, async, ct).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            _progress.OnError(error);
            throw;
        }
        _progress.OnCompleted();
        return model;
    }

    private async Task<IModel> FitSteps(LearnerInput input, bool async, CancellationToken ct)
    {
        if (input.InitialModel is not null)
            throw new NotSupportedException(
                "A pipeline cannot continue training from an InitialModel, because its steps are fitted again.");

        CheckSteps(_steps, input.TrainData.Schema, "training data", "");
        if (input.ValidationData is not null)
            CheckSteps(_steps, input.ValidationData.Schema, "validation data", "");

        void ThrowIfCancelled()
        {
            ct.ThrowIfCancellationRequested();
            input.Environment?.CancellationToken.ThrowIfCancellationRequested();
        }

        var train = input.TrainData;
        var validation = input.ValidationData;
        var transforms = new List<ITransform>(_steps.Length);
        var parameters = new List<ILearnedParameters>();

        for (int i = 0; i < _steps.Length; i++)
        {
            ThrowIfCancelled();
            // Again, because a learner's exact output columns can depend on the data (feature selection).
            CheckStep(_steps[i], train.Schema, "training data", $"{i + 1}");

            if (_steps[i] is not ILearner learner)
            {
                transforms.Add((ITransform)_steps[i]);
            }
            else
            {
                // The caller's own data is passed on as it is; the output of earlier steps is kept once read,
                // so that these steps do not run again for every pass and for every later step.
                var trainRows = i == 0 ? null : new StepOutput(train, ThrowIfCancelled);
                var validationRows = i == 0 || validation is null ? null : new StepOutput(validation, ThrowIfCancelled);
                var stepInput = new LearnerInput(
                    trainRows ?? train, validationRows ?? validation, Environment: input.Environment);

                IModel fitted;
                using (learner.Progress.Subscribe(new Forwarder(_progress)))
                    fitted = async
                        ? await learner.FitAsync(stepInput, ct).ConfigureAwait(false)
                        : learner.Fit(stepInput);

                train = trainRows?.ReadOrSource ?? train;
                validation = validationRows?.ReadOrSource ?? validation;
                transforms.Add(fitted.Transform);
                parameters.Add(fitted.Parameters);
            }

            if (i < _steps.Length - 1)
            {
                train = transforms[i].Apply(train);
                validation = validation is null ? null : transforms[i].Apply(validation);
            }
        }

        ThrowIfCancelled();
        return new Model(new ComposedTransform([.. transforms]), new PipelineParameters(parameters));
    }

    /// <summary>Returns the schema after the steps, or throws an error that names the first step that cannot work.</summary>
    private static ISchema CheckSteps(IEnumerable<object> steps, ISchema schema, string data, string prefix)
    {
        int position = 0;
        foreach (var step in steps)
            schema = CheckStep(step, schema, data, $"{prefix}{++position}");
        return schema;
    }

    private static ISchema CheckStep(object step, ISchema schema, string data, string position)
    {
        if (step is PipelineLearner pipeline)
            return CheckSteps(pipeline._steps, schema, data, position + ".");
        if (step is ComposedTransform composed)
            return CheckSteps(composed.Transforms, schema, data, position + ".");

        string Failure(string problem)
            => $"Pipeline step {position} ({step.GetType().Name.Split('`')[0]}) cannot use the {data}: {problem}";

        if (step is IRequiresColumns consumer)
            foreach (var requirement in consumer.RequiredColumns)
                if (requirement.FindProblem(schema) is { } problem)
                    throw new InvalidOperationException(Failure(problem));

        try
        {
            return step is ILearner learner
                ? learner.GetOutputSchema(schema)
                : ((ITransform)step).GetOutputSchema(schema);
        }
        catch (Exception error)
        {
            throw new InvalidOperationException(Failure(error.Message), error);
        }
    }

    /// <summary>Passes on a step's events, but not its completion: the pipeline completes once, itself.</summary>
    private sealed class Forwarder(ProgressSubject target) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value) => target.OnNext(value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }
}
