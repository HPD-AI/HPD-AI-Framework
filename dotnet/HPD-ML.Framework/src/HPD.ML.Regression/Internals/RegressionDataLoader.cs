namespace HPD.ML.Regression;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>The features and labels that the regressions learn from. A label is a number of any type.</summary>
internal static class RegressionDataLoader
{
    public static (FeatureMatrix Features, double[] Labels, int FeatureCount) Load(
        IDataHandle data, string featureColumn, string labelColumn, CancellationToken ct)
    {
        using var table = data.ToTable(new() { Columns = [.. new[] { featureColumn, labelColumn }.Distinct()] }, ct);
        var labels = table.ReadDoubles(labelColumn, ct: ct);
        var features = table.ReadFeatures(featureColumn, ct: ct);
        return (features, labels, features.Width);
    }
}
