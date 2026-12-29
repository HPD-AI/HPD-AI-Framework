namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Linear algebra, checked with plain C#, and its gradients against measured slopes.</summary>
public class LinearTests
{
    /// <summary>A matrix, or a batch of them, in plain C#.</summary>
    private sealed record M(float[] Data, params int[] Sizes)
    {
        public int Rows => Sizes[^2];
        public int Columns => Sizes[^1];
        public int Batch => Data.Length / (Rows * Columns);
        public float this[int b, int i, int j]
        {
            get => Data[(b * Rows + i) * Columns + j];
            set => Data[(b * Rows + i) * Columns + j] = value;
        }

        public static M Of(int[] sizes, Func<int, int, int, float> number)
        {
            var m = new M(new float[sizes.Aggregate(1, (a, b) => a * b)], sizes);
            for (int b = 0; b < m.Batch; b++)
            for (int i = 0; i < m.Rows; i++)
            for (int j = 0; j < m.Columns; j++)
                m[b, i, j] = number(b, i, j);
            return m;
        }

        public static M Random(int seed, params int[] sizes)
        {
            var random = new Random(seed);
            return Of(sizes, (_, _, _) => random.NextSingle() * 2 - 1);
        }

        public M T => Of([.. Sizes[..^2], Columns, Rows], (b, i, j) => this[b, j, i]);

        public static M operator *(M x, M y) => Of([.. x.Sizes[..^2], x.Rows, y.Columns], (b, i, j) =>
        {
            double sum = 0;
            for (int k = 0; k < x.Columns; k++)
                sum += (double)x[b, i, k] * y[b, k, j];
            return (float)sum;
        });

        /// <summary>A positive definite matrix.</summary>
        public static M Definite(int seed, params int[] sizes)
        {
            var x = Random(seed, sizes);
            var square = x * x.T;
            return Of(sizes, (b, i, j) => square[b, i, j] + (i == j ? 1 : 0));
        }

        public static M Identity(params int[] sizes) => Of(sizes, (_, i, j) => i == j ? 1 : 0);
    }

    private static Values[] Run(Func<Tensor[], Tensor[]> function, params M[] inputs)
        => new Step(x => function([.. x])).Run([.. inputs.Select(i => new Values(i.Data, i.Sizes))]);

    private static M Read(Values v) => new(v.Data.ToArray(), [.. v.Shape]);

    private static void Near(M expected, M actual, float within = 1e-4f)
    {
        Assert.Equal(expected.Sizes, actual.Sizes);
        for (int i = 0; i < expected.Data.Length; i++)
            Assert.True(Math.Abs(expected.Data[i] - actual.Data[i]) <= within,
                $"Number {i} is {actual.Data[i]}, not {expected.Data[i]}.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(7)]
    [InlineData(64)]
    public void Cholesky_TimesItsTranspose_IsTheMatrix(int n)
    {
        var a = M.Definite(n, 2, n, n);
        var l = Read(Run(x => [Cholesky(x[0])], a)[0]);
        Near(a, l * l.T, 1e-5f * n * n);
        Near(l, M.Of(l.Sizes, (b, i, j) => j > i ? 0 : l[b, i, j]), 0);
    }

    [Fact]
    public void Cholesky_OfAMatrixThatIsNotPositiveDefinite_IsNaN_AndOthersAreNot()
    {
        // Negative, only rounding away from singular, zero, and a good one.
        var a = new M([1, 2, 2, 1, /**/ 0.1f, 0.3f, 0.3f, 0.9f, /**/ 0, 0, 0, 0, /**/ 4, 2, 2, 3], 4, 2, 2);
        var l = Read(Run(x => [Cholesky(x[0])], a)[0]);
        Assert.All(l.Data[..12], v => Assert.True(float.IsNaN(v)));
        Near(new([2, 0, 1, MathF.Sqrt(2)], 2, 2), new(l.Data[12..], 2, 2));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 9)]
    [InlineData(true, 9)]
    [InlineData(true, 64)]
    public void SolveTriangular_ReadsOneTriangle(bool upper, int n)
    {
        var a = M.Random(n, 2, n, n);
        a = M.Of(a.Sizes, (b, i, j) => i == j ? 2 + a[b, i, j] : a[b, i, j] / n);
        var right = M.Random(n + 1, 2, n, 3);
        var solved = Read(Run(x => [SolveTriangular(x[0], x[1], upper)], a, right)[0]);
        var triangle = M.Of(a.Sizes, (b, i, j) => (upper ? i <= j : i >= j) ? a[b, i, j] : 0);
        Near(right, triangle * solved);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(8)]
    [InlineData(64)]
    public void Solve_AndInverse(int n)
    {
        var a = M.Random(n, 3, n, n);
        var right = M.Random(n + 1, 3, n, 2);
        var results = Run(x => [Solve(x[0], x[1]), Inverse(x[0])], a, right);
        Near(right, a * Read(results[0]), n < 32 ? 1e-4f : 1e-3f);
        Near(M.Identity(a.Sizes), a * Read(results[1]), n < 32 ? 1e-4f : 1e-3f);
    }

    [Fact]
    public void Solve_ExchangesRows_WhereThereIsAZeroOnTheDiagonal()
    {
        // Each matrix of the batch needs other exchanges.
        var a = new M([0, 1, 0, 0, 0, 1, 1, 0, 0, /**/ 0, 0, 2, 0, 3, 0, 4, 0, 0, /**/ 1e-12f, 1, 0, 1, 1, 0, 0, 0, 1], 3, 3, 3);
        var right = M.Random(3, 3, 3, 2);
        var results = Run(x => [Solve(x[0], x[1]), LogDeterminant(x[0]).Sign, LogDeterminant(x[0]).LogAbs], a, right);
        Near(right, a * Read(results[0]), 1e-6f);
        Assert.Equal([1, -1, -1], results[1].Data);
        Assert.Equal([3, 1], results[1].Shape);
        Near(new([0, MathF.Log(24), 0], 3, 1), Read(results[2]), 1e-6f);
    }

    [Fact]
    public void ASingularMatrix_IsNaN_AndOthersAreNot()
    {
        // Zero, exactly singular, singular but for rounding, not a number, infinite, and a good one.
        var a = new M(
            [
                0, 0, 0, 0, 0, 0, 0, 0, 0,
                1, 2, 3, 2, 4, 6, 1, 1, 1,
                1, 2, 3, 4, 5, 6, 7, 8, 9,
                1, 0, 0, 0, float.NaN, 0, 0, 0, 1,
                1, 0, 0, 0, float.PositiveInfinity, 0, 0, 0, 1,
                2, 0, 0, 0, 2, 0, 0, 0, 2
            ], 6, 3, 3);
        var results = Run(
            x => [Solve(x[0], x[1]), Inverse(x[0]), LogDeterminant(x[0]).Sign, LogDeterminant(x[0]).LogAbs], a, M.Random(1, 3, 1));
        foreach (var result in results)
        {
            int each = result.Data.Length / 6;
            Assert.All(result.Data.ToArray()[..(5 * each)], v => Assert.True(float.IsNaN(v), $"{v}"));
            Assert.All(result.Data.ToArray()[(5 * each)..], v => Assert.True(float.IsFinite(v)));
        }
    }

    [Theory]
    [InlineData(10)]
    [InlineData(40)]
    public void MatricesOfTooFewDirections_AreNaN(int n)
    {
        // The product of n x (n - 1) and (n - 1) x n is singular, but for rounding.
        var a = M.Random(n, 20, n, n - 1) * M.Random(n + 1, 20, n - 1, n);
        var x = Read(Run(v => [Solve(v[0], v[1])], a, M.Random(2, n, 1))[0]);
        Assert.All(x.Data, v => Assert.True(float.IsNaN(v)));
    }

    [Fact]
    public void ASingularTriangle_IsNaN()
    {
        var a = new M([1, 0, 5, 0, /**/ 2, 0, 1, 1], 2, 2, 2);
        var x = Read(Run(v => [SolveTriangular(v[0], v[1])], a, new M([0, 0], 2, 1))[0]);
        Assert.Equal([float.NaN, float.NaN, 0, 0], x.Data);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(5, 5)]
    [InlineData(9, 4)]
    [InlineData(48, 48)]
    public void QR_IsOrthonormalTimesUpperTriangular(int m, int n)
    {
        var a = M.Random(m + n, 2, m, n);
        var results = Run(x => [QR(x[0]).Q, QR(x[0]).R], a);
        M q = Read(results[0]), r = Read(results[1]);
        Near(a, q * r, 1e-4f);
        Near(M.Identity(2, n, n), q.T * q, 1e-4f);
        Near(r, M.Of(r.Sizes, (b, i, j) => i > j ? 0 : r[b, i, j]), 0);
        Assert.All(Enumerable.Range(0, n), i => Assert.True(r[1, i, i] >= 0));
    }

    [Fact]
    public void QR_AlsoOfColumnsThatDependOnEachOther()
    {
        var a = new M([0, 0, 1, 0, 0, 2, 0, 0, 3], 3, 3);
        var results = Run(x => [QR(x[0]).Q, QR(x[0]).R], a);
        M q = Read(results[0]), r = Read(results[1]);
        Near(a, q * r, 1e-5f);
        Near(M.Identity(3, 3), q.T * q, 1e-5f);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(32)]
    [InlineData(65)]
    public void SymmetricEigen_GivesDirectionsThatAreOnlyStretched(int n)
    {
        var x = M.Random(n, 2, n, n);
        var a = M.Of(x.Sizes, (b, i, j) => x[b, i, j] + x[b, j, i]);
        var results = Run(v => [SymmetricEigen(v[0]).Values, SymmetricEigen(v[0]).Vectors], a);
        var values = results[0].Data.ToArray();
        M vectors = Read(results[1]);
        Assert.Equal([2, n], results[0].Shape);
        Near(M.Identity(a.Sizes), vectors.T * vectors, 2e-6f * n + 1e-5f);
        Near(a * vectors, M.Of(a.Sizes, (b, i, j) => vectors[b, i, j] * values[b * n + j]), 3e-6f * n * MathF.Sqrt(n) + 1e-5f);
        for (int i = 1; i < n; i++)
            Assert.True(values[i - 1] <= values[i]);
    }

    [Fact]
    public void SymmetricEigen_OfEqualValues_AndOfZero()
    {
        var a = new M([2, 0, 0, 0, 2, 0, 0, 0, 2, /**/ 0, 0, 0, 0, 0, 0, 0, 0, 0, /**/ 1, 1, 1, 1, 1, 1, 1, 1, 1, /**/ float.NaN, 0, 0, 0, 1, 0, 0, 0, 1], 4, 3, 3);
        var results = Run(v => [SymmetricEigen(v[0]).Values, SymmetricEigen(v[0]).Vectors], a);
        Near(new([2, 2, 2, 0, 0, 0, 0, 0, 3], 3, 3), new(results[0].Data[..9].ToArray(), 3, 3), 1e-5f);
        Assert.All(results[0].Data[9..].ToArray(), v => Assert.True(float.IsNaN(v)));
        M vectors = new(results[1].Data[..27].ToArray(), 3, 3, 3);
        Near(M.Identity(3, 3, 3), vectors.T * vectors, 1e-5f);
    }

    [Fact]
    public void SymmetricEigen_OfManyEqualValues_StillEnds()
    {
        // All ones: 40 once, and 0 39 times. Rounding must not keep the rotations going.
        var values = Run(v => [SymmetricEigen(v[0]).Values], M.Of([40, 40], (_, _, _) => 1))[0];
        Near(M.Of([1, 40], (_, _, j) => j == 39 ? 40 : 0), new(values.Data.ToArray(), 1, 40), 1e-4f);
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(5, 5)]
    [InlineData(9, 4)]
    [InlineData(4, 9)]
    [InlineData(48, 48)]
    public void SVD_PutsTheMatrixTogether(int m, int n) => CheckSVD(M.Random(m * n, 2, m, n));

    [Fact]
    public void SVD_AlsoWhereValuesAreZero()
    {
        var one = M.Random(1, 6, 1) * M.Random(2, 1, 4);
        var values = CheckSVD(one);
        Assert.All(values[1..], v => Assert.InRange(v, 0, 1e-5f));
        Assert.All(CheckSVD(new M(new float[12], 4, 3)), v => Assert.Equal(0, v));
        Assert.All(Run(v => [SVD(v[0]).Values], new M([1, float.PositiveInfinity, 0, 1], 2, 2))[0].Data.ToArray(),
            v => Assert.True(float.IsNaN(v)));
    }

    private static float[] CheckSVD(M a)
    {
        var results = Run(x => [SVD(x[0]).U, SVD(x[0]).Values, SVD(x[0]).V], a);
        M u = Read(results[0]), v = Read(results[2]);
        var values = results[1].Data.ToArray();
        int k = Math.Min(a.Rows, a.Columns);
        Near(M.Identity([.. a.Sizes[..^2], k, k]), u.T * u, 1e-4f);
        Near(M.Identity([.. a.Sizes[..^2], k, k]), v.T * v, 1e-4f);
        Near(a, M.Of(u.Sizes, (b, i, j) => u[b, i, j] * values[b * k + j]) * v.T, 1e-4f);
        for (int i = 1; i < k; i++)
            Assert.True(values[i - 1] >= values[i]);
        return values;
    }

    [Fact]
    public void LeadingAxes_AreABatch_AndAreRepeated()
    {
        var a = M.Definite(4, 2, 1, 3, 3);
        var right = M.Random(5, 3, 3, 2);
        var results = Run(x => [Solve(x[0], x[1]), Cholesky(x[0]), LogDeterminant(x[0]).LogAbs], a, right);
        Assert.Equal([2, 3, 3, 2], results[0].Shape);
        Assert.Equal([2, 1, 3, 3], results[1].Shape);
        Assert.Equal([2, 1, 1], results[2].Shape);
        for (int i = 0; i < 2; i++)
        for (int j = 0; j < 3; j++)
            Near(new(right.Data[(j * 6)..(j * 6 + 6)], 3, 2),
                new M(a.Data[(i * 9)..(i * 9 + 9)], 3, 3) * new M(results[0].Data[((i * 3 + j) * 6)..((i * 3 + j) * 6 + 6)].ToArray(), 3, 2));
    }

    [Fact]
    public void WrongShapes_AreRefused()
    {
        var tests = new Func<Tensor, Tensor, Tensor>[]
        {
            (a, _) => Cholesky(a), (a, b) => SolveTriangular(a, b), (a, b) => Solve(a, b), (a, _) => Inverse(a),
            (a, _) => LogDeterminant(a).LogAbs, (a, _) => SymmetricEigen(a).Values
        };
        foreach (var test in tests)
            Assert.Throws<ArgumentException>(() => Run(x => [test(x[0], x[1])], M.Random(1, 2, 3), M.Random(1, 2, 1)));
        Assert.Throws<ArgumentException>(() => Run(x => [QR(x[0]).Q], M.Random(1, 2, 3)));
        Assert.Throws<ArgumentException>(() => Run(x => [Solve(x[0], x[1])], M.Random(1, 3, 3), M.Random(1, 2, 1)));
        Assert.Throws<ArgumentException>(() => Run(x => [SVD(Reshape(x[0], 9)).Values], M.Random(1, 3, 3)));
    }

    // Gradients against measured slopes.

    /// <summary>One number that depends on every number of y in its own way, and not on a straight line.</summary>
    private static Tensor Mixed(Tensor y)
    {
        var factors = Constant([.. Enumerable.Range(0, y.Length).Select(i => 0.5f + i * 7 % 5 * 0.3f)], y.Sizes);
        return Sum(y * y * factors + y * factors);
    }

    private static void CheckSlopes(Func<Tensor[], Tensor> loss, params M[] at)
    {
        Tensor[] x = [.. at.Select(a => new Tensor(Op.Weight, a.Sizes))];
        var result = loss(x);
        var gradients = Gradients.Core(result, [.. x]);
        var program = Engine.Current.Prepared(new(x, [result, .. x.Select(v => gradients[v])]));
        float[][] inputs = [.. at.Select(a => a.Data.ToArray())];
        var found = program.Run(inputs);
        const float nudge = 1e-2f;
        float largest = found[1..].SelectMany(g => g).Select(Math.Abs).Append(1).Max();

        for (int i = 0; i < x.Length; i++)
        for (int j = 0; j < inputs[i].Length; j++)
        {
            float middle = inputs[i][j];
            float At(float by)
            {
                inputs[i][j] = middle + by;
                return program.Run(inputs)[0][0];
            }

            // Four points, so that the error of the measurement is small also where the slope bends.
            float slope = (8 * (At(nudge) - At(-nudge)) - (At(2 * nudge) - At(-2 * nudge))) / (12 * nudge);
            inputs[i][j] = middle;
            Assert.True(Math.Abs(slope - found[i + 1][j]) <= 6e-3f * largest,
                $"Input {i}, number {j}: the gradient is {found[i + 1][j]}, the slope {slope}.");
        }
    }

    // Matrices that are far from singular, so that slopes can be measured.
    private static M Solid(int seed, params int[] sizes)
    {
        var x = M.Random(seed, sizes);
        return M.Of(sizes, (b, i, j) => x[b, i, j] * 0.4f + (i == j ? 1.5f : 0));
    }

    // Also the gradient of the gradient, weighed so that both stay near 1.
    private static void CheckBoth(Func<Tensor[], Tensor> loss, params M[] at)
    {
        CheckSlopes(loss, at);
        CheckSlopes(x =>
        {
            var gradients = Gradients.Core(loss(x), [.. x]);
            return x.Select(v => Mixed(gradients[v] * 0.3f)).Aggregate((a, b) => a + b);
        }, at);
    }

    [Fact]
    public void Gradient_OfSolve() => CheckBoth(x => Mixed(Solve(x[0], x[1])), Solid(1, 2, 3, 3), M.Random(2, 2, 3, 2));

    [Fact]
    public void Gradient_OfSolve_WithExchanges_AndARepeatedMatrix()
        => CheckSlopes(x => Mixed(Solve(x[0], x[1])), new M([0.1f, 1.5f, 1.2f, 0.2f], 2, 2), M.Random(2, 3, 2, 1));

    [Fact]
    public void Gradient_OfInverse() => CheckBoth(x => Mixed(Inverse(x[0])), Solid(3, 3, 3));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Gradient_OfSolveTriangular(bool upper)
        => CheckBoth(x => Mixed(SolveTriangular(x[0], x[1], upper)), Solid(4, 2, 3, 3), M.Random(5, 3, 2));

    [Fact]
    public void Gradient_OfCholesky() => CheckBoth(x => Mixed(Cholesky(x[0])), Solid(6, 2, 3, 3));

    [Fact]
    public void Gradient_OfLogDeterminant() => CheckBoth(x => Mixed(LogDeterminant(x[0]).LogAbs), Solid(7, 2, 3, 3));

    [Theory]
    [InlineData(3, 3)]
    [InlineData(4, 2)]
    public void Gradient_OfQR(int m, int n)
        => CheckBoth(x => Mixed(QR(x[0]).Q) + Mixed(QR(x[0]).R), Solid(8, 2, m, n));

    [Fact]
    public void Gradient_OfEigenvalues()
        => CheckSlopes(x => Mixed(SymmetricEigen(x[0]).Values), new M([1, 0.2f, 0.1f, 0.4f, 2, 0.3f, 0.2f, 0.1f, 3.5f], 3, 3));

    [Theory]
    [InlineData(3, 3)]
    [InlineData(4, 2)]
    [InlineData(2, 4)]
    public void Gradient_OfSingularValues(int m, int n)
    {
        var x = M.Random(9, m, n);
        CheckSlopes(v => Mixed(SVD(v[0]).Values), M.Of(x.Sizes, (b, i, j) => x[b, i, j] * 0.2f + (i == j ? 1 + i : 0)));
    }

    [Fact]
    public void WhatHasNoGradient_SaysSo()
    {
        var a = Solid(1, 3, 3);
        Func<Tensor, Tensor>[] without =
        [
            x => LogDeterminant(x).Sign, x => SymmetricEigen(x).Vectors, x => SVD(x).U, x => SVD(x).V
        ];
        foreach (var function in without)
            Assert.Throws<ArgumentException>(() => Run(x => [Gradients.Of(Sum(function(x[0])), x[0])], a));

        foreach (Func<Tensor, Tensor> values in (Func<Tensor, Tensor>[])[x => SymmetricEigen(x).Values, x => SVD(x).Values])
        {
            var second = Run(x => [Gradients.Of(Sum(Square(Gradients.Of(Sum(Square(values(x[0]))), x[0]))), x[0])], a)[0];
            Assert.All(second.Data.ToArray(), v => Assert.True(float.IsNaN(v)));
        }
    }

    [Fact]
    public void WorksInsideALoop_AlsoWithItsGradient()
        => CheckSlopes(
            x => Mixed(While([x[1]], _ => 1f, s => [Solve(x[0], s[0]) + SymmetricEigen(x[0]).Values[..1] * 0f + 0.1f], max: 2)[0]),
            Solid(2, 2, 2), M.Random(3, 2, 1));
}
