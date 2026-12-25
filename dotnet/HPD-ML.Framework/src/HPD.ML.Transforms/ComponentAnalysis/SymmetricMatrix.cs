namespace HPD.ML.Transforms;

using System.Numerics;
using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

/// <summary>A large symmetric matrix, with rows that are whole strips long.</summary>
internal sealed class SymmetricMatrix(int size)
{
    /// <summary>Below this many numbers, starting other threads costs more than it saves.</summary>
    private const int WorthThreads = 100_000;

    public int Size => size;
    public int Stride { get; } = Strips.RoundUp(size);

    /// <summary>Row after row. Until <see cref="Mirror"/> only the blocks from the diagonal to the right count.</summary>
    public double[] Values { get; } = new double[(long)Strips.RoundUp(size) * Strips.RoundUp(size)];

    /// <summary>Adds aᵀ · a, where a comes in parts of <see cref="Strips.Depth"/> rows.</summary>
    /// <param name="parts">The parts one after another, each as strips.</param>
    /// <param name="rows">Of all parts together. Only the last part may have fewer.</param>
    public void AddSquare(double[] parts, int rows, ParallelOptions options)
    {
        int strips = Stride / Strips.Width, partSize = Strips.Depth * Stride;
        For(strips > 16, strips, options, i =>
        {
            for (int part = 0; part * Strips.Depth < rows; part++)
            {
                int depth = Math.Min(Strips.Depth, rows - part * Strips.Depth);
                ReadOnlySpan<double> Strip(int s) => parts.AsSpan(part * partSize + s * Strips.Depth * Strips.Width, depth * Strips.Width);
                for (int j = i; j < strips; j++)
                    Strips.AddProduct(Strip(i), Strip(j), depth, Values.AsSpan(i * Strips.Width * Stride + j * Strips.Width), Stride);
            }
        });
    }

    /// <summary>Adds factor · v · vᵀ.</summary>
    public void AddOuter(double factor, double[] v, ParallelOptions options)
        => For((long)size * size > WorthThreads, size, options, i =>
        {
            int from = i / Strips.Width * Strips.Width;
            AddScaled(Row(i)[from..], factor * v[i], v.AsSpan(from, size - from));
        });

    public void Add(SymmetricMatrix other)
        => TensorPrimitives.Add(Values, other.Values, Values);

    /// <summary>Copies what is above the diagonal below it.</summary>
    public void Mirror()
    {
        for (int i = 0; i < size; i += 64)
            for (int j = i; j < size; j += 64)
                for (int r = i; r < Math.Min(size, i + 64); r++)
                    for (int c = Math.Max(j, r + 1); c < Math.Min(size, j + 64); c++)
                        Values[(long)c * Stride + r] = Values[(long)r * Stride + c];
    }

    private Span<double> Row(int i) => Values.AsSpan(i * Stride, size);

    /// <summary>
    /// The eigenvalues, largest first, and the eigenvectors of the first ones. This uses up the matrix.
    /// </summary>
    /// <param name="keep">Tells, from all eigenvalues, how many vectors are wanted.</param>
    /// <remarks>
    /// The classical way: Householder reflections leave only the diagonal and the numbers beside it, and QL steps with
    /// implicit shifts remove those. See Golub and Van Loan, Matrix Computations, section 8.3.
    /// </remarks>
    public (double[] Values, double[][] Vectors) Eigen(Func<double[], int> keep, ParallelOptions options)
    {
        var diagonal = new double[size];
        var beside = new double[size];
        var factors = new double[size];
        Reduce(diagonal, beside, factors, options);

        var turned = new double[(long)Stride * size]; // strips, whose rows become the eigenvectors of the reduced matrix
        for (int i = 0; i < size; i++)
            turned[Strips.At(i, i, size)] = 1;
        RemoveBeside(diagonal, beside, turned, options);

        int[] order = [.. Enumerable.Range(0, size).OrderByDescending(i => diagonal[i])];
        double[] values = [.. order.Select(i => diagonal[i])];
        var vectors = new double[keep(values)][];
        For((long)size * size > WorthThreads, vectors.Length, options, v =>
        {
            var vector = new double[size];
            for (int i = 0; i < size; i++)
                vector[i] = turned[Strips.At(order[v], i, size)];
            for (int k = size - 3; k >= 0; k--)
            {
                if (factors[k] == 0) continue;
                var mirror = Row(k)[(k + 1)..];
                var part = vector.AsSpan(k + 1);
                AddScaled(part, -factors[k] * Dot(mirror, part), mirror);
            }
            vectors[v] = vector;
        });
        return (values, vectors);
    }

    /// <summary>
    /// Reflects the matrix step by step until only two diagonals are left. The reflection of step k stays in row k.
    /// Each step changes what remains by v · wᵀ + w · vᵀ and then multiplies it with the next v. Both happen in one walk
    /// through the memory, which is what takes the time.
    /// </summary>
    private void Reduce(double[] diagonal, double[] beside, double[] factors, ParallelOptions options)
    {
        double[] v = new double[size], w = new double[size], next = new double[size], product = new double[size];
        for (int k = 0; k < size; k++)
        {
            options.CancellationToken.ThrowIfCancellationRequested();
            var row = Row(k);
            if (k > 0) // v and w are of the step before
                for (int j = k; j < size; j++)
                    row[j] -= v[k] * w[j] + w[k] * v[j];
            diagonal[k] = row[k];
            if (k == size - 1)
                break;

            var x = row[(k + 1)..];
            double first = x[0], rest = Dot(x[1..], x[1..]);
            double factor = 0;
            beside[k] = first;
            if (rest > 0)
            {
                double length = Math.Sqrt(first * first + rest);
                double reflected = first >= 0 ? -length : length;
                factor = (reflected - first) / reflected;
                double scale = 1 / (first - reflected);
                for (int j = 1; j < x.Length; j++)
                    x[j] *= scale;
                x[0] = 1;
                beside[k] = reflected;
            }
            factors[k] = factor;
            Array.Clear(next);
            if (factor != 0)
                x.CopyTo(next.AsSpan(k + 1));

            int left = size - k - 1, start = k + 1;
            bool change = k > 0;
            const int rowsAtOnce = 32;
            For((long)left * left > WorthThreads, (left + rowsAtOnce - 1) / rowsAtOnce, options, block =>
            {
                for (int i = start + block * rowsAtOnce; i < Math.Min(size, start + (block + 1) * rowsAtOnce); i++)
                    product[i] = change
                        ? ChangeAndMultiply(Row(i)[start..], -v[i], w.AsSpan(start), -w[i], v.AsSpan(start), next.AsSpan(start))
                        : Dot(Row(i)[start..], next.AsSpan(start));
            });

            var now = next.AsSpan(start);
            double half = factor * factor / 2 * Dot(product.AsSpan(start), now);
            for (int j = start; j < size; j++)
                w[j] = factor * product[j] - half * next[j];
            (v, next) = (next, v);
        }
    }

    /// <summary>row += a · x + b · y, and then the product of row and z.</summary>
    private static double ChangeAndMultiply(
        Span<double> row, double a, ReadOnlySpan<double> x, double b, ReadOnlySpan<double> y, ReadOnlySpan<double> z)
    {
        x = x[..row.Length];
        y = y[..row.Length];
        z = z[..row.Length];
        ref double r0 = ref MemoryMarshal.GetReference(row), x0 = ref MemoryMarshal.GetReference(x),
            y0 = ref MemoryMarshal.GetReference(y), z0 = ref MemoryMarshal.GetReference(z);
        Vector<double> va = new(a), vb = new(b), sum0 = default, sum1 = default;
        nuint i = 0, count = (nuint)Vector<double>.Count, length = (nuint)row.Length;
        for (; i + 2 * count <= length; i += 2 * count)
        {
            var r = Vector.LoadUnsafe(ref r0, i) + va * Vector.LoadUnsafe(ref x0, i) + vb * Vector.LoadUnsafe(ref y0, i);
            r.StoreUnsafe(ref r0, i);
            sum0 += r * Vector.LoadUnsafe(ref z0, i);
            r = Vector.LoadUnsafe(ref r0, i + count) + va * Vector.LoadUnsafe(ref x0, i + count) + vb * Vector.LoadUnsafe(ref y0, i + count);
            r.StoreUnsafe(ref r0, i + count);
            sum1 += r * Vector.LoadUnsafe(ref z0, i + count);
        }
        double sum = Vector.Sum(sum0 + sum1);
        for (int j = (int)i; j < row.Length; j++)
        {
            row[j] += a * x[j] + b * y[j];
            sum += row[j] * z[j];
        }
        return sum;
    }

    /// <summary>
    /// QL steps, until nothing is left beside the diagonal. The rows of <paramref name="turned"/> make every turn as well.
    /// That is most of the work, so many turns are collected and then made for one strip after another, on all cores.
    /// </summary>
    private void RemoveBeside(double[] diagonal, double[] beside, double[] turned, ParallelOptions options)
    {
        var turns = new List<(int Row, double Cos, double Sin)>();
        int many = Math.Max(1024, 16 * size);
        // The reduction left rounding errors of about this size everywhere. Where the diagonal itself is no more than that,
        // as with columns that say the same, a number beside it is never small next to its neighbours.
        double noise = 0;
        for (int i = 0; i < size; i++)
            noise = Math.Max(noise, Epsilon * (Math.Abs(diagonal[i]) + Math.Abs(beside[i])));

        for (int l = 0; l < size; l++)
        {
            for (int step = 0; ; step++)
            {
                int m = l;
                for (; m < size - 1; m++)
                    if (Math.Abs(beside[m]) <= noise)
                        break;
                if (m == l)
                    break;
                if (step == 100)
                    throw new InvalidOperationException("The eigenvalues of the covariance matrix were not found.");

                double g = (diagonal[l + 1] - diagonal[l]) / (2 * beside[l]);
                g = diagonal[m] - diagonal[l] + beside[l] / (g + Math.CopySign(Math.Sqrt(g * g + 1), g));
                double cos = 1, sin = 1, moved = 0;
                int i = m - 1;
                for (; i >= l; i--)
                {
                    double f = sin * beside[i], b = cos * beside[i], r = Math.Sqrt(f * f + g * g);
                    beside[i + 1] = r;
                    if (r == 0) // the matrix falls into two parts here
                    {
                        diagonal[i + 1] -= moved;
                        beside[m] = 0;
                        break;
                    }
                    sin = f / r;
                    cos = g / r;
                    g = diagonal[i + 1] - moved;
                    r = (diagonal[i] - g) * sin + 2 * cos * b;
                    moved = sin * r;
                    diagonal[i + 1] = g + moved;
                    g = cos * r - b;
                    turns.Add((i, cos, sin));
                }
                if (i < l)
                {
                    diagonal[l] -= moved;
                    beside[l] = g;
                    beside[m] = 0;
                }
                if (turns.Count >= many)
                    Turn(turned, turns, options);
            }
        }
        Turn(turned, turns, options);
    }

    private const double Epsilon = 2.220446049250313e-16;

    private void Turn(double[] turned, List<(int Row, double Cos, double Sin)> turns, ParallelOptions options)
    {
        int strip = size * Strips.Width;
        For((long)turns.Count * size > WorthThreads, Stride / Strips.Width, options, s =>
            TurnRows(turned.AsSpan(s * strip, strip), CollectionsMarshal.AsSpan(turns)));
        turns.Clear();
    }

    /// <summary>
    /// Each turn mixes a row with the next one. Usually the row before has its turn after that, so it is kept at hand
    /// instead of being written and read again. A turn has to wait for the one before, so four vectors go side by side.
    /// </summary>
    private static void TurnRows(Span<double> strip, ReadOnlySpan<(int Row, double Cos, double Sin)> turns)
    {
        ref double first = ref MemoryMarshal.GetReference(strip);
        nuint count = (nuint)Vector<double>.Count;
        // With 8 numbers in a vector, two fill the row, and the others do the same work again.
        nuint second = count, third = 2 * count % Strips.Width, fourth = 3 * count % Strips.Width;
        for (nuint lane = 0; lane < Strips.Width; lane += 4 * count)
        {
            Vector<double> kept0 = default, kept1 = default, kept2 = default, kept3 = default;
            int keptRow = 0;
            bool isKept = false;
            foreach (var (row, cos, sin) in turns)
            {
                ref double low = ref Unsafe.Add(ref first, (nuint)row * Strips.Width + lane);
                ref double high = ref Unsafe.Add(ref low, Strips.Width);
                if (!isKept || row + 1 != keptRow)
                {
                    if (isKept)
                        Store(ref first, (nuint)keptRow * Strips.Width + lane, kept0, kept1, kept2, kept3);
                    isKept = true;
                    kept0 = Vector.LoadUnsafe(ref high);
                    kept1 = Vector.LoadUnsafe(ref high, second);
                    kept2 = Vector.LoadUnsafe(ref high, third);
                    kept3 = Vector.LoadUnsafe(ref high, fourth);
                }
                Vector<double> c = new(cos), s = new(sin);
                Vector<double> low0 = Vector.LoadUnsafe(ref low), low1 = Vector.LoadUnsafe(ref low, second),
                    low2 = Vector.LoadUnsafe(ref low, third), low3 = Vector.LoadUnsafe(ref low, fourth);
                Store(ref high, 0, s * low0 + c * kept0, s * low1 + c * kept1, s * low2 + c * kept2, s * low3 + c * kept3);
                kept0 = c * low0 - s * kept0;
                kept1 = c * low1 - s * kept1;
                kept2 = c * low2 - s * kept2;
                kept3 = c * low3 - s * kept3;
                keptRow = row;
            }
            if (isKept)
                Store(ref first, (nuint)keptRow * Strips.Width + lane, kept0, kept1, kept2, kept3);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static void Store(ref double to, nuint at, Vector<double> a, Vector<double> b, Vector<double> c, Vector<double> d)
        {
            nuint count = (nuint)Vector<double>.Count;
            a.StoreUnsafe(ref to, at);
            b.StoreUnsafe(ref to, at + count);
            c.StoreUnsafe(ref to, at + 2 * count % Strips.Width);
            d.StoreUnsafe(ref to, at + 3 * count % Strips.Width);
        }
    }

    /// <summary>
    /// The product of two vectors. The one of TensorPrimitives does not promise the same last digits in every run, because
    /// it does not say in which order it adds.
    /// </summary>
    public static double Dot(ReadOnlySpan<double> a, ReadOnlySpan<double> b)
    {
        b = b[..a.Length];
        ref double a0 = ref MemoryMarshal.GetReference(a), b0 = ref MemoryMarshal.GetReference(b);
        Vector<double> s0 = default, s1 = default, s2 = default, s3 = default;
        nuint i = 0, count = (nuint)Vector<double>.Count, length = (nuint)a.Length;
        for (; i + 4 * count <= length; i += 4 * count)
        {
            s0 += Vector.LoadUnsafe(ref a0, i) * Vector.LoadUnsafe(ref b0, i);
            s1 += Vector.LoadUnsafe(ref a0, i + count) * Vector.LoadUnsafe(ref b0, i + count);
            s2 += Vector.LoadUnsafe(ref a0, i + 2 * count) * Vector.LoadUnsafe(ref b0, i + 2 * count);
            s3 += Vector.LoadUnsafe(ref a0, i + 3 * count) * Vector.LoadUnsafe(ref b0, i + 3 * count);
        }
        double sum = Vector.Sum(s0 + s1 + (s2 + s3));
        for (int j = (int)i; j < a.Length; j++)
            sum += a[j] * b[j];
        return sum;
    }

    /// <summary>target += factor · x</summary>
    public static void AddScaled(Span<double> target, double factor, ReadOnlySpan<double> x)
    {
        x = x[..target.Length];
        ref double t0 = ref MemoryMarshal.GetReference(target), x0 = ref MemoryMarshal.GetReference(x);
        var f = new Vector<double>(factor);
        nuint i = 0, count = (nuint)Vector<double>.Count;
        for (; i + count <= (nuint)target.Length; i += count)
            (Vector.LoadUnsafe(ref t0, i) + f * Vector.LoadUnsafe(ref x0, i)).StoreUnsafe(ref t0, i);
        for (int j = (int)i; j < target.Length; j++)
            target[j] += factor * x[j];
    }

    public static void For(bool parallel, int count, ParallelOptions options, Action<int> body)
    {
        if (parallel && count > 1)
            Parallel.For(0, count, options, body);
        else
            for (int i = 0; i < count; i++)
                body(i);
    }
}
