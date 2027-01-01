namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Computes a confusion matrix from predictions and labels.
/// Returns a DataHandle where each row is a (TrueLabel, PredictedLabel, Count) triple.
/// </summary>
public sealed class ConfusionMatrixTransform : ITransform
{
    private readonly string _labelColumn;
    private readonly string _predictedLabelColumn;

    public ConfusionMatrixTransform(
        string labelColumn = "Label",
        string predictedLabelColumn = "PredictedLabel")
    {
        _labelColumn = labelColumn;
        _predictedLabelColumn = predictedLabelColumn;
    }

    public TransformProperties Properties => new() { PreservesRowCount = false };

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => new(new("TrueLabel", DataType.Text), new("PredictedLabel", DataType.Text), new("Count", DataType.Int32));

    public IDataHandle Apply(IDataHandle input)
    {
        var counts = new Dictionary<(string True, string Predicted), int>();

        foreach (var batch in input.Batches(new() { Columns = [.. new[] { _labelColumn, _predictedLabelColumn }.Distinct()] }))
            using (batch)
            {
                var labels = batch.ReadValues(_labelColumn);
                var predictions = batch.ReadValues(_predictedLabelColumn);
                for (int row = 0; row < batch.Rows; row++)
                {
                    var key = (labels[row]?.ToString() ?? "", predictions[row]?.ToString() ?? "");
                    counts[key] = counts.GetValueOrDefault(key) + 1;
                }
            }

        var trueLabels = counts.Keys.Select(k => k.True).ToArray();
        var predictedLabels = counts.Keys.Select(k => k.Predicted).ToArray();
        var countValues = counts.Values.ToArray();

        return Table.From(
            ("TrueLabel", trueLabels),
            ("PredictedLabel", predictedLabels),
            ("Count", countValues));
    }
}

/// <summary>
/// Convenience methods for confusion matrix display.
/// </summary>
public static class ConfusionMatrixFormatter
{
    public static string Format(IDataHandle confusionMatrix)
    {
        var trueColumn = confusionMatrix.ReadTexts("TrueLabel");
        var predictedColumn = confusionMatrix.ReadTexts("PredictedLabel");
        var countColumn = confusionMatrix.ReadDoubles("Count");
        var rows = trueColumn.Select((t, i) => (True: t!, Predicted: predictedColumn[i]!, Count: (int)countColumn[i])).ToList();

        var labels = rows.Select(r => r.True)
            .Union(rows.Select(r => r.Predicted))
            .Distinct().Order().ToList();

        var sb = new System.Text.StringBuilder();

        // Header
        sb.Append("".PadRight(15));
        foreach (var l in labels) sb.Append(l.PadRight(12));
        sb.AppendLine();

        // Rows
        foreach (var trueLabel in labels)
        {
            sb.Append(trueLabel.PadRight(15));
            foreach (var predLabel in labels)
            {
                int count = rows.FirstOrDefault(r => r.True == trueLabel && r.Predicted == predLabel).Count;
                sb.Append(count.ToString().PadRight(12));
            }
            sb.AppendLine();
        }

        return sb.ToString();
    }
}
