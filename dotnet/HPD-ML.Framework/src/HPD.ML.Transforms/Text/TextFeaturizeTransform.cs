namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// All-in-one text featurization: tokenize, lowercase, n-grams, TF-IDF, and removal of stop words if asked for.
/// </summary>
public sealed class TextFeaturizeLearner : ILearner, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string _outputColumnName;
    private readonly TextFeaturizeOptions _options;

    public TextFeaturizeLearner(
        string columnName,
        string? outputColumnName = null,
        TextFeaturizeOptions? options = null)
    {
        _columnName = columnName;
        _outputColumnName = outputColumnName ?? $"{columnName}_Features";
        _options = options ?? new TextFeaturizeOptions();
    }

    public IObservable<ProgressEvent> Progress => new ProgressSubject();

    public bool LearnsFromLabels => false;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName, ColumnKind.Text)];

    /// <summary>The number of features is known only after fitting.</summary>
    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => inputSchema.With(new DataField(_outputColumnName, DataType.List(DataType.Float32)));

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);

        var docFreq = new Dictionary<string, int>();
        int totalDocs = 0;

        foreach (var batch in input.TrainData.Batches(new() { Columns = [_columnName] }, ct))
            using (batch)
                foreach (var text in batch.ReadTexts(_columnName))
                {
                    var tokens = Tokenize(text ?? "", _options);
                    var unique = new HashSet<string>(ExtractNgrams(tokens, _options));
                    foreach (var ng in unique)
                        docFreq[ng] = docFreq.GetValueOrDefault(ng) + 1;
                    totalDocs++;
                }

        var topFeatures = docFreq
            .OrderByDescending(kv => kv.Value)
            .Take(_options.MaxFeatures)
            .Select((kv, idx) => (kv.Key, Index: idx, Idf: Math.Log((double)totalDocs / kv.Value)))
            .ToList();

        var featureIndex = topFeatures.ToDictionary(f => f.Key, f => f.Index);
        var idfWeights = new double[topFeatures.Count];
        foreach (var f in topFeatures)
            idfWeights[f.Index] = f.Idf;

        var transform = new TextFeaturizeTransform(
            _columnName, _outputColumnName, featureIndex, idfWeights, _options);

        return new Model(transform, new TextFeaturizeParameters(featureIndex, idfWeights), input.TrainData.Schema);
    }

    internal static string[] Tokenize(string text, TextFeaturizeOptions options)
    {
        if (options.CaseNormalize)
            text = text.ToLowerInvariant();
        return text.Split(options.Separators, StringSplitOptions.RemoveEmptyEntries);
    }

    internal static IEnumerable<string> ExtractNgrams(string[] tokens, TextFeaturizeOptions options)
    {
        if (options.RemoveStopWords)
            tokens = tokens.Where(t => !StopWords.English.Contains(t)).ToArray();

        for (int n = options.NgramMin; n <= options.NgramMax; n++)
        {
            for (int i = 0; i <= tokens.Length - n; i++)
            {
                yield return string.Join("|", tokens[i..(i + n)]);
            }
        }
    }
}

public sealed class TextFeaturizeTransform : ITransform, IRequiresColumns
{
    private readonly string _columnName;
    private readonly string _outputColumnName;
    private readonly IReadOnlyDictionary<string, int> _featureIndex;
    private readonly double[] _idfWeights;
    private readonly TextFeaturizeOptions _options;

    public string ColumnName => _columnName;
    public string OutputColumnName => _outputColumnName;
    public IReadOnlyDictionary<string, int> FeatureIndex => _featureIndex;
    public IReadOnlyList<double> IdfWeights => _idfWeights;
    public TextFeaturizeOptions Options => _options;

    public TextFeaturizeTransform(
        string columnName,
        string outputColumnName,
        IReadOnlyDictionary<string, int> featureIndex,
        double[] idfWeights,
        TextFeaturizeOptions options)
    {
        _columnName = columnName;
        _outputColumnName = outputColumnName;
        _featureIndex = Owned.Copy(featureIndex);
        _idfWeights = [.. idfWeights];
        _options = options;
    }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName, ColumnKind.Text)];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema.With(Output);

    private DataField Output => new(_outputColumnName,
        _featureIndex.Count > 0 ? DataType.Vector(DataType.Float32, _featureIndex.Count) : DataType.List(DataType.Float32));

    public IDataHandle Apply(IDataHandle input)
    {
        var output = Output;
        return input.Compute([output], [_columnName], batch =>
        {
            var texts = batch.ReadTexts(_columnName);
            int width = _featureIndex.Count;
            var vectors = new float[texts.Length * width];
            var counts = new Dictionary<string, int>();
            for (int row = 0; row < texts.Length; row++)
            {
                counts.Clear();
                var tokens = TextFeaturizeLearner.Tokenize(texts[row] ?? "", _options);
                foreach (var term in TextFeaturizeLearner.ExtractNgrams(tokens, _options))
                    counts[term] = counts.GetValueOrDefault(term) + 1;

                foreach (var (term, count) in counts)
                    if (_featureIndex.TryGetValue(term, out int index))
                        vectors[row * width + index] = (float)(count * _idfWeights[index]);
            }
            return [ColumnSteps.Floats(output.Type, vectors, null, texts.Length, width)];
        });
    }
}

public sealed record TextFeaturizeOptions
{
    public bool CaseNormalize { get; init; } = true;
    /// <summary>
    /// Drops common English words. They include words such as "not", so it can turn a meaning around. Default: false.
    /// </summary>
    public bool RemoveStopWords { get; init; }
    public int NgramMin { get; init; } = 1;
    public int NgramMax { get; init; } = 2;
    public int MaxFeatures { get; init; } = 10000;
    public char[] Separators { get; init; } = [' ', '\t', '\n', '\r', '.', ',', ';', '!', '?'];
}

public sealed record TextFeaturizeParameters(
    IReadOnlyDictionary<string, int> FeatureIndex,
    double[] IdfWeights) : ILearnedParameters;

internal static class StopWords
{
    public static readonly HashSet<string> English =
    [
        "a", "an", "and", "are", "as", "at", "be", "been", "but", "by",
        "for", "from", "had", "has", "have", "he", "her", "his", "how",
        "i", "if", "in", "into", "is", "it", "its", "me", "my", "no",
        "nor", "not", "of", "on", "or", "our", "out", "own", "she",
        "so", "some", "than", "that", "the", "their", "them", "then",
        "there", "these", "they", "this", "to", "too", "up", "us",
        "very", "was", "we", "were", "what", "when", "where", "which",
        "while", "who", "why", "will", "with", "you", "your"
    ];
}
