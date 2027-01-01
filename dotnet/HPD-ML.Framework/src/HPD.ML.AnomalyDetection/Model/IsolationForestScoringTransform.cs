namespace HPD.ML.AnomalyDetection;

using System.Numerics.Tensors;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Adds "Score" (0 to 1, higher is odder) and "PredictedLabel" (true if the score is above the threshold). The names
/// are those of a yes/no classifier, so that the same metrics measure the result if there are labels.
/// </summary>
public sealed class IsolationForestScoringTransform : ITransform, IRequiresColumns
{
    private static readonly DataField[] Added = [new("Score", DataType.Float32), new("PredictedLabel", DataType.Bool)];

    public IsolationForestParameters Parameters { get; }
    public string FeatureColumn { get; }

    public IsolationForestScoringTransform(IsolationForestParameters parameters, string featureColumn = "Features")
        => (Parameters, FeatureColumn) = (parameters, featureColumn);

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(FeatureColumn, ColumnKind.Features)];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => OutputSchema(inputSchema);

    internal static DataSchema OutputSchema(DataSchema inputSchema) => inputSchema.With(Added);

    public IDataHandle Apply(IDataHandle input)
        => input.Compute(Added, [FeatureColumn], batch =>
        {
            var x = batch.ReadFeatures(FeatureColumn);
            if (x.Rows > 0 && x.Width != Parameters.FeatureCount)
                throw new InvalidOperationException(
                    $"The isolation forest was trained on {Parameters.FeatureCount} features, but '{FeatureColumn}' has {x.Width}. " +
                    "Prepare the data as for training.");
            // An infinite value is let through: it is on one side of every split, and as odd as the greatest of all numbers.
            if (TensorPrimitives.IsNaNAny<float>(x.Values))
                throw FeatureRows.Gap(FeatureColumn);
            var scores = new float[x.Rows];
            var odd = new bool[x.Rows];
            for (int row = 0; row < x.Rows; row++)
            {
                scores[row] = Parameters.Score(x[row]);
                odd[row] = scores[row] > Parameters.Threshold;
            }
            return [ColumnData.From<float>(scores), ColumnData.From<bool>(odd)];
        });
}
