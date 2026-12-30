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
    private static readonly Schema Added = new([
        new Column("PredictedLabel", FieldType.Scalar<uint>(), AnnotationSet.Empty.With(ColumnRoles.NoiseLabel, 0))
    ]);

    public DbscanParameters Parameters { get; }
    public string FeatureColumn { get; }

    public DbscanScoringTransform(DbscanParameters parameters, string featureColumn = "Features")
        => (Parameters, FeatureColumn) = (parameters, featureColumn);

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(FeatureColumn, ColumnKind.Features)];

    public ISchema GetOutputSchema(ISchema inputSchema) => OutputSchema(inputSchema);

    internal static ISchema OutputSchema(ISchema inputSchema)
        => inputSchema.MergeHorizontal(Added, ConflictPolicy.LastWriterWins);

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema),
            ComputedColumns.One("PredictedLabel", FeatureColumn, Cluster));

    private uint Cluster(IRow row)
    {
        if (row.TryGetValue<float[]>(FeatureColumn, out var vector))
            return Cluster(vector);
        float number = row.GetValue<float>(FeatureColumn);
        return Cluster(new ReadOnlySpan<float>(in number));
    }

    private uint Cluster(ReadOnlySpan<float> features)
    {
        if (features.Length != Parameters.FeatureCount)
            throw new InvalidOperationException(
                $"The clusters were found with {Parameters.FeatureCount} features, but '{FeatureColumn}' has {features.Length}. " +
                "Prepare the data as for training.");
        // An infinite value is let through: it is far from every cluster, so the row is noise.
        if (TensorPrimitives.IsNaNAny(features))
            throw FeatureRows.Gap(FeatureColumn);
        return Parameters.ClusterOf(features);
    }
}
