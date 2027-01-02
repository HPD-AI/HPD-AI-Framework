namespace HPD.ML.BinaryClassification;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>The features and yes-or-no labels that the linear classifiers learn from.</summary>
internal static class TrainingDataLoader
{
    /// <param name="bytesPerRow">What the learner keeps for each row beside its features and label.</param>
    public static TrainingRows<bool> Load(
        IDataHandle data, string featureColumn, string labelColumn, CancellationToken ct, int bytesPerRow = 0)
    {
        bool yes = false, no = false;
        var rows = TrainingRows<bool>.Read(
            data, featureColumn, labelColumn, batch => batch.ReadYesNo(labelColumn),
            (block, _) =>
            {
                for (int i = 0; i < block.Count; i++)
                    if (block.Label(i))
                        yes = true;
                    else
                        no = true;
            }, ct, bytesPerRow: bytesPerRow);
        if (rows.Count > 0 && !(yes && no))
        {
            rows.Dispose();
            throw YesNo.OnlyOneKind(yes, labelColumn);
        }
        return rows;
    }
}
