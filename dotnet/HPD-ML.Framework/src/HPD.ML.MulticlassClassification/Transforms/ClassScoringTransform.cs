namespace HPD.ML.MulticlassClassification;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Adds Score, a vector with the probability of each class, and PredictedLabel, the number of the most probable one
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

    public DataSchema GetOutputSchema(DataSchema inputSchema) => OutputSchema(inputSchema, Parameters.ClassCount);

    /// <param name="classCount">Null if it is not known yet.</param>
    internal static DataSchema OutputSchema(DataSchema inputSchema, int? classCount) => inputSchema.With(Added(classCount));

    private static DataField[] Added(int? classCount) =>
    [
        new("Score", classCount is { } count ? DataType.Vector(DataType.Float32, count) : DataType.List(DataType.Float32)),
        new("PredictedLabel", DataType.UInt32)
    ];

    public IDataHandle Apply(IDataHandle input)
    {
        var added = Added(Parameters.ClassCount);
        return input.Compute(added, [FeatureColumn], batch =>
        {
            var x = batch.ReadFeatures(FeatureColumn);
            int classes = Parameters.ClassCount;
            if (x.Rows > 0 && x.Width != Parameters.FeatureCount)
                throw new InvalidOperationException(
                    $"'{FeatureColumn}' has {x.Width} values, but the model was trained on {Parameters.FeatureCount}. Prepare the data as for the training.");

            var probabilities = new float[checked(x.Rows * classes)];
            var labels = new uint[x.Rows];
            double[] wide = new double[Parameters.FeatureCount], scores = new double[classes];
            for (int row = 0; row < x.Rows; row++)
            {
                if (Features.FindUnusable(x[row]) is >= 0 and var place)
                    throw new InvalidOperationException($"'{FeatureColumn}' has {Features.Describe(x[row], place)}. {Features.Advice}");
                Features.Widen(x[row], wide);
                Parameters.Score(wide, scores);
                labels[row] = Probabilities(scores, probabilities.AsSpan(row * classes, classes));
            }
            return [ColumnData.From<float>(probabilities, added[0].Type), ColumnData.From<uint>(labels)];
        });
    }

    /// <summary>The probabilities of the scores, which are overwritten, and the most probable class.</summary>
    private static uint Probabilities(Span<double> scores, Span<float> probabilities)
    {
        int best = 0;
        for (int c = 1; c < scores.Length; c++)
            if (scores[c] > scores[best])
                best = c;

        double largest = scores[best], sum = 0;
        for (int c = 0; c < scores.Length; c++)
            sum += scores[c] = Math.Exp(scores[c] - largest);
        for (int c = 0; c < scores.Length; c++)
            probabilities[c] = (float)(scores[c] / sum);
        return (uint)best;
    }
}
