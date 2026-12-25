namespace HPD.ML.MulticlassClassification;

using System.Globalization;
using System.Numerics.Tensors;

/// <summary>What learning and scoring need of the numbers of a row.</summary>
internal static class Features
{
    public const string Advice =
        "It must be a number. Fill gaps with ReplaceMissing before the features are put together, or drop such rows.";

    /// <summary>The place of the first NaN or infinity, or -1.</summary>
    public static int FindUnusable(ReadOnlySpan<float> features)
    {
        if (TensorPrimitives.IsFiniteAll(features))
            return -1;
        int place = 0;
        while (float.IsFinite(features[place]))
            place++;
        return place;
    }

    public static string Describe(ReadOnlySpan<float> features, int place)
        => features[place].ToString(CultureInfo.InvariantCulture) + (features.Length > 1 ? $" at position {place}" : "");

    /// <summary>The same numbers as double.</summary>
    public static void Widen(ReadOnlySpan<float> features, Span<double> to) => TensorPrimitives.ConvertTruncating(features, to);
}
