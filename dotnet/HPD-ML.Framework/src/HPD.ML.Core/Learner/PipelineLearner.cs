namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>
/// Fits an ordered list of learners and transforms as one learner. Created by <c>|</c>.
/// <see cref="PipelineExtensions"/> documents the rules.
/// </summary>
internal sealed class PipelineLearner : IContinuableLearner, IFitTransform, IHasGroups
{
    private readonly object[] _steps; // each an ILearner or an ITransform, at least one a learner, none a pipeline
    private readonly int _lastLearner;
    private readonly ProgressSubject _progress;

    private readonly SplitBy? _splitBy; // how the caller splits the rows, for the folds of cross-fitted steps

    private PipelineLearner(object[] steps, SplitBy? splitBy = null, ProgressSubject? progress = null)
    {
        _steps = steps;
        _splitBy = splitBy;
        _progress = progress ?? new();
        _lastLearner = Array.FindLastIndex(steps, s => s is ILearner);
    }

    /// <summary>The same pipeline, with these folds where it cross-fits. It reports to the same observers.</summary>
    public PipelineLearner SplitAlike(SplitBy by) => new(_steps, by, _progress);

    /// <summary>The steps from one to another, both included, as a pipeline that trains beside this one.</summary>
    private PipelineLearner Segment(int first, int last)
        => new([.. _steps[first..(last + 1)].Select(step => step is ILearner learner ? CrossFitting.ForFold(learner) : step)], _splitBy);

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

    public bool LearnsFromLabels => _steps.Any(s => s is ILearner { LearnsFromLabels: true });

    public bool CanContinue => _steps[_lastLearner] is IContinuableLearner { CanContinue: true };

    /// <summary>
    /// The groups of every learner, by the names their columns have in the data that goes into the pipeline, which
    /// is the data that is split.
    /// </summary>
    public IReadOnlyList<string> GroupColumns
        => [.. _steps.SelectMany((step, i) => step is IHasGroups learner
            ? learner.GroupColumns.Select(column => NameInInput(column, i))
            : []).Distinct()];

    /// <summary>The groups of the learners from a step on, by the names their columns have at that step.</summary>
    private IReadOnlyList<string> GroupsAt(int first)
        => [.. _steps.SelectMany((step, i) => step is IHasGroups learner
            ? learner.GroupColumns.Select(column => NameInInput(column, i, Math.Min(first, i)))
            : []).Distinct()];

    /// <summary>Follows a column of a step back through the renames and copies before it.</summary>
    private string NameInInput(string column, int step, int first = 0)
    {
        for (int i = step - 1; i >= first; i--)
            column = _steps[i] switch
            {
                ColumnRenameTransform rename => rename.Renames.FirstOrDefault(r => r.Value == column).Key ?? column,
                ColumnCopyTransform copy when copy.DestinationName == column => copy.SourceName,
                _ => column
            };
        return column;
    }

    public DataSchema GetOutputSchema(DataSchema inputSchema) => CheckSteps(inputSchema, "input data");

    public IModel Fit(LearnerInput input, CancellationToken ct = default) => Fit(input, output: false, ct).Model;

    /// <summary>The training rows go through each step's own training output, where it has one.</summary>
    public FitTransformResult FitTransform(LearnerInput input, CancellationToken ct = default)
        => Fit(input, output: true, ct);

    private FitTransformResult Fit(LearnerInput input, bool output, CancellationToken ct)
    {
        FitTransformResult result;
        try
        {
            result = FitSteps(input, output, ct);
        }
        catch (Exception error)
        {
            _progress.OnError(error);
            throw;
        }
        _progress.OnCompleted();
        return result;
    }

    /// <param name="output">Whether the training rows' output after all steps is wanted.</param>
    private FitTransformResult FitSteps(LearnerInput input, bool output, CancellationToken ct)
    {
        var old = input.InitialModel is null ? null : FittedSteps(input.InitialModel);
        CheckSteps(input.TrainData.Schema, "training data");
        if (input.ValidationData is not null)
            CheckSteps(input.ValidationData.Schema, "validation data");

        var train = input.TrainData;
        var validation = input.ValidationData;
        // The first step that chose something by the labels for all training rows at once, and what went into it.
        int chose = -1;
        IDataHandle? beforeChoice = null, checkBeforeChoice = null;
        var transforms = new List<ITransform>(_steps.Length);
        var parameters = new List<ILearnedParameters>();
        using var kept = new KeptPlans(ct);

        for (int i = 0; i < _steps.Length; i++)
        {
            ct.ThrowIfCancellationRequested();
            // Again, because a learner's exact output columns can depend on the data (feature selection).
            CheckStep(_steps[i], train.Schema, "training data", i + 1);
            IDataHandle? trainOutput = null;

            if (_steps[i] is not ILearner step)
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
                var trainRows = i == 0 ? null : kept.Of(train);
                var validationRows = i == 0 || validation is null ? null : kept.Of(validation);
                var learner = CrossFitting.Unwrap(step);
                if (chose < 0 && i < _lastLearner && CrossFitting.ChoosesForAllRows(step))
                    (chose, beforeChoice, checkBeforeChoice) = (i, trainRows ?? train, validationRows ?? validation);
                bool crossFit = CrossFitting.IsNeeded(_steps, i, train.Schema, output);
                var stepInput = new LearnerInput(
                    trainRows ?? train, validationRows ?? validation,
                    old is null ? null : new Model(old[i].Transform, old[i].Parameters!, train.Schema), input.Environment);

                IModel fitted;
                IDataHandle? own = null;
                using (learner.Progress.Subscribe(new Forwarder(_progress)))
                    // The rows that the step was fitted on are only needed if something learns from them or they are asked for.
                    if (!crossFit && learner is IFitTransform labelled && (output || i < _lastLearner))
                        (fitted, own) = labelled.FitTransform(stepInput, ct);
                    else
                        fitted = learner.Fit(stepInput, ct);

                train = trainRows?.ReadOrSource ?? train;
                if (own is not null)
                    trainOutput = CheckOutput(own, fitted.Transform, train, i + 1);
                else if (crossFit)
                {
                    string name = $"Pipeline step {i + 1} ({NameOf(step)})";
                    // A fold repeats the choice too, or the rows it holds out had a part in what it predicts them with.
                    trainOutput = chose < 0 || chose == i
                        ? CrossFitting.TrainOutput(
                            step, stepInput with { TrainData = train }, fitted.Transform, GroupsAt(i), _splitBy, name, ct)
                        : CrossFitting.TrainOutput(
                            step, stepInput with { TrainData = beforeChoice!, ValidationData = checkBeforeChoice },
                            fitted.Transform, GroupsAt(chose), _splitBy, name, ct,
                            new(Segment(chose, i), train, Enumerable.Range(chose, i - chose).FirstOrDefault(
                                j => !transforms[j].Properties.PreservesRowCount, -1) + 1));
                }
                validation = validationRows?.ReadOrSource ?? validation;
                transforms.Add(fitted.Transform);
                parameters.Add(fitted.Parameters);
            }

            if (i < _steps.Length - 1 || output)
            {
                train = trainOutput ?? transforms[i].Apply(train);
                validation = validation is null ? null : transforms[i].Apply(validation);
            }
        }

        ct.ThrowIfCancellationRequested();
        var model = new Model(
            new ComposedTransform([.. transforms]), new PipelineParameters(parameters), input.TrainData.Schema,
            ReadInTrainingOnly(transforms));
        return new(model, train);
    }

    /// <summary>What the fit keeps in memory for its steps, and gives up when it is over.</summary>
    private sealed class KeptPlans(CancellationToken ct) : IDisposable
    {
        private readonly List<KeptPlan> _all = [];

        public KeptPlan Of(IDataHandle plan)
        {
            var kept = new KeptPlan(plan, ct);
            _all.Add(kept);
            return kept;
        }

        public void Dispose()
        {
            foreach (var kept in _all)
                kept.Release();
        }
    }

    /// <summary>A step's own training output has the rows and columns that its transform would give.</summary>
    private IDataHandle CheckOutput(IDataHandle own, ITransform transform, IDataHandle train, int position)
    {
        string name = NameOf(_steps[position - 1]);
        try
        {
            transform.GetOutputSchema(train.Schema).CheckSameColumns(own.Schema);
        }
        catch (InvalidOperationException error)
        {
            throw new InvalidOperationException(
                $"Pipeline step {position} ({name}) gave a training output with other columns than its transform gives: {error.Message}", error);
        }
        if (own.RowCount is { } rows && train.RowCount is { } given && rows != given)
            throw new InvalidOperationException(
                $"Pipeline step {position} ({name}) gave a training output of {rows} rows for {given} training rows.");
        return own;
    }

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

    /// <summary>
    /// What each step became in a model fitted earlier by the same steps. A transform step has no parameters.
    /// </summary>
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
        if (step is ILearner wrapped)
            step = CrossFitting.Unwrap(wrapped);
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

    private static string NameOf(object step)
        => (step is ILearner learner ? CrossFitting.Unwrap(learner) : step).GetType().Name.Split('`')[0];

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
