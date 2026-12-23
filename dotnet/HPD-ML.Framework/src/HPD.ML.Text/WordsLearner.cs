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

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => [new(_column, ColumnKind.Text)];

    public ISchema GetOutputSchema(ISchema inputSchema) => TextColumn.OutputSchema(inputSchema, _output);

    public IModel Fit(LearnerInput input) => Fit(input, CancellationToken.None);

    public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default) => Task.Run(() => Fit(input, ct), ct);

    private IModel Fit(LearnerInput input, CancellationToken ct)
    {
        input.RefuseInitialModel(this);
        var counts = new Dictionary<string, long>(StringComparer.Ordinal);
        var lookup = counts.GetAlternateLookup<ReadOnlySpan<char>>();
        using (var cursor = input.TrainData.GetCursor([_column]))
            while (cursor.MoveNext())
            {
                ct.ThrowIfCancellationRequested();
                input.Environment?.CancellationToken.ThrowIfCancellationRequested();
                foreach (var word in WordList.In(cursor.Current.GetValue<string?>(_column)))
                    lookup[word.Span] = lookup.TryGetValue(word.Span, out long count) ? count + 1 : 1;
            }
        if (counts.Count == 0)
            throw new InvalidOperationException($"There is not a single word in '{_column}'.");

        // Words that occur equally often go by the alphabet, so that the same texts always give the same numbers.
        var words = new WordList([.. counts.OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal)
            .Take(_max - WordList.First).Select(c => c.Key)]);
        return new Model(new WordsTransform(_column, words, _output), words);
    }
}

/// <summary>Turns texts into the numbers of their words, with a list that was learned.</summary>
public sealed class WordsTransform : ITransform, IRequiresColumns
{
    internal WordsTransform(string column, WordList words, string output) => (Column, Words, Output) = (column, words, output);

    public string Column { get; }
    public WordList Words { get; }
    public string Output { get; }

    public TransformProperties Properties => new() { PreservesRowCount = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => [new(Column, ColumnKind.Text)];

    public ISchema GetOutputSchema(ISchema inputSchema) => TextColumn.OutputSchema(inputSchema, Output);

    public IDataHandle Apply(IDataHandle input) => TextColumn.Apply(input, Column, Output, Words.Read);
}

/// <summary>What the steps of this package share.</summary>
internal static class TextColumn
{
    public static ISchema OutputSchema(ISchema input, string output)
        => OutputColumn.AddTo(input, new Column(output, FieldType.Scalar<int[]>()));

    public static IDataHandle Apply(IDataHandle input, string column, string output, Func<string?, int[]> read)
    {
        var schema = OutputSchema(input.Schema, output);
        return new CursorDataHandle(
            schema,
            columns => new MappedCursor(
                input.GetCursor(OutputColumn.Needed(input.Schema, columns, column)),
                row => new ReplacedColumnRow(row, schema, output, read(row.GetValue<string?>(column)))),
            input.RowCount,
            input.Ordering);
    }
}
