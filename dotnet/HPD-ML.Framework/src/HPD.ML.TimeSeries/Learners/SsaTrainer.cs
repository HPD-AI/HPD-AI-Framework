namespace HPD.ML.TimeSeries;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// A series, whose values can be passed over as often as needed: in one array where it is held, and otherwise read again
/// some thousands at a time.
/// </summary>
internal sealed class SsaSeries(int length, Func<IEnumerable<ReadOnlyMemory<double>>> chunks)
{
    public SsaSeries(double[] values) : this(values.Length, () => [values]) { }

    public int Length => length;

    /// <summary>
    /// The first <paramref name="n"/> values in stretches, one after another. Each starts with the last
    /// <paramref name="carried"/> values of the one before it, so that every run of so many and one more is whole in one.
    /// </summary>
    public IEnumerable<ReadOnlyMemory<double>> Stretches(int n, int carried)
    {
        var buffer = Array.Empty<double>();
        int kept = 0, seen = 0;
        foreach (var chunk in chunks())
        {
            int take = Math.Min(chunk.Length, n - seen);
            seen += take;
            if (kept == 0)
            {
                // Nothing to put before it, so it is not copied.
                yield return chunk[..take];
                if (seen == n)
                    yield break;
                kept = Math.Min(carried, take);
                if (buffer.Length < kept)
                    buffer = new double[kept];
                chunk.Span[(take - kept)..take].CopyTo(buffer);
                continue;
            }
            if (buffer.Length < kept + take)
                Array.Resize(ref buffer, kept + take);
            chunk.Span[..take].CopyTo(buffer.AsSpan(kept));
            int length = kept + take;
            yield return buffer.AsMemory(0, length);
            if (seen == n)
                yield break;
            kept = Math.Min(carried, length);
            buffer.AsSpan(length - kept, kept).CopyTo(buffer);
        }
    }
}

/// <summary>
/// Shared SSA training logic: materialize series → build trajectory matrix → SVD → AR coefficients.
/// Used by both SsaAnomalyLearner and SsaForecastingLearner.
/// </summary>
internal static class SsaTrainer
{
    public static double[] MaterializeSeries(IDataHandle data, string inputColumn, CancellationToken ct)
        => Array.ConvertAll(data.ReadSingles(inputColumn, ct: ct), value => (double)value);

    /// <summary>Reads the series of a column, which is held where it fits and read again where it does not, and trains on it.</summary>
    public static SsaModelParameters Fit(
        IDataHandle data, string inputColumn, int windowSize, int seriesLength, int rank, int horizon, CancellationToken ct)
    {
        using var rows = TrainingRows<byte>.Read(
            data, inputColumn, null, null, (_, batch) => batch.ReadSingles(inputColumn), ct, bytesPerRow: sizeof(double));
        var series = rows.Features is { } held
            ? new SsaSeries(Array.ConvertAll(held.Values, value => (double)value))
            : new SsaSeries(rows.Count, () => rows.InOrder().Select(block =>
            {
                var values = new double[block.Count];
                for (int i = 0; i < values.Length; i++)
                    values[i] = block[i][0];
                return (ReadOnlyMemory<double>)values;
            }));
        return Train(series, windowSize, seriesLength, rank, horizon, ct);
    }

    public static SsaModelParameters Train(
        double[] series,
        int windowSize,
        int seriesLength,
        int rank,
        int horizon,
        CancellationToken ct)
        => Train(new SsaSeries(series), windowSize, seriesLength, rank, horizon, ct);

    private static SsaModelParameters Train(
        SsaSeries series,
        int windowSize,
        int seriesLength,
        int rank,
        int horizon,
        CancellationToken ct)
    {
        int n = seriesLength > 0 ? Math.Min(seriesLength, series.Length) : series.Length;
        int L = windowSize;

        if (rank < 0 || rank >= L)
            throw new ArgumentOutOfRangeException(nameof(rank), $"The rank is from 1 to the window less 1 ({L - 1}), or 0.");
        if (n < L + 1)
            throw new ArgumentException($"Series length ({n}) must be at least windowSize + 1 ({L + 1}).");

        var (eigenvalues, eigenvectors) = Decompose(series, n, L, ct);

        // The end of the series: what is held back to choose the rank, and the window that the model starts from.
        int held = Math.Max(Math.Min(Math.Min(n / 4, MostHeldBack), n - L - 1), 0);
        var tail = Tail(series, n, held + L);
        int selectedRank = rank > 0 ? rank : ChooseRank(series, n, L, held, tail, horizon, eigenvectors, ct);
        var alpha = Recurrence(eigenvectors, L, selectedRank)
            ?? throw new InvalidOperationException($"No recurrence follows from {selectedRank} patterns of this series. Ask for fewer.");

        // How far off the recurrence is, one step ahead, on the series itself.
        double squares = 0;
        foreach (var stretch in series.Stretches(n, L - 1))
        {
            var values = stretch.Span;
            for (int t = L - 1; t < values.Length; t++)
            {
                double predicted = 0;
                for (int j = 0; j < L - 1; j++)
                    predicted += alpha[j] * values[t - (L - 1) + j];
                squares += (values[t] - predicted) * (values[t] - predicted);
            }
        }

        // Initial state vector
        var lastWindow = tail[^L..];
        var stateVec = new double[selectedRank];
        for (int k = 0; k < selectedRank; k++)
        {
            double dot = 0;
            for (int i = 0; i < L; i++)
                dot += eigenvectors[k * L + i] * lastWindow[i];
            stateVec[k] = dot;
        }

        var singularVals = new double[selectedRank];
        for (int k = 0; k < selectedRank; k++)
            singularVals[k] = Math.Sqrt(Math.Max(eigenvalues[k], 0));

        var eigenvectorSubset = new double[selectedRank * L];
        Array.Copy(eigenvectors, 0, eigenvectorSubset, 0, selectedRank * L);

        return new SsaModelParameters(L, n, selectedRank, alpha, eigenvectorSubset, singularVals, stateVec, squares / (n - L + 1));
    }

    private const int MostHeldBack = 1_000, MostStarts = 200, LongestTried = 100;

    /// <summary>The patterns of the first <paramref name="n"/> values: of their windows of <paramref name="L"/>.</summary>
    private static (double[] eigenvalues, double[] eigenvectors) Decompose(SsaSeries series, int n, int L, CancellationToken ct)
    {
        // SVD of the trajectory (Hankel) matrix by way of its covariance: eigenvectors of (1/K) X Xᵀ.
        int K = n - L + 1;
        var cov = new double[L * L];
        // Each sum adds the windows in their order, however they are cut into stretches.
        foreach (var stretch in series.Stretches(n, L - 1))
        {
            var values = stretch.Span;
            for (int i = 0; i < L; i++)
                for (int j = 0; j <= i; j++)
                {
                    ct.ThrowIfCancellationRequested();
                    double sum = cov[i * L + j];
                    for (int k = 0; k < values.Length - L + 1; k++)
                        sum += values[k + i] * values[k + j];
                    cov[i * L + j] = sum;
                }
        }
        for (int i = 0; i < L; i++)
            for (int j = 0; j <= i; j++)
                cov[j * L + i] = cov[i * L + j] /= K;

        return EigenDecompose(cov, L, ct);
    }

    /// <summary>
    /// The coefficients that give the next value from the L-1 before it, for the strongest <paramref name="rank"/>
    /// patterns, or null where those give none.
    /// </summary>
    private static double[]? Recurrence(double[] eigenvectors, int L, int rank)
    {
        double denominator = 1.0;
        for (int k = 0; k < rank; k++)
        {
            double last = eigenvectors[k * L + (L - 1)];
            denominator -= last * last;
        }

        if (denominator < 1e-10)
            return null;

        var alpha = new double[L - 1];
        for (int j = 0; j < L - 1; j++)
        {
            double sum = 0;
            for (int k = 0; k < rank; k++)
                sum += eigenvectors[k * L + (L - 1)] * eigenvectors[k * L + j];
            alpha[j] = sum / denominator;
        }

        return alpha;
    }

    /// <summary>
    /// Holds back the end of the series, and takes the rank that forecasts it best, as far ahead as the model will be
    /// asked to. The strength of a pattern alone does not say this: the level of a series is usually far stronger than
    /// what moves about it. A rank has to do well twice, learned from what comes before the end and learned from all,
    /// since some are good on one part of a series and far off on a little more of it.
    /// </summary>
    private static int ChooseRank(
        SsaSeries series, int n, int L, int held, double[] tail, int horizon, double[] allEigenvectors, CancellationToken ct)
    {
        if (held < 1)
            return 1; // too short to hold anything back

        var (_, earlierEigenvectors) = Decompose(series, n - held, L, ct);
        int ahead = Math.Clamp(horizon, 1, Math.Min(held, LongestTried));

        int best = 1;
        double least = double.PositiveInfinity;
        for (int rank = 1; rank < L; rank++)
        {
            ct.ThrowIfCancellationRequested();
            if (Recurrence(earlierEigenvectors, L, rank) is not { } earlier
                || Recurrence(allEigenvectors, L, rank) is not { } all)
                continue;

            double squares = Misses(tail, tail.Length, held, ahead, earlier) + Misses(tail, tail.Length, held, ahead, all);

            // More patterns have to be clearly better: of two that do as well, the simpler one.
            if (squares < least * 0.999)
                (best, least) = (rank, squares);
        }

        return best;
    }

    /// <summary>The last <paramref name="count"/> of the first <paramref name="n"/> values.</summary>
    private static double[] Tail(SsaSeries series, int n, int count)
    {
        var tail = new double[count];
        int first = n - count, at = 0;
        foreach (var chunk in series.Stretches(n, 0))
        {
            var values = chunk.Span;
            for (int i = Math.Max(first - at, 0); i < values.Length; i++)
                tail[at + i - first] = values[i];
            at += values.Length;
        }
        return tail;
    }

    /// <summary>The squared errors of forecasting into the last <paramref name="held"/> values, from many starts.</summary>
    private static double Misses(double[] series, int n, int held, int ahead, double[] alpha)
    {
        int order = alpha.Length;
        int step = Math.Max(1, (held - ahead + 1) / MostStarts);
        var window = new double[order + ahead];
        double squares = 0;
        for (int start = n - held; start + ahead <= n; start += step)
        {
            Array.Copy(series, start - order, window, 0, order);
            for (int h = 0; h < ahead; h++)
            {
                double predicted = 0;
                for (int j = 0; j < order; j++)
                    predicted += alpha[j] * window[h + j];
                window[order + h] = predicted;
                double error = series[start + h] - predicted;
                squares += error * error;
            }
        }

        return squares;
    }

    internal static (double[] eigenvalues, double[] eigenvectors) EigenDecompose(double[] cov, int n, CancellationToken ct)
    {
        var eigenvalues = new double[n];
        var eigenvectors = new double[n * n];

        for (int i = 0; i < n; i++)
            eigenvectors[i * n + i] = 1.0;

        var A = (double[])cov.Clone();

        // Jacobi rotations
        for (int sweep = 0; sweep < 100; sweep++)
        {
            double offDiag = 0;
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                    offDiag += A[i * n + j] * A[i * n + j];

            if (offDiag < 1e-20) break;

            for (int p = 0; p < n - 1; p++)
            {
                ct.ThrowIfCancellationRequested();
                for (int q = p + 1; q < n; q++)
                {
                    if (Math.Abs(A[p * n + q]) < 1e-15) continue;

                    double tau = (A[q * n + q] - A[p * n + p]) / (2 * A[p * n + q]);
                    // Where tau is 0 the turn is by 45 degrees, not by none.
                    double t = (tau < 0 ? -1 : 1) / (Math.Abs(tau) + Math.Sqrt(1 + tau * tau));
                    double c = 1.0 / Math.Sqrt(1 + t * t);
                    double s = t * c;

                    double app = A[p * n + p], aqq = A[q * n + q], apq = A[p * n + q];
                    A[p * n + p] = c * c * app - 2 * s * c * apq + s * s * aqq;
                    A[q * n + q] = s * s * app + 2 * s * c * apq + c * c * aqq;
                    A[p * n + q] = 0;
                    A[q * n + p] = 0;

                    for (int i = 0; i < n; i++)
                    {
                        if (i == p || i == q) continue;
                        double aip = A[i * n + p], aiq = A[i * n + q];
                        A[i * n + p] = c * aip - s * aiq;
                        A[p * n + i] = A[i * n + p];
                        A[i * n + q] = s * aip + c * aiq;
                        A[q * n + i] = A[i * n + q];
                    }

                    for (int i = 0; i < n; i++)
                    {
                        double vip = eigenvectors[p * n + i], viq = eigenvectors[q * n + i];
                        eigenvectors[p * n + i] = c * vip - s * viq;
                        eigenvectors[q * n + i] = s * vip + c * viq;
                    }
                }
            }
        }

        for (int i = 0; i < n; i++)
            eigenvalues[i] = A[i * n + i];

        // Sort by eigenvalue descending
        var indices = Enumerable.Range(0, n).OrderByDescending(i => eigenvalues[i]).ToArray();
        var sortedEvals = indices.Select(i => eigenvalues[i]).ToArray();
        var sortedEvecs = new double[n * n];
        for (int k = 0; k < n; k++)
            for (int i = 0; i < n; i++)
                sortedEvecs[k * n + i] = eigenvectors[indices[k] * n + i];

        return (sortedEvals, sortedEvecs);
    }
}
