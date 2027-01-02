namespace HPD.ML.Core;

using HPD.ML.Abstractions;

/// <summary>A step with its own say on cross-fitting. Fitted alone, it is the learner it holds.</summary>
internal sealed class CrossFitLearner(ILearner inner, bool on, int folds, SplitBy? by, int? seed, int? atOnce)
    : IContinuableLearner, IRequiresColumns, IHasGroups
{
    public ILearner Inner => inner;
    public bool On => on;
    public int Folds => folds;
    public SplitBy? By => by;
    public int? Seed => seed;
    public int? AtOnce => atOnce;
    public bool LearnsFromLabels => inner.LearnsFromLabels;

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

    /// <summary>
    /// A learner as it trains on the rows of one fold, with the settings of its step.
    /// </summary>
    public static ILearner ForFold(ILearner step)
    {
        var learner = Unwrap(step);
        var fold = (learner as IFoldAware)?.ForFold() ?? learner;
        return ReferenceEquals(fold, learner) ? step
            : step is CrossFitLearner wrapper
                ? new CrossFitLearner(fold, wrapper.On, wrapper.Folds, wrapper.By, wrapper.Seed, wrapper.AtOnce)
                : fold;
    }

    /// <summary>
    /// Whether a step learns from labels and is still fitted once on all training rows, by default: a selection, whose
    /// columns differ between models. A step that <c>CrossFit</c> or <c>WithoutCrossFit</c> was said of is as said.
    /// </summary>
    public static bool ChoosesForAllRows(ILearner step)
        => step is not (CrossFitLearner or IFitTransform) && step.LearnsFromLabels
            && step is IFoldAware { SameMeaningInEveryFold: false };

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
            IFitTransform => false, // it gives its own training output
            IFoldAware { SameMeaningInEveryFold: false } => false,
            ILearner learner => learner.LearnsFromLabels,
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

    /// <summary>What is cross-fitted when more than the predictor has to be repeated in each fold.</summary>
    /// <param name="Learner">The steps from the first that chose by the labels through the predictor.</param>
    /// <param name="Before">The training rows as they go into the predictor.</param>
    /// <param name="Dropping">The position, from 1 after the first of these steps, of one that changes the number of rows, or 0.</param>
    public sealed record Repeated(ILearner Learner, IDataHandle Before, int Dropping);

    /// <summary>
    /// The training rows with the columns of the step, each row's from a model that was not trained on it. With folds
    /// in the order of time, the rows that no fold tests are left out.
    /// </summary>
    /// <param name="step">The step as it is in the pipeline.</param>
    /// <param name="input">What the model that is kept was trained with.</param>
    /// <param name="transform">The transform of that model.</param>
    /// <param name="groups">The columns of the training rows that name groups.</param>
    /// <param name="split">How the caller splits the rows, if the step does not say.</param>
    /// <param name="repeated">
    /// If more than the step is repeated in each fold: <paramref name="input"/> then holds the rows that go into the
    /// first of those steps. Only the columns that the step itself gives are taken from the folds.
    /// </param>
    public static IDataHandle TrainOutput(
        ILearner step, LearnerInput input, ITransform transform, IReadOnlyList<string> groups, SplitBy? split,
        string name, CancellationToken ct, Repeated? repeated = null)
    {
        var settings = step as CrossFitLearner;
        var learner = Unwrap(step);
        var data = input.TrainData.ToTable(ct: ct);
        var before = repeated?.Before.Schema ?? data.Schema;
        var expected = transform.GetOutputSchema(before);
        int rows = checked((int)data.RowCount!.Value);
        if (rows == 0)
            return transform.Apply(repeated?.Before ?? data);
        // Of repeated steps the folds give what the predictor gives; the rest is that of the steps fitted on all rows.
        string[]? given = repeated is null ? null : [.. Given(before, expected)];
        var taken = given is null ? expected : new DataSchema(given.Select(column => expected[column])) { Level = expected.Level };

        InvalidOperationException Failed(string problem, Exception? error = null) => new(
            $"{name} cannot be cross-fitted, which it is because a later step learns from what it predicts: {problem} " +
            "WithoutCrossFit() on the step turns it off, and then later steps train on predictions that are too good.", error);

        if (repeated is { Dropping: > 0 })
            throw Failed(
                "a step before it learns from the labels, such as a feature selection, so each fold repeats the steps " +
                "from there on, but one of them changes the number of rows. Put that step before the one that learns from the labels.");

        var by = settings?.By ?? split;
        if (by is null && groups.Count == 1)
            by = SplitBy.Group(groups[0]);
        if (by is null && groups.Count == 0 && (learner as IFoldAware)?.ClassColumn(before) is { } classes
            && data.Schema.Find(classes) is not null)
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

        var fold = repeated?.Learner ?? (learner as IFoldAware)?.ForFold() ?? learner;
        var progress = fold.Progress as ProgressSubject;
        int atOnce = progress is null ? 1 : AtOnce(
            folds.Count, Math.Min((fold as IFoldAware)?.MostFoldsAtOnce ?? 1, settings?.AtOnce ?? int.MaxValue),
            Environment.ProcessorCount, BytesForFold(learner, data.Schema, rows), FreeMemory());

        // Held in memory, so that folds that train together do not each compute or read it.
        if (atOnce > 1 && input.ValidationData is { } validation)
            input = input with { ValidationData = validation.ToTable(ct: ct) };

        Exception FoldFailed(int f, InvalidOperationException error)
            => Failed($"fold {f + 1} of {folds.Count} failed: {error.Message}", error);

        IDataHandle Run(int f, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var (train, test) = folds[f];
            try
            {
                var model = fold.Fit(input with { TrainData = train }, token);
                var applied = model.Transform.Apply(test);
                var output = (given is null ? applied : applied.Select(given)).ToTable(ct: token);
                // A fold without some class, for example, gives fewer scores.
                taken.CheckSameColumns(output.Schema);
                if (output.RowCount != test.RowCount)
                    throw new InvalidOperationException($"its model gave {output.RowCount} rows for {test.RowCount}.");
                return output;
            }
            catch (InvalidOperationException error)
            {
                throw FoldFailed(f, error);
            }
        }

        IDataHandle[] outputs;
        if (atOnce > 1)
            outputs = FoldRuns.Together(folds.Count, atOnce, progress!, Run, FoldFailed, ct);
        else
        {
            outputs = new IDataHandle[folds.Count];
            for (int f = 0; f < folds.Count; f++)
                outputs[f] = Run(f, ct);
        }

        var place = new long[rows];
        Array.Fill(place, -1);
        long next = 0;
        foreach (var (_, test) in folds)
            foreach (long row in test.Rows)
                place[row] = next++;

        var all = Table.From(taken, outputs.SelectMany(output => output.Batches(ct: ct)));
        var ordered = new TableView(all, place.Where(p => p >= 0));
        if (repeated is null)
            return ordered;

        var kept = repeated.Before.ToTable(ct: ct);
        long[] tested = [.. Enumerable.Range(0, rows).Where(row => place[row] >= 0).Select(row => (long)row)];
        using var mine = all.Gather([.. place.Where(p => p >= 0)]);
        using var others = kept.Gather(tested);
        var columns = expected.Fields.Select(f => taken.Find(f.Name) is not null
            ? mine[taken.IndexOf(f.Name)].Retain()
            : others[kept.Schema.IndexOf(f.Name)].Retain()).ToArray();
        return Table.From(expected, [new ColumnBatch(expected, columns, tested.Length)]);
    }

    /// <summary>How many folds to train at the same time.</summary>
    /// <param name="most">The most that the learner and the caller allow.</param>
    /// <param name="bytes">What the training of one fold is thought to take.</param>
    /// <param name="free">The memory that nothing uses. Half of it is left alone.</param>
    internal static int AtOnce(int folds, int most, int processors, long bytes, long free)
        => (int)Math.Max(1, Math.Min(Math.Min(folds, most), Math.Min(processors, free / 2 / Math.Max(1, bytes))));

    /// <summary>
    /// A rough figure of what one fold takes: its rows of the columns that the learner reads, twice over as 4-byte
    /// numbers, and its own output. A learner that does not name them is taken to read them all.
    /// </summary>
    private static long BytesForFold(ILearner learner, DataSchema schema, int rows)
    {
        var read = (learner as IRequiresColumns)?.RequiredColumns.Select(c => c.Name).ToHashSet();
        long values = schema.Fields.Where(f => read is null || read.Contains(f.Name))
            .Sum(f => f.Type.Size > 0 ? f.Type.Size : f.Type.Kind is DataKind.Text or DataKind.Bytes or DataKind.List ? 64 : 1L);
        return rows * (8 * values + 64);
    }

    /// <summary>What tests give as the free memory, so that what they prove does not depend on the machine's.</summary>
    internal static readonly AsyncLocal<long?> FreeMemoryInTests = new();

    private static long FreeMemory()
    {
        if (FreeMemoryInTests.Value is { } given)
            return given;
        var memory = GC.GetGCMemoryInfo();
        if (memory.TotalAvailableMemoryBytes == 0) // nothing was collected yet
        {
            GC.Collect(0);
            memory = GC.GetGCMemoryInfo();
        }
        // The working set also counts what native libraries took, which the collector does not see in a container.
        return memory.TotalAvailableMemoryBytes - Math.Max(memory.MemoryLoadBytes, Environment.WorkingSet);
    }
}
