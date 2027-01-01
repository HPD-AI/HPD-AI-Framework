namespace HPD.ML.Evaluation;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>
/// Computes ranking metrics: NDCG and DCG at various K values.
/// </summary>
public sealed class RankingMetricsTransform : ITransform, IRedrawable
{
    private readonly string _labelColumn;
    private readonly string _scoreColumn;
    private readonly string _groupColumn;
    private readonly int[] _truncationLevels;

    public RankingMetricsTransform(
        string labelColumn = "Label",
        string scoreColumn = "Score",
        string groupColumn = "GroupId",
        int[]? truncationLevels = null)
    {
        _labelColumn = labelColumn;
        _scoreColumn = scoreColumn;
        _groupColumn = groupColumn;
        _truncationLevels = truncationLevels ?? [1, 3, 5, 10];
    }

    string IRedrawable.GroupColumn => _groupColumn;

    public TransformProperties Properties => new() { PreservesRowCount = false };

    public DataSchema GetOutputSchema(DataSchema inputSchema)
        => new(_truncationLevels.SelectMany(k => new DataField[]
        {
            new($"NDCG@{k}", DataType.Float64),
            new($"DCG@{k}", DataType.Float64)
        }));

    /// <summary>The rows of each search, in the order in which the searches first appear, and the first row of each.</summary>
    private (List<(double Label, double Score)> Rows, int First)[] Read(IDataHandle input)
    {
        var groups = new Dictionary<object, List<(double Label, double Score)>>();

        var first = new List<int>();
        int row = 0;
        foreach (var batch in input.Batches(new() { Columns = [.. new[] { _labelColumn, _scoreColumn, _groupColumn }.Distinct()] }))
            using (batch)
            {
                var ids = batch.ReadValues(_groupColumn);
                var labels = batch.ReadDoubles(_labelColumn);
                var scores = batch.ReadDoubles(_scoreColumn);
                for (int i = 0; i < batch.Rows; i++, row++)
                {
                    // A group id is only compared, so its type does not matter
                    var group = ids[i] ?? "";
                    if (!groups.TryGetValue(group, out var members))
                    {
                        groups[group] = members = [];
                        first.Add(row);
                    }
                    members.Add((labels[i], scores[i]));
                }
            }

        return [.. groups.Values.Zip(first)];
    }

    public IDataHandle Apply(IDataHandle input)
    {
        var groups = Read(input);

        var columnData = new List<(string Name, Array Values)>();
        foreach (var k in _truncationLevels)
        {
            double avgDcg = 0, avgNdcg = 0;
            foreach (var (group, _) in groups)
            {
                var (dcg, ndcg) = Gain(group, k);
                avgDcg += dcg;
                avgNdcg += ndcg;
            }
            int numGroups = groups.Length;
            columnData.Add(($"NDCG@{k}", new double[] { numGroups > 0 ? avgNdcg / numGroups : 0 }));
            columnData.Add(($"DCG@{k}", new double[] { numGroups > 0 ? avgDcg / numGroups : 0 }));
        }

        return Table.From((ReadOnlySpan<(string, Array)>)columnData.ToArray());
    }

    private static (double Dcg, double Ndcg) Gain(List<(double Label, double Score)> group, int k)
    {
        double dcg = ComputeDcg(group.OrderByDescending(x => x.Score).Take(k).Select(x => x.Label));
        double ideal = ComputeDcg(group.OrderByDescending(x => x.Label).Take(k).Select(x => x.Label));
        return (dcg, ideal > 0 ? dcg / ideal : 0);
    }

    // A search is worth the same whichever others are drawn, so it is measured once. A search drawn twice counts
    // twice. (The transform, given its rows twice, would take them for one longer search.)
    RedrawnMetric IRedrawable.Prepare(IDataHandle predictions, string metric)
    {
        int at = metric.IndexOf('@');
        bool normalized = metric.StartsWith('N');
        int k = int.Parse(metric.AsSpan(at + 1), System.Globalization.CultureInfo.InvariantCulture);
        var groups = Read(predictions);
        var first = Array.ConvertAll(groups, group => group.First);
        var gains = Array.ConvertAll(groups, group => normalized ? Gain(group.Rows, k).Ndcg : Gain(group.Rows, k).Dcg);

        return new RedrawnBy(groups.Sum(group => group.Rows.Count), counts =>
        {
            long n = 0;
            double sum = 0;
            for (int g = 0; g < gains.Length; g++)
            {
                n += counts[first[g]];
                sum += counts[first[g]] * gains[g];
            }
            return sum / n;
        });
    }

    internal static double ComputeDcg(IEnumerable<double> relevances)
    {
        double dcg = 0;
        int i = 0;
        foreach (var rel in relevances)
        {
            dcg += (Math.Pow(2, rel) - 1) / Math.Log2(i + 2);
            i++;
        }
        return dcg;
    }
}
