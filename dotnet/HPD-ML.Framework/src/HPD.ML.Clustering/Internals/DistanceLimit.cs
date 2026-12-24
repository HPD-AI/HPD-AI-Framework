namespace HPD.ML.Clustering;

/// <summary>
/// A greatest squared distance. Distances are decided in double, where the squares of any two floats' difference
/// neither overflow nor vanish. That is slow, so a sum in float decides first, if it is so far from the limit that
/// its rounding cannot matter.
/// </summary>
internal readonly struct DistanceLimit
{
    /// <summary>A squared distance up to this one is within the limit.</summary>
    public readonly double Exact;

    /// <summary>A sum in float above this is certainly not within the limit.</summary>
    public readonly float Outside;

    /// <summary>A sum in float below this certainly is.</summary>
    public readonly float Inside;

    public DistanceLimit(double squared, int features)
    {
        // An infinite limit would let an infinite distance in.
        Exact = Math.Min(squared, double.MaxValue);

        // Each number goes through at most features + 2 roundings, of 2^-24 each. This is more than twice that. Outside
        // the range below, squares in float overflow or lose digits, so there the sum decides less, or nothing.
        double slack = (features + 8) * Math.ScaleB(1, -23);
        const double least = 1e-30, greatest = 1e37;
        Outside = squared > greatest || slack > 0.5 ? float.PositiveInfinity : float.BitIncrement((float)(Math.Max(squared, least) * (1 + slack)));
        Inside = squared is < least or > greatest || slack > 0.5 ? -1 : float.BitDecrement((float)(squared * (1 - slack)));
    }

    public static DistanceLimit Radius(double radius, int features) => new(radius * radius, features);
}
