namespace HPD.ML.BinaryClassification;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>The features and yes-or-no labels that the linear classifiers learn from.</summary>
internal static class TrainingDataLoader
{
    public static (FeatureMatrix Features, bool[] Labels, int FeatureCount) Load(
        IDataHandle data, string featureColumn, string labelColumn, CancellationToken ct)
    {
        using var table = data.ToTable(new() { Columns = [.. new[] { featureColumn, labelColumn }.Distinct()] }, ct);
        var labels = table.ReadYesNo(labelColumn, ct);
        var features = table.ReadFeatures(featureColumn, ct: ct);
        YesNo.CheckBothKinds(labels, labelColumn);
        return (features, labels, features.Width);
    }
}
