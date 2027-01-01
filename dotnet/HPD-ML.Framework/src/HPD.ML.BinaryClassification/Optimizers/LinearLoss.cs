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
/// <param name="features">The features of each row.</param>
/// <param name="lossOf">For a row and its score, the loss and how much it changes with the score.</param>
/// <param name="ct">Looked at before each block.</param>
internal sealed class LinearLoss(FeatureMatrix features, Func<int, double, (double Loss, double Slope)> lossOf, CancellationToken ct)
{
    private const int LeastRows = 1024;
    private const int MostBlocks = 64; // each has a gradient of its own

    /// <param name="parameters">The weights, and then the bias.</param>
    public (double Loss, double[] Gradient) At(double[] parameters)
    {
        int rows = features.Rows, featureCount = features.Width, size = Math.Max(LeastRows, (rows + MostBlocks - 1) / MostBlocks);
        var blocks = new (double Loss, double[] Gradient)[(rows + size - 1) / size];
        if (blocks.Length == 1)
            blocks[0] = Block(parameters, 0, rows);
        else
            Parallelism.InBlocks(blocks.Length, b => blocks[b] = Block(parameters, b * size, Math.Min(rows, (b + 1) * size)));

        double loss = 0;
        var gradient = new double[featureCount + 1];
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
    private (double, double[]) Block(double[] parameters, int first, int end)
    {
        ct.ThrowIfCancellationRequested();
        double total = 0;
        int featureCount = features.Width;
        var gradient = new double[featureCount + 1];
        var row = new double[featureCount];
        var weights = parameters.AsSpan(0, featureCount);
        for (int i = first; i < end; i++)
        {
            TensorPrimitives.ConvertTruncating(features[i], row.AsSpan());
            var (loss, slope) = lossOf(i, Dot(weights, row) + parameters[featureCount]);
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
