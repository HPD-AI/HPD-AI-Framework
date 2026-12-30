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

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        var outputColumns = new Schema([
            new Column("PredictedLabel", FieldType.Scalar<uint>()),
            new Column("Score", FieldType.Vector<float>(_params.K))
        ]);
        return inputSchema.MergeHorizontal(outputColumns, ConflictPolicy.LastWriterWins);
    }

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema),
            new ComputedColumns<(uint Cluster, float[] Distances)>([_featureColumn], () => row =>
            {
                var features = ExtractFeatures(row);
                var distances = new float[_params.K];
                int nearest = 0;
                float least = float.MaxValue;
                for (int k = 0; k < distances.Length; k++)
                {
                    distances[k] = _params.DistanceSquared(features, k);
                    if (distances[k] < least)
                        (least, nearest) = (distances[k], k);
                }
                return ((uint)(nearest + 1), distances);
            })
            .Give("PredictedLabel", s => s.Cluster)
            .Give("Score", s => s.Distances));

    private ReadOnlySpan<float> ExtractFeatures(IRow row)
    {
        if (row.TryGetValue<float[]>(_featureColumn, out var vector))
            return vector;

        // Single scalar feature
        var scalar = row.GetValue<float>(_featureColumn);
        return new float[] { scalar };
    }
}
