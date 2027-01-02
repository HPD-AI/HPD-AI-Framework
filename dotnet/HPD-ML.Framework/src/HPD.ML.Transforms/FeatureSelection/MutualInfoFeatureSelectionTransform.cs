namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Selects top-K features by mutual information with a label column.
/// Mutual information measures the dependency between each feature and the label:
/// MI(X,Y) = Σ p(x,y) * log(p(x,y) / (p(x) * p(y)))
/// Discretizes continuous features into bins before computing MI.
/// </summary>
public sealed class MutualInfoFeatureSelectionTransform : ITransform, IRequiresColumns
{
    private readonly string _labelColumn;
    private readonly IReadOnlyList<string> _selectedColumns;

    public string LabelColumn => _labelColumn;
    public IReadOnlyList<string> SelectedColumns => _selectedColumns;

    public MutualInfoFeatureSelectionTransform(
        string labelColumn,
        IReadOnlyList<string> selectedColumns)
    {
        _labelColumn = labelColumn;
        _selectedColumns = [.. selectedColumns];
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => _selectedColumns.Select(name => new ColumnRequirement(name));

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => new(inputSchema.Fields.Where(Stays)) { Level = inputSchema.Level };

    public IDataHandle Apply(IDataHandle input)
        => new SelectNode(input, this.OutputSchemaFor(input.Schema),
            [.. Enumerable.Range(0, input.Schema.Count).Where(i => Stays(input.Schema[i]))]);

    private bool Stays(DataField field) => field.Name == _labelColumn || _selectedColumns.Contains(field.Name);
}

/// <summary>
/// Fits a MutualInfoFeatureSelectionTransform by computing mutual information
/// between each feature column and the label, then selecting top-K.
/// </summary>
public sealed class MutualInfoFeatureSelectionLearner : IFoldAware, IRequiresColumns
{
    private readonly string _labelColumn;
    private readonly string[] _featureColumns;
    private readonly int _topK;
    private readonly int _numBins;

    public MutualInfoFeatureSelectionLearner(
        string labelColumn,
        string[] featureColumns,
        int topK = 10,
        int numBins = 32)
    {
        _labelColumn = labelColumn;
        _featureColumns = featureColumns;
        _topK = topK;
        _numBins = numBins;
    }

    public IObservable<ProgressEvent> Progress => new ProgressSubject();

    public bool LearnsFromLabels => true;

    // Each fold would select other features, so its own columns are not cross-fitted. A predictor after it whose output a
    // later learner reads is cross-fitted together with it.
    bool IFoldAware.SameMeaningInEveryFold => false;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => _featureColumns.Append(_labelColumn).Select(name => new ColumnRequirement(name, ColumnKind.Number));

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        // Which features are kept depends on the data, so every candidate is still possible here.
        => new MutualInfoFeatureSelectionTransform(_labelColumn, _featureColumns)
            .GetOutputSchema(inputSchema);

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);

        // Collect all feature + label values
        // The quantiles that the values are sorted into need every value.
        using var room = new AllRows("Feature selection by mutual information");
        string[] columns = [.. _featureColumns.Append(_labelColumn).Distinct()];
        var parts = columns.ToDictionary(c => c, _ => new List<float>());
        foreach (var batch in input.TrainData.Batches(new() { Columns = columns }, ct))
            using (batch)
                foreach (string column in columns)
                {
                    // The values, a sorted copy, and the bins.
                    room.Add(batch.Rows * 5L * sizeof(float));
                    parts[column].AddRange(batch.ReadSingles(column, MissingNumbers.NaN));
                }
        var featureValues = _featureColumns.ToDictionary(c => c, c => parts[c].ToArray());
        var labelValues = parts[_labelColumn].ToArray();

        int n = labelValues.Length;
        if (n == 0)
        {
            var transform = new MutualInfoFeatureSelectionTransform(_labelColumn, Array.Empty<string>());
            return new Model(transform, new MutualInfoParameters(new Dictionary<string, double>()), input.TrainData.Schema);
        }

        // Discretize label
        var labelBins = Discretize(labelValues, _numBins);

        // Compute MI for each feature
        var scores = new Dictionary<string, double>();
        foreach (var col in _featureColumns)
        {
            ct.ThrowIfCancellationRequested();
            var featureBins = Discretize(featureValues[col], _numBins);
            scores[col] = ComputeMutualInformation(featureBins, labelBins, n);
        }

        // Select top-K
        var selected = scores
            .OrderByDescending(kv => kv.Value)
            .Take(_topK)
            .Select(kv => kv.Key)
            .ToList();

        var selectedScores = scores
            .Where(kv => selected.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value);

        var result = new MutualInfoFeatureSelectionTransform(_labelColumn, selected);
        return new Model(result, new MutualInfoParameters(selectedScores), input.TrainData.Schema);
    }

    internal static int[] Discretize(IReadOnlyList<float> values, int numBins)
    {
        float[] sorted = [.. values];
        Array.Sort(sorted);

        var edges = new float[numBins - 1];
        for (int i = 0; i < edges.Length; i++)
        {
            int idx = (int)((i + 1.0) / numBins * sorted.Length);
            idx = Math.Min(idx, sorted.Length - 1);
            edges[i] = sorted[idx];
        }

        var bins = new int[values.Count];
        for (int i = 0; i < values.Count; i++)
        {
            int bin = Array.BinarySearch(edges, values[i]);
            bins[i] = bin < 0 ? ~bin : bin;
        }
        return bins;
    }

    internal static double ComputeMutualInformation(int[] x, int[] y, int n)
    {
        // Joint and marginal counts
        var joint = new Dictionary<(int, int), int>();
        var xCounts = new Dictionary<int, int>();
        var yCounts = new Dictionary<int, int>();

        for (int i = 0; i < n; i++)
        {
            var key = (x[i], y[i]);
            joint[key] = joint.GetValueOrDefault(key) + 1;
            xCounts[x[i]] = xCounts.GetValueOrDefault(x[i]) + 1;
            yCounts[y[i]] = yCounts.GetValueOrDefault(y[i]) + 1;
        }

        double mi = 0;
        foreach (var ((xi, yi), count) in joint)
        {
            double pxy = (double)count / n;
            double px = (double)xCounts[xi] / n;
            double py = (double)yCounts[yi] / n;
            if (pxy > 0 && px > 0 && py > 0)
                mi += pxy * Math.Log(pxy / (px * py));
        }

        return mi;
    }
}

public sealed record MutualInfoParameters(
    IReadOnlyDictionary<string, double> FeatureScores) : ILearnedParameters;
