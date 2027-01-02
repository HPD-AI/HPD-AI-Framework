namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>A step with its own say on cross-fitting. Fitted alone, it is the learner it holds.</summary>
internal sealed class CrossFitLearner(ILearner inner, bool on, int folds, SplitBy? by, int? seed)
    : IContinuableLearner, IRequiresColumns, IHasGroups
{
    public ILearner Inner => inner;
    public bool On => on;
    public int Folds => folds;
    public SplitBy? By => by;
    public int? Seed => seed;

    public IObservable<ProgressEvent> Progress => inner.Progress;
    public bool CanContinue => inner is IContinuableLearner { CanContinue: true };
    public IReadOnlyList<string> GroupColumns => (inner as IHasGroups)?.GroupColumns ?? [];
    public IEnumerable<ColumnRequirement> RequiredColumns => (inner as IRequiresColumns)?.RequiredColumns ?? [];
    public DataSchema GetOutputSchema(DataSchema inputSchema) => inner.GetOutputSchema(inputSchema);
    public IModel Fit(LearnerInput input, CancellationToken ct = default) => inner.Fit(input, ct);
}

/// <summary>
/// Which steps of a pipeline are cross-fitted, and the training rows' output of such a step.
/// <see cref="CrossFitExtensions"/> documents the rules.
/// </summary>
internal static class CrossFitting
{
    public const int Folds = 5;

    public static ILearner Unwrap(ILearner learner) => learner is CrossFitLearner wrapper ? wrapper.Inner : learner;

    /// <summary>The learner with the folds of its cross-fitted steps split as the caller splits the rows.</summary>
    public static ILearner SplitAlike(ILearner learner, SplitBy? by)
        => by is not null && learner is PipelineLearner pipeline ? pipeline.SplitAlike(by) : learner;

    /// <summary>Whether the training output of step <paramref name="index"/> must be cross-fitted.</summary>
    /// <param name="schema">The columns that go into the step.</param>
    /// <param name="output">Whether the training output of the whole pipeline is wanted.</param>
    public static bool IsNeeded(object[] steps, int index, DataSchema schema, bool output)
    {
        bool enabled = steps[index] switch
        {
            CrossFitLearner wrapper => wrapper.On,
            IPredictor => true,
            _ => false
        };
        return enabled && (output || IsRead(steps, index, schema));
    }

    /// <summary>Whether a later learner reads what the step gives, directly or through transforms.</summary>
    private static bool IsRead(object[] steps, int index, DataSchema schema)
    {
        var next = ((ILearner)steps[index]).GetOutputSchema(schema);
        var predicted = Given(schema, next);
        for (int i = index + 1; i < steps.Length; i++)
        {
            schema = next;
            var step = steps[i] is ILearner wrapped ? Unwrap(wrapped) : steps[i];
            var declared = (step as IRequiresColumns)?.RequiredColumns.Select(c => c.Name).ToList();
            bool reads = declared is null || declared.Any(predicted.Contains);
            if (step is ILearner learner)
            {
                if (reads)
                    return true;
                next = learner.GetOutputSchema(schema);
            }
            else
                next = ((ITransform)step).GetOutputSchema(schema);

            if (declared is null)
                predicted.UnionWith(next.Fields.Select(f => f.Name)); // it may have written any of them
            else if (reads)
                predicted.UnionWith(Given(schema, next));
            else
                predicted.ExceptWith(Given(schema, next));
        }
        return false;
    }

    /// <summary>The columns that a step added or replaced.</summary>
    private static HashSet<string> Given(DataSchema before, DataSchema after)
        => [.. after.Fields.Where(f => !ReferenceEquals(before.Find(f.Name), f)).Select(f => f.Name)];

    /// <summary>
    /// The training rows with the columns of the step, each row's from a model that was not trained on it. With folds
    /// in the order of time, the rows that no fold tests are left out.
    /// </summary>
    /// <param name="step">The step as it is in the pipeline.</param>
    /// <param name="input">What the model that is kept was trained with.</param>
    /// <param name="transform">The transform of that model.</param>
    /// <param name="groups">The columns of the training rows that name groups.</param>
    /// <param name="split">How the caller splits the rows, if the step does not say.</param>
    public static IDataHandle TrainOutput(
        ILearner step, LearnerInput input, ITransform transform, IReadOnlyList<string> groups, SplitBy? split,
        string name, CancellationToken ct)
    {
        var settings = step as CrossFitLearner;
        var learner = Unwrap(step);
        var data = input.TrainData.ToTable(ct: ct);
        var expected = transform.GetOutputSchema(data.Schema);
        int rows = checked((int)data.RowCount!.Value);
        if (rows == 0)
            return transform.Apply(data);

        InvalidOperationException Failed(string problem, Exception? error = null) => new(
            $"{name} cannot be cross-fitted, which it is because a later step learns from what it predicts: {problem} " +
            "WithoutCrossFit() on the step turns it off, and then later steps train on predictions that are too good.", error);

        var by = settings?.By ?? split;
        if (by is null && groups.Count == 1)
            by = SplitBy.Group(groups[0]);
        if (by is null && groups.Count == 0 && (learner as IPredictor)?.ClassColumn(data.Schema) is { } classes)
            by = SplitBy.Label(classes);

        IReadOnlyList<(TableView Train, TableView Test)> folds;
        try
        {
            // Small data has fewer folds: one for each row, group or time that can be held out.
            int most = by?.Kind switch
            {
                SplitKind.Group => Splitter.Groups(data, rows, by.Column).Count,
                SplitKind.Time => Splitter.Groups(data, rows, by.Column).Count - 1,
                _ => rows
            };
            int count = Math.Max(2, Math.Min(settings?.Folds ?? Folds, most));
            folds = data.FoldsFor(groups, count, by, settings?.Seed ?? input.Environment?.Seed ?? 0);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            throw Failed(error.Message, error);
        }

        var outputs = new List<IDataHandle>(folds.Count);
        var place = new long[rows];
        Array.Fill(place, -1);
        long next = 0;
        var fold = (learner as IPredictor)?.ForFold() ?? learner;
        for (int f = 0; f < folds.Count; f++)
        {
            ct.ThrowIfCancellationRequested();
            var (train, test) = folds[f];
            try
            {
                var model = fold.Fit(input with { TrainData = train }, ct);
                var output = model.Transform.Apply(test).ToTable(ct: ct);
                // A fold without some class, for example, gives fewer scores.
                expected.CheckSameColumns(output.Schema);
                if (output.RowCount != test.RowCount)
                    throw new InvalidOperationException($"its model gave {output.RowCount} rows for {test.RowCount}.");
                outputs.Add(output);
            }
            catch (InvalidOperationException error)
            {
                throw Failed($"fold {f + 1} of {folds.Count} failed: {error.Message}", error);
            }
            foreach (long row in test.Rows)
                place[row] = next++;
        }

        var all = Table.From(expected, outputs.SelectMany(output => output.Batches(ct: ct)));
        return new TableView(all, place.Where(p => p >= 0));
    }
}
