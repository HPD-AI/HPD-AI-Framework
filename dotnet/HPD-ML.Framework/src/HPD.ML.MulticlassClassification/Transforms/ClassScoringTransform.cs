namespace HPD.ML.MulticlassClassification;

using System.Buffers;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Adds Score, a float[] with the probability of each class, and PredictedLabel, the number of the most probable one
/// as uint. These are the columns of LightGBM for several classes, so that one model can take the place of the other.
/// </summary>
public sealed class ClassScoringTransform : ITransform, IRequiresColumns
{
    public ClassScoringTransform(ClassParameters parameters, string featureColumn = "Features")
    {
        Parameters = parameters;
        FeatureColumn = featureColumn;
    }

    public ClassParameters Parameters { get; }
    public string FeatureColumn { get; }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(FeatureColumn, ColumnKind.Features)];

    public ISchema GetOutputSchema(ISchema inputSchema) => OutputSchema(inputSchema, Parameters.ClassCount);

    /// <param name="classCount">Null if it is not known yet.</param>
    internal static ISchema OutputSchema(ISchema inputSchema, int? classCount)
        => inputSchema.MergeHorizontal(new Schema(
        [
            new Column("Score", classCount is { } count ? FieldType.Vector<float>(count) : new FieldType(typeof(float), IsVector: true)),
            new Column("PredictedLabel", FieldType.Scalar<uint>())
        ]), ConflictPolicy.LastWriterWins);

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema),
            new ComputedColumns<(float[] Probabilities, uint Class)>([FeatureColumn], () => Score)
                .Give("Score", s => s.Probabilities)
                .Give("PredictedLabel", s => s.Class));

    private (float[], uint) Score(IRow row)
    {
        ReadOnlySpan<float> features = row.TryGetValue<float[]>(FeatureColumn, out var vector) ? vector : [row.GetValue<float>(FeatureColumn)];
        int classes = Parameters.ClassCount;
        if (features.Length != Parameters.FeatureCount)
            throw new InvalidOperationException(
                $"'{FeatureColumn}' has {features.Length} values, but the model was trained on {Parameters.FeatureCount}. Prepare the data as for the training.");
        if (Features.FindUnusable(features) is >= 0 and var place)
            throw new InvalidOperationException($"'{FeatureColumn}' has {Features.Describe(features, place)}. {Features.Advice}");

        const int most = 512;
        int size = features.Length + classes;
        var rented = size > most ? ArrayPool<double>.Shared.Rent(size) : null;
        Span<double> numbers = rented is null ? stackalloc double[size] : rented.AsSpan(0, size);
        var wide = numbers[..features.Length];
        var scores = numbers[features.Length..];

        Features.Widen(features, wide);
        Parameters.Score(wide, scores);
        var result = Probabilities(scores);
        if (rented is not null)
            ArrayPool<double>.Shared.Return(rented);
        return result;
    }

    private static (float[], uint) Probabilities(Span<double> scores)
    {
        int best = 0;
        for (int c = 1; c < scores.Length; c++)
            if (scores[c] > scores[best])
                best = c;

        double largest = scores[best], sum = 0;
        for (int c = 0; c < scores.Length; c++)
            sum += scores[c] = Math.Exp(scores[c] - largest);
        var probabilities = new float[scores.Length];
        for (int c = 0; c < scores.Length; c++)
            probabilities[c] = (float)(scores[c] / sum);
        return (probabilities, (uint)best);
    }
}
