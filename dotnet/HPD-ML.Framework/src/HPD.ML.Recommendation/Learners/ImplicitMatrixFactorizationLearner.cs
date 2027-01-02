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
public sealed class ImplicitMatrixFactorizationLearner : IFoldAware, IRequiresColumns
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

    public bool LearnsFromLabels => true;

    int IFoldAware.MostFoldsAtOnce => int.MaxValue;

    private ColumnRequirement[] Columns
        => [new(_userColumn, ColumnKind.Id), new(_itemColumn, ColumnKind.Id),
            .. _amountColumn is null ? Array.Empty<ColumnRequirement>() : [new(_amountColumn, ColumnKind.Number)]];

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => Columns;

    public DataSchema GetOutputSchema(DataSchema inputSchema) => RecommendationScoringTransform.OutputSchema(inputSchema);

    /// <summary>
    /// Validation data is not used: the loss on it says little about how good the lists of items are. The README shows
    /// how to measure those.
    /// </summary>
    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);
        if (_amountColumn is not null)
            input.RefuseLabelNamedLikeOutput(this, _amountColumn);

        var batches = TrainingRows.Read(input.TrainData, Columns, "training", ct);
        var userIds = IdList.For(input.TrainData.Schema, _userColumn);
        var itemIds = IdList.For(input.TrainData.Schema, _itemColumn);
        using var rows = new Interactions();
        double most = 0;
        foreach (var (batch, before) in batches)
        {
            var (amounts, none) = Amounts(batch, before);
            int[] who = userIds.Add(batch, _userColumn, none), what = itemIds.Add(batch, _itemColumn, none);
            if (none is not null)
            {
                who = [.. who.Where(p => p >= 0)];
                what = [.. what.Where(p => p >= 0)];
                amounts = [.. amounts.Where(a => a > 0)];
            }
            if (amounts.Length > 0)
                most = Math.Max(most, amounts.Max());
            rows.Add(new(who, what, amounts, amounts.Length));
        }
        if (rows.Count == 0)
            throw new InvalidOperationException($"Every row of '{_amountColumn}' is 0, so there is nothing to learn from.");

        using var training = rows.IsHeld
            ? Held(rows, most, userIds.Count, itemIds.Count, ct)
            : Sorted(rows, most, userIds.Count, itemIds.Count, ct);
        var (users, items) = (training.Users, training.Items);
        int count = training.SeenItems.Length;
        Factorization.Run(users, items, _options.Iterations, _options.ConvergenceTolerance,
            SeededRandom.Create(_options.Seed ?? input.Environment?.Seed), AlternatingLeastSquares.SolveChoices, ct,
            (round, loss, _) =>
            {
                _progress.OnNext(new ProgressEvent { Epoch = round, MetricName = "Loss", MetricValue = loss / count });
                return true;
            });

        var parameters = new ImplicitMatrixFactorizationParameters(
            userIds, itemIds, _options.Factors, users.Factors(1), items.Factors(1), training.SeenStarts, training.SeenItems);
        _progress.OnCompleted();
        return new Model(new RecommendationScoringTransform(parameters, _userColumn, _itemColumn), parameters, input.TrainData.Schema);
    }

    private TrainingPairs Held(Interactions rows, double most, int userCount, int itemCount, CancellationToken ct)
    {
        var all = rows.Blocks(ct).Single();

        // The average is over pairs, so that it is the weight of a usual pair and not of a usual row.
        var pairs = Pairs.ByUser(all.Users, userCount, all.Items, itemCount,
            Array.ConvertAll(all.Values, a => (float)(a / most))).AddUp();
        double toWeight = _options.ConfidenceWeight / pairs.Values.Average(v => (double)v);
        pairs = pairs with { Values = Array.ConvertAll(pairs.Values, v => Weight(v, toWeight)) };

        Side Start(Pairs rows, int others) => new(rows, _options.Factors, Ridge(rows, others), hasBias: false);
        return new(Start(pairs, itemCount), Start(pairs.Turn(itemCount), userCount), pairs.Starts, pairs.Others);
    }

    private static float Weight(double value, double toWeight) => (float)Math.Clamp(value * toWeight, 1e-9, 1e30);

    /// <summary>The same from disk: the rows of one pair are added up in the sorted rows, and those are then read in every round.</summary>
    private TrainingPairs Sorted(Interactions rows, double most, int userCount, int itemCount, CancellationToken ct)
    {
        var disposables = new List<IDisposable>();
        try
        {
            var pairs = new SpillTable(new DataSchema(
                [Interactions.Schema[0], Interactions.Schema[1], new DataField("Value", DataType.Float32)]));
            disposables.Add(pairs);
            var memory = BatchPool.Shared.Reserve();
            disposables.Add(memory);
            TrainingPairs.Room(memory, userCount, itemCount, _options.Factors);
            var userStarts = new int[userCount + 1];
            var itemStarts = new int[itemCount + 1];
            double total = 0;
            int count = 0;

            var (users, items, values) = (new int[4096], new int[4096], new float[4096]);
            int waiting = 0, user = -1, item = -1;
            double sum = 0;
            foreach (var batch in rows.Table.Sort("User", "Item").Batches(ct: ct))
                using (batch)
                {
                    var who = batch.Column<int>("User").Values;
                    var what = batch.Column<int>("Item").Values;
                    var amounts = batch.Column<double>("Value").Values;
                    for (int row = 0; row < batch.Rows; row++)
                    {
                        if (who[row] != user || what[row] != item)
                        {
                            Put();
                            (user, item, sum) = (who[row], what[row], 0);
                        }
                        sum += (float)(amounts[row] / most);
                    }
                }
            Put();
            Write();

            void Put()
            {
                if (user < 0)
                    return;
                float value = (float)sum;
                (users[waiting], items[waiting], values[waiting]) = (user, item, value);
                userStarts[user + 1]++;
                itemStarts[item + 1]++;
                total += value;
                count++;
                if (++waiting == users.Length)
                    Write();
            }

            void Write()
            {
                if (waiting == 0)
                    return;
                pairs.Add(new(pairs.Schema,
                [
                    ColumnData.From<int>(users.AsSpan(0, waiting), pool: BatchPool.Shared),
                    ColumnData.From<int>(items.AsSpan(0, waiting), pool: BatchPool.Shared),
                    ColumnData.From<float>(values.AsSpan(0, waiting), pool: BatchPool.Shared)
                ], waiting));
                waiting = 0;
            }

            double toWeight = _options.ConfidenceWeight / (total / count);
            // What the ridge grows with: each one's weights, in the order of its rows, on top of the count of all others.
            var userWeights = new double[userCount];
            var itemWeights = new double[itemCount];
            userWeights.AsSpan().Fill(itemCount);
            itemWeights.AsSpan().Fill(userCount);
            memory.Grow(count * (long)sizeof(int));
            var seen = new int[count];
            int at = 0;
            foreach (var batch in pairs.Batches(ct: ct))
                using (batch)
                {
                    var who = batch.Column<int>("User").Values;
                    var what = batch.Column<int>("Item").Values;
                    var added = batch.Column<float>("Value").Values;
                    for (int row = 0; row < batch.Rows; row++)
                    {
                        seen[at++] = what[row];
                        double weight = Weight(added[row], toWeight);
                        userWeights[who[row]] += weight;
                        itemWeights[what[row]] += weight;
                    }
                }

            Side Start(IDataHandle sorted, int[] starts, string other, double[] weights)
            {
                for (int one = 1; one < starts.Length; one++)
                    starts[one] += starts[one - 1];
                var byOne = new SortedPairs(sorted, starts, other, v => Weight(v, toWeight));
                disposables.Add(byOne);
                return new(byOne, _options.Factors,
                    Array.ConvertAll(weights, w => _options.L2Regularization * Math.Sqrt(w)), hasBias: false);
            }

            return new(
                Start(pairs, userStarts, "Item", userWeights), Start(pairs.Sort("Item"), itemStarts, "User", itemWeights),
                userStarts, seen, disposables);
        }
        catch
        {
            foreach (var disposable in disposables)
                disposable.Dispose();
            throw;
        }
    }

    /// <summary>
    /// The amount of each row of a batch, and which rows are 0, or null if none is. Someone who did something 0 times did
    /// not do it, so such a row is like one that is not there.
    /// </summary>
    private (double[] Amounts, bool[]? None) Amounts(ColumnBatch batch, long before)
    {
        if (_amountColumn is null)
        {
            var ones = new double[batch.Rows];
            Array.Fill(ones, 1);
            return (ones, null);
        }

        var amounts = TrainingRows.Numbers(batch, before, _amountColumn,
            $"Drop such rows before Fit: ITransform.DropMissing(\"{_amountColumn}\").Apply(data).");
        int negative = Array.FindIndex(amounts, a => a < 0);
        if (negative >= 0)
            throw new InvalidOperationException(
                $"Row {before + negative} of '{_amountColumn}' is {amounts[negative]}, but an amount says how often or how long, so it cannot be negative. " +
                "For ratings that can be bad, use ILearner.MatrixFactorization.");
        return (amounts, amounts.Contains(0) ? Array.ConvertAll(amounts, a => a == 0) : null);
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
