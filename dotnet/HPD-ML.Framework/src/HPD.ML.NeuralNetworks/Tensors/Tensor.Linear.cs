namespace HPD.ML.NeuralNetworks;

// Linear algebra, made of other operations, so every engine has it.
//
// A matrix is the last two axes; axes before them are a batch, and each matrix of it is computed on its own. Every
// function loops over the rows or columns with While, so the recorded steps do not grow with the matrix, and the work
// grows with the cube of its size. No gradient goes through a loop: each gradient is a formula of matrices.
//
// Where the numbers allow no answer, everything about that matrix is NaN, and the other matrices of the batch are not
// touched. Float32 tells a singular matrix from a nearly singular one only roughly: an answer for a matrix close to
// singular can be far off, as with any float32 solver.
public sealed partial class Tensor
{
    // The gap between 1 and the next float.
    private const float Precision = 1.1920929e-7f;

    // Rotations stop long before this, unless something is wrong.
    private const int MostSweeps = 30;

    /// <summary>
    /// The lower triangular L with L * Transpose(L) = a, for a symmetric positive definite a of [.., n, n]. It takes the
    /// symmetric part, (a + Transpose(a)) / 2. NaN where the matrix is not positive definite, or so close to that as for
    /// <see cref="Solve"/>.
    /// </summary>
    public static Tensor Cholesky(Tensor a)
    {
        var (stack, lead, n) = Squares(a, nameof(Cholesky));
        var symmetric = (stack + Transpose(stack)) * 0.5f;
        Tensor rows = Down(n), columns = Across(n);

        var end = While(
            [symmetric, Counter()],
            s => s[1] < n,
            s =>
            {
                Tensor m = s[0], k = s[1];
                var here = Equal(columns, k);
                var column = Sum(Where(here, m, 0f), -1);
                var pivot = Sum(Where(Equal(rows, k), column, 0f), -2);
                var l = Where(GreaterOrEqual(rows, k), column / Sqrt(pivot), 0f);
                m = Where(columns > k, m - l * Transpose(l), m);
                return [Where(here, l, m), k + 1f];
            },
            n)[0];

        var lower = Where(GreaterOrEqual(rows, columns), end, 0f);
        var root = Diagonal(lower);
        var good = And(Min(root * root > Diagonal(symmetric) * (n * Precision), -2), Finite(stack));
        // With 1 on the diagonal, and two solves to see how close to singular it then is.
        var unit = NotZero(Sqrt(Abs(Diagonal(symmetric))));
        var probes = Probes(n);
        var half = Substitute(lower, Expand(probes * unit, [stack.Sizes[0], n, 2]), upper: false);
        var probed = Substitute(Transpose(lower), half, upper: true) * unit;
        good = And(good, WithinFloat(symmetric / unit / Transpose(unit), probed));
        var value = Where(good, lower, float.NaN);
        var matrix = Reshape(symmetric, [.. lead, n, n]);

        Tensor result = null!;
        result = Backward(Reshape(value, [.. lead, n, n]), [matrix], g =>
        {
            // L^-T * Phi(L^T * g) * L^-1, where Phi keeps the lower triangle and halves the diagonal.
            var l = Reshape(result, -1, n, n);
            var t = MatMul(Transpose(l), Where(GreaterOrEqual(rows, columns), Reshape(g, -1, n, n), 0f));
            var phi = Where(rows > columns, t, Where(Equal(rows, columns), t * 0.5f, 0f));
            var left = SolveTriangular(Transpose(l), phi, upper: true);
            var both = Transpose(SolveTriangular(Transpose(l), Transpose(left), upper: true));
            return [Reshape((both + Transpose(both)) * 0.5f, matrix.Sizes)];
        });
        return result;
    }

    /// <summary>
    /// x with a * x = b, for a triangular a of [.., n, n] and b of [.., n, m]. A vector is [n, 1]. Batches are repeated
    /// where needed. Only the named triangle of a is read. NaN where the diagonal has a 0.
    /// </summary>
    /// <param name="upper">Whether a is upper triangular, not lower.</param>
    public static Tensor SolveTriangular(Tensor a, Tensor b, bool upper = false)
    {
        var (left, right, lead, n, m) = Sides(a, b, nameof(SolveTriangular));
        Tensor rows = Down(n), columns = Across(n);
        var triangle = Where(upper ? LessOrEqual(rows, columns) : GreaterOrEqual(rows, columns), left, 0f);

        var value = Substitute(triangle, right, upper);
        var diagonal = Diagonal(triangle);
        value = Where(Min(And(Abs(diagonal), Finite(diagonal, keep: true)), -2), value, float.NaN);

        Tensor matrix = Reshape(left, [.. lead, n, n]), target = Reshape(right, [.. lead, n, m]);
        Tensor result = null!;
        result = Backward(Reshape(value, target.Sizes), [matrix, target], g =>
        {
            var forB = SolveTriangular(Transpose(matrix), g, !upper);
            var forA = -MatMul(forB, Transpose(result));
            var read = Where(upper ? LessOrEqual(rows, columns) : GreaterOrEqual(rows, columns), Reshape(forA, -1, n, n), 0f);
            return [Reshape(read, matrix.Sizes), forB];
        });
        return result;
    }

    /// <summary>
    /// x with a * x = b, for a of [.., n, n] and b of [.., n, m]. A vector is [n, 1]. Batches are repeated where needed.
    /// Rows are exchanged so that each step divides by the largest number (LU with partial pivoting). NaN where a is
    /// singular, or so close to it that float32 has hardly a digit of the answer: a condition of about 2e6 or more, not
    /// counting the units of rows and columns.
    /// </summary>
    public static Tensor Solve(Tensor a, Tensor b)
    {
        var (left, right, lead, n, m) = Sides(a, b, nameof(Solve));
        var (solved, _, _, good) = Eliminate(left, right);
        var value = Where(good, solved, float.NaN);

        Tensor matrix = Reshape(left, [.. lead, n, n]), target = Reshape(right, [.. lead, n, m]);
        Tensor result = null!;
        result = Backward(Reshape(value, target.Sizes), [matrix, target], g =>
        {
            var forB = Solve(Transpose(matrix), g);
            return [-MatMul(forB, Transpose(result)), forB];
        });
        return result;
    }

    /// <summary>The matrix that a of [.., n, n] multiplies to 1. NaN where a is singular, as for <see cref="Solve"/>.</summary>
    public static Tensor Inverse(Tensor a)
    {
        var (_, _, n) = Squares(a, nameof(Inverse));
        return Solve(a, Identity(n, n));
    }

    /// <summary>
    /// The sign of the determinant of a, 1 or -1, and the natural logarithm of its size, each of [.., 1], for a of
    /// [.., n, n]. Both are NaN where a is singular, as for <see cref="Solve"/>. The sign has no gradient.
    /// </summary>
    public static (Tensor Sign, Tensor LogAbs) LogDeterminant(Tensor a)
    {
        var (stack, lead, n) = Squares(a, nameof(LogDeterminant));
        var (_, diagonal, swaps, good) = Eliminate(stack, null);
        var negatives = Sum(diagonal < 0f, -2);
        var odd = negatives - Floor(negatives * 0.5f) * 2f;
        int[] sizes = [.. lead, 1];
        var sign = Reshape(Where(good, swaps * (1f - odd * 2f), float.NaN), sizes);
        var log = Reshape(Where(good, Sum(Log(Abs(diagonal)), -2), float.NaN), sizes);

        var result = Backward(log, [a], g => [Reshape(g, [.. lead, 1, 1]) * Inverse(Transpose(a))]);
        return (StopGradient(sign), result);
    }

    /// <summary>
    /// Q with orthonormal columns and upper triangular R with Q * R = a, for a of [.., m, n] with m at least n: Q is
    /// [.., m, n] and R [.., n, n], with a diagonal that is not below 0 (Householder reflections). NaN where a holds a
    /// number that is not finite. The gradient needs the columns of a to be independent, and is NaN where R has a 0 on its
    /// diagonal.
    /// </summary>
    public static (Tensor Q, Tensor R) QR(Tensor a)
    {
        var (stack, lead, m, n) = Matrices(a, nameof(QR));
        if (m < n)
            throw new ArgumentException($"QR needs at least as many rows as columns, but got {a}.");
        Tensor rows = Down(m), columns = Across(n);

        // One reflection for each column makes all below the diagonal 0. Its direction is kept in that column.
        var reflected = While(
            [stack, Fill(0, stack.Sizes), Counter()],
            s => s[2] < n,
            s =>
            {
                Tensor r = s[0], k = s[2];
                var here = Equal(columns, k);
                var atK = Equal(rows, k);
                var x = Where(GreaterOrEqual(rows, k), Sum(Where(here, r, 0f), -1), 0f);
                // Divided by the largest, the squares neither overflow nor vanish.
                var largest = Max(Abs(x), -2);
                var y = x / Where(Equal(largest, 0f), 1f, largest);
                var length = Sqrt(Sum(y * y, -2));
                var away = Where(-Sum(Where(atK, y, 0f), -2), -1f, 1f);
                var v = y + Where(atK, away * length, 0f);
                var u = Where(Equal(largest, 0f), 0f, v / Sqrt(Sum(v * v, -2)));
                return [r - u * (MatMul(Transpose(u), r) * 2f), Where(here, u, s[1]), k + 1f];
            },
            n);

        var directions = reflected[1];
        var q = While(
            [Expand(Identity(m, n), stack.Sizes), Counter()],
            s => s[1] < n,
            s =>
            {
                var u = Sum(Where(Equal(columns, (n - 1f) - s[1]), directions, 0f), -1);
                return [s[0] - u * (MatMul(Transpose(u), s[0]) * 2f), s[1] + 1f];
            },
            n)[0];

        var square = Where(LessOrEqual(Down(n), columns), Slice(reflected[0], 1, 0, n), 0f);
        var flip = Where(-Diagonal(square), -1f, 1f);
        var good = Finite(stack);
        Tensor matrix = Reshape(stack, [.. lead, m, n]);

        Tensor orthogonal = null!, triangle = null!;
        // With M = R * gR^T - gQ^T * Q, mirrored from its lower triangle: the gradient is (gQ + Q * M) * R^-T.
        Tensor Back(Tensor forQ, Tensor forR)
        {
            Tensor i = Down(n), j = Across(n);
            Tensor basis = Reshape(orthogonal, -1, m, n), r = Reshape(triangle, -1, n, n);
            var t = MatMul(r, Transpose(forR)) - MatMul(Transpose(forQ), basis);
            var mirrored = Where(GreaterOrEqual(i, j), t, Transpose(t));
            var inner = forQ + MatMul(basis, mirrored);
            return Reshape(Transpose(SolveTriangular(r, Transpose(inner), upper: true)), matrix.Sizes);
        }

        orthogonal = Backward(
            Reshape(Where(good, q * Transpose(flip), float.NaN), [.. lead, m, n]), [matrix],
            g => [Back(Reshape(g, -1, m, n), Fill(0, stack.Sizes[0], n, n))]);
        triangle = Backward(
            Reshape(Where(good, square * flip, float.NaN), [.. lead, n, n]), [matrix],
            g => [Back(Fill(0, stack.Sizes[0], m, n), Where(LessOrEqual(Down(n), Across(n)), Reshape(g, -1, n, n), 0f))]);
        return (orthogonal, triangle);
    }

    /// <summary>
    /// The eigenvalues of a symmetric matrix of [.., n, n], from smallest to largest as [.., n], and its eigenvectors as
    /// the columns of [.., n, n] (Jacobi rotations). It takes the symmetric part, (a + Transpose(a)) / 2. NaN where a
    /// holds a number that is not finite. The values have a gradient, which is exact where they differ from each other.
    /// The vectors have none, and so a gradient of the gradient is NaN.
    /// </summary>
    public static (Tensor Values, Tensor Vectors) SymmetricEigen(Tensor a)
    {
        var (stack, lead, n) = Squares(a, nameof(SymmetricEigen));
        var symmetric = (stack + Transpose(stack)) * 0.5f;
        var (scaled, scale) = Scaled(symmetric);

        // Pairs are rotated at once, so an odd size gets one more line, of zeros, which no rotation touches.
        int size = n + n % 2, batch = stack.Sizes[0];
        var (partner, next, side) = Tournament(size);
        Tensor rows = Down(size), columns = Across(size);
        var pairs = Equal(rows, Reshape(Constant([.. partner.Select(p => (float)p)], size), 1, 1, size));
        var same = Equal(rows, columns);

        var (end, failed) = Sweeps(
            [Pad(Pad(scaled, 1, 0, size - n), 2, 0, size - n), Expand(Identity(size, size), [batch, size, size])],
            batch, size,
            s =>
            {
                Tensor m = s[0], v = s[1];
                var diagonal = Sum(Where(same, m, 0f), -1);
                // Both of a pair must see the same number, or they turn by different angles.
                var off = Sum(Where(pairs, m, 0f), -1);
                off = (off + Pick(off, 1, partner)) * 0.5f;
                var needed = Abs(off) > Precision;
                var (cos, sin) = Rotation(diagonal, Pick(diagonal, 1, partner), off, needed, Reshape(side, 1, size, 1));

                m = cos * m + sin * Pick(m, 1, partner);
                Tensor cosAcross = Transpose(cos), sinAcross = Transpose(sin);
                m = m * cosAcross + Pick(m, 2, partner) * sinAcross;
                m = Where(And(pairs, needed), 0f, m);
                v = v * cosAcross + Pick(v, 2, partner) * sinAcross;
                // Rounding would let the two halves of the matrix drift apart.
                m = (m + Transpose(m)) * 0.5f;
                return ([Pick(Pick(m, 1, next), 2, next), Pick(v, 2, next)], Max(needed, -2));
            });

        var values = Transpose(Diagonal(Slice(Slice(end[0], 1, 0, n), 2, 0, n))) * scale;
        var order = ArgSort(values, -1);
        var sorting = Equal(Down(n), order);
        var good = And(Finite(stack), 1f - failed);
        values = Where(good, MatMul(values, sorting), float.NaN);
        var vectors = Where(good, MatMul(Slice(Slice(end[1], 1, 0, n), 2, 0, n), sorting), float.NaN);

        var matrix = Reshape(symmetric, [.. lead, n, n]);
        var basis = StopGradient(Reshape(vectors, [.. lead, n, n]));
        var result = Backward(Reshape(values, [.. lead, n]), [matrix], g =>
        {
            var v = NoSecondGradient(basis, matrix);
            return [MatMul(v * Reshape(g, [.. lead, 1, n]), Transpose(v))];
        });
        return (result, basis);
    }

    /// <summary>
    /// The singular value decomposition U * diagonal(Values) * Transpose(V) = a of [.., m, n]. With k the smaller of m and
    /// n: U is [.., m, k] and V [.., n, k], both with orthonormal columns, and the values [.., k] go from largest to
    /// smallest (one-sided Jacobi rotations). NaN where a holds a number that is not finite. The values have a gradient,
    /// which is exact where they differ from each other and from 0. U and V have none, and so a gradient of the gradient
    /// is NaN.
    /// </summary>
    public static (Tensor U, Tensor Values, Tensor V) SVD(Tensor a)
    {
        var (stack, lead, m, n) = Matrices(a, nameof(SVD));
        if (m < n)
        {
            var (otherU, values, otherV) = SVD(Transpose(a));
            return (otherV, values, otherU);
        }

        var (scaled, scale) = Scaled(stack);
        int size = n + n % 2, batch = stack.Sizes[0];
        var (partner, next, side) = Tournament(size);

        // Columns are rotated in pairs until all are at right angles. Their lengths are then the singular values.
        var (end, failed) = Sweeps(
            [Pad(scaled, 2, 0, size - n), Expand(Identity(size, size), [batch, size, size])],
            batch, size,
            s =>
            {
                Tensor w = s[0], v = s[1];
                var other = Pick(w, 2, partner);
                var square = Sum(w * w, 1);
                var otherSquare = Pick(square, 2, partner);
                var product = Sum(w * other, 1);
                // A column as short as rounding has no direction to speak of.
                const float none = Precision * Precision;
                var needed = And(
                    Abs(product) > Sqrt(square) * Sqrt(otherSquare) * (m * Precision), And(square > none, otherSquare > none));
                var (cos, sin) = Rotation(square, otherSquare, product, needed, Reshape(side, 1, 1, size));

                w = w * cos + other * sin;
                v = v * cos + Pick(v, 2, partner) * sin;
                return ([Pick(w, 2, next), Pick(v, 2, next)], Max(needed, -1));
            });

        var columns = Slice(end[0], 2, 0, n);
        var lengths = Sqrt(Sum(columns * columns, 1));
        var sorting = Equal(Down(n), ArgSort(lengths, -1, descending: true));
        var good = And(Finite(stack), 1f - failed);
        var sorted = Where(good, MatMul(lengths, sorting) * scale, float.NaN);
        // QR of columns that are at right angles is their directions, also where a column is 0 and has none.
        var u = StopGradient(Reshape(Where(good, QR(MatMul(columns, sorting)).Q, float.NaN), [.. lead, m, n]));
        var right = Where(good, MatMul(Slice(Slice(end[1], 1, 0, n), 2, 0, n), sorting), float.NaN);
        var basis = StopGradient(Reshape(right, [.. lead, n, n]));

        var result = Backward(Reshape(sorted, [.. lead, n]), [a], g =>
        {
            Tensor left = NoSecondGradient(u, a), turned = NoSecondGradient(basis, a);
            return [MatMul(left * Reshape(g, [.. lead, 1, n]), Transpose(turned))];
        });
        return (u, result, basis);
    }

    // value, with a gradient of your own for several tensors.
    private static Tensor Backward(Tensor value, Tensor[] of, Func<Tensor, Tensor[]> back)
        => new(Op.Reshape, value.Sizes, [value]) { Custom = (of, back) };

    // The numbers of x, but asking how they change with y gives NaN, not a 0 that looks like an answer.
    private static Tensor NoSecondGradient(Tensor x, Tensor y) => WithGradient(x, y, _ => Fill(float.NaN, y.Sizes));

    // Row numbers, one below another, and column numbers, side by side, for a batch of matrices.
    private static Tensor Down(int count) => Reshape(Range(count), 1, count, 1);

    private static Tensor Across(int count) => Reshape(Range(count), 1, 1, count);

    private static Tensor Identity(int rows, int columns) => Equal(Reshape(Range(rows), rows, 1), Range(columns));

    private static Tensor Counter() => Fill(0, 1, 1, 1);

    // The diagonal of each square matrix of a batch, as a column.
    private static Tensor Diagonal(Tensor x) => Sum(Where(Equal(Down(x.Sizes[1]), Across(x.Sizes[2])), x, 0f), -1);

    // For each matrix of a batch, or with keep for each number: 1 where all is finite. 0 * infinity is NaN.
    private static Tensor Finite(Tensor x, bool keep = false) => Equal(keep ? x * 0f : Sum(x * 0f, 1, 2), 0f);

    // Each matrix divided by its largest number, so that squares neither overflow nor vanish.
    private static (Tensor Scaled, Tensor Scale) Scaled(Tensor x)
    {
        var largest = Max(Abs(x), 1, 2);
        var scale = Where(Equal(largest, 0f), 1f, largest);
        return (x / scale, scale);
    }

    // The batch in one axis.
    private static (Tensor Stack, int[] Lead, int Rows, int Columns) Matrices(Tensor a, string what)
    {
        if (a.Sizes.Length < 2)
            throw new ArgumentException($"{what} takes matrices, so at least two axes, not {a}.");
        int rows = a.Sizes[^2], columns = a.Sizes[^1];
        return (Reshape(a, a.Length / (rows * columns), rows, columns), a.Sizes[..^2], rows, columns);
    }

    private static (Tensor Stack, int[] Lead, int Size) Squares(Tensor a, string what)
    {
        var (stack, lead, rows, columns) = Matrices(a, what);
        return rows == columns
            ? (stack, lead, rows)
            : throw new ArgumentException($"{what} takes square matrices, not {a}.");
    }

    // a and b of a * x = b, with the same batch in one axis.
    private static (Tensor A, Tensor B, int[] Lead, int Size, int Width) Sides(Tensor a, Tensor b, string what)
    {
        if (a.Sizes.Length < 2 || b.Sizes.Length < 2 || a.Sizes[^1] != a.Sizes[^2] || b.Sizes[^2] != a.Sizes[^1])
            throw new ArgumentException(
                $"{what} takes a of [.., n, n] and b of [.., n, m], where a vector is [n, 1], not {a} and {b}.");
        int n = a.Sizes[^1], m = b.Sizes[^1];
        int[] lead = Common(a, b, a.Sizes[..^2], b.Sizes[..^2]);
        int batch = Count(lead);
        return (
            Reshape(Expand(a, [.. lead, n, n]), batch, n, n),
            Reshape(Expand(b, [.. lead, n, m]), batch, n, m),
            lead, n, m);
    }

    // x with triangle * x = b, one row after another.
    private static Tensor Substitute(Tensor triangle, Tensor b, bool upper)
    {
        int n = triangle.Sizes[1];
        Tensor rows = Down(n), columns = Across(n);
        return While(
            [b, Counter()],
            s => s[1] < n,
            s =>
            {
                Tensor rest = s[0], k = upper ? (n - 1f) - s[1] : s[1];
                var atK = Equal(rows, k);
                var column = Sum(Where(Equal(columns, k), triangle, 0f), -1);
                var x = Sum(Where(atK, rest, 0f), -2) / Sum(Where(atK, column, 0f), -2);
                rest = Where(upper ? rows < k : rows > k, rest - column * x, rest);
                return [Where(atK, x, rest), s[1] + 1f];
            },
            n)[0];
    }

    // a * x = b by Gaussian elimination with exchanged rows. Also gives the diagonal that a became, the sign that the
    // exchanges give the determinant, and 1 for each matrix that is not singular. Without b, x has no columns to give.
    private static (Tensor X, Tensor Pivots, Tensor Sign, Tensor Good) Eliminate(Tensor a, Tensor? b)
    {
        int batch = a.Sizes[0], n = a.Sizes[1], m = b?.Sizes[2] ?? 0;
        // The largest of each row, and then of each column with the rows divided by that: what a matrix looks like
        // without the units of its rows and columns.
        var rowScale = NotZero(Max(Abs(a), 2));
        var even = a / rowScale;
        var columnScale = NotZero(Max(Abs(even), 1));
        even /= columnScale;
        var probes = Probes(n);
        var right = probes * rowScale;
        right = Expand(right, [batch, n, probes.Sizes[2]]);
        var table = Concat(2, b is null ? [a, right] : [a, b, right]);

        Tensor rows = Down(n), columns = Across(table.Sizes[2]);
        var end = While(
            [table, Fill(1, batch, 1, 1), Counter()],
            s => s[2] < n,
            s =>
            {
                Tensor t = s[0], k = s[2];
                var here = Equal(columns, k);
                var atK = Equal(rows, k);
                var column = Sum(Where(here, t, 0f), -1);
                var best = ArgMax(Where(rows < k, -1f, Abs(column)), -2);
                var atBest = Equal(rows, best);
                var first = Sum(Where(atK, t, 0f), -2);
                var chosen = Sum(Where(atBest, t, 0f), -2);
                t = Where(atK, chosen, Where(atBest, first, t));
                column = Sum(Where(here, t, 0f), -1);
                var factor = Where(rows > k, column / Sum(Where(atK, column, 0f), -2), 0f);
                return [t - factor * chosen, Where(Equal(best, k), s[1], -s[1]), k + 1f];
            },
            n);

        var upper = Where(LessOrEqual(Down(n), Across(n)), Slice(end[0], 2, 0, n), 0f);
        var x = Substitute(upper, Slice(end[0], 2, n, table.Sizes[2] - n), upper: true);
        var pivots = Diagonal(upper);
        var rounding = Reshape(Max(Abs(a), 1), batch, n, 1) * (n * Precision);
        var good = And(Min(Abs(pivots) > rounding, -2), Finite(a));
        var probed = Slice(x, 2, m, probes.Sizes[2]) * Transpose(columnScale);
        good = And(good, WithinFloat(even, probed));
        return (m == 0 ? x : Slice(x, 2, 0, m), pivots, end[1], good);
    }

    private static Tensor NotZero(Tensor x) => Where(Equal(x, 0f), 1f, x);

    // Two columns of -1 and 1 without a pattern, the same every time.
    private static Tensor Probes(int n)
    {
        ulong draw = SeededRandom.Draw(n, 0, 0);
        return Constant([.. Enumerable.Range(0, 2 * n).Select(i => SeededRandom.Uniform(draw, (ulong)i) < 0.5f ? -1f : 1f)], 1, n, 2);
    }

    // Whether a matrix, without its units, is far enough from singular for float32 to have a digit of the answer. x is
    // what the inverse makes of the probes: how large that gets, times how large the matrix is, is about its condition.
    private static Tensor WithinFloat(Tensor even, Tensor x)
    {
        var size = Max(Sum(Abs(even), 2), 1);
        return size * Max(Abs(x), 1, 2) < 0.25f / Precision;
    }

    // For pairs side by side (0 and 1, 2 and 3, ...): each one's partner, where each comes from after a round so that
    // size - 1 rounds pair everything with everything and end where they began, and -1 or 1 for the first or second.
    private static (int[] Partner, int[] Next, Tensor Side) Tournament(int size)
    {
        int[] partner = [.. Enumerable.Range(0, size).Select(i => i ^ 1)];
        // All but the first go round in a ring.
        int[] ring =
        [
            .. Enumerable.Range(1, size / 2 - 1).Select(i => 2 * i),
            .. Enumerable.Range(0, size / 2).Select(i => size - 1 - 2 * i)
        ];
        int[] next = new int[size];
        for (int i = 0; i < ring.Length; i++)
            next[ring[(i + 1) % ring.Length]] = ring[i];
        return (partner, next, Constant([.. Enumerable.Range(0, size).Select(i => i % 2 == 0 ? -1f : 1f)], size));
    }

    // The rotation that makes `off` 0 between two that have `own` and `other` on the diagonal, as cos and signed sin.
    private static (Tensor Cos, Tensor Sin) Rotation(Tensor own, Tensor other, Tensor off, Tensor needed, Tensor side)
    {
        var apart = (own - other) * side;
        var twice = off * 2f;
        var tan = Where(needed,
            Where(-apart, -1f, 1f) * twice / (Abs(apart) + Sqrt(apart * apart + twice * twice)), 0f);
        var cos = ReciprocalSqrt(1f + tan * tan);
        return (cos, tan * cos * side);
    }

    // Sweeps of rounds until a whole sweep finds nothing to rotate. A round gives the new state, and for each matrix of
    // the batch 1 if it rotated something. Failed is 1 where the sweeps ran out.
    private static (Tensor[] State, Tensor Failed) Sweeps(
        Tensor[] start, int batch, int size, Func<Tensor[], (Tensor[] State, Tensor Rotated)> round)
    {
        int rounds = size - 1;
        var end = While(
            [.. start, Fill(1, batch, 1, 1)],
            s => Max(s[^1]),
            s => While(
                [.. s[..^1], Fill(0, batch, 1, 1), Counter()],
                r => r[^1] < rounds,
                r =>
                {
                    var (state, rotated) = round(r[..^2]);
                    return [.. state, Maximum(r[^2], rotated), r[^1] + 1f];
                },
                rounds)[..^1],
            MostSweeps);
        return (end[..^1], end[^1]);
    }
}
