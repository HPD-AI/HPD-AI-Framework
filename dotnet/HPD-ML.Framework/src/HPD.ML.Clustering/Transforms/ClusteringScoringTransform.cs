namespace HPD.ML.Clustering;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Assigns each row a cluster ID and a distance vector to all centroids.
/// Output: PredictedLabel (uint, 1-indexed), Score (float[K] distances).
/// </summary>
public sealed class ClusteringScoringTransform : ITransform, IRequiresColumns
{
    private readonly ClusteringModelParameters _params;
    private readonly string _featureColumn;

    public ClusteringModelParameters Parameters => _params;
    public string FeatureColumn => _featureColumn;

    public ClusteringScoringTransform(ClusteringModelParameters parameters, string featureColumn = "Features")
    {
        _params = parameters;
        _featureColumn = featureColumn;
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_featureColumn, ColumnKind.Features)];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(Added());

    private DataField[] Added() => [new("PredictedLabel", DataType.UInt32), new("Score", DataType.Vector(DataType.Float32, _params.K))];

    public IDataHandle Apply(IDataHandle input)
    {
        var added = Added();
        return input.Compute(added, [_featureColumn], batch =>
        {
            var x = batch.ReadFeatures(_featureColumn, width: _params.Dimensionality);
            var clusters = new uint[x.Rows];
            var distances = new float[checked(x.Rows * _params.K)];
            for (int row = 0; row < x.Rows; row++)
            {
                int nearest = 0;
                float least = float.MaxValue;
                for (int k = 0; k < _params.K; k++)
                {
                    float distance = distances[row * _params.K + k] = _params.DistanceSquared(x[row], k);
                    if (distance < least)
                        (least, nearest) = (distance, k);
                }
                clusters[row] = (uint)(nearest + 1);
            }
            return [ColumnData.From<uint>(clusters), ColumnData.From<float>(distances, added[1].Type)];
        });
    }
}
