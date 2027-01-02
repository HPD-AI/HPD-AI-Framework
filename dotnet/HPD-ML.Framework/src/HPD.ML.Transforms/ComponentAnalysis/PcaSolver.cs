namespace HPD.ML.Transforms;

using System.Buffers;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using static HPD.ML.Transforms.SymmetricMatrix;

/// <summary>
/// Finds the principal components. The work is cut into parts by the size of the data and never by the number of cores,
/// and the parts are put together in order, so the result is the same to the last bit on any number of cores.
/// </summary>
/// <remarks>
/// There are three ways, all exact to seven digits or more. Only a component with less than a millionth of the variance of
/// the first one has fewer exact digits.
/// <list type="bullet">
/// <item>As many rows as values, or more: the eigenvectors of the covariance matrix.</item>
/// <item>Fewer rows than values: the same from the products of the rows with each other, which is a smaller matrix.</item>
/// <item>Many of both, and few components wanted: search for these alone, without such a matrix.</item>
/// </list>
/// </remarks>
/// <param name="cores">How many cores to use, or -1 for all.</param>
internal sealed class PcaSolver(FeatureRows rows, Action<ProgressEvent> report, CancellationToken ct, int cores = -1)
{
    /// <summary>The largest matrix that is made: 800 MB, as much again for its eigenvectors, and minutes of work.</summary>
    internal const int LargestMatrix = 10_000;

    /// <summary>The most components that are searched for without a matrix.</summary>
    internal const int LargestSearch = 1_000;

    private const int RowsAtOnce = 8 * Strips.Depth;
    private const double Epsilon = 2.220446049250313e-16;

    private readonly int _n = rows.Count, _d = rows.Length;
    private readonly ParallelOptions _parallel = new() { CancellationToken = ct, MaxDegreeOfParallelism = cores };

    /// <param name="components">How many are wanted, or null for as many as keep a share of the variance.</param>
    public PcaParameters Solve(int? components, double share)
    {
        int size = Math.Min(_n, _d);
        if (size > LargestMatrix && components is not <= LargestSearch)
            throw new InvalidOperationException(
                $"Column '{rows.ColumnName}' has {_n} rows of {_d} values. Where both are above {LargestMatrix}, PCA can only find a " +
                $"given number of components: set {nameof(PcaOptions)}.{nameof(PcaOptions.Components)} to at most {LargestSearch}.");

        if (components is { } count && IsSearchFaster(_n, _d, count))
            return Search(count);
        return _n >= _d ? FromCovariance(components, share) : FromRowProducts(components, share);
    }

    /// <summary>
    /// Guesses the number of multiplications, with the factors measured. The step from a matrix to its eigenvectors also
    /// waits for memory, which is counted in.
    /// </summary>
    internal static bool IsSearchFaster(int rowCount, int length, int components)
    {
        double numbers = (double)rowCount * length, size = Math.Min(rowCount, length);
        return size > LargestMatrix
            || (size > 1_000 && components <= size / 4
                && 60 * numbers * components < numbers * size / 2 + 12 * size * size * size);
    }

    // ── Covariance ─────────────────────────────────────────────

    /// <summary>
    /// The mean of some rows, and the products of their distances to it. Two of these can be joined without the rows, so
    /// one pass is enough, and large values that are close together lose no digits.
    /// </summary>
    private sealed class Moments(int length)
    {
        public long Count;
        public readonly double[] Mean = new double[Strips.RoundUp(length)];
        public readonly SymmetricMatrix Products = new(length);

        /// <summary>Takes in the mean of more rows, whose own products are or will be added.</summary>
        public void Join(long count, double[] mean, ParallelOptions options)
        {
            long all = Count + count;
            var distance = new double[mean.Length];
            for (int i = 0; i < mean.Length; i++)
            {
                distance[i] = mean[i] - Mean[i];
                Mean[i] += distance[i] * count / all;
            }
            if (Count > 0)
                Products.AddOuter((double)Count * count / all, distance, options);
            Count = all;
        }
    }

    private PcaParameters FromCovariance(int? components, double share)
    {
        // Narrow data: every part of the rows gets a matrix of its own. Wide data: these would not fit in memory, and one
        // matrix is large enough to keep all cores busy.
        int parts = _d > 512 ? 1 : (int)Math.Clamp(_n / 4096L, 1, 32);
        var total = rows.IsHeld ? GatherHeld(parts) : GatherInOrder(parts);

        total.Products.Mirror();
        int kept = 0;
        var (values, vectors) = total.Products.Eigen(all => kept = HowMany(all, components, share), _parallel);
        return Result(total.Mean, vectors, values[..kept], values.Sum());
    }

    private int Start(int part, int parts) => (int)((long)_n * part / parts);

    private Moments GatherHeld(int parts)
    {
        var moments = new Moments[parts];
        bool isUsable = true;
        For(parts > 1, parts, _parallel, part =>
        {
            var some = new Moments(_d);
            var options = parts > 1 ? new ParallelOptions { MaxDegreeOfParallelism = 1 } : _parallel;
            var buffer = new double[RowsAtOnce * some.Products.Stride];
            int end = Start(part + 1, parts);
            for (int from = Start(part, parts); from < end && Volatile.Read(ref isUsable); from += RowsAtOnce)
            {
                if (ct.IsCancellationRequested)
                    return;
                if (!Add(some, rows.Values, from, Math.Min(RowsAtOnce, end - from), buffer, options))
                    Volatile.Write(ref isUsable, false);
            }
            moments[part] = some;
        });
        ct.ThrowIfCancellationRequested();
        if (!isUsable)
            throw rows.FindProblem();

        var total = moments[0];
        for (int i = 1; i < parts; i++)
        {
            Take(total, moments[i]);
            moments[i] = null!;
        }
        return total;
    }

    /// <summary>The same parts and chunks as for rows that are held, one after another, so with the same result.</summary>
    private Moments GatherInOrder(int parts)
    {
        Moments? total = null;
        var some = new Moments(_d);
        var buffer = new double[RowsAtOnce * some.Products.Stride];
        int part = 0;
        foreach (var (values, first, count) in rows.Chunks(from =>
        {
            int end = 1;
            while (Start(end, parts) <= from)
                end++;
            return Math.Min(RowsAtOnce, Start(end, parts) - from);
        }))
        {
            ct.ThrowIfCancellationRequested();
            if (!Add(some, values, 0, count, buffer, _parallel))
                throw rows.FindProblem(values, 0, count, first)!;
            if (first + count < Start(part + 1, parts))
                continue;
            if (total is null)
                total = some;
            else
                Take(total, some);
            if (++part < parts)
                some = new Moments(_d);
        }
        return total!;
    }

    private void Take(Moments total, Moments more)
    {
        total.Products.Add(more.Products);
        total.Join(more.Count, more.Mean, _parallel);
    }

    /// <summary>False if a value cannot be used.</summary>
    private bool Add(Moments moments, float[] values, int from, int count, double[] buffer, ParallelOptions options)
    {
        var mean = new double[moments.Mean.Length];
        if (!AddSums(values, from, count, mean))
            return false;
        for (int i = 0; i < _d; i++)
            mean[i] /= count;

        int stride = moments.Products.Stride, parts = (count + Strips.Depth - 1) / Strips.Depth;
        For(stride > 512 && options.MaxDegreeOfParallelism != 1, parts, options, part =>
        {
            int start = part * Strips.Depth;
            for (int r = start; r < Math.Min(count, start + Strips.Depth); r++)
            {
                var row = values.AsSpan((from + r) * _d, _d);
                for (int i = 0; i < _d; i += Strips.Width)
                    Strips.Subtract(row[i..Math.Min(_d, i + Strips.Width)], mean.AsSpan(i),
                        buffer.AsSpan(start * stride + i * Strips.Depth + (r - start) * Strips.Width, Strips.Width));
            }
        });
        moments.Products.AddSquare(buffer, count, options);
        moments.Join(count, mean, options);
        return true;
    }

    /// <summary>Adds up rows. False if one has a value that is no finite number.</summary>
    private bool AddSums(float[] values, int from, int count, double[] sums)
    {
        for (int r = from; r < from + count; r++)
            Strips.Add(values.AsSpan(r * _d, _d), sums);
        foreach (double sum in sums)
            if (!double.IsFinite(sum)) // finite floats never add up to infinity in a double
                return false;
        return true;
    }

    // ── Products of rows ───────────────────────────────────────

    /// <summary>
    /// If x are the centered rows, x · xᵀ has the same eigenvalues as xᵀ · x, and xᵀ turns its eigenvectors into the components.
    /// </summary>
    private PcaParameters FromRowProducts(int? components, double share)
    {
        var mean = Mean();
        var products = new SymmetricMatrix(_n);
        int parts = RowsAtOnce / Strips.Depth;
        // The products are added up some values of all rows at a time. Where the rows are read again, one pass collects as
        // many such blocks of values as there is room for, and they are added in the same order.
        int blocks = (_d + RowsAtOnce - 1) / RowsAtOnce;
        int atOnce = rows.IsHeld ? 1 : (int)Math.Clamp(
            AllRows.Most(BatchPool.Shared) / 2 / (RowsAtOnce * (long)products.Stride * sizeof(double)), 1, blocks);
        var buffers = new double[atOnce][];
        for (int i = 0; i < atOnce; i++)
            buffers[i] = new double[RowsAtOnce * products.Stride];
        for (int block = 0; block < blocks; block += atOnce)
        {
            int some = Math.Min(atOnce, blocks - block);
            foreach (var (numbers, at, first, count) in rows.Parts(from => SearchRows(_n - from)))
            {
                ct.ThrowIfCancellationRequested();
                for (int i = 0; i < some; i++)
                {
                    int from = (block + i) * RowsAtOnce, wide = Math.Min(RowsAtOnce, _d - from);
                    var buffer = buffers[i];
                    For(true, parts, _parallel, part =>
                    {
                        int start = part * Strips.Depth, depth = Math.Min(Strips.Depth, wide - start);
                        if (depth > 0)
                            Turned(numbers, at, count, from + start, depth, mean, buffer.AsSpan(start * products.Stride), first);
                    });
                }
            }
            for (int i = 0; i < some; i++)
                products.AddSquare(buffers[i], Math.Min(RowsAtOnce, _d - (block + i) * RowsAtOnce), _parallel);
        }

        products.Mirror();
        int kept = 0;
        var (values, vectors) = products.Eigen(all => kept = HowMany(all, components, share), _parallel);

        int width = Strips.RoundUp(kept), length = Strips.RoundUp(_d);
        var result = new double[width * length];
        var factors = ToStrips(vectors, _n);
        foreach (var (numbers, at, first, count) in rows.Parts(from => SearchRows(_n - from)))
        {
            ct.ThrowIfCancellationRequested();
            AddTurnedProduct(numbers, at, count, mean, factors, first, Strips.RoundUp(_n), width, result);
        }

        // A component along which nothing varies comes out as rounding errors. Any direction that is left will do.
        var directions = FromStrips(result, length, kept, _d);
        var basis = new List<double[]>(kept);
        for (int i = 0; i < kept; i++)
            if (values[i] <= 0 || !TryAdd(basis, directions[i], 1e-6))
                AddAnyDirection(basis);
        return Result(mean, [.. basis], values[..kept], values.Sum());
    }

    private double[] Mean()
    {
        int parts = Math.Clamp(_n / RowsAtOnce, 1, 32);
        var sums = new double[parts][];
        for (int part = 0; part < parts; part++)
            sums[part] = new double[Strips.RoundUp(_d)];
        bool isUsable = true;
        if (rows.IsHeld)
        {
            For(parts > 1, parts, _parallel, part =>
            {
                int from = Start(part, parts);
                if (!AddSums(rows.Values, from, Start(part + 1, parts) - from, sums[part]))
                    Volatile.Write(ref isUsable, false);
            });
            if (!isUsable)
                throw rows.FindProblem();
        }
        else
            foreach (var (values, first, part, count) in PartsInOrder(parts))
                if (!AddSums(values, 0, count, sums[part]))
                    throw rows.FindProblem(values, 0, count, first)!;

        var mean = sums[0];
        for (int part = 1; part < parts; part++)
            for (int i = 0; i < mean.Length; i++)
                mean[i] += sums[part][i];
        for (int i = 0; i < mean.Length; i++)
            mean[i] /= _n;
        return mean;
    }

    // ── Products with the centered rows x, never kept as a whole ──

    /// <summary>Some values of some rows, centered, as strips in which a row of the data is a column.</summary>
    private void Turned(float[] values, int row, int count, int value, int depth, double[] mean, Span<double> strips, int column = 0)
    {
        for (int r = 0; r < count; r++)
        {
            var from = values.AsSpan((row + r) * _d + value, depth);
            var to = strips[((column + r) / Strips.Width * Strips.Width * Strips.Depth + (column + r) % Strips.Width)..];
            for (int i = 0, at = 0; i < depth; i++, at += Strips.Width)
                to[at] = from[i] - mean[value + i];
        }
    }

    /// <summary>result = x · vectors, for some rows. All matrices are strips, and <paramref name="width"/> columns wide.</summary>
    private void Product(float[] values, int from, int count, double[] mean, double[] vectors, int width, double[] result, int resultLength)
    {
        Array.Clear(result);
        int length = Strips.RoundUp(_d);
        For(true, (count + Strips.Depth - 1) / Strips.Depth, _parallel, part =>
        {
            int first = part * Strips.Depth, some = Math.Min(Strips.Depth, count - first);
            var buffer = ArrayPool<double>.Shared.Rent(Strips.Depth * Strips.Depth);
            Array.Clear(buffer);
            for (int value = 0; value < _d; value += Strips.Depth)
            {
                int depth = Math.Min(Strips.Depth, _d - value);
                Turned(values, from + first, some, value, depth, mean, buffer);
                for (int c = 0; c < width; c += Strips.Width)
                    for (int r = 0; r < some; r += Strips.Width)
                        Strips.AddProduct(
                            buffer.AsSpan(r * Strips.Depth), vectors.AsSpan(c * length + value * Strips.Width), depth,
                            result.AsSpan(c * resultLength + (first + r) * Strips.Width), Strips.Width);
            }
            ArrayPool<double>.Shared.Return(buffer);
        });
    }

    /// <summary>result += xᵀ · factors, for some rows, whose factors start at <paramref name="factor"/>.</summary>
    private void AddTurnedProduct(
        float[] values, int from, int count, double[] mean, double[] factors, int factor, int factorsLength, int width, double[] result)
    {
        int length = Strips.RoundUp(_d);
        For(true, (_d + Strips.Depth - 1) / Strips.Depth, _parallel, part =>
        {
            int first = part * Strips.Depth, some = Math.Min(Strips.Depth, _d - first);
            var buffer = ArrayPool<double>.Shared.Rent(Strips.Depth * Strips.Depth);
            Array.Clear(buffer);
            for (int row = 0; row < count; row += Strips.Depth)
            {
                int depth = Math.Min(Strips.Depth, count - row);
                for (int r = 0; r < depth; r++)
                    for (int i = 0; i < some; i += Strips.Width)
                        Strips.Subtract(
                            values.AsSpan((from + row + r) * _d + first + i, Math.Min(Strips.Width, some - i)), mean.AsSpan(first + i),
                            buffer.AsSpan(i * Strips.Depth + r * Strips.Width, Strips.Width));
                for (int c = 0; c < width; c += Strips.Width)
                    for (int i = 0; i < some; i += Strips.Width)
                        Strips.AddProduct(
                            buffer.AsSpan(i * Strips.Depth), factors.AsSpan(c * factorsLength + (factor + row) * Strips.Width), depth,
                            result.AsSpan(c * length + (first + i) * Strips.Width), Strips.Width);
            }
            ArrayPool<double>.Shared.Return(buffer);
        });
    }

    private static double[] ToStrips(double[][] vectors, int length)
    {
        int rowsInStrip = Strips.RoundUp(length);
        var strips = new double[(long)Strips.RoundUp(vectors.Length) * rowsInStrip];
        for (int c = 0; c < vectors.Length; c++)
            for (int i = 0, at = Strips.At(0, c, rowsInStrip); i < length; i++, at += Strips.Width)
                strips[at] = vectors[c][i];
        return strips;
    }

    private static double[][] FromStrips(double[] strips, int rowsInStrip, int count, int length)
    {
        var vectors = new double[count][];
        for (int c = 0; c < count; c++)
        {
            vectors[c] = new double[length];
            for (int i = 0, at = Strips.At(0, c, rowsInStrip); i < length; i++, at += Strips.Width)
                vectors[c][i] = strips[at];
        }
        return vectors;
    }

    // ── Search ─────────────────────────────────────────────────

    private const int RowsInSearch = 32 * Strips.Depth;
    private const int MostSteps = 300;

    /// <summary>
    /// Builds a small space that holds the wanted directions (Krylov): it starts with random ones, finds the best
    /// components within the space, and adds what the covariance does to them that the space does not hold yet. It ends
    /// when nothing worth mentioning is left, unlike the usual randomized methods, which end after a fixed number of steps.
    /// </summary>
    internal PcaParameters Search(int wanted)
    {
        var mean = Mean();
        double total = SumOfSquares(mean);
        if (total <= 0)
            throw NothingVaries();

        int start = Math.Min(wanted + 10, Math.Min(_n, _d));
        int largest = Math.Min(Math.Min(4 * wanted + 100, wanted + 330), _d);
        var random = new Random(1); // the end result does not depend on it, except for its last digits
        var space = new List<double[]>();
        while (space.Count < start)
        {
            var direction = new double[_d];
            for (int i = 0; i < _d; i++)
                direction[i] = random.NextDouble() - 0.5;
            TryAdd(space, direction, 1e-6);
        }

        var moved = new List<double[]>(); // the covariance times each direction of the space
        for (int step = 0; step < MostSteps; step++)
        {
            ct.ThrowIfCancellationRequested();
            moved.AddRange(TimesCovariance([.. space[moved.Count..]], mean));

            var inside = new SymmetricMatrix(space.Count);
            For(true, space.Count, _parallel, i =>
            {
                for (int j = i; j < space.Count; j++)
                    inside.Values[i * inside.Stride + j] = Dot(space[i], moved[j]);
            });
            inside.Mirror();
            int keep = Math.Min(space.Count, wanted + 10 + (largest - wanted - 10) / 4);
            bool isFull = space.Count >= largest;
            var (values, mixes) = inside.Eigen(_ => isFull ? keep : wanted, _parallel);

            var best = Mix(space, mixes);
            var bestMoved = Mix(moved, mixes);
            var rest = new double[wanted][];
            var errors = new double[wanted];
            For(true, wanted, _parallel, i =>
            {
                rest[i] = [.. bestMoved[i]];
                AddScaled(rest[i], -values[i], best[i]);
                errors[i] = Math.Sqrt(Dot(rest[i], rest[i])) / Math.Max(values[i], 1e-6 * values[0]);
            });
            report(new ProgressEvent { Epoch = step, MetricName = "LargestError", MetricValue = errors.Max() });

            int[] open = [.. Enumerable.Range(0, wanted).Where(i => errors[i] > 1e-7)];
            if (open.Length == 0 || space.Count == _d)
                return Result(mean, best[..wanted], [.. values[..wanted].Select(v => v <= Negligible(values[0], _d) ? 0 : v)], total);

            if (isFull)
                (space, moved) = ([.. best], [.. bestMoved]);
            int before = space.Count;
            foreach (var direction in Orthogonal(space, [.. open.Take(Math.Max(16, largest - before)).Select(i => rest[i])]))
                TryAdd(space, direction, 1e-6, before);
            if (space.Count == before) // only rounding errors are left
                AddAnyDirection(space);
        }
        throw new InvalidOperationException(
            $"PCA could not tell the {wanted} most important components of column '{rows.ColumnName}' from the others: the " +
            $"rows vary about equally in too many directions. Ask for another number of {nameof(PcaOptions.Components)}.");
    }

    /// <summary>xᵀ · (x · v) for each v.</summary>
    private double[][] TimesCovariance(double[][] vectors, double[] mean)
    {
        int width = Strips.RoundUp(vectors.Length), length = Strips.RoundUp(_d);
        var right = ToStrips(vectors, _d);
        var result = new double[(long)width * length];
        var middle = new double[width * RowsInSearch];
        foreach (var (values, at, _, count) in rows.Parts(from => Math.Min(RowsInSearch, SearchRows(_n - from))))
        {
            ct.ThrowIfCancellationRequested();
            Product(values, at, count, mean, right, width, middle, RowsInSearch);
            AddTurnedProduct(values, at, count, mean, middle, 0, RowsInSearch, width, result);
        }
        return FromStrips(result, length, vectors.Length, _d);
    }

    /// <summary>How much all values vary together.</summary>
    private double SumOfSquares(double[] mean)
    {
        int parts = Math.Clamp(_n / RowsAtOnce, 1, 32);
        var sums = new double[parts];
        void Add(float[] values, int at, int count, int part, double[] centered)
        {
            for (int r = at; r < at + count; r++)
            {
                Strips.Subtract(values.AsSpan(r * _d, _d), mean, centered);
                sums[part] += Dot(centered, centered);
            }
        }
        if (rows.IsHeld)
            For(parts > 1, parts, _parallel, part =>
            {
                int from = Start(part, parts);
                Add(rows.Values, from, Start(part + 1, parts) - from, part, new double[_d]);
            });
        else
        {
            var centered = new double[_d];
            foreach (var (values, _, part, count) in PartsInOrder(parts))
            {
                ct.ThrowIfCancellationRequested();
                Add(values, 0, count, part, centered);
            }
        }
        return sums.Sum();
    }

    /// <summary>Rows that are read again, cut where the parts of all rows end.</summary>
    private IEnumerable<(float[] Values, int First, int Part, int Count)> PartsInOrder(int parts)
    {
        int part = 0, room = rows.RowsAtHand;
        foreach (var (values, first, count) in rows.Chunks(from =>
        {
            int end = 1;
            while (Start(end, parts) <= from)
                end++;
            return Math.Min(room, Start(end, parts) - from);
        }))
        {
            while (Start(part + 1, parts) <= first)
                part++;
            yield return (values, first, part, count);
        }
    }

    /// <summary>
    /// How many rows are multiplied next: a whole number of <see cref="Strips.Depth"/> until the end, so that every sum
    /// adds its terms in the same order however they are cut.
    /// </summary>
    private int SearchRows(int left)
        => Math.Min(left, rows.IsHeld ? left : Math.Max(Strips.Depth, Math.Min(RowsInSearch, rows.RowsAtHand / Strips.Depth * Strips.Depth)));

    private double[][] Mix(List<double[]> vectors, double[][] mixes)
    {
        var mixed = new double[mixes.Length][];
        For(true, mixes.Length, _parallel, i =>
        {
            mixed[i] = new double[_d];
            for (int j = 0; j < vectors.Count; j++)
                AddScaled(mixed[i], mixes[i][j], vectors[j]);
        });
        return mixed;
    }

    // ── Directions ─────────────────────────────────────────────

    /// <summary>
    /// Takes away from each vector what the basis holds, on all cores. The vectors are scaled to length 1 first, and one of
    /// which almost nothing is left becomes 0.
    /// </summary>
    private double[][] Orthogonal(List<double[]> basis, double[][] vectors)
    {
        For(true, vectors.Length, _parallel, i =>
        {
            double length = Math.Sqrt(Dot(vectors[i], vectors[i]));
            if (length > 0)
                for (int j = 0; j < vectors[i].Length; j++)
                    vectors[i][j] /= length;
            TakeAway(basis, vectors[i], 0);
            if (Dot(vectors[i], vectors[i]) < 1e-12)
                Array.Clear(vectors[i]);
        });
        return vectors;
    }

    /// <summary>Twice, because the first time leaves rounding errors that are large next to a short rest.</summary>
    private static void TakeAway(List<double[]> basis, double[] vector, int first)
    {
        for (int time = 0; time < 2; time++)
            for (int i = first; i < basis.Count; i++)
                AddScaled(vector, -Dot(basis[i], vector), basis[i]);
    }

    /// <summary>
    /// Adds a vector's direction, at right angles to the basis. False if less than <paramref name="least"/> of it is left.
    /// </summary>
    /// <param name="first">The vector is known to be at right angles to those before.</param>
    private static bool TryAdd(List<double[]> basis, double[] vector, double least, int first = 0)
    {
        double before = Math.Sqrt(Dot(vector, vector));
        TakeAway(basis, vector, first);
        double length = Math.Sqrt(Dot(vector, vector));
        if (!(length > least * before))
            return false;
        for (int i = 0; i < vector.Length; i++)
            vector[i] /= length;
        basis.Add(vector);
        return true;
    }

    /// <summary>Along one of the input values, one of which must be far enough from all that the basis holds.</summary>
    private void AddAnyDirection(List<double[]> basis)
    {
        double least = Math.Sqrt((_d - basis.Count) / (double)_d) / 2;
        for (int i = 0; i < _d; i++)
        {
            var axis = new double[_d];
            axis[i] = 1;
            if (TryAdd(basis, axis, least))
                return;
        }
        throw new InvalidOperationException("There is no other direction left.");
    }

    // ── Result ─────────────────────────────────────────────────

    /// <summary>Sets eigenvalues that are only rounding errors to 0, and tells how many components are kept.</summary>
    private int HowMany(double[] values, int? components, double share)
    {
        double negligible = Negligible(values[0], values.Length);
        for (int i = 0; i < values.Length; i++)
            if (values[i] <= negligible)
                values[i] = 0;
        double total = values.Sum();
        if (total <= 0)
            throw NothingVaries();
        if (components is { } wanted)
            return wanted;

        double kept = 0;
        for (int i = 0; i < values.Length; i++)
        {
            kept += values[i];
            if (kept >= share * total * (1 - 1e-12)) // a share that is met exactly is met, whatever the rounding
                return i + 1;
        }
        return values.Length;
    }

    private static double Negligible(double largest, int size) => largest * size * Epsilon;

    private InvalidOperationException NothingVaries() => new(
        $"PCA cannot learn from column '{rows.ColumnName}': all {_n} rows have the same values, so there is no direction in which they vary.");

    private PcaParameters Result(double[] mean, double[][] components, double[] sums, double total)
    {
        foreach (var component in components)
            FixSign(component);
        double[] variance = [.. sums.Select(s => s / (_n - 1))];
        double[] ratio = [.. sums.Select(s => s / total)];
        report(new ProgressEvent { MetricName = "ExplainedVarianceRatio", MetricValue = ratio.Sum() });
        return new PcaParameters(mean[.._d], components, variance, ratio);
    }

    /// <summary>
    /// A direction and its opposite are equally right. The largest weight is made positive, and of several that are equally
    /// large the first one, so that rounding does not decide.
    /// </summary>
    internal static void FixSign(double[] component)
    {
        double largest = component.Max(Math.Abs);
        if (component.First(w => Math.Abs(w) >= largest * (1 - 1e-5)) < 0)
            for (int i = 0; i < component.Length; i++)
                component[i] = -component[i];
    }
}
