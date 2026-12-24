namespace HPD.ML.Recommendation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Options for <see cref="ImplicitMatrixFactorizationLearner"/>.</summary>
public sealed record ImplicitMatrixFactorizationOptions
{
    /// <summary>
    /// The numbers that describe the taste of each user and the kind of each item. More can tell finer differences, and
    /// need more rows and time.
    /// </summary>
    public int Factors { get; init; } = 32;

    /// <summary>The most rounds of training. It stops before if a round no longer makes a difference.</summary>
    public int Iterations { get; init; } = 20;

    /// <summary>
    /// How strongly the model holds back, above 0. More is safer with few rows, less fits them more closely.
    /// The best value changes little with the number of rows. 0.5 to 2 is usual.
    /// </summary>
    public double L2Regularization { get; init; } = 1;

    /// <summary>
    /// How much more a pair in the data counts than one that is not there, above 0. If someone did not buy something, it
    /// says little, because perhaps they never saw it. With an amount column, this is for the average amount, and other
    /// amounts count in proportion. The paper calls it alpha.
    /// </summary>
    public double ConfidenceWeight { get; init; } = 5;

    /// <summary>
    /// Training stops once a round lowers the loss by less than this share. 0 runs all <see cref="Iterations"/>.
    /// </summary>
    public double ConvergenceTolerance { get; init; } = 1e-4;

    /// <summary>The same seed gives the same model for the same rows, on any number of cores.</summary>
    public int? Seed { get; init; }
}

/// <summary>
/// Matrix factorization of what people chose, without ratings (Hu, Koren and Volinsky, 2008). Every pair that is in the
/// data should have the score 1 and any other the score 0, but the first weigh more.
/// </summary>
public sealed class ImplicitMatrixFactorizationLearner : ILearner, IRequiresColumns
{
    private readonly string _userColumn, _itemColumn;
    private readonly string? _amountColumn;
    private readonly ImplicitMatrixFactorizationOptions _options;
    private readonly ProgressSubject _progress = new();

    public ImplicitMatrixFactorizationLearner(
        string userColumn, string itemColumn, string? amountColumn = null, ImplicitMatrixFactorizationOptions? options = null)
    {
        TrainingRows.CheckNames(userColumn, itemColumn, amountColumn);
        (_userColumn, _itemColumn, _amountColumn) = (userColumn, itemColumn, amountColumn);
        _options = options ?? new ImplicitMatrixFactorizationOptions();
        Factorization.CheckOptions(_options.Factors, _options.Iterations, _options.L2Regularization, _options.ConvergenceTolerance);
        if (!(_options.ConfidenceWeight > 0 && double.IsFinite(_options.ConfidenceWeight)))
            throw Factorization.Impossible("ConfidenceWeight", _options.ConfidenceWeight, "must be above 0. 1 to 40 is usual.");
    }

    /// <summary>MetricValue is the loss that training lowers, per pair in the data.</summary>
    public IObservable<ProgressEvent> Progress => _progress;

    private ColumnRequirement[] Columns
        => [new(_userColumn, ColumnKind.Id), new(_itemColumn, ColumnKind.Id),
            .. _amountColumn is null ? Array.Empty<ColumnRequirement>() : [new(_amountColumn, ColumnKind.Number)]];

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => Columns;

    public ISchema GetOutputSchema(ISchema inputSchema) => RecommendationScoringTransform.OutputSchema(inputSchema);

    /// <summary>
    /// Validation data is not used: the loss on it says little about how good the lists of items are. The README shows
    /// how to measure those.
    /// </summary>
    public IModel Fit(LearnerInput input) => Fit(input, CancellationToken.None);

    public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default)
        => Task.Run(() => Fit(input, ct), ct);

    private IModel Fit(LearnerInput input, CancellationToken ct)
    {
        input.RefuseInitialModel(this);
        if (_amountColumn is not null)
            input.RefuseLabelNamedLikeOutput(this, _amountColumn);
        using var either = input.Environment is { CancellationToken: { CanBeCanceled: true } other }
            ? CancellationTokenSource.CreateLinkedTokenSource(ct, other) : null;
        ct = either?.Token ?? ct;

        var rows = TrainingRows.Read(input.TrainData, Columns, "training", ct);
        var (amounts, none) = Amounts(rows);
        var (userIds, userPlaces) = IdList.Collect(rows, _userColumn, none);
        var (itemIds, itemPlaces) = IdList.Collect(rows, _itemColumn, none);
        if (none is not null)
        {
            userPlaces = [.. userPlaces.Where(p => p >= 0)];
            itemPlaces = [.. itemPlaces.Where(p => p >= 0)];
            amounts = [.. amounts.Where(a => a > 0)];
        }

        // The average is over pairs, so that it is the weight of a usual pair and not of a usual row.
        double most = amounts.Max();
        var pairs = Pairs.ByUser(userPlaces, userIds.Count, itemPlaces, itemIds.Count,
            Array.ConvertAll(amounts, a => (float)(a / most))).AddUp();
        double toWeight = _options.ConfidenceWeight / pairs.Values.Average(v => (double)v);
        pairs = pairs with { Values = Array.ConvertAll(pairs.Values, v => (float)Math.Clamp(v * toWeight, 1e-9, 1e30)) };

        Side Start(Pairs rows, int others) => new(rows, _options.Factors, Ridge(rows, others), hasBias: false);
        Side users = Start(pairs, itemIds.Count), items = Start(pairs.Turn(itemIds.Count), userIds.Count);
        Factorization.Run(users, items, _options.Iterations, _options.ConvergenceTolerance,
            SeededRandom.Create(_options.Seed ?? input.Environment?.Seed), AlternatingLeastSquares.SolveChoices, ct,
            (round, loss, _) =>
            {
                _progress.OnNext(new ProgressEvent { Epoch = round, MetricName = "Loss", MetricValue = loss / pairs.Others.Length });
                return true;
            });

        var parameters = new ImplicitMatrixFactorizationParameters(
            userIds, itemIds, _options.Factors, users.Factors(1), items.Factors(1), pairs.Starts, pairs.Others);
        _progress.OnCompleted();
        return new Model(new RecommendationScoringTransform(parameters, _userColumn, _itemColumn), parameters);
    }

    /// <summary>
    /// The amount of each row, and which rows are 0, or null if none is. Someone who did something 0 times did not do it,
    /// so such a row is like one that is not there.
    /// </summary>
    private (double[] Amounts, bool[]? None) Amounts(InMemoryDataHandle rows)
    {
        if (_amountColumn is null)
        {
            var ones = new double[checked((int)rows.RowCount!.Value)];
            Array.Fill(ones, 1);
            return (ones, null);
        }

        var amounts = TrainingRows.Numbers(rows, _amountColumn,
            $"Drop such rows before Fit: ITransform.DropMissing(\"{_amountColumn}\").Apply(data).");
        int negative = Array.FindIndex(amounts, a => a < 0);
        if (negative >= 0)
            throw new InvalidOperationException(
                $"Row {negative} of '{_amountColumn}' is {amounts[negative]}, but an amount says how often or how long, so it cannot be negative. " +
                "For ratings that can be bad, use ILearner.MatrixFactorization.");
        if (!amounts.Contains(0))
            return (amounts, null);
        return amounts.Any(a => a > 0)
            ? (amounts, Array.ConvertAll(amounts, a => a == 0))
            : throw new InvalidOperationException($"Every row of '{_amountColumn}' is 0, so there is nothing to learn from.");
    }

    /// <summary>
    /// The penalty grows with the root of what all squared errors of a user or an item weigh together. In proportion to
    /// it, or the same for all, the best strength for a small table is far from the best one for a large table.
    /// </summary>
    private double[] Ridge(Pairs rows, int others)
    {
        var ridge = new double[rows.Count];
        for (int one = 0; one < ridge.Length; one++)
        {
            double weight = others;
            for (int i = rows.Starts[one]; i < rows.Starts[one + 1]; i++)
                weight += rows.Values[i];
            ridge[one] = _options.L2Regularization * Math.Sqrt(weight);
        }
        return ridge;
    }
}
