namespace HPD.ML.Clustering;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// What <see cref="DbscanLearner.Cluster"/> found in the training rows. A model keeps every core point in memory, and
/// where they do not fit, there are still the labels. Dispose it to delete the files that the labels may be in.
/// </summary>
public sealed class DbscanClustering : IDisposable
{
    private const int LabelsAtOnce = 4096;
    private static readonly DataSchema LabelSchema = new([DbscanScoringTransform.Label]);

    private readonly Func<uint[]>? _labels;
    private readonly IModel? _model;
    private readonly string? _noModel;
    private SpillTable? _table;

    internal DbscanClustering(Func<uint[]> labels, IModel? model, string? noModel)
        => (_labels, _model, _noModel) = (labels, model, noModel);

    public required int RowCount { get; init; }
    public required int CoreCount { get; init; }
    public required int ClusterCount { get; init; }
    public required int NoiseRowCount { get; init; }

    /// <summary>How many times the data was read: more than once where it did not fit in memory.</summary>
    public required int Passes { get; init; }

    /// <summary>The cluster of each training row, in the order of the rows, from 1, or 0 for noise.</summary>
    public IDataHandle Labels => _table ?? Write(_labels!());

    /// <exception cref="MemoryBudgetException">The core points do not fit the memory budget.</exception>
    public IModel Model => _model ?? throw new MemoryBudgetException(_noModel!);

    internal SpillTable Write(uint[] labels)
    {
        var table = new SpillTable(LabelSchema);
        try
        {
            for (int first = 0; first < labels.Length; first += LabelsAtOnce)
            {
                int count = Math.Min(LabelsAtOnce, labels.Length - first);
                table.Add(new(LabelSchema, [ColumnData.From<uint>(labels.AsSpan(first, count))], count,
                    sources: RowPositions.Range(0, first, count)));
            }
            return _table = table;
        }
        catch
        {
            table.Dispose();
            throw;
        }
    }

    public void Dispose() => _table?.Dispose();
}
