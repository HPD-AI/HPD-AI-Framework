namespace HPD.ML.Clustering;

using System.Numerics.Tensors;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Adds "PredictedLabel": the cluster of each row, from 1, or 0 for noise. There is no "Score", because the clusters
/// have no centre to be near to.
/// </summary>
public sealed class DbscanScoringTransform : ITransform, IRequiresColumns
{
    internal static readonly DataField Label =
        new("PredictedLabel", DataType.UInt32, AnnotationSet.Empty.With(ColumnRoles.NoiseLabel, 0));
    private static readonly DataField[] Added = [Label];

    public DbscanParameters Parameters { get; }
    public string FeatureColumn { get; }

    public DbscanScoringTransform(DbscanParameters parameters, string featureColumn = "Features")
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
                    $"The clusters were found with {Parameters.FeatureCount} features, but '{FeatureColumn}' has {x.Width}. " +
                    "Prepare the data as for training.");
            // An infinite value is let through: it is far from every cluster, so the row is noise.
            if (TensorPrimitives.IsNaNAny<float>(x.Values))
                throw FeatureRows.Gap(FeatureColumn);
            var clusters = new uint[x.Rows];
            for (int row = 0; row < x.Rows; row++)
                clusters[row] = Parameters.ClusterOf(x[row]);
            return [ColumnData.From<uint>(clusters)];
        });
}
