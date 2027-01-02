namespace HPD.ML.Recommendation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Options for <see cref="MatrixFactorizationLearner"/>.</summary>
public sealed record MatrixFactorizationOptions
{
    /// <summary>
    /// The numbers that describe the taste of each user and the kind of each item. More can tell finer differences, and
    /// need more ratings and time.
    /// </summary>
    public int Factors { get; init; } = 16;

    /// <summary>The most rounds of training. It stops before if a round no longer makes a difference.</summary>
    public int Iterations { get; init; } = 30;

    /// <summary>
    /// How strongly the model holds back, above 0. More is safer with few or noisy ratings, less fits them more closely.
    /// It does not matter whether ratings go from 1 to 5 or from 0 to 100, and the best value changes little with the
    /// number of ratings. 0.5 to 2 is usual.
    /// </summary>
    public double L2Regularization { get; init; } = 1;

    /// <summary>
    /// Training stops once a round lowers the loss by less than this share. 0 runs all <see cref="Iterations"/>.
    /// </summary>
    public double ConvergenceTolerance { get; init; } = 1e-4;

    /// <summary>The same seed gives the same model for the same rows, on any number of cores.</summary>
    public int? Seed { get; init; }
}

/// <summary>
/// Matrix factorization of ratings with alternating least squares. A rating is the average, plus a bias of the user and
/// one of the item, plus the product of their factors.
/// </summary>
public sealed class MatrixFactorizationLearner : IFoldAware, IRequiresColumns
{
    private const int PatientRounds = 3;

    private readonly string _userColumn, _itemColumn, _ratingColumn;
    private readonly MatrixFactorizationOptions _options;
    private readonly ProgressSubject _progress = new();

    public MatrixFactorizationLearner(
        string userColumn, string itemColumn, string ratingColumn, MatrixFactorizationOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(ratingColumn);
        TrainingRows.CheckNames(userColumn, itemColumn, ratingColumn);
        (_userColumn, _itemColumn, _ratingColumn) = (userColumn, itemColumn, ratingColumn);
        _options = options ?? new MatrixFactorizationOptions();
        Factorization.CheckOptions(_options.Factors, _options.Iterations, _options.L2Regularization, _options.ConvergenceTolerance);
    }

    /// <summary>
    /// MetricValue is the root mean squared error, in the units of the rating: "ValidationRMSE" if there is validation
    /// data, and otherwise "RMSE" of the training data.
    /// </summary>
    public IObservable<ProgressEvent> Progress => _progress;

    public bool LearnsFromLabels => true;

    int IFoldAware.MostFoldsAtOnce => int.MaxValue;

    private ColumnRequirement[] Columns
        => [new(_userColumn, ColumnKind.Id), new(_itemColumn, ColumnKind.Id), new(_ratingColumn, ColumnKind.Number)];

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => Columns;

    public DataSchema GetOutputSchema(DataSchema inputSchema) => RecommendationScoringTransform.OutputSchema(inputSchema);

    /// <summary>
    /// With validation data, training also stops once the error on it has not gone down for a few rounds, and gives the
    /// round with the lowest error.
    /// </summary>
    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);
        input.RefuseLabelNamedLikeOutput(this, _ratingColumn);

        var batches = TrainingRows.Read(input.TrainData, Columns, "training", ct);
        var userIds = IdList.For(input.TrainData.Schema, _userColumn);
        var itemIds = IdList.For(input.TrainData.Schema, _itemColumn);
        using var rows = new Interactions();
        foreach (var (batch, before) in batches)
        {
            var ratings = Ratings(batch, before);
            rows.Add(new(userIds.Add(batch, _userColumn, null), itemIds.Add(batch, _itemColumn, null), ratings, batch.Rows));
        }

        // Everything is learned from ratings with the average 0 and the usual distance 1, so that the regularization
        // means the same for all units.
        double sum = 0, squares = 0;
        foreach (var block in rows.Blocks(ct))
            for (int i = 0; i < block.Count; i++)
                sum += block.Values[i];
        double average = sum / rows.Count;
        foreach (var block in rows.Blocks(ct))
            for (int i = 0; i < block.Count; i++)
                squares += (block.Values[i] - average) * (block.Values[i] - average);
        double spread = Math.Sqrt(squares / rows.Count);
        if (spread == 0)
            spread = 1;

        using var training = rows.IsHeld
            ? Held(rows, average, spread, userIds.Count, itemIds.Count, ct)
            : Sorted(rows, average, spread, userIds.Count, itemIds.Count, ct);
        var (users, items) = (training.Users, training.Items);

        using var validation = input.ValidationData is { } data ? ReadValidation(data, userIds, itemIds, ct) : null;
        double best = double.PositiveInfinity;
        (double[] Users, double[] Items)? kept = null;
        int worse = 0;
        Factorization.Run(users, items, _options.Iterations, _options.ConvergenceTolerance,
            SeededRandom.Create(_options.Seed ?? input.Environment?.Seed), AlternatingLeastSquares.SolveRatings, ct,
            (round, loss, penalty) =>
            {
                if (validation is null)
                {
                    Report(round, "RMSE", Math.Sqrt(Math.Max(0, loss - penalty) / rows.Count) * spread);
                    return true;
                }

                double missed = 0;
                foreach (var block in validation.Blocks(ct))
                    for (int i = 0; i < block.Count; i++)
                    {
                        double miss = block.Values[i] - average - spread * Predict(users, items, block.Users[i], block.Items[i]);
                        missed += miss * miss;
                    }
                double error = Math.Sqrt(missed / validation.Count);
                Report(round, "ValidationRMSE", error);
                worse = error < best ? 0 : worse + 1;
                if (worse == 0)
                    (best, kept) = (error, (users.Copy(), items.Copy()));
                return worse < PatientRounds;
            });
        if (kept is { } numbers)
        {
            users.Restore(numbers.Users);
            items.Restore(numbers.Items);
        }

        // The product of the factors is in units of the spread, so each side gets the root of it.
        double root = Math.Sqrt(spread);
        var parameters = new MatrixFactorizationParameters(
            userIds, itemIds, average, users.Biases(spread), items.Biases(spread),
            _options.Factors, users.Factors(root), items.Factors(root), training.SeenStarts, training.SeenItems);
        _progress.OnCompleted();
        return new Model(new RecommendationScoringTransform(parameters, _userColumn, _itemColumn), parameters, input.TrainData.Schema);
    }

    private void Report(int round, string metric, double value)
        => _progress.OnNext(new ProgressEvent { Epoch = round, MetricName = metric, MetricValue = value });

    private TrainingPairs Held(
        Interactions rows, double average, double spread, int userCount, int itemCount, CancellationToken ct)
    {
        var all = rows.Blocks(ct).Single();
        var pairs = Pairs.ByUser(all.Users, userCount, all.Items, itemCount,
            Array.ConvertAll(all.Values, r => (float)((r - average) / spread)));
        Side Start(Pairs rows) => new(rows, _options.Factors, Ridge(rows), hasBias: true);
        var (users, items) = (Start(pairs), Start(pairs.Turn(itemCount)));
        var seen = pairs.AddUp();
        return new(users, items, seen.Starts, seen.Others);
    }

    /// <summary>The same from disk: the sorted rows are read in every round.</summary>
    private TrainingPairs Sorted(
        Interactions rows, double average, double spread, int userCount, int itemCount, CancellationToken ct)
    {
        var disposables = new List<IDisposable>();
        try
        {
            var byUser = rows.Table.Sort("User", "Item");
            var memory = BatchPool.Shared.Reserve();
            disposables.Add(memory);
            TrainingPairs.Room(memory, userCount, itemCount, _options.Factors + 1);
            var userStarts = new int[userCount + 1];
            var itemStarts = new int[itemCount + 1];
            var seenStarts = new int[userCount + 1];

            // Each pair once, of which the model keeps who has seen what.
            void Pairs(Action<int, int> row, Action<int, int> pair)
            {
                int user = -1, item = -1;
                foreach (var batch in byUser.Batches(new() { Columns = ["User", "Item"] }, ct))
                    using (batch)
                    {
                        var who = batch.Column<int>("User").Values;
                        var what = batch.Column<int>("Item").Values;
                        for (int i = 0; i < batch.Rows; i++)
                        {
                            row(who[i], what[i]);
                            if (who[i] != user || what[i] != item)
                                pair(user = who[i], item = what[i]);
                        }
                    }
            }

            Pairs((user, item) => (userStarts[user + 1], itemStarts[item + 1]) = (userStarts[user + 1] + 1, itemStarts[item + 1] + 1),
                (user, _) => seenStarts[user + 1]++);
            foreach (var starts in (int[][])[userStarts, itemStarts, seenStarts])
                for (int one = 1; one < starts.Length; one++)
                    starts[one] += starts[one - 1];
            memory.Grow(seenStarts[^1] * (long)sizeof(int));
            var seen = new int[seenStarts[^1]];
            int at = 0;
            Pairs((_, _) => { }, (_, item) => seen[at++] = item);

            Side Start(IDataHandle sorted, int[] starts, string other)
            {
                var byOne = new SortedPairs(sorted, starts, other, r => (float)((r - average) / spread));
                disposables.Add(byOne);
                return new(byOne, _options.Factors, Ridge(byOne), hasBias: true);
            }

            return new(Start(byUser, userStarts, "Item"), Start(byUser.Sort("Item"), itemStarts, "User"),
                seenStarts, seen, disposables);
        }
        catch
        {
            foreach (var disposable in disposables)
                disposable.Dispose();
            throw;
        }
    }

    private double[] Ratings(ColumnBatch batch, long before)
        => TrainingRows.Numbers(batch, before, _ratingColumn,
            $"Leave out what was not rated before Fit: ITransform.DropMissing(\"{_ratingColumn}\").Apply(data). Do not fill it: a 0 would count as a bad rating.");

    /// <summary>The part of the prediction that is learned. It leaves out who or what is unknown, as the model does.</summary>
    private static double Predict(Side users, Side items, int user, int item)
    {
        double sum = 0;
        if (user >= 0 && item >= 0)
            for (int i = 0; i < users.FactorCount; i++)
                sum += users[user][i] * items[item][i];
        return sum + (user < 0 ? 0 : users[user][^1]) + (item < 0 ? 0 : items[item][^1]);
    }

    private Interactions ReadValidation(IDataHandle data, IdList users, IdList items, CancellationToken ct)
    {
        var validation = new Interactions();
        try
        {
            foreach (var (batch, before) in TrainingRows.Read(data, Columns, "validation", ct))
            {
                var ratings = Ratings(batch, before);
                validation.Add(new(users.Find(batch, _userColumn), items.Find(batch, _itemColumn), ratings, batch.Rows));
            }
            return validation;
        }
        catch
        {
            validation.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The penalty grows with the root of the count of ratings. If it was the same for all, those with many ratings would
    /// hardly be held back, and with more data the best strength would be another. In proportion to the count, it would
    /// not hold back those with few ratings, and one rating of 5 would put an item at the top of every list.
    /// </summary>
    private double[] Ridge(IPairRows rows)
    {
        var ridge = new double[rows.Count];
        for (int one = 0; one < ridge.Length; one++)
            ridge[one] = _options.L2Regularization * Math.Sqrt(rows.Starts[one + 1] - rows.Starts[one]);
        return ridge;
    }
}
