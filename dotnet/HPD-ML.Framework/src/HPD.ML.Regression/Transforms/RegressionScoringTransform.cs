namespace HPD.ML.Regression;

using HPD.ML.Abstractions;
using HPD.ML.BinaryClassification;
using HPD.ML.Core;

/// <summary>
/// Applies a linear model to produce regression predictions.
/// Output column: "Score" (float).
/// For Poisson: applies exp() to the linear score.
/// </summary>
public sealed class RegressionScoringTransform : ITransform, IRequiresColumns
{
    private readonly LinearModelParameters _params;
    private readonly string _featureColumn;
    private readonly bool _applyExp;

    public LinearModelParameters Parameters => _params;
    public string FeatureColumn => _featureColumn;
    public bool AppliesExp => _applyExp;

    public RegressionScoringTransform(
        LinearModelParameters parameters,
        string featureColumn = "Features",
        bool applyExp = false)
    {
        _params = parameters;
        _featureColumn = featureColumn;
        _applyExp = applyExp;
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_featureColumn, ColumnKind.Features)];

    private static readonly DataField[] Added = [new("Score", DataType.Float32)];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(Added);

    public IDataHandle Apply(IDataHandle input)
        => input.Compute(Added, [_featureColumn], batch =>
        {
            var x = batch.ReadFeatures(_featureColumn, width: _params.FeatureCount);
            var scores = new float[x.Rows];
            for (int row = 0; row < x.Rows; row++)
            {
                double score = _params.Score(x[row]);
                scores[row] = (float)(_applyExp ? Math.Exp(score) : score);
            }
            return [ColumnData.From<float>(scores)];
        });
}
