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
    private static readonly Schema Added = new([
        new Column("Score", FieldType.Scalar<float>()),
        new Column("PredictedLabel", FieldType.Scalar<bool>())
    ]);

    public IsolationForestParameters Parameters { get; }
    public string FeatureColumn { get; }

    public IsolationForestScoringTransform(IsolationForestParameters parameters, string featureColumn = "Features")
        => (Parameters, FeatureColumn) = (parameters, featureColumn);

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(FeatureColumn, ColumnKind.Features)];

    public ISchema GetOutputSchema(ISchema inputSchema) => OutputSchema(inputSchema);

    internal static ISchema OutputSchema(ISchema inputSchema)
        => inputSchema.MergeHorizontal(Added, ConflictPolicy.LastWriterWins);

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema),
            new ComputedColumns<float>([FeatureColumn], () => Score)
                .Give("Score", score => score)
                .Give("PredictedLabel", score => score > Parameters.Threshold));

    private float Score(IRow row)
    {
        if (row.TryGetValue<float[]>(FeatureColumn, out var vector))
            return Score(vector);
        float number = row.GetValue<float>(FeatureColumn);
        return Score(new ReadOnlySpan<float>(in number));
    }

    private float Score(ReadOnlySpan<float> features)
    {
        if (features.Length != Parameters.FeatureCount)
            throw new InvalidOperationException(
                $"The isolation forest was trained on {Parameters.FeatureCount} features, but '{FeatureColumn}' has {features.Length}. " +
                "Prepare the data as for training.");
        // An infinite value is let through: it is on one side of every split, and as odd as the greatest of all numbers.
        if (TensorPrimitives.IsNaNAny(features))
            throw FeatureRows.Gap(FeatureColumn);
        return Parameters.Score(features);
    }
}
