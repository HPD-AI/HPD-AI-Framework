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

    private DataField[] Added() => _mode switch
    {
        OutputMode.BinaryClassification =>
            [new("Score", DataType.Float32), new("Probability", DataType.Float32), new("PredictedLabel", DataType.Bool)],
        OutputMode.Multiclass =>
            [new("Score", DataType.Vector(DataType.Float32, _numberOfClasses)), new("PredictedLabel", DataType.UInt32)],
        _ => [new("Score", DataType.Float32)] // Regression, Ranking
    };

    public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(Added());

    public IDataHandle Apply(IDataHandle input)
    {
        var added = Added();
        return input.Compute(added, [_featureColumn], batch =>
        {
            // NaN is what the trees take to mean missing.
            var x = batch.ReadFeatures(_featureColumn, MissingNumbers.NaN);
            int rows = x.Rows;
            var raw = new double[rows][];
            for (int row = 0; row < rows; row++)
                raw[row] = _params.Ensemble.Score(x[row]);

            switch (_mode)
            {
                case OutputMode.BinaryClassification:
                    var probabilities = Array.ConvertAll(raw, r => Sigmoid(r[0]));
                    return
                    [
                        ColumnData.From<float>(Array.ConvertAll(raw, r => (float)r[0])),
                        ColumnData.From<float>(probabilities),
                        ColumnData.From<bool>(Array.ConvertAll(probabilities, p => p >= 0.5f))
                    ];
                case OutputMode.Multiclass:
                    var scores = new float[checked(rows * _numberOfClasses)];
                    var labels = new uint[rows];
                    for (int row = 0; row < rows; row++)
                    {
                        var classes = Softmax(raw[row]);
                        classes.CopyTo(scores, row * _numberOfClasses);
                        labels[row] = (uint)Largest(classes);
                    }
                    return [ColumnData.From<float>(scores, added[0].Type), ColumnData.From<uint>(labels)];
                case OutputMode.LogLinkRegression:
                    return [ColumnData.From<float>(Array.ConvertAll(raw, r => (float)Math.Exp(r[0])))];
                default:
                    return [ColumnData.From<float>(Array.ConvertAll(raw, r => (float)r[0]))];
            }
        });
    }

    private static int Largest(float[] values)
    {
        int largest = 0;
        for (int i = 1; i < values.Length; i++)
            if (values[i] > values[largest])
                largest = i;
        return largest;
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
