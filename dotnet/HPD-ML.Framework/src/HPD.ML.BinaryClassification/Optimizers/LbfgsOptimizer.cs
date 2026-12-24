namespace HPD.ML.BinaryClassification;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Limited-memory BFGS optimizer for linear models trained on a mean per-row loss.
/// The parameter vector is the feature weights followed by the bias, or by one bias for each class.
/// Minimizes meanLoss + (L2 / rowCount) * |w|^2 / 2, which has the same minimizer as
/// sum of losses + L2 * |w|^2 / 2. A bias is never L2-penalized.
/// L1 is a soft threshold applied once to every parameter, bias included, after optimization.
/// </summary>
internal sealed class LbfgsOptimizer
{
    private readonly int _memorySize;
    private readonly double _tolerance;
    private readonly int _maxIterations;
    private readonly double _l1Regularization;
    private readonly double _l2Regularization;
    private readonly int _biasCount;

    public LbfgsOptimizer(
        int memorySize = 20,
        double tolerance = 1e-7,
        int maxIterations = 100,
        double l1Regularization = 0,
        double l2Regularization = 1.0,
        int biasCount = 1)
    {
        _memorySize = memorySize;
        _tolerance = tolerance;
        _maxIterations = maxIterations;
        _l1Regularization = l1Regularization;
        _l2Regularization = l2Regularization;
        _biasCount = biasCount;
    }

    public double[] Minimize(
        Func<double[], (double Loss, double[] Gradient)> meanLoss,
        ReadOnlySpan<double> initial,
        int rowCount,
        ProgressSubject? progress = null)
    {
        int n = initial.Length;
        var parameters = initial.ToArray();
        var l2 = _l2Regularization / rowCount;

        var sHistory = new Queue<double[]>(_memorySize);
        var yHistory = new Queue<double[]>(_memorySize);
        var rhoHistory = new Queue<double>(_memorySize);

        var (loss, gradient) = EvaluateRegularized(meanLoss, l2, parameters);
        for (int iter = 0; iter < _maxIterations; iter++)
        {
            progress?.OnNext(new ProgressEvent
            {
                Epoch = iter,
                MetricValue = loss,
                MetricName = "Loss"
            });

            if (Norm(gradient) < _tolerance)
                break;

            var direction = ComputeDirection(gradient, sHistory, yHistory, rhoHistory);
            var next = LineSearch(meanLoss, l2, parameters, direction, loss, gradient, isFirst: sHistory.Count == 0);
            if (next is null && sHistory.Count > 0)
            {
                // What it remembers may no longer fit. Straight down is the last thing to try.
                sHistory.Clear();
                yHistory.Clear();
                rhoHistory.Clear();
                next = LineSearch(meanLoss, l2, parameters, Scale(gradient, -1.0), loss, gradient, isFirst: true);
            }
            if (next is not var (newParameters, newLoss, newGradient))
                break; // no step makes the loss smaller, so this is as exact as it gets

            // How far this one step went, and how much the slope changed on it.
            var s = Subtract(newParameters, parameters);
            var y = Subtract(newGradient, gradient);
            var ys = Dot(y, s);
            if (ys > 1e-16 * Norm(y) * Norm(s))
            {
                if (sHistory.Count >= _memorySize)
                {
                    sHistory.Dequeue();
                    yHistory.Dequeue();
                    rhoHistory.Dequeue();
                }

                sHistory.Enqueue(s);
                yHistory.Enqueue(y);
                rhoHistory.Enqueue(1.0 / ys);
            }

            (parameters, loss, gradient) = (newParameters, newLoss, newGradient);
        }

        if (_l1Regularization > 0)
        {
            for (int i = 0; i < parameters.Length; i++)
            {
                var value = parameters[i];
                parameters[i] = Math.Sign(value) * Math.Max(0, Math.Abs(value) - _l1Regularization);
            }
        }

        return parameters;
    }

    private (double Loss, double[] Gradient) EvaluateRegularized(
        Func<double[], (double Loss, double[] Gradient)> meanLoss,
        double l2,
        double[] parameters)
    {
        var (loss, gradient) = meanLoss(parameters);

        if (l2 <= 0)
            return (loss, gradient);

        var regularizedGradient = gradient.ToArray();
        var squaredNorm = 0.0;
        for (int i = 0; i < parameters.Length - _biasCount; i++)
        {
            squaredNorm += parameters[i] * parameters[i];
            regularizedGradient[i] += l2 * parameters[i];
        }

        return (loss + 0.5 * l2 * squaredNorm, regularizedGradient);
    }

    private double[] ComputeDirection(
        double[] gradient,
        Queue<double[]> sHistory,
        Queue<double[]> yHistory,
        Queue<double> rhoHistory)
    {
        int n = gradient.Length;
        int m = sHistory.Count;

        if (m == 0)
            return Scale(gradient, -1.0);

        var s = sHistory.ToArray();
        var y = yHistory.ToArray();
        var rho = rhoHistory.ToArray();
        var alpha = new double[m];
        var q = gradient.ToArray();

        for (int i = m - 1; i >= 0; i--)
        {
            alpha[i] = rho[i] * Dot(s[i], q);
            for (int j = 0; j < n; j++)
                q[j] -= alpha[i] * y[i][j];
        }

        var gammaDenominator = Dot(y[m - 1], y[m - 1]);
        var gamma = gammaDenominator > 0
            ? Dot(s[m - 1], y[m - 1]) / gammaDenominator
            : 1.0;

        var r = Scale(q, gamma);

        for (int i = 0; i < m; i++)
        {
            var beta = rho[i] * Dot(y[i], r);
            for (int j = 0; j < n; j++)
                r[j] += (alpha[i] - beta) * s[i][j];
        }

        for (int i = 0; i < n; i++)
            r[i] = -r[i];

        return r;
    }

    /// <summary>The first step, of ever smaller ones, that makes the loss smaller by enough, with the loss and the gradient there. Null if none does.</summary>
    private (double[] Parameters, double Loss, double[] Gradient)? LineSearch(
        Func<double[], (double Loss, double[] Gradient)> meanLoss,
        double l2,
        double[] parameters,
        double[] direction,
        double currentLoss,
        double[] gradient,
        bool isFirst)
    {
        const double c = 1e-4;
        const int mostHalvings = 60;
        // Without a memory of the curve, the length of the gradient says nothing about how far to go.
        var step = isFirst ? Math.Min(1.0, 1.0 / Norm(gradient)) : 1.0;
        var dirGrad = Dot(gradient, direction);

        for (int i = 0; i < mostHalvings; i++, step *= 0.5)
        {
            var trial = new double[parameters.Length];
            for (int j = 0; j < parameters.Length; j++)
                trial[j] = parameters[j] + step * direction[j];

            var (loss, slope) = EvaluateRegularized(meanLoss, l2, trial);
            if (loss <= currentLoss + c * step * dirGrad)
                return (trial, loss, slope);
        }

        return null;
    }

    private static double Dot(ReadOnlySpan<double> a, ReadOnlySpan<double> b)
    {
        var sum = 0.0;
        for (int i = 0; i < a.Length; i++)
            sum += a[i] * b[i];
        return sum;
    }

    private static double Norm(ReadOnlySpan<double> values) => Math.Sqrt(Dot(values, values));

    private static double[] Scale(ReadOnlySpan<double> values, double scalar)
    {
        var result = new double[values.Length];
        for (int i = 0; i < values.Length; i++)
            result[i] = values[i] * scalar;
        return result;
    }

    private static double[] Subtract(ReadOnlySpan<double> left, ReadOnlySpan<double> right)
    {
        var result = new double[left.Length];
        for (int i = 0; i < left.Length; i++)
            result[i] = left[i] - right[i];
        return result;
    }
}
