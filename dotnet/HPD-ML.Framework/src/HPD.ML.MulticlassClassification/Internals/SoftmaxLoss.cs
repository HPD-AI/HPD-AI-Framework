namespace HPD.ML.MulticlassClassification;

using System.Runtime.CompilerServices;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;

/// <summary>
/// The mean of -log(probability of the right class) over all rows, and how it changes with each parameter. Parameters
/// are the weights of the first class, then those of the next, and at the end a bias for each class.
/// </summary>
internal sealed class SoftmaxLoss
{
    private readonly ClassRows _rows;
    private readonly int _classes;
    private readonly int _features;
    private readonly Action _checkCancelled;
    private readonly int _size;
    private readonly double[] _losses;
    private readonly double[][] _gradients; // one for each block, kept because the loss is worked out many times

    /// <param name="checkCancelled">Throws if the training was cancelled. Several threads call it.</param>
    public SoftmaxLoss(ClassRows rows, Action checkCancelled)
    {
        (_rows, _classes, _features, _checkCancelled) = (rows, rows.Seen.Length, rows.FeatureCount, checkCancelled);
        ParameterCount = checked(_classes * (_features + 1));
        (int blocks, _size) = rows.InBlocks(ParameterCount);
        _losses = new double[blocks];
        _gradients = new double[blocks][];
    }

    public int ParameterCount { get; }

    public (double Loss, double[] Gradient) At(double[] parameters)
    {
        ComputedColumns.InBlocks(_losses.Length, b =>
        {
            _checkCancelled();
            var gradient = _gradients[b] ??= new double[ParameterCount];
            Array.Clear(gradient);
            _losses[b] = Block(parameters, gradient, b * _size, Math.Min(_rows.Count, (b + 1) * _size));
        });

        double loss = 0;
        var sum = new double[ParameterCount]; // the optimizer keeps it
        for (int b = 0; b < _losses.Length; b++)
        {
            loss += _losses[b];
            LinearLoss.AddScaled(_gradients[b], 1, sum);
        }
        for (int i = 0; i < sum.Length; i++)
            sum[i] /= _rows.Count;
        return (loss / _rows.Count, sum);
    }

    // Optimized from the start, because most programs train once.
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private double Block(double[] parameters, double[] gradient, int first, int end)
    {
        double total = 0;
        double[] row = new double[_features], scores = new double[_classes];
        int biases = _classes * _features;
        for (int i = first; i < end; i++)
        {
            Features.Widen(_rows[i], row);
            double largest = double.NegativeInfinity;
            for (int c = 0; c < scores.Length; c++)
            {
                scores[c] = LinearLoss.Dot(parameters.AsSpan(c * _features, _features), row) + parameters[biases + c];
                largest = Math.Max(largest, scores[c]);
            }

            int right = _rows.ClassOf[i];
            double missed = largest - scores[right], sum = 0;
            for (int c = 0; c < scores.Length; c++)
                sum += scores[c] = Math.Exp(scores[c] - largest); // at most 1, so it is never too large
            total += Math.Log(sum) + missed;

            for (int c = 0; c < scores.Length; c++)
            {
                double slope = scores[c] / sum - (c == right ? 1 : 0);
                LinearLoss.AddScaled(row, slope, gradient.AsSpan(c * _features, _features));
                gradient[biases + c] += slope;
            }
        }
        return total;
    }
}
