namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using Seeded = HPD.ML.NeuralNetworks.SeededRandom;

/// <summary>How sure one can be that one model beats another.</summary>
public static class Compare
{
    /// <summary>
    /// Measures two models on the same test rows, and how far the difference between them depends on which rows those
    /// are. Both models predict the rows once. The rows are then drawn again with replacement, as many as there are,
    /// the same rows for both, and the metric is computed each time. <see cref="ModelComparison.Low"/> and
    /// <see cref="ModelComparison.High"/> hold the middle 95% of these differences (the percentile bootstrap).
    /// </summary>
    /// <remarks>
    /// <para>
    /// It measures the luck of which test rows one has, not how different another training run would be. It also
    /// cannot tell that the test rows are unlike the rows the models will meet. With few rows or groups, or few rows
    /// of one answer, the interval is too narrow: on made-up data it held the true difference 95 times in 100 from
    /// some hundred rows or 50 groups on, but 91 times with 30 rows and 89 times with 10 groups.
    /// </para>
    /// <para>
    /// A redraw on which the metric is not defined for either model, such as AUC of rows that are all yes, is left
    /// out for both and counted in <see cref="ModelComparison.UndefinedRedraws"/>. A metric of your own says so by NaN.
    /// </para>
    /// <para>
    /// The metrics of this library are computed on several threads without reading the predictions again. Any other
    /// transform is applied to a view of the drawn rows, one redraw at a time, which is much slower. It sees a group
    /// that was drawn twice as one group with every row twice.
    /// </para>
    /// </remarks>
    /// <param name="testData">Rows that neither model was trained on. Each model must give one row for each, in order.</param>
    /// <param name="metrics">A metric transform, such as <c>ITransform.BinaryClassificationMetrics("Churned")</c>.</param>
    /// <param name="metric">A column of the metrics, such as "AUC".</param>
    /// <param name="by">
    /// What is drawn. Default: single rows, or whole searches for a ranking metric. <see cref="SplitBy.Group"/> draws
    /// whole groups, for rows of one customer or patient that are not independent. <see cref="SplitBy.Label"/> draws
    /// as many rows of each answer as the test data has.
    /// </param>
    /// <param name="seed">The same seed gives the same result, on any number of cores. Default: another one every time.</param>
    /// <param name="redraws">How often the rows are drawn again, at least 100.</param>
    /// <exception cref="ArgumentException">
    /// There is no such metric, or <paramref name="by"/> is <see cref="SplitBy.Time"/>, or it would draw the rows of
    /// one search apart.
    /// </exception>
    /// <exception cref="InvalidOperationException">
    /// The metric is not defined on the test data, or on more than 1 redraw in 20, or there are fewer than two rows or
    /// groups to draw from.
    /// </exception>
    public static ModelComparison Models(
        IDataHandle testData,
        IModel modelA,
        IModel modelB,
        ITransform metrics,
        string metric,
        SplitBy? by = null,
        int? seed = null,
        int redraws = 1000,
        CancellationToken ct = default)
        => Models(testData, modelA, modelB, metrics, metric, by, seed, redraws, threads: -1, ct);

    internal static ModelComparison Models(
        IDataHandle testData, IModel modelA, IModel modelB, ITransform metrics, string metric,
        SplitBy? by, int? seed, int redraws, int threads, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(testData);
        ArgumentNullException.ThrowIfNull(modelA);
        ArgumentNullException.ThrowIfNull(modelB);
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentException.ThrowIfNullOrEmpty(metric);
        ArgumentOutOfRangeException.ThrowIfLessThan(redraws, 100);
        if (by?.Kind == SplitKind.Time)
            throw new ArgumentException(
                $"{by} says which rows are later, not which belong together, so rows cannot be drawn by it. " +
                "Leave it out, or use SplitBy.Group.", nameof(by));

        var rows = testData.Materialize();
        int count = checked((int)(rows.RowCount
            ?? throw new InvalidOperationException("Cannot compare on data with unknown row count.")));
        var predictionsA = modelA.Transform.Apply(rows);
        var predictionsB = modelB.Transform.Apply(rows);

        var redrawable = metrics as IRedrawable;
        if (redrawable is not null)
        {
            var names = metrics.GetOutputSchema(predictionsA.Schema).Columns.Select(c => c.Name).ToList();
            if (!names.Contains(metric))
                throw new ArgumentException(
                    $"There is no metric '{metric}'. There are: {string.Join(", ", names)}.", nameof(metric));
        }

        string? ranked = redrawable?.GroupColumn;
        if (ranked is not null)
        {
            if (by?.Kind == SplitKind.Label)
                throw new ArgumentException(
                    $"{by} draws single rows, but a ranking metric needs each search as a whole. " +
                    $"Leave it out to draw the searches of '{ranked}'.", nameof(by));
            by ??= SplitBy.Group(ranked);
        }

        // A metric of this library reads the predictions once. Any other one is given views of them.
        RedrawnMetric a, b;
        if (redrawable is not null)
        {
            a = redrawable.Prepare(predictionsA, metric);
            b = redrawable.Prepare(predictionsB, metric);
        }
        else
        {
            predictionsA = predictionsA.Materialize();
            predictionsB = predictionsB.Materialize();
            a = Applied(metrics, metric, predictionsA);
            b = Applied(metrics, metric, predictionsB);
            threads = 1; // a transform of your own need not be safe to call from several threads
        }
        if (a.Rows != count || b.Rows != count)
            throw new InvalidOperationException(
                $"Both models must give one row for each of the {count} test rows, but they give {a.Rows} and {b.Rows}.");

        var draw = Drawing.Of(rows, predictionsA, count, by, ranked);

        var once = new int[count];
        once.AsSpan().Fill(1);
        double valueA = a.Compute(once), valueB = b.Compute(once);
        if (double.IsNaN(valueA) || double.IsNaN(valueB))
            throw new InvalidOperationException(
                $"'{metric}' is not defined for model {(double.IsNaN(valueA) ? "A" : "B")} on the test data, " +
                "for example because all rows have the same answer. Use more rows or another metric.");

        int used = seed ?? Random.Shared.Next();
        var differences = new double[redraws];
        var options = new ParallelOptions { MaxDegreeOfParallelism = threads, CancellationToken = ct };
        Parallel.For(0, redraws, options, () => (Counts: new int[count], Units: draw.Buffer()), (redraw, _, buffers) =>
        {
            draw.Redraw(used, redraw, buffers.Units, buffers.Counts);
            differences[redraw] = b.Compute(buffers.Counts) - a.Compute(buffers.Counts);
            return buffers;
        }, _ => { });

        var defined = differences.Where(d => !double.IsNaN(d)).Order().ToArray();
        int undefined = redraws - defined.Length;
        if (undefined > redraws / 20)
            throw new InvalidOperationException(
                $"'{metric}' is not defined on {undefined} of {redraws} redraws of the test rows, so no interval can be trusted. " +
                "Use more test rows, especially of the rarer answer, or draw with SplitBy.Label.");

        return new ModelComparison(
            metric, valueA, valueB, valueB - valueA,
            Quantile(defined, 0.025), Quantile(defined, 0.975), redraws, undefined, used);
    }

    private static RedrawnMetric Applied(ITransform metrics, string metric, IDataHandle predictions)
    {
        int rows = checked((int)predictions.RowCount!.Value);
        return new RedrawnBy(rows, counts =>
        {
            var taken = new int[counts.Sum()];
            for (int row = 0, at = 0; row < counts.Length; row++)
                for (int i = 0; i < counts[row]; i++)
                    taken[at++] = row;
            return MetricHelpers.ReadMetric(metrics.Apply(new IndexedDataHandle(predictions, taken)), metric);
        });
    }

    /// <summary>Between the two nearest of the sorted values.</summary>
    private static double Quantile(double[] sorted, double share)
    {
        double place = (sorted.Length - 1) * share;
        int below = (int)place;
        return below + 1 < sorted.Length
            ? sorted[below] + (place - below) * (sorted[below + 1] - sorted[below])
            : sorted[below];
    }

    /// <summary>What a redraw draws from: single rows, whole groups, or the rows of each answer apart.</summary>
    private sealed class Drawing
    {
        private int _rows;
        private int[]? _groupOfRow;
        private int _groups;
        private int[][]? _strata;

        public static Drawing Of(IDataHandle testData, IDataHandle predictions, int count, SplitBy? by, string? ranked)
        {
            // A step of a model may be what makes the column.
            IDataHandle Holding(string column) => testData.Schema.FindByName(column) is null ? predictions : testData;

            var drawing = new Drawing { _rows = count };
            string what = "rows";
            int units = count;
            if (by is not null)
            {
                var values = Splitter.Groups(Holding(by.Column), count, by.Column);
                if (by.Kind == SplitKind.Group)
                {
                    (drawing._groupOfRow, drawing._groups) = (values.OfRow, values.Count);
                    (what, units) = ($"groups in '{by.Column}'", values.Count);
                    if (ranked is not null && ranked != by.Column)
                        CheckWhole(Splitter.Groups(Holding(ranked), count, ranked), values, by);
                }
                else
                {
                    var strata = values.Sizes().Select(size => new List<int>(size)).ToArray();
                    for (int row = 0; row < count; row++)
                        strata[values.OfRow[row]].Add(row);
                    drawing._strata = [.. strata.Select(s => s.ToArray())];
                }
            }
            if (units < 2)
                throw new InvalidOperationException(
                    $"There must be at least two {what} to draw from, but there {(units == 1 ? "is 1" : "are none")}.");
            return drawing;
        }

        private static void CheckWhole(Splitter.Grouping searches, Splitter.Grouping groups, SplitBy by)
        {
            var first = new int?[searches.Count];
            for (int row = 0; row < searches.OfRow.Length; row++)
                if ((first[searches.OfRow[row]] ??= groups.OfRow[row]) != groups.OfRow[row])
                    throw new ArgumentException(
                        $"{by} does not keep each search together: the rows of one search in '{searches.Column}' have " +
                        $"different values in '{by.Column}'. Leave it out, or use a column with one value for each search.",
                        nameof(by));
        }

        /// <summary>Room for the counts of the groups, one for each thread.</summary>
        public int[] Buffer() => new int[_groupOfRow is null ? 0 : _groups];

        /// <summary>Sets how often each row is taken. It depends on the seed and the number of the redraw alone.</summary>
        public void Redraw(int seed, int redraw, int[] groups, int[] counts)
        {
            if (_groupOfRow is { } groupOfRow)
            {
                Array.Clear(groups);
                ulong draw = Seeded.Draw(seed, (ulong)redraw, 0);
                for (int i = 0; i < groups.Length; i++)
                    groups[Below(draw, i, groups.Length)]++;
                for (int row = 0; row < counts.Length; row++)
                    counts[row] = groups[groupOfRow[row]];
                return;
            }

            Array.Clear(counts);
            if (_strata is null)
            {
                ulong draw = Seeded.Draw(seed, (ulong)redraw, 0);
                for (int i = 0; i < _rows; i++)
                    counts[Below(draw, i, _rows)]++;
                return;
            }
            for (int s = 0; s < _strata.Length; s++)
            {
                var stratum = _strata[s];
                ulong draw = Seeded.Draw(seed, (ulong)redraw, (ulong)s);
                for (int i = 0; i < stratum.Length; i++)
                    counts[stratum[Below(draw, i, stratum.Length)]]++;
            }
        }

        private static int Below(ulong draw, int position, int limit)
            => (int)Math.BigMul(Seeded.Bits(draw, (ulong)position), (ulong)limit, out _);
    }
}

/// <summary>What <see cref="Compare.Models(IDataHandle, IModel, IModel, ITransform, string, SplitBy?, int?, int, CancellationToken)"/> finds.</summary>
/// <param name="Metric">The metric that was compared.</param>
/// <param name="ValueA">The metric of model A on the test data.</param>
/// <param name="ValueB">The metric of model B on the test data.</param>
/// <param name="Difference">
/// <paramref name="ValueB"/> minus <paramref name="ValueA"/>. Above 0 means that B is higher, which is better for a
/// metric such as AUC and worse for an error such as RMSE.
/// </param>
/// <param name="Low">
/// The low end of the interval that holds 95% of the differences over the redraws. If it is above 0, or
/// <paramref name="High"/> below 0, the test rows are unlikely to have made the difference by luck. It says nothing of
/// how different another training run would be.
/// </param>
/// <param name="High">The high end of that interval.</param>
/// <param name="Redraws">How often the test rows were drawn again.</param>
/// <param name="UndefinedRedraws">How many redraws were left out, because the metric is not defined on them.</param>
/// <param name="Seed">Give it as <c>seed</c> to get the same result again.</param>
public sealed record ModelComparison(
    string Metric,
    double ValueA,
    double ValueB,
    double Difference,
    double Low,
    double High,
    int Redraws,
    int UndefinedRedraws,
    int Seed);
