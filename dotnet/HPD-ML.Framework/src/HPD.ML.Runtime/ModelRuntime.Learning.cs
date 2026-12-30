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
        if (predict.Inputs.FindByName(learning.Label) is not null)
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
            await KeepAsync(name, learning, FeedbackKind.Asked, new(id, _options.Time.GetUtcNow(), Copy(inputs)), ct)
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

    /// <summary>The rows in arrays of their own: those of a call may be the caller's, to be filled again.</summary>
    private static IDataHandle Copy(IDataHandle rows)
    {
        var read = Materializer.Read(rows);
        var columns = new Dictionary<string, Array>(StringComparer.Ordinal);
        foreach (var column in read.Schema.Columns)
        {
            var values = (Array)read.Column(column.Name).Clone();
            if (values.GetType().GetElementType() is { IsArray: true } or { IsValueType: false })
                for (int i = 0; i < values.Length; i++)
                    if (values.GetValue(i) is Array one)
                        values.SetValue(one.Clone(), i);
            columns[column.Name] = values;
        }

        return Materializer.Create(read.Schema, columns, read.RowCount!.Value);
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
        var column = labels.Schema.FindByName(label)
            ?? throw new ArgumentException($"The feedback has no column '{label}'.", nameof(labels));
        var given = Table.Read(labels, [column]);

        // One at a time, so that of two answers about the same call neither is lost.
        await learning.Feedback.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var asked = await learning.Store.FindAsync(name, FeedbackKind.Asked, id, ct).ConfigureAwait(false)
                ?? throw new FeedbackNotFoundException(
                    $"The rows of '{id}' are not kept: they were never, or have left with age or number.");
            var rows = Table.Read(asked.Rows, asked.Rows.Schema.Columns);
            var which = places ?? [.. Enumerable.Range(0, rows.Count)];
            if (which.Count != given.Count)
                throw new ArgumentException($"There are {given.Count} labels for {which.Count} rows.", nameof(labels));
            if (which.Any(p => p < 0 || p >= rows.Count) || which.Distinct().Count() != which.Count)
                throw new ArgumentException($"The rows of the call are 0 to {rows.Count - 1}, each named once.", nameof(places));
            if (given.Rows.Any(r => r[0] is null or "" or float.NaN or double.NaN))
                throw new ArgumentException("A label is missing.", nameof(labels));

            var labelled = new SortedDictionary<int, object?>();
            var before = await learning.Store.FindAsync(name, FeedbackKind.Labelled, id, ct).ConfigureAwait(false);
            if (before is { Places: { } there })
            {
                var old = Table.Read(before.Rows, before.Rows.Schema.Columns);
                int at = old.Columns.FindIndex(c => c.Name == label);
                if (at >= 0 && old.Columns[at].Type.ClrType == column.Type.ClrType)
                    for (int i = 0; i < there.Count; i++)
                        labelled[there[i]] = old.Rows[i][at];
            }

            int added = which.Count(p => !labelled.ContainsKey(p));
            for (int i = 0; i < which.Count; i++)
                labelled[which[i]] = given.Rows[i][0];

            var joined = new Table(
                [.. rows.Columns, column], [.. labelled.Select(p => (object?[])[.. rows.Rows[p.Key], p.Value])]);
            await KeepAsync(
                name, learning, FeedbackKind.Labelled,
                new(id, _options.Time.GetUtcNow(), Copy(joined.ToData()), [.. labelled.Keys]), ct)
                .ConfigureAwait(false);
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

        var names = predict.Inputs.Columns.Select(c => c.Name).Append(learning.Options.Label).Distinct().ToList();
        var columns = names.ConvertAll(n => rows.Schema.FindByName(n)
            ?? throw new ArgumentException($"The examples have no column '{n}'.", nameof(rows)));
        foreach (var column in columns)
            if (predict.Inputs.FindByName(column.Name) is { } taken && taken.Type.ClrType != column.Type.ClrType)
                throw new ArgumentException(
                    $"Column '{column.Name}' holds {column.Type.ClrType.Name}, and the model takes {taken.Type.ClrType.Name}.",
                    nameof(rows));
        var table = Table.Read(rows, columns);
        var id = NewId();
        await KeepAsync(
            name, learning, FeedbackKind.Labelled, new(id, _options.Time.GetUtcNow(), Copy(table.ToData())), ct)
            .ConfigureAwait(false);
        Labelled(name, learning, table.Count);
        return id;
    }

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
        var wanted = predict.Inputs.Columns.Select(c => c.Name).Append(options.Label).Distinct().ToList();

        // All rows with these columns: those kept for a version with other inputs are of no use to this one.
        Table? all = null;
        var told = new List<(long At, int Row)>(); // where each row stands in the order in which they were told
        await foreach (var kept in learning.Store.ReadAsync(name, FeedbackKind.Labelled, ct).ConfigureAwait(false))
        {
            var columns = wanted.ConvertAll(n => kept.Rows.Schema.FindByName(n));
            if (columns.Any(c => c is null))
                continue;
            var table = Table.Read(kept.Rows, columns!);
            all ??= new(table.Columns, []);
            foreach (var (first, here) in all.Columns.Zip(table.Columns))
                if (first.Type.ClrType != here.Type.ClrType)
                    throw new InvalidOperationException(
                        $"Column '{here.Name}' is {first.Type.ClrType.Name} in some of the rows kept for model '{name}' " +
                        $"and {here.Type.ClrType.Name} in others. Forget the wrong ones.");
            all.Rows.AddRange(table.Rows);
            told.AddRange(Enumerable.Range(0, table.Count).Select(i => (kept.At.UtcTicks, i)));
        }

        if (all is null || all.Count < options.MinRows)
            throw new InvalidOperationException(
                $"Model '{name}' has {all?.Count ?? 0} labelled rows, and an update needs {options.MinRows}.");

        int held = (int)(all.Count * options.HoldOut);
        var learned = new Table(all.Columns, all.Rows.GetRange(0, all.Count - held)).ToData();
        var judged = held == 0 ? null : new Table(all.Columns, all.Rows.GetRange(all.Count - held, held)).ToData();

        // It learns from all that is kept, so that it does not lose what the newest rows do not show. Its summary counts
        // each row once: those told after the last one that the serving version learned from.
        var last = current.Contract?.Origin is { } origin ? (origin.Through, origin.ThroughRow) : (0L, -1);
        var unseen = new Table(
            all.Columns, [.. all.Rows.Take(all.Count - held).Where((_, i) => told[i].CompareTo(last) > 0)]).ToData();
        var through = told[all.Count - held - 1];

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
        if (options.Error is { } own)
            return own(answers, judged);

        bool labels = answers.Schema.FindByName("PredictedLabel") is not null;
        string column = labels ? "PredictedLabel" : "Score";
        if (answers.Schema.FindByName(column) is null)
            throw new InvalidOperationException(
                $"The model gives neither PredictedLabel nor Score: say how wrong its answers are with {nameof(LearningOptions.Error)}.");

        double sum = 0;
        long rows = 0;
        using var given = answers.GetCursor([column]);
        using var truth = judged.GetCursor([options.Label]);
        while (given.MoveNext() && truth.MoveNext())
        {
            ct.ThrowIfCancellationRequested();
            var answer = given.Current.GetValue<object>(column);
            var actual = truth.Current.GetValue<object>(options.Label);
            var invariant = System.Globalization.CultureInfo.InvariantCulture;
            sum += labels
                ? Convert.ToString(answer, invariant) == Convert.ToString(actual, invariant) ? 0 : 1
                : Math.Abs(Convert.ToDouble(answer, invariant) - Convert.ToDouble(actual, invariant));
            rows++;
        }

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

    /// <summary>Rows held as they are, to pick from, join and put together.</summary>
    private sealed class Table(List<IColumn> columns, List<object?[]> rows)
    {
        public List<IColumn> Columns { get; } = columns;
        public List<object?[]> Rows { get; } = rows;
        public int Count => Rows.Count;

        public static Table Read(IDataHandle data, IEnumerable<IColumn> columns)
        {
            var wanted = columns.ToList();
            var read = Materializer.Read(Only(data, Selection.Of(new Schema(wanted)), static () => { }));
            var values = wanted.ConvertAll(c => read.Column(c.Name));
            var rows = new List<object?[]>((int)read.RowCount!.Value);
            for (int i = 0; i < read.RowCount; i++)
                rows.Add([.. values.Select(column => column.GetValue(i))]);
            return new(wanted, rows);
        }

        public IDataHandle ToData() => Materializer.Create(
            new Schema(Columns),
            Columns.Select((column, at) => (column, at)).ToDictionary(
                p => p.column.Name,
                p => Materializer.ToArray(p.column.Type, Rows.ConvertAll(row => row[p.at]))),
            Count);
    }
}
