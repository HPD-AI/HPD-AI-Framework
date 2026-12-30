namespace HPD.ML.LightGBM;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Scores new data using a trained tree ensemble.
/// All prediction happens in managed code — no native LightGBM dependency at inference time.
/// </summary>
public sealed class TreeEnsembleScoringTransform : ITransform, IRequiresColumns
{
    public enum OutputMode
    {
        /// <summary>Score is the sum of the leaves. Ranking uses this too.</summary>
        Regression,
        /// <summary>Score is the sum of the leaves, and Probability its sigmoid.</summary>
        BinaryClassification,
        /// <summary>Score is the vector of class probabilities.</summary>
        Multiclass,
        /// <summary>The trees predict a logarithm, as for Poisson and Tweedie. Score is its exponential.</summary>
        LogLinkRegression
    }

    private readonly TreeEnsembleParameters _params;
    private readonly string _featureColumn;
    private readonly OutputMode _mode;
    private readonly int _numberOfClasses;

    public TreeEnsembleParameters Parameters => _params;
    public string FeatureColumn => _featureColumn;
    public OutputMode Mode => _mode;
    public int NumberOfClasses => _numberOfClasses;

    public TreeEnsembleScoringTransform(
        TreeEnsembleParameters parameters,
        string featureColumn,
        OutputMode mode,
        int numberOfClasses = 2)
    {
        _params = parameters;
        _featureColumn = featureColumn;
        _mode = mode;
        _numberOfClasses = numberOfClasses;
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_featureColumn, ColumnKind.Features)];

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        Column[] columns = _mode switch
        {
            OutputMode.BinaryClassification =>
            [
                new Column("Score", FieldType.Scalar<float>()),
                new Column("Probability", FieldType.Scalar<float>()),
                new Column("PredictedLabel", FieldType.Scalar<bool>())
            ],
            OutputMode.Multiclass =>
            [
                new Column("Score", FieldType.Vector<float>(_numberOfClasses)),
                new Column("PredictedLabel", FieldType.Scalar<uint>())
            ],
            _ => // Regression, Ranking
            [
                new Column("Score", FieldType.Scalar<float>())
            ]
        };

        return inputSchema.MergeHorizontal(new Schema(columns), ConflictPolicy.LastWriterWins);
    }

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, this.OutputSchemaFor(input.Schema), _mode switch
        {
            OutputMode.BinaryClassification => Scores(raw => (Score: (float)raw[0], Probability: Sigmoid(raw[0])))
                .Give("Score", s => s.Score)
                .Give("Probability", s => s.Probability)
                .Give("PredictedLabel", s => s.Probability >= 0.5f),
            OutputMode.Multiclass => Scores(Softmax)
                .Give("Score", probabilities => probabilities)
                .Give("PredictedLabel", probabilities => (uint)Largest(probabilities)),
            OutputMode.LogLinkRegression => Scores(raw => (float)Math.Exp(raw[0])).Give("Score", s => s),
            _ => Scores(raw => (float)raw[0]).Give("Score", s => s) // Regression, Ranking
        });

    private ComputedColumns<T> Scores<T>(Func<double[], T> from)
        => new([_featureColumn], () => row => from(_params.Ensemble.Score(ExtractFeatures(row))));

    private static int Largest(float[] values)
    {
        int largest = 0;
        for (int i = 1; i < values.Length; i++)
            if (values[i] > values[largest])
                largest = i;
        return largest;
    }

    private ReadOnlySpan<float> ExtractFeatures(IRow row)
    {
        if (row.TryGetValue<float[]>(_featureColumn, out var vector))
            return vector;
        return new float[] { row.GetValue<float>(_featureColumn) };
    }

    private static float Sigmoid(double x) => (float)(1 / (1 + Math.Exp(-x)));

    private static float[] Softmax(double[] scores)
    {
        double max = double.MinValue;
        for (int i = 0; i < scores.Length; i++)
            if (scores[i] > max) max = scores[i];

        double sum = 0;
        for (int i = 0; i < scores.Length; i++)
            sum += Math.Exp(scores[i] - max);

        var result = new float[scores.Length];
        for (int i = 0; i < scores.Length; i++)
            result[i] = (float)(Math.Exp(scores[i] - max) / sum);

        return result;
    }
}
