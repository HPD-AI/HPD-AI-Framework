namespace HPD.ML.BinaryClassification;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Scores rows using w·x + b, then applies sigmoid for probability.
/// Adds "Score" (raw), "Probability" (sigmoid), and "PredictedLabel" columns.
/// </summary>
public sealed class LinearScoringTransform : ITransform, IRequiresColumns
{
    private readonly LinearModelParameters _params;
    private readonly string _featureColumn;
    private readonly double _threshold;

    public LinearModelParameters Parameters => _params;
    public string FeatureColumn => _featureColumn;
    public double Threshold => _threshold;

    public LinearScoringTransform(
        LinearModelParameters parameters,
        string featureColumn = "Features",
        double threshold = 0.5)
    {
        _params = parameters;
        _featureColumn = featureColumn;
        _threshold = threshold;
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_featureColumn, ColumnKind.Features)];

    private static readonly DataField[] Added =
        [new("Score", DataType.Float32), new("Probability", DataType.Float32), new("PredictedLabel", DataType.Bool)];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(Added);

    public IDataHandle Apply(IDataHandle input)
        => input.Compute(Added, [_featureColumn], batch =>
        {
            var x = batch.ReadFeatures(_featureColumn, width: _params.FeatureCount);
            var scores = new float[x.Rows];
            var probabilities = new float[x.Rows];
            var labels = new bool[x.Rows];
            for (int row = 0; row < x.Rows; row++)
            {
                double score = _params.Score(x[row]);
                double probability = 1.0 / (1.0 + Math.Exp(-score));
                (scores[row], probabilities[row], labels[row]) = ((float)score, (float)probability, probability >= _threshold);
            }
            return [ColumnData.From<float>(scores), ColumnData.From<float>(probabilities), ColumnData.From<bool>(labels)];
        });
}
