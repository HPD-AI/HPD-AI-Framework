namespace HPD.ML.Runtime;

using System.Security.Cryptography;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.Serialization.Zip;

public sealed partial class ModelRuntime
{
    private readonly CancellationTokenSource _stopping = new();

    private static string NewId() => RandomNumberGenerator.GetHexString(32, lowercase: true);

    /// <summary>Says now, not at the first update, if a model cannot learn as asked.</summary>
    private static void CheckCanLearn(string name, ModelContract contract, LearningOptions learning)
    {
        ArgumentNullException.ThrowIfNull(learning.Learner);
        ArgumentException.ThrowIfNullOrWhiteSpace(learning.Label);
        if (learning.Sample is not (> 0 and <= 1) || learning.HoldOut is not (>= 0 and < 1) || learning.MaxRows <= 0
            || learning.MinRows <= 0 || learning.Keep <= TimeSpan.Zero || learning.UpdateAfter <= 0)
            throw new ArgumentException("A setting of learning is out of its range.", nameof(learning));
        if (learning.Learner is not IContinuableLearner { CanContinue: true })
            throw new InvalidOperationException(
                $"Model '{name}' cannot learn with {learning.Learner.GetType().Name}: it cannot train a model further.");
        if (contract.Find(ModelContract.Predict) is not { Stateful: false } predict)
            throw new InvalidOperationException($"Model '{name}' has no '{ModelContract.Predict}' that learning can use.");
        if (predict.Inputs.Find(learning.Label) is not null)
            throw new InvalidOperationException($"'{learning.Label}' is an input of model '{name}', so it cannot be its label.");
    }

    private Learning LearningOf(string name)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Find(name).Learning
                ?? throw new InvalidOperationException($"Learning is not on for model '{name}'.");
        }
    }

    /// <summary>Keeps the rows of a call so that their true answers can be told, and names them.</summary>
    private async Task<string?> RememberAsync(string name, IDataHandle inputs, CancellationToken ct)
    {
        Learning? learning;
        lock (_gate)
            learning = _models.TryGetValue(name, out var served) ? served.Learning : null;
        if (learning is null || (learning.Options.Sample < 1 && Random.Shared.NextDouble() >= learning.Options.Sample))
            return null;

        var id = NewId();
        try
        {
            await KeepAsync(name, learning, FeedbackKind.Asked, new(id, _options.Time.GetUtcNow(), inputs), ct)
                .ConfigureAwait(false);
            return id;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The answer is what was asked for. It goes without an id, and the loss is counted.
            _metrics.NotKept(name);
            return null;
        }
    }

    private async Task KeepAsync(
        string name, Learning learning, FeedbackKind kind, FeedbackRows rows, CancellationToken ct)
    {
        await learning.Store.SaveAsync(name, kind, rows, ct).ConfigureAwait(false);
        await learning.Store
            .PruneAsync(name, kind, _options.Time.GetUtcNow() - learning.Options.Keep, learning.Options.MaxRows, ct)
            .ConfigureAwait(false);
    }

    internal async Task FeedbackAsync(
        string name, string id, IDataHandle labels, IReadOnlyList<int>? places, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(id);
        ArgumentNullException.ThrowIfNull(labels);
        var learning = LearningOf(name);
        string label = learning.Options.Label;
        if (labels.Schema.Find(label) is null)
            throw new ArgumentException($"The feedback has no column '{label}'.", nameof(labels));
        using var given = labels.ToTable(new() { Columns = [label] }, ct);

        // One at a time, so that of two answers about the same call neither is lost.
        await learning.Feedback.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            using var asked = await learning.Store.FindAsync(name, FeedbackKind.Asked, id, ct).ConfigureAwait(false)
                ?? throw new FeedbackNotFoundException(
                    $"The rows of '{id}' are not kept: they were never, or have left with age or number.");
            using var rows = asked.Rows.ToTable(ct: ct);
            int count = (int)rows.RowCount!.Value;
            var which = places ?? [.. Enumerable.Range(0, count)];
            if (which.Count != given.RowCount)
                throw new ArgumentException($"There are {given.RowCount} labels for {which.Count} rows.", nameof(labels));
            if (which.Any(p => p < 0 || p >= count) || which.Distinct().Count() != which.Count)
                throw new ArgumentException($"The rows of the call are 0 to {count - 1}, each named once.", nameof(places));
            if (given.ReadValues(label).Any(v => v is null or "" or float.NaN or double.NaN))
                throw new ArgumentException("A label is missing.", nameof(labels));

            using var before = await learning.Store.FindAsync(name, FeedbackKind.Labelled, id, ct).ConfigureAwait(false);
            using var old = before?.Rows.ToTable(ct: ct);

            // The label of each row that has one by now: from before, and over those the ones just told.
            var field = given.Schema[label];
            var labelled = new SortedDictionary<int, long>(); // the row of the call, and where its label is
            List<ColumnBatch> batches = [];
            long earlier = 0;
            if (before is { Places: { } there } && old!.Schema.Find(label) is { } had && had.Type.Equals(field.Type))
            {
                foreach (var batch in old.Batches)
                    batches.Add(batch.Select(label));
                for (int i = 0; i < there.Count; i++)
                    labelled[there[i]] = i;
                earlier = old.RowCount!.Value;
            }

            int added = which.Count(p => !labelled.ContainsKey(p));
            for (int i = 0; i < which.Count; i++)
                labelled[which[i]] = earlier + i;

            foreach (var batch in given.Batches)
                batches.Add(batch.Retain());
            try
            {
                using var chosen = rows.Gather([.. labelled.Keys.Select(p => (long)p)]);
                using var answers = ColumnBatch.Gather(batches, [.. labelled.Values]);
                using var joined = Table.From(
                    chosen.Schema.With(field), [chosen.With((field, answers[0].Retain()))]);
                await KeepAsync(
                    name, learning, FeedbackKind.Labelled,
                    new(id, _options.Time.GetUtcNow(), joined, [.. labelled.Keys]), ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                batches.ForEach(batch => batch.Dispose());
            }

            Labelled(name, learning, added);
        }
        finally
        {
            learning.Feedback.Release();
        }
    }

    internal async Task<string> AddExamplesAsync(string name, IDataHandle rows, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var learning = LearningOf(name);
        ModelOperation predict;
        lock (_gate)
            predict = Find(name).Serving.Contract.Find(ModelContract.Predict)!;

        string[] names = [.. predict.Inputs.Fields.Select(c => c.Name).Append(learning.Options.Label).Distinct()];
        foreach (string column in names)
        {
            var given = rows.Schema.Find(column)
                ?? throw new ArgumentException($"The examples have no column '{column}'.", nameof(rows));
            if (predict.Inputs.Find(column) is { } taken && Values(taken.Type) != Values(given.Type))
                throw new ArgumentException(
                    $"Column '{column}' holds {given.Type}, and the model takes {taken.Type}.", nameof(rows));
        }

        using var table = rows.ToTable(new() { Columns = names }, ct);
        var id = NewId();
        await KeepAsync(name, learning, FeedbackKind.Labelled, new(id, _options.Time.GetUtcNow(), table), ct)
            .ConfigureAwait(false);
        Labelled(name, learning, (int)table.RowCount!.Value);
        return id;
    }

    /// <summary>What the values of a column are, whether a row holds one, a vector or a list of them.</summary>
    private static string Values(DataType type)
        => type.Kind is DataKind.Vector or DataKind.List ? $"{type.Element}[]" : type.ToString();

    internal Task<bool> ForgetAsync(string name, string id, CancellationToken ct)
        => LearningOf(name).Store.RemoveAsync(name, id, ct);

    private void Labelled(string name, Learning learning, int rows)
    {
        lock (_gate)
        {
            learning.NewRows += rows;
            // After an update that failed, as many rows again have to arrive before the next one.
            if (learning.Updating || _disposed
                || learning.NewRows - learning.Tried < (learning.Options.UpdateAfter ?? int.MaxValue))
                return;
            learning.Tried = learning.NewRows;
        }

        // Its outcome is in the status, so nothing here waits for it.
        _ = Task.Run(async () =>
        {
            try
            {
                await UpdateAsync(name, _stopping.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        });
    }

    internal LearningStatus? StatusOf(string name)
    {
        lock (_gate)
            return Find(name).Learning is { } learning
                ? new(learning.NewRows, learning.Updating, learning.Last, learning.LastError)
                : null;
    }

    /// <summary>
    /// Trains a new version from the serving one and the labelled rows kept, judges both on the newest rows, which the
    /// new one does not learn from, and loads it as a shadow. It runs on a thread of its own, apart from the calls.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// Learning is not on, an update of the model is running, or there are too few labelled rows.
    /// </exception>
    public async Task<ModelUpdate> UpdateAsync(string name, CancellationToken ct = default)
    {
        var learning = LearningOf(name);
        Entry serving;
        int counted;
        lock (_gate)
        {
            if (learning.Updating)
                throw new InvalidOperationException($"Model '{name}' is being updated already.");
            serving = Find(name).Serving;
            learning.Updating = true;
            counted = learning.NewRows;
            Start(serving); // so that it stays loaded
        }

        try
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(ct, _stopping.Token);
            var update = await MakeAsync(name, learning, serving, either.Token).ConfigureAwait(false);
            lock (_gate)
            {
                learning.NewRows -= Math.Min(counted, learning.NewRows);
                learning.Tried = 0;
                (learning.Last, learning.LastError) = (update, null);
            }

            return update;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            lock (_gate)
                learning.LastError = ex.Message;
            _metrics.UpdateFailed(name);
            throw;
        }
        finally
        {
            lock (_gate)
                learning.Updating = false;
            Finish(serving);
        }
    }

    private async Task<ModelUpdate> MakeAsync(string name, Learning learning, Entry serving, CancellationToken ct)
    {
        var options = learning.Options;
        var current = serving.Model ?? await ReloadAsync(serving, ct).ConfigureAwait(false);
        var predict = serving.Contract.Find(ModelContract.Predict)!;

        var wanted = predict.Inputs.Fields.Select(c => c.Name).Append(options.Label).Distinct().ToList();

        // All rows with these columns: those kept for a version with other inputs are of no use to this one.
        var parts = new List<ColumnBatch>();
        var told = new List<(long At, int Row)>(); // where each row stands in the order in which they were told
        DataSchema? schema = null;
        Table? all = null;
        try
        {
            await foreach (var rows in learning.Store.ReadAsync(name, FeedbackKind.Labelled, ct).ConfigureAwait(false))
            {
                using var kept = rows;
                if (wanted.Any(column => kept.Rows.Schema.Find(column) is null))
                    continue;
                using var table = kept.Rows.ToTable(new() { Columns = wanted }, ct);
                // Rows may have been given as lists where the model takes vectors, and are kept as the model takes them.
                schema ??= new(wanted.Select(column => predict.Inputs.Find(column) ?? table.Schema[column]).ToArray());
                foreach (var field in schema.Fields)
                    if (Values(field.Type) != Values(table.Schema[field.Name].Type))
                        throw new InvalidOperationException(
                            $"Column '{field.Name}' is {field.Type} in some of the rows kept for model '{name}' " +
                            $"and {table.Schema[field.Name].Type} in others. Forget the wrong ones.");
                int row = 0;
                foreach (var batch in table.Batches)
                {
                    parts.Add(new(schema, [.. schema.Fields.Select(field => As(batch[field.Name], field.Type))],
                        batch.Rows, sources: batch.Sources));
                    for (int i = 0; i < batch.Rows; i++, row++)
                        told.Add((kept.At.UtcTicks, row));
                }
            }

            if (schema is null || told.Count < options.MinRows)
                throw new InvalidOperationException(
                    $"Model '{name}' has {told.Count} labelled rows, and an update needs {options.MinRows}.");

            all = Table.From(schema, parts);
            parts.Clear(); // the table's now
            return await UpdateFromAsync(name, learning, serving, current, all, told, ct).ConfigureAwait(false);
        }
        finally
        {
            parts.ForEach(batch => batch.Dispose());
            all?.Dispose();
        }
    }

    /// <summary>A hold on a column, or a copy of it as another type of the same values.</summary>
    private static ColumnData As(ColumnData column, DataType type)
    {
        if (column.Type.Equals(type))
            return column.Retain();
        var values = new object?[column.Length];
        for (int row = 0; row < values.Length; row++)
            values[row] = column.GetValue(row);
        return ColumnData.FromArray(values, type);
    }

    private async Task<ModelUpdate> UpdateFromAsync(
        string name, Learning learning, Entry serving, IModel current, Table all, List<(long At, int Row)> told,
        CancellationToken ct)
    {
        var options = learning.Options;
        int count = (int)all.RowCount!.Value;
        int held = (int)(count * options.HoldOut);
        using var learned = new TableView(all, Enumerable.Range(0, count - held).Select(i => (long)i));
        using var judged = held == 0 ? null : new TableView(all, Enumerable.Range(count - held, held).Select(i => (long)i));

        // It learns from all that is kept, so that it does not lose what the newest rows do not show. Its summary counts
        // each row once: those told after the last one that the serving version learned from.
        var last = current.Contract?.Origin is { } origin ? (origin.Through, origin.ThroughRow) : (0L, -1);
        using var unseen = new TableView(
            all, Enumerable.Range(0, count - held).Where(i => told[i].CompareTo(last) > 0).Select(i => (long)i));
        var through = told[count - held - 1];

        var (model, errors) = await Task.Factory.StartNew(() =>
        {
            var next = options.Learner.Fit(new LearnerInput(learned, InitialModel: current), ct);
            next = Described(
                next, current, unseen, new(serving.Version, learned.RowCount!.Value, through.At, through.Row), ct);
            (double? Old, double? New) wrong = judged is null
                ? (null, null)
                : (ErrorOf(current, judged, options, ct), ErrorOf(next, judged, options, ct));
            return (next, wrong);
        }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);

        lock (_gate)
            if (!_models.TryGetValue(name, out var now) || now.Serving != serving)
                throw new InvalidOperationException($"Model '{name}' was replaced while it was being updated.");

        var folder = options.Folder ?? System.IO.Path.GetDirectoryName(serving.Path)!;
        Directory.CreateDirectory(folder);
        var safe = string.Concat(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_'));
        var path = System.IO.Path.Combine(folder, $"{safe}-{_options.Time.GetUtcNow():yyyyMMdd-HHmmss}-{NewId()[..8]}.zip");
        model.Save(path, _serializer);

        // The shadow of an update before that was never promoted makes way.
        if (learning.Candidate is { } before)
        {
            bool shadow;
            lock (_gate)
                shadow = Find(name).Others.Any(e => e.Version == before && e.Role == ModelRole.Shadow);
            if (shadow)
                Remove(name, before);
        }

        var info = await LoadAsync(name, path, new() { Shadow = true }, ct).ConfigureAwait(false);
        var version = info.Versions.Single(v => v.Path == path).Version;
        learning.Candidate = version;

        bool promote = options.Promote is { } rule && held >= rule.MinRows
            && errors.New < errors.Old && errors.New <= errors.Old * (1 - rule.BetterBy);
        if (promote)
            await PromoteAsync(name, version, ct).ConfigureAwait(false);

        return new(version, path, serving.Version, (int)learned.RowCount!.Value, held, errors.Old, errors.New, promote);
    }

    /// <summary>
    /// The new model with where it came from, and with a summary of all that it learned from: the one before it had,
    /// with the new rows counted in.
    /// </summary>
    private static IModel Described(
        IModel next, IModel current, IDataHandle unseen, ModelOrigin origin, CancellationToken ct)
    {
        if (next is not Model { Contract: { } contract } plain)
            return next;

        IReadOnlyList<ColumnSummary>? reference = null;
        if (current.Contract?.Reference is { Count: > 0 } before && unseen.RowCount > 0)
        {
            var counter = new DriftCounter(before);
            counter.Add(unseen, output: false, ct);
            counter.Add(next.Invoke(ModelContract.Predict, unseen), output: true, ct);
            reference = counter.Merged();
        }

        return plain with
        {
            Contract = contract with { Reference = reference ?? current.Contract?.Reference, Origin = origin }
        };
    }

    private static double ErrorOf(IModel model, IDataHandle judged, LearningOptions options, CancellationToken ct)
    {
        var answers = model.Invoke(ModelContract.Predict, judged);
        using var owned = ReferenceEquals(answers, judged) ? null : answers as IDisposable;
        if (options.Error is { } own)
            return own(answers, judged);

        bool labels = answers.Schema.Find("PredictedLabel") is not null;
        string column = labels ? "PredictedLabel" : "Score";
        if (answers.Schema.Find(column) is null)
            throw new InvalidOperationException(
                $"The model gives neither PredictedLabel nor Score: say how wrong its answers are with {nameof(LearningOptions.Error)}.");

        using var answered = answers.ToTable(new() { Columns = [column] }, ct);
        var given = answered.ReadValues(column);
        var truth = judged.ReadValues(options.Label, ct);
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        double sum = 0;
        int rows = Math.Min(given.Length, truth.Length);
        for (int row = 0; row < rows; row++)
            sum += labels
                ? Convert.ToString(given[row], invariant) == Convert.ToString(truth[row], invariant) ? 0 : 1
                : Math.Abs(Convert.ToDouble(given[row], invariant) - Convert.ToDouble(truth[row], invariant));

        return rows == 0 ? 0 : sum / rows;
    }

    /// <summary>What learning holds for a name. The gate guards what changes.</summary>
    private sealed class Learning(LearningOptions options)
    {
        public LearningOptions Options { get; } = options;
        public IFeedbackStore Store { get; } = options.Store ?? new MemoryFeedbackStore();
        public SemaphoreSlim Feedback { get; } = new(1, 1);
        public int NewRows;
        public int Tried;
        public bool Updating;
        public ModelUpdate? Last;
        public string? LastError;
        public string? Candidate;
    }
}
