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

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        var columns = inputSchema.Columns.ToList();
        columns.Add(new Column("Score", FieldType.Scalar<float>()));
        columns.Add(new Column("Probability", FieldType.Scalar<float>()));
        columns.Add(new Column("PredictedLabel", FieldType.Scalar<bool>()));
        return new Schema(columns, inputSchema.Level);
    }

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema),
            new ComputedColumns<(double Score, double Probability)>([_featureColumn], () => row =>
            {
                double score = _params.Score(row, _featureColumn);
                return (score, 1.0 / (1.0 + Math.Exp(-score)));
            })
            .Give("Score", s => (float)s.Score)
            .Give("Probability", s => (float)s.Probability)
            .Give("PredictedLabel", s => s.Probability >= _threshold));
}
