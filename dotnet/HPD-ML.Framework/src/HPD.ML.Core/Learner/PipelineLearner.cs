namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Fits an ordered list of learners and transforms as one learner. Created by <c>|</c>.
/// <see cref="PipelineExtensions"/> documents the rules.
/// </summary>
internal sealed class PipelineLearner : IContinuableLearner, IHasGroups
{
    private readonly object[] _steps; // each an ILearner or an ITransform, at least one a learner, none a pipeline
    private readonly int _lastLearner;
    private readonly ProgressSubject _progress = new();

    private PipelineLearner(object[] steps)
    {
        _steps = steps;
        _lastLearner = Array.FindLastIndex(steps, s => s is ILearner);
    }

    public static PipelineLearner Join(object first, object next) => new(StepsOf(first, next));

    /// <summary>The single steps of two operands of <c>|</c>, each itself a step or several steps.</summary>
    public static object[] StepsOf(object? first, object? next)
    {
        object[] before = [.. Steps(first, 1)];
        return [.. before, .. Steps(next, before.Length + 1)];

        static IEnumerable<object> Steps(object? step, int position) => step switch
        {
            null => throw new ArgumentNullException(nameof(step), $"Pipeline step {position} is null."),
            PipelineLearner pipeline => pipeline._steps,
            ComposedTransform composed => composed.Transforms.SelectMany(t => Steps(t, position)),
            _ => [step]
        };
    }

    public IObservable<ProgressEvent> Progress => _progress;

    public bool CanContinue => _steps[_lastLearner] is IContinuableLearner { CanContinue: true };

    /// <summary>
    /// The groups of every learner, by the names their columns have in the data that goes into the pipeline, which
    /// is the data that is split.
    /// </summary>
    public IReadOnlyList<string> GroupColumns
        => [.. _steps.SelectMany((step, i) => step is IHasGroups learner
            ? learner.GroupColumns.Select(column => NameInInput(column, i))
            : []).Distinct()];

    /// <summary>Follows a column of a step back through the renames and copies before it.</summary>
    private string NameInInput(string column, int step)
    {
        for (int i = step - 1; i >= 0; i--)
            column = _steps[i] switch
            {
                ColumnRenameTransform rename => rename.Renames.FirstOrDefault(r => r.Value == column).Key ?? column,
                ColumnCopyTransform copy when copy.DestinationName == column => copy.SourceName,
                _ => column
            };
        return column;
    }

    public DataSchema GetOutputSchema(DataSchema inputSchema) => CheckSteps(inputSchema, "input data");

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        IModel model;
        // What the steps between gave, which is in memory until the fit is over.
        var kept = new List<CachedTable>();
        try
        {
            model = FitSteps(input, kept, ct);
        }
        catch (Exception error)
        {
            _progress.OnError(error);
            throw;
        }
        finally
        {
            kept.ForEach(table => table.Dispose());
        }
        _progress.OnCompleted();
        return model;
    }

    private Model FitSteps(LearnerInput input, List<CachedTable> kept, CancellationToken ct)
    {
        var old = input.InitialModel is null ? null : FittedSteps(input.InitialModel);
        CheckSteps(input.TrainData.Schema, "training data");
        if (input.ValidationData is not null)
            CheckSteps(input.ValidationData.Schema, "validation data");

        var train = input.TrainData;
        var validation = input.ValidationData;
        var transforms = new List<ITransform>(_steps.Length);
        var parameters = new List<ILearnedParameters>();

        for (int i = 0; i < _steps.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            // Again, because a learner's exact output columns can depend on the data (feature selection).
            CheckStep(_steps[i], train.Schema, "training data", i + 1);

            if (_steps[i] is not ILearner learner)
            {
                transforms.Add((ITransform)_steps[i]);
            }
            else if (old is not null && i < _lastLearner)
            {
                // Continued training reuses what the earlier learners gave.
                CheckStep(old[i].Transform, train.Schema, "training data", i + 1);
                transforms.Add(old[i].Transform);
                parameters.Add(old[i].Parameters!);
            }
            else
            {
                // The caller's own data is passed on as it is; the output of earlier steps is kept once read,
                // so that these steps do not run again for every pass and for every later step.
                var trainRows = i == 0 ? null : new CachedTable(train, ct);
                var validationRows = i == 0 || validation is null ? null : new CachedTable(validation, ct);
                if (trainRows is not null)
                    kept.Add(trainRows);
                if (validationRows is not null)
                    kept.Add(validationRows);
                var stepInput = new LearnerInput(
                    trainRows ?? train, validationRows ?? validation,
                    old is null ? null : new Model(old[i].Transform, old[i].Parameters!, train.Schema), input.Environment);

                IModel fitted;
                using (learner.Progress.Subscribe(new Forwarder(_progress)))
                    fitted = learner.Fit(stepInput, ct);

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

        ct.ThrowIfCancellationRequested();
        return new Model(
            new ComposedTransform([.. transforms]), new PipelineParameters(parameters), input.TrainData.Schema,
            ReadInTrainingOnly(transforms));
    }

    /// <summary>
    /// What each step became in a model fitted earlier by the same steps. A transform step has no parameters.
    /// </summary>
    /// <summary>Columns that a learner reads and the transform it gave does not, such as the label.</summary>
    private HashSet<string> ReadInTrainingOnly(List<ITransform> fitted)
    {
        var columns = new HashSet<string>();
        for (int i = 0; i < _steps.Length; i++)
            if (_steps[i] is ILearner and IRequiresColumns learner)
                columns.UnionWith(learner.RequiredColumns.Select(c => c.Name)
                    .Except((fitted[i] as IRequiresColumns)?.RequiredColumns.Select(c => c.Name) ?? []));
        return columns;
    }

    private (ITransform Transform, ILearnedParameters? Parameters)[] FittedSteps(IModel model)
    {
        if (model is not { Transform: ComposedTransform { Transforms: var transforms }, Parameters: PipelineParameters { Learners: var learned } })
            throw new NotSupportedException(
                "A pipeline can only continue from a model of the same pipeline, but this model has " +
                $"{model.Transform.GetType().Name} and {model.Parameters.GetType().Name}. " +
                "Pass a model that these steps gave, or fit without one.");

        static InvalidOperationException Different(string difference) => new(
            $"The model to continue from does not come from the same steps as this pipeline: {difference}. " +
            "Use the steps that the model was fitted with, or fit without it.");

        if (transforms.Count != _steps.Length)
            throw Different($"the pipeline has {_steps.Length} steps, but the model has {transforms.Count}");

        for (int i = 0; i < _steps.Length; i++)
            if (FindDifference(_steps[i], transforms[i]) is { } difference)
                throw Different($"step {i + 1} {difference}");

        int learners = _steps.Count(s => s is ILearner);
        if (learned.Count != learners)
            throw Different($"the pipeline has {learners} learners, but the model has the parameters of {learned.Count}");

        int next = 0;
        return [.. _steps.Select((step, i) => (transforms[i], step is ILearner ? learned[next++] : null))];
    }

    /// <summary>How a fitted transform shows that it does not come from a step, or null. What a learner gives cannot be known.</summary>
    private static string? FindDifference(object step, ITransform fitted)
    {
        if (step is ITransform && step.GetType() != fitted.GetType())
            return $"is {NameOf(step)}, but {NameOf(fitted)} in the model";
        if (step is not IRequiresColumns current || fitted is not IRequiresColumns former)
            return null;

        var reads = current.RequiredColumns.Select(c => c.Name).ToHashSet();
        var read = former.RequiredColumns.Select(c => c.Name).ToHashSet();
        // A learner may read more than its transform, such as the label.
        return (step is ILearner ? read.IsSubsetOf(reads) : read.SetEquals(reads)) ? null
            : $"({NameOf(step)}) reads {string.Join(", ", reads)}, but {string.Join(", ", read)} in the model";
    }

    private static string NameOf(object step) => step.GetType().Name.Split('`')[0];

    /// <summary>Returns the schema after the steps, or throws an error that names the first step that cannot work.</summary>
    private DataSchema CheckSteps(DataSchema schema, string data)
    {
        for (int i = 0; i < _steps.Length; i++)
            schema = CheckStep(_steps[i], schema, data, i + 1);
        return schema;
    }

    private static DataSchema CheckStep(object step, DataSchema schema, string data, int position)
    {
        string Failure(string problem)
            => $"Pipeline step {position} ({NameOf(step)}) cannot use the {data}: {problem}";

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
