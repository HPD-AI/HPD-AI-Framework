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
public sealed class MatrixFactorizationLearner : ILearner, IRequiresColumns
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

    private ColumnRequirement[] Columns
        => [new(_userColumn, ColumnKind.Id), new(_itemColumn, ColumnKind.Id), new(_ratingColumn, ColumnKind.Number)];

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => Columns;

    public ISchema GetOutputSchema(ISchema inputSchema) => RecommendationScoringTransform.OutputSchema(inputSchema);

    /// <summary>
    /// With validation data, training also stops once the error on it has not gone down for a few rounds, and gives the
    /// round with the lowest error.
    /// </summary>
    public IModel Fit(LearnerInput input) => Fit(input, CancellationToken.None);

    public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default)
        => Task.Run(() => Fit(input, ct), ct);

    private IModel Fit(LearnerInput input, CancellationToken ct)
    {
        input.RefuseInitialModel(this);
        input.RefuseLabelNamedLikeOutput(this, _ratingColumn);
        using var either = input.Environment is { CancellationToken: { CanBeCanceled: true } other }
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, other) : null;
        ct = either?.Token ?? ct;

        var (rows, ratings) = Read(input.TrainData, "training", ct);
        var (userIds, userPlaces) = IdList.Collect(rows, _userColumn);
        var (itemIds, itemPlaces) = IdList.Collect(rows, _itemColumn);

        // Everything is learned from ratings with the average 0 and the usual distance 1, so that the regularization
        // means the same for all units.
        double average = ratings.Average();
        double spread = Math.Sqrt(ratings.Average(r => (r - average) * (r - average)));
        if (spread == 0)
            spread = 1;
        var pairs = Pairs.ByUser(userPlaces, userIds.Count, itemPlaces, itemIds.Count,
            Array.ConvertAll(ratings, r => (float)((r - average) / spread)));

        Side Start(Pairs rows) => new(rows, _options.Factors, Ridge(rows), hasBias: true);
        Side users = Start(pairs), items = Start(pairs.Turn(itemIds.Count));

        var validation = input.ValidationData is { } data ? ReadValidation(data, userIds, itemIds, ct) : null;
        double best = double.PositiveInfinity;
        (double[] Users, double[] Items)? kept = null;
        int worse = 0;
        Factorization.Run(users, items, _options.Iterations, _options.ConvergenceTolerance,
            SeededRandom.Create(_options.Seed ?? input.Environment?.Seed), AlternatingLeastSquares.SolveRatings, ct,
            (round, loss, penalty) =>
            {
                if (validation is null)
                {
                    Report(round, "RMSE", Math.Sqrt(Math.Max(0, loss - penalty) / ratings.Length) * spread);
                    return true;
                }

                double error = Math.Sqrt(validation.Average(v =>
                {
                    double miss = v.Rating - average - spread * Predict(users, items, v.User, v.Item);
                    return miss * miss;
                }));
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

        var seen = pairs.AddUp();
        // The product of the factors is in units of the spread, so each side gets the root of it.
        double root = Math.Sqrt(spread);
        var parameters = new MatrixFactorizationParameters(
            userIds, itemIds, average, users.Biases(spread), items.Biases(spread),
            _options.Factors, users.Factors(root), items.Factors(root), seen.Starts, seen.Others);
        _progress.OnCompleted();
        return new Model(new RecommendationScoringTransform(parameters, _userColumn, _itemColumn), parameters);
    }

    private void Report(int round, string metric, double value)
        => _progress.OnNext(new ProgressEvent { Epoch = round, MetricName = metric, MetricValue = value });

    private (InMemoryDataHandle Rows, double[] Ratings) Read(IDataHandle data, string kind, CancellationToken ct)
    {
        var rows = TrainingRows.Read(data, Columns, kind, ct);
        return (rows, TrainingRows.Numbers(rows, _ratingColumn,
            $"Leave out what was not rated before Fit: ITransform.DropMissing(\"{_ratingColumn}\").Apply(data). Do not fill it: a 0 would count as a bad rating."));
    }

    /// <summary>The part of the prediction that is learned. It leaves out who or what is unknown, as the model does.</summary>
    private static double Predict(Side users, Side items, int user, int item)
    {
        double sum = 0;
        if (user >= 0 && item >= 0)
            for (int i = 0; i < users.FactorCount; i++)
                sum += users[user][i] * items[item][i];
        return sum + (user < 0 ? 0 : users[user][^1]) + (item < 0 ? 0 : items[item][^1]);
    }

    private (int User, int Item, double Rating)[] ReadValidation(IDataHandle data, IdList users, IdList items, CancellationToken ct)
    {
        var (rows, ratings) = Read(data, "validation", ct);
        var row = rows.Row(0);
        return [.. ratings.Select((rating, i) =>
        {
            row.MoveTo(i);
            return (users.Find(row, _userColumn), items.Find(row, _itemColumn), rating);
        })];
    }

    /// <summary>
    /// The penalty grows with the root of the count of ratings. If it was the same for all, those with many ratings would
    /// hardly be held back, and with more data the best strength would be another. In proportion to the count, it would
    /// not hold back those with few ratings, and one rating of 5 would put an item at the top of every list.
    /// </summary>
    private double[] Ridge(Pairs rows)
    {
        var ridge = new double[rows.Count];
        for (int one = 0; one < ridge.Length; one++)
            ridge[one] = _options.L2Regularization * Math.Sqrt(rows.Starts[one + 1] - rows.Starts[one]);
        return ridge;
    }
}
