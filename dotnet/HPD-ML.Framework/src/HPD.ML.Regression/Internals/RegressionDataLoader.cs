namespace HPD.ML.Regression;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>The features and labels that the regressions learn from. A label is a number of any type.</summary>
internal static class RegressionDataLoader
{
    /// <param name="check">Called with each batch of rows, in order; it throws for rows that cannot be learned from.</param>
    /// <param name="bytesPerRow">What the learner keeps for each row beside its features and label.</param>
    public static TrainingRows<double> Load(
        IDataHandle data, string featureColumn, string labelColumn, CancellationToken ct,
        Action<RowBlock<double>>? check = null, int bytesPerRow = 0)
        => TrainingRows<double>.Read(
            data, featureColumn, labelColumn, batch => batch.ReadDoubles(labelColumn),
            check is null ? null : (block, _) => check(block), ct, bytesPerRow: bytesPerRow);
}
