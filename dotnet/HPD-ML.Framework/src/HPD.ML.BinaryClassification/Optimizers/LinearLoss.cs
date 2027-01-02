namespace HPD.ML.BinaryClassification;

using System.Numerics.Tensors;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using HPD.ML.Core;

/// <summary>
/// The mean loss of a linear model over all rows, and how it changes with each weight and with the bias. It is worked
/// out on all cores, in blocks of rows. The blocks depend on the number of rows alone, so the result does not depend
/// on the number of cores.
/// </summary>
internal sealed class LinearLoss
{
    private const int LeastRows = 1024;
    private const int MostBlocks = 64; // each has a gradient of its own

    private readonly int _rows, _features;
    private readonly Action<double[], int, (double Loss, double[] Gradient)[]> _pass;

    private LinearLoss(int rows, int features, Action<double[], int, (double Loss, double[] Gradient)[]> pass)
        => (_rows, _features, _pass) = (rows, features, pass);

    /// <param name="features">The features of each row.</param>
    /// <param name="lossOf">For a row and its score, the loss and how much it changes with the score.</param>
    /// <param name="ct">Looked at before each block.</param>
    public LinearLoss(FeatureMatrix features, Func<int, double, (double Loss, double Slope)> lossOf, CancellationToken ct)
    {
        var held = Of(TrainingRows<int>.Held(features, [.. Enumerable.Range(0, features.Rows)], ct), lossOf, ct);
        (_rows, _features, _pass) = (held._rows, held._features, held._pass);
    }

    /// <param name="rows">The features and label of each row.</param>
    /// <param name="lossOf">For a label and a score, the loss and how much it changes with the score.</param>
    /// <param name="ct">Looked at before each block.</param>
    public static LinearLoss Of<TLabel>(
        TrainingRows<TLabel> rows, Func<TLabel, double, (double Loss, double Slope)> lossOf, CancellationToken ct)
        where TLabel : unmanaged
        => new(rows.Count, rows.Width, (parameters, size, blocks) =>
            rows.Blocks(size, parallel: true, (b, block) => blocks[b] = Block(parameters, block, lossOf, ct)));

    /// <param name="parameters">The weights, and then the bias.</param>
    public (double Loss, double[] Gradient) At(double[] parameters)
    {
        int rows = _rows, size = Math.Max(LeastRows, (int)((rows + (long)MostBlocks - 1) / MostBlocks));
        var blocks = new (double Loss, double[] Gradient)[(rows + (long)size - 1) / size];
        _pass(parameters, size, blocks);

        double loss = 0;
        var gradient = new double[_features + 1];
        foreach (var block in blocks)
        {
            loss += block.Loss;
            for (int i = 0; i < gradient.Length; i++)
                gradient[i] += block.Gradient[i];
        }
        for (int i = 0; i < gradient.Length; i++)
            gradient[i] /= rows;
        return (loss / rows, gradient);
    }

    // Optimized from the start, because most programs train once.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static (double, double[]) Block<TLabel>(
        double[] parameters, RowBlock<TLabel> rows, Func<TLabel, double, (double Loss, double Slope)> lossOf, CancellationToken ct)
        where TLabel : unmanaged
    {
        ct.ThrowIfCancellationRequested();
        double total = 0;
        int featureCount = rows.Width;
        var gradient = new double[featureCount + 1];
        var row = new double[featureCount];
        var weights = parameters.AsSpan(0, featureCount);
        for (int i = 0; i < rows.Count; i++)
        {
            TensorPrimitives.ConvertTruncating(rows[i], row.AsSpan());
            var (loss, slope) = lossOf(rows.Label(i), Dot(weights, row) + parameters[featureCount]);
            total += loss;
            AddScaled(row, slope, gradient);
            gradient[featureCount] += slope;
        }
        return (total, gradient);
    }

    /// <summary>The sum of the squares of a row, added one after another.</summary>
    public static double SquaredLength(ReadOnlySpan<float> row)
    {
        double sum = 0;
        foreach (double value in row)
            sum += value * value;
        return sum;
    }

    /// <summary>Always four numbers at a time, so that the bits do not depend on the processor.</summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static double Dot(ReadOnlySpan<double> a, ReadOnlySpan<double> b)
    {
        var sum = Vector256<double>.Zero;
        ReadOnlySpan<Vector256<double>> fours = MemoryMarshal.Cast<double, Vector256<double>>(a), others = MemoryMarshal.Cast<double, Vector256<double>>(b);
        for (int i = 0; i < fours.Length; i++)
            sum += fours[i] * others[i];
        double total = Vector256.Sum(sum);
        for (int i = fours.Length * 4; i < a.Length; i++)
            total += a[i] * b[i];
        return total;
    }

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public static void AddScaled(ReadOnlySpan<double> x, double scale, Span<double> to)
    {
        var fours = MemoryMarshal.Cast<double, Vector256<double>>(x);
        var sums = MemoryMarshal.Cast<double, Vector256<double>>(to[..x.Length]);
        for (int i = 0; i < fours.Length; i++)
            sums[i] += fours[i] * scale;
        for (int i = fours.Length * 4; i < x.Length; i++)
            to[i] += x[i] * scale;
    }
}
