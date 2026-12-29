namespace HPD.ML.Core;

internal static class Statistics
{
    /// <summary>The value that a normal number is below with this probability, after Acklam, to about 1e-9.</summary>
    public static double NormalQuantile(double p)
    {
        if (p is <= 0 or >= 1)
            return p <= 0 ? double.NegativeInfinity : double.PositiveInfinity;

        if (p is >= 0.02425 and <= 0.97575)
        {
            double q = p - 0.5, r = q * q;
            return q * (((((-39.69683028665376 * r + 220.9460984245205) * r - 275.9285104469687) * r + 138.3577518672690) * r
                    - 30.66479806614716) * r + 2.506628277459239)
                / (((((-54.47609879822406 * r + 161.5858368580409) * r - 155.6989798598866) * r + 66.80131188771972) * r
                    - 13.28068155288572) * r + 1);
        }

        double t = Math.Sqrt(-2 * Math.Log(Math.Min(p, 1 - p)));
        double tail = (((((-0.007784894002430293 * t - 0.3223964580411365) * t - 2.400758277161838) * t - 2.549732539343734) * t
                + 4.374664141464968) * t + 2.938163982698783)
            / ((((0.007784695709041462 * t + 0.3224671290700398) * t + 2.445134137142996) * t + 3.754408661907416) * t + 1);
        return p < 0.5 ? tail : -tail;
    }

    /// <summary>The same for a chi-square, after Wilson and Hilferty, given the normal quantile of the probability.</summary>
    public static double ChiSquareQuantile(int degrees, double z)
    {
        double spread = 2.0 / (9 * degrees);
        double cube = 1 - spread + z * Math.Sqrt(spread);
        return degrees * cube * cube * cube;
    }
}
