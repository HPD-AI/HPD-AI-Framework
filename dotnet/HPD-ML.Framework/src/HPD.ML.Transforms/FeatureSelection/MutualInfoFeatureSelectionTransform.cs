namespace HPD.ML.Transforms;

using System.Runtime.InteropServices;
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

        string[] features = [.. _featureColumns];
        if (features.Distinct().Count() != features.Length)
            throw new ArgumentException("A feature column is named twice.", nameof(input));
        string[] columns = [.. features.Append(_labelColumn).Distinct()];
        var schema = input.TrainData.Schema;
        // Whole numbers and yes or no are classes, each counted on its own. Other numbers are binned as a feature is.
        bool classes = schema.Find(_labelColumn)?.Type.Kind is >= DataKind.Bool and <= DataKind.UInt64;
        string[] binned = classes ? [.. features.Distinct()] : columns;
        int labelAt = classes ? -1 : Array.IndexOf(binned, _labelColumn);

        using var read = new Reread(input.TrainData, columns, ct);
        using var labels = classes ? new KeyTable([schema[_labelColumn].Type], missingMatches: true, BatchPool.Shared) : null;
        var heldLabels = new List<int>();
        long rows = 0;
        bool first = true;
        using var ranks = Ranks.Find("Feature selection by mutual information", sink =>
        {
            sink.Begin(binned.Length);
            read.Each(batch =>
            {
                for (int c = 0; c < binned.Length; c++)
                    sink.Add(c, batch.ReadSingles(binned[c], MissingNumbers.NaN));
                if (!first)
                    return;
                rows += batch.Rows;
                if (labels is not null)
                {
                    var ids = labels.Add([batch[_labelColumn]]);
                    if (sink.IsHolding)
                        heldLabels.AddRange(ids);
                    else
                        heldLabels = [];
                }
            });
            first = false;
        }, (_, count) =>
        {
            var places = new long[count == 0 ? 0 : _numBins - 1];
            for (int i = 0; i < places.Length; i++)
                places[i] = Math.Min((long)((i + 1.0) / _numBins * count), count - 1);
            return places;
        }, keep: true, bytesPerValue: 5 * sizeof(float), ct: ct);

        if (rows == 0)
        {
            var transform = new MutualInfoFeatureSelectionTransform(_labelColumn, Array.Empty<string>());
            var none = new MutualInfoParameters(new Dictionary<string, double>()) { Passes = ranks.Passes };
            return new Model(transform, none, schema);
        }

        // The joint counts of each feature and the label, in the order in which the pairs first appear.
        var joint = features.Select(_ => new Dictionary<(int, int), long>()).ToArray();
        int[] featureAt = [.. features.Select(name => Array.IndexOf(binned, name))];
        using var room = BatchPool.Shared.Reserve();
        void Count(int feature, ReadOnlySpan<float> values, ReadOnlySpan<int> y)
        {
            var edges = ranks.Of(featureAt[feature]);
            var counts = joint[feature];
            for (int row = 0; row < values.Length; row++)
                CollectionsMarshal.GetValueRefOrAddDefault(counts, (Bin(edges, values[row]), y[row]), out _)++;
        }
        int[] Bins(ReadOnlySpan<float> values)
        {
            var edges = ranks.Of(labelAt);
            var bins = new int[values.Length];
            for (int row = 0; row < bins.Length; row++)
                bins[row] = Bin(edges, values[row]);
            return bins;
        }

        int passes = ranks.Passes;
        if (ranks.IsHolding)
        {
            var y = classes
                ? CollectionsMarshal.AsSpan(heldLabels)
                : Bins(CollectionsMarshal.AsSpan(ranks.Held(labelAt)));
            for (int f = 0; f < features.Length; f++)
            {
                ct.ThrowIfCancellationRequested();
                Count(f, CollectionsMarshal.AsSpan(ranks.Held(featureAt[f])), y);
            }
        }
        else
        {
            passes++;
            read.Each(batch =>
            {
                var y = labels is not null
                    ? labels.Add([batch[_labelColumn]])
                    : Bins(batch.ReadSingles(_labelColumn, MissingNumbers.NaN));
                for (int f = 0; f < features.Length; f++)
                    Count(f, batch.ReadSingles(features[f], MissingNumbers.NaN), y);
                // About what a dictionary takes for each pair, and the classes.
                long bytes = joint.Sum(j => j.Count * 48L) + (labels?.Bytes ?? 0);
                if (bytes > room.Bytes && !room.TryGrow(bytes - room.Bytes))
                    throw new MemoryBudgetException(
                        "Feature selection by mutual information counts every pair of a feature's bin and a class of the " +
                        $"label, and they do not fit the memory budget of {BatchPool.Shared.Budget:N0} bytes. Raise " +
                        "BatchPool.Shared.Budget.");
            });
        }

        // Compute MI for each feature
        var scores = new Dictionary<string, double>();
        for (int f = 0; f < features.Length; f++)
            scores[features[f]] = Information(joint[f], rows);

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
        var parameters = new MutualInfoParameters(selectedScores) { Rows = rows, Passes = passes };
        return new Model(result, parameters, schema);
    }

    private static int Bin(float[] edges, float value)
    {
        int bin = Array.BinarySearch(edges, value);
        return bin < 0 ? ~bin : bin;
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
            bins[i] = Bin(edges, values[i]);
        return bins;
    }

    internal static double ComputeMutualInformation(int[] x, int[] y, int n)
    {
        var joint = new Dictionary<(int, int), long>();
        for (int i = 0; i < n; i++)
            CollectionsMarshal.GetValueRefOrAddDefault(joint, (x[i], y[i]), out _)++;
        return Information(joint, n);
    }

    private static double Information(Dictionary<(int, int), long> joint, long n)
    {
        var xCounts = new Dictionary<int, long>();
        var yCounts = new Dictionary<int, long>();
        foreach (var ((xi, yi), count) in joint)
        {
            CollectionsMarshal.GetValueRefOrAddDefault(xCounts, xi, out _) += count;
            CollectionsMarshal.GetValueRefOrAddDefault(yCounts, yi, out _) += count;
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
    IReadOnlyDictionary<string, double> FeatureScores) : ILearnedParameters
{
    /// <summary>The training rows that were counted; 0 in a model that was loaded, as it is not saved.</summary>
    public long Rows { get; init; }

    /// <summary>How many times they were read; more than once where they did not fit in memory.</summary>
    public int Passes { get; init; }
}
