namespace HPD.ML.AnomalyDetection;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Options for <see cref="IsolationForestLearner"/>.</summary>
public sealed record IsolationForestOptions
{
    /// <summary>More trees give steadier scores, and take longer in proportion.</summary>
    public int NumberOfTrees { get; init; } = 100;

    /// <summary>
    /// The rows that each tree sees, drawn at random. All rows if there are fewer. Few are enough, and even better than
    /// many: odd rows stand out more clearly in a small sample.
    /// </summary>
    public int RowsPerTree { get; init; } = 256;

    /// <summary>
    /// The share of odd rows that you expect in the training data, above 0 and at most 0.5. The threshold is then set
    /// so that about this share of the training rows is odd. scikit-learn calls it contamination.
    /// </summary>
    public double? ExpectedShare { get; init; }

    /// <summary>
    /// A row is odd if its score is above this number, from 0 to 1. It is 0.5 if neither this nor
    /// <see cref="ExpectedShare"/> is set.
    /// </summary>
    public double? Threshold { get; init; }

    /// <summary>The same seed gives the same model for the same rows, on any number of cores.</summary>
    public int? Seed { get; init; }
}

/// <summary>
/// Isolation forest (Liu, Ting and Zhou, 2008). Each tree splits a few rows at random places until every row is alone.
/// An odd row is alone after a few splits, and the score comes from how many it takes on average.
/// </summary>
public sealed class IsolationForestLearner : ILearner, IRequiresColumns
{
    private const int ProgressReports = 10;
    private const int RowsInBlock = 512;

    private readonly string _featureColumn;
    private readonly IsolationForestOptions _options;
    private readonly ProgressSubject _progress = new();

    public IsolationForestLearner(string featureColumn = "Features", IsolationForestOptions? options = null)
    {
        _featureColumn = featureColumn;
        _options = options ?? new IsolationForestOptions();

        if (_options.NumberOfTrees < 1)
            throw Impossible(nameof(_options.NumberOfTrees), _options.NumberOfTrees, "must be at least 1. 100 is usual.");
        if (_options.RowsPerTree < 2)
            throw Impossible(nameof(_options.RowsPerTree), _options.RowsPerTree, "must be at least 2, because one row has nothing to be compared with. 256 is usual.");
        if (_options.ExpectedShare is not (null or (> 0 and <= 0.5)))
            throw Impossible(nameof(_options.ExpectedShare), _options.ExpectedShare, "must be above 0 and at most 0.5. For 1 odd row in 100 it is 0.01.");
        if (_options.Threshold is not (null or (>= 0 and <= 1)))
            throw Impossible(nameof(_options.Threshold), _options.Threshold, "must be between 0 and 1, as the score is. 0.5 is usual.");
        if (_options is { ExpectedShare: not null, Threshold: not null })
            throw new ArgumentException(
                $"Set {nameof(_options.ExpectedShare)} or {nameof(_options.Threshold)}, but not both: the share is used to compute the threshold.",
                nameof(options));

        static ArgumentOutOfRangeException Impossible(string option, object? value, string rule)
            => new(nameof(options), value, $"{option} {rule}");
    }

    /// <summary>MetricValue is the number of trees that are done.</summary>
    public IObservable<ProgressEvent> Progress => _progress;

    public bool LearnsFromLabels => false;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_featureColumn, ColumnKind.Features)];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => IsolationForestScoringTransform.OutputSchema(inputSchema);

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);

        using var rows = TrainingRows<byte>.Read(
            input.TrainData, _featureColumn, null, null,
            (block, _) => FeatureRows.CheckFinite(block.Values, block.Width, block.First, _featureColumn), ct);
        FeatureRows.CheckShape(rows.Count, rows.Width, _featureColumn);
        var trees = Grow(rows, ct);
        int rowsPerTree = Math.Min(_options.RowsPerTree, rows.Count);
        double threshold = _options.Threshold ?? 0.5;
        int passes = 1;
        if (_options.ExpectedShare is { } share)
        {
            // The threshold is an exact quantile of the scores of all rows. Where the scores do not fit, they are
            // counted, and computed again.
            var forest = new IsolationForestParameters(trees, rows.Width, rowsPerTree, threshold);
            using var ranks = Ranks.Find("An isolation forest with an ExpectedShare", sink =>
            {
                sink.Begin(1);
                Scores(forest, rows, sink, ct);
            }, (_, count) => [(long)((1 - share) * (count - 1)), Math.Min((long)((1 - share) * (count - 1)) + 1, count - 1)],
                bytesPerValue: sizeof(float), ct: ct);
            var around = ranks.Of(0);
            threshold = Between((1 - share) * (rows.Count - 1), around[0], around[1]);
            passes += ranks.Passes;
        }

        var parameters = new IsolationForestParameters(trees, rows.Width, rowsPerTree, threshold) { Rows = rows.Count, Passes = passes };
        _progress.OnCompleted();
        return new Model(new IsolationForestScoringTransform(parameters, _featureColumn), parameters, input.TrainData.Schema);
    }

    private IsolationTree[] Grow(TrainingRows<byte> rows, CancellationToken ct)
    {
        // Drawn, not counted up from the seed: forests with the seeds 1 and 2 would share most of their trees.
        var random = SeededRandom.Create(_options.Seed);
        var trees = new IsolationTree[_options.NumberOfTrees];
        var seeds = new int[trees.Length];
        for (int i = 0; i < seeds.Length; i++)
            seeds[i] = random.Next();

        // Rows that are not held are gathered for all trees at once: the samples are small.
        var source = rows.Features is { } held ? new FeatureRows(held) : null;
        Random[]? drawing = null;
        int[][]? samples = null;
        if (source is null)
        {
            drawing = [.. seeds.Select(seed => new Random(seed))];
            samples = [.. drawing.Select(r => IsolationTreeGrower.Sample(rows.Count, _options.RowsPerTree, r))];
            int[] wanted = [.. samples.SelectMany(s => s).Distinct().Order()];
            var placeOf = new Dictionary<int, int>(wanted.Length);
            for (int i = 0; i < wanted.Length; i++)
                placeOf[wanted[i]] = i;
            foreach (var sample in samples)
                for (int i = 0; i < sample.Length; i++)
                    sample[i] = placeOf[sample[i]];
            source = new(new FeatureMatrix(rows.Gather(wanted), wanted.Length, rows.Width));
        }

        int step = (trees.Length + ProgressReports - 1) / ProgressReports;
        for (int from = 0; from < trees.Length; from += step)
        {
            int to = Math.Min(from + step, trees.Length);
            Parallel.For(from, to, new ParallelOptions { CancellationToken = ct },
                i => trees[i] = samples is null
                    ? IsolationTreeGrower.Grow(source, _options.RowsPerTree, new Random(seeds[i]))
                    : IsolationTreeGrower.Grow(source, samples[i], drawing![i]));
            _progress.OnNext(new ProgressEvent { Epoch = from / step, MetricValue = to, MetricName = "Trees" });
        }
        return trees;
    }

    private static void Scores(IsolationForestParameters forest, TrainingRows<byte> rows, Ranks to, CancellationToken ct)
    {
        foreach (var stretch in rows.InOrder())
        {
            var scores = new float[stretch.Count];
            int blocks = (stretch.Count - 1) / RowsInBlock + 1;
            Parallel.For(0, blocks, new ParallelOptions { CancellationToken = ct }, block =>
            {
                int end = (int)Math.Min(stretch.Count, (block + 1L) * RowsInBlock);
                for (int i = block * RowsInBlock; i < end; i++)
                    scores[i] = forest.Score(stretch[i]);
            });
            to.Add(0, scores);
        }
    }

    /// <summary>
    /// The score below which the other rows lie, between two scores if it has to be. For 1 in 100 of 1000 different
    /// scores, exactly 10 are above it. Equal scores are never told apart, so there may be fewer.
    /// </summary>
    internal static double ThresholdFor(double share, float[] scores)
    {
        Array.Sort(scores);
        double place = (1 - share) * (scores.Length - 1);
        int below = (int)place;
        return Between(place, scores[below], scores[Math.Min(below + 1, scores.Length - 1)]);
    }

    private static double Between(double place, double low, double high) => low + (place - (long)place) * (high - low);
}
