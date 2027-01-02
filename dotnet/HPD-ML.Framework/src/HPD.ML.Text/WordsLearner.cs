namespace HPD.ML.Text;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Learns which words occur, and turns texts into lists of their numbers.</summary>
public sealed class WordsLearner : ILearner, IRequiresColumns
{
    private readonly string _column, _output;
    private readonly int _max;

    public WordsLearner(string column, int max, string output)
    {
        ArgumentException.ThrowIfNullOrEmpty(column);
        ArgumentException.ThrowIfNullOrEmpty(output);
        if (max <= WordList.First)
            throw new ArgumentOutOfRangeException(nameof(max), max,
                "It counts 0, which fills up short texts, and 1, which is an unknown word. So it must be at least 3, and is usually thousands.");
        (_column, _max, _output) = (column, max, output);
    }

    public IObservable<ProgressEvent> Progress => new ProgressSubject();

    public bool LearnsFromLabels => false;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => [new(_column, ColumnKind.Text)];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => TextSteps.OutputSchema(inputSchema, _output);

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        var lookup = counts.GetAlternateLookup<ReadOnlySpan<char>>();
        foreach (var batch in input.TrainData.Batches(new() { Columns = [_column] }, ct))
            using (batch)
                foreach (var text in batch.ReadTexts(_column))
                    foreach (var word in WordList.In(text))
                        lookup[word.Span] = lookup.TryGetValue(word.Span, out long count) ? count + 1 : 1;
        if (counts.Count == 0)
            throw new InvalidOperationException($"There is not a single word in '{_column}'.");

        // Words that occur equally often go by the alphabet, so that the same texts always give the same numbers.
        var words = new WordList([.. counts.OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal)
            .Take(_max - WordList.First).Select(c => c.Key)]);
        return new Model(new WordsTransform(_column, words, _output), words, input.TrainData.Schema);
    }
}

/// <summary>Turns texts into the numbers of their words, with a list that was learned.</summary>
public sealed class WordsTransform : ITransform, IRequiresColumns
{
    internal WordsTransform(string column, WordList words, string output) => (Column, Words, Output) = (column, words, output);

    public string Column { get; }
    public WordList Words { get; }
    public string Output { get; }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => [new(Column, ColumnKind.Text)];

    public DataSchema GetOutputSchema(DataSchema inputSchema) => TextSteps.OutputSchema(inputSchema, Output);

    public IDataHandle Apply(IDataHandle input) => TextSteps.Apply(input, Column, Output, Words.Read);
}

/// <summary>What the steps of this package share.</summary>
internal static class TextSteps
{
    private static DataField Added(string output) => new(output, DataType.List(DataType.Int32));

    public static DataSchema OutputSchema(DataSchema input, string output) => input.With(Added(output));

    /// <summary>The numbers of each text. A missing text gives what <paramref name="read"/> gives for null.</summary>
    public static IDataHandle Apply(IDataHandle input, string column, string output, Func<string?, int[]> read)
        => input.Compute([Added(output)], [column], batch =>
        {
            var texts = batch[column].Text();
            using var lists = new ListBuilder();
            using var numbers = new ColumnWriter<int>();
            for (int row = 0; row < batch.Rows; row++)
            {
                var given = read(texts.GetString(row));
                numbers.Append(given);
                lists.Append(given.Length);
            }
            return [lists.Finish(numbers.Finish())];
        });
}
