namespace HPD.ML.Transforms;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Gives each value of a column the number that was learned for it: the mean label of its rows, drawn toward the mean of
/// all. A missing value is a value of its own; one that was not seen gets the mean of all.
/// </summary>
public sealed class TargetEncodeTransform : ITransform, IRequiresColumns
{
    private readonly Dictionary<string, int> _keys;
    private readonly float[] _values;

    /// <param name="keys">For each value of the column, as text, its place in <paramref name="values"/>.</param>
    /// <param name="missing">What a missing value gets.</param>
    /// <param name="unknown">What a value that is not among the keys gets.</param>
    public TargetEncodeTransform(
        string columnName, IReadOnlyDictionary<string, int> keys, IReadOnlyList<float> values,
        float missing, float unknown, string? outputColumnName = null)
    {
        ColumnName = columnName;
        OutputColumnName = outputColumnName ?? columnName;
        _keys = Owned.Copy(keys);
        _values = [.. values];
        if (_keys.Values.Any(at => (uint)at >= (uint)_values.Length))
            throw new ArgumentException("A key's place is outside the values.", nameof(keys));
        (Missing, Unknown) = (missing, unknown);
    }

    public string ColumnName { get; }
    public string OutputColumnName { get; }
    public IReadOnlyDictionary<string, int> Keys => _keys;
    public IReadOnlyList<float> Values => _values;
    public float Missing { get; }
    public float Unknown { get; }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => [new(ColumnName, ColumnKind.Id)];

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => ColumnSteps.OutputSchema(inputSchema, ColumnName, OutputColumnName, DataType.Float32);

    public IDataHandle Apply(IDataHandle input)
        => ColumnSteps.Apply(input, GetOutputSchema(input.Schema), ColumnName, OutputColumnName, batch =>
        {
            var column = batch[ColumnName];
            var numbers = new float[batch.Rows];
            for (int row = 0; row < batch.Rows; row++)
                numbers[row] = column.IsMissing(row) ? Missing
                    : ColumnSteps.Key(_keys, column, row) is >= 0 and var at ? _values[at] : Unknown;
            return ColumnData.From<float>(numbers, DataType.Float32);
        });
}

/// <summary>
/// Learns a <see cref="TargetEncodeTransform"/>. The training rows' own output is computed out of fold: each row's
/// number comes from the labels of other rows only, never from its own. In a pipeline,
/// <c>ILearner.TargetEncode</c> also keeps the learners' groups together in the folds.
/// </summary>
/// <remarks>
/// A label is a number or a yes or no; a row without one is not learned from. The number of a value is
/// (sum of its labels + smoothing * mean of all) / (its rows + smoothing).
/// </remarks>
public sealed class TargetEncodeLearner : IFitTransform, IRequiresColumns
{
    private readonly string _columnName, _labelColumn;
    private readonly string? _outputColumnName;
    private readonly int _folds;
    private readonly SplitBy? _by;
    private readonly int? _seed;
    private readonly double _smoothing;

    /// <param name="folds">The folds of the training output, at least 2.</param>
    /// <param name="by">
    /// What the folds of the training output keep apart or share alike. With time, the rows that no fold tests have no
    /// number in that output.
    /// </param>
    /// <param name="smoothing">How many rows of the mean of all are added to each value's own. 0 for none.</param>
    public TargetEncodeLearner(
        string columnName, string labelColumn, int folds = 5, SplitBy? by = null, int? seed = null,
        double smoothing = 10, string? outputColumnName = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(folds, 2);
        ArgumentOutOfRangeException.ThrowIfNegative(smoothing);
        (_columnName, _labelColumn, _folds, _by, _seed) = (columnName, labelColumn, folds, by, seed);
        (_smoothing, _outputColumnName) = (smoothing, outputColumnName);
    }

    public IObservable<ProgressEvent> Progress => new ProgressSubject();

    public bool LearnsFromLabels => true;

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => [new(_columnName, ColumnKind.Id), new(_labelColumn, ColumnKind.Number)];

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => new TargetEncodeTransform(_columnName, new Dictionary<string, int>(), [], 0, 0, _outputColumnName)
            .GetOutputSchema(inputSchema);

    public IModel Fit(LearnerInput input, CancellationToken ct = default)
    {
        input.RefuseInitialModel(this);
        var transform = Learn(input.TrainData, ct);
        return new Model(transform, new TargetEncodeParameters(transform.Keys, transform.Values, transform.Unknown),
            input.TrainData.Schema);
    }

    public FitTransformResult FitTransform(LearnerInput input, CancellationToken ct = default)
    {
        var rows = input.TrainData.ToTable(ct: ct);
        var model = Fit(input with { TrainData = rows }, ct);
        var output = model.Transform.Apply(rows).ToTable(ct: ct);
        int count = checked((int)rows.RowCount!.Value);
        if (count == 0)
            return new(model, output);
        if (count < 2)
            throw new InvalidOperationException("Out-of-fold values need at least 2 training rows.");

        var numbers = new float[count];
        var there = new bool[count];
        var folds = rows.Folds(Math.Min(_folds, count), _by, _seed ?? input.Environment?.Seed ?? 0);
        foreach (var (train, test) in folds)
        {
            var applied = Learn(train, ct).Apply(test).Select(Output).ToTable(ct: ct);
            int next = 0;
            foreach (var batch in applied.Batches)
            {
                var values = batch[0].Column<float>();
                for (int row = 0; row < batch.Rows; row++)
                {
                    long at = test.Rows[next++];
                    (numbers[at], there[at]) = (values[row], true);
                }
            }
        }

        var field = output.Schema[Output];
        long start = 0;
        var batches = new List<ColumnBatch>();
        foreach (var batch in output.Batches)
        {
            using var writer = new ColumnWriter<float>(capacity: batch.Rows);
            for (int row = 0; row < batch.Rows; row++)
                if (there[start + row])
                    writer.Append(numbers[start + row]);
                else
                    writer.AppendMissing();
            start += batch.Rows;
            batches.Add(batch.With((field, writer.Finish())));
        }
        return new(model, Table.From(output.Schema, batches));
    }

    private string Output => _outputColumnName ?? _columnName;

    private TargetEncodeTransform Learn(IDataHandle data, CancellationToken ct)
    {
        var keys = new Dictionary<string, int>();
        var sums = new List<(double Sum, long Rows)>();
        (double Sum, long Rows) missing = default, all = default;
        foreach (var batch in data.Batches(new() { Columns = [.. new[] { _columnName, _labelColumn }.Distinct()] }, ct))
            using (batch)
            {
                ct.ThrowIfCancellationRequested();
                var column = batch[_columnName];
                var labels = batch.ReadDoubles(_labelColumn, MissingNumbers.NaN);
                for (int row = 0; row < batch.Rows; row++)
                {
                    double label = labels[row];
                    if (double.IsNaN(label))
                        continue;
                    all = (all.Sum + label, all.Rows + 1);
                    if (column.IsMissing(row))
                    {
                        missing = (missing.Sum + label, missing.Rows + 1);
                        continue;
                    }
                    int at = ColumnSteps.Key(keys, column, row);
                    if (at < 0)
                    {
                        keys[column.GetValue(row)!.ToString()!] = at = sums.Count;
                        sums.Add(default);
                    }
                    sums[at] = (sums[at].Sum + label, sums[at].Rows + 1);
                }
            }
        if (all.Rows == 0)
            throw new InvalidOperationException($"No row has a label in column '{_labelColumn}', so there is nothing to learn.");

        double mean = all.Sum / all.Rows;
        float Encoded((double Sum, long Rows) of)
            => (float)(of.Rows + _smoothing > 0 ? (of.Sum + _smoothing * mean) / (of.Rows + _smoothing) : mean);
        return new(_columnName, keys, [.. sums.Select(Encoded)], Encoded(missing), (float)mean, _outputColumnName);
    }
}

public sealed record TargetEncodeParameters(
    IReadOnlyDictionary<string, int> Keys, IReadOnlyList<float> Values, float Mean) : ILearnedParameters;
