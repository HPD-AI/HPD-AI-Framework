namespace HPD.ML.Core;

using HPD.ML.Abstractions;

public static class ReferenceExtensions
{
    private const int MostRows = 10_000, MostAnswered = 1_000, Ranges = 10, MostValues = 100, ValuesKept = 20;

    extension(IModel model)
    {
        /// <summary>
        /// The same model with a summary of <paramref name="data"/> in its contract: how the values of each input, and of
        /// each answer to them, are spread. <c>Fit</c> does this unless told not to. The summary is saved with the model,
        /// so it holds facts about the data: the bounds of ranges of numbers, and the values of columns that hold few.
        /// A model that is not a <see cref="Model"/>, or has no contract, is given back as it is.
        /// </summary>
        /// <param name="data">The training rows.</param>
        /// <param name="ct">Stops the reading of the rows.</param>
        /// <param name="unseen">
        /// Rows that the model was not trained on, such as validation rows. The answers are then summarized from these:
        /// a model answers its own training rows more surely than new ones, and against those, new rows that are like
        /// the old ones can seem to have drifted. Without them, or if they lack an input, the training rows are used.
        /// </param>
        public IModel WithReference(IDataHandle data, CancellationToken ct = default, IDataHandle? unseen = null)
        {
            if (model is not Model { Contract: { } contract } plain || contract.Find(ModelContract.Predict) is not { } predict)
                return model;

            // Pictures and files are not summarized: reading each of them once more would cost much of what training does.
            var columns = predict.Inputs.Fields
                .Where(c => data.Schema.Find(c.Name) is not null && !IsCostly(c, predict))
                .ToList();
            if (columns.Count == 0)
                return model;

            var sample = Sample(data, columns, ct);
            var summaries = new List<ColumnSummary>();
            foreach (var column in columns)
                summaries.Add(Summarize(column.Name, output: false, sample.Select(row => row[columns.IndexOf(column)])));

            // A stateful model's answer to a row depends on the rows before it, which a sample does not keep.
            if (!predict.Stateful && columns.Count == predict.Inputs.Count && sample.Count > 0)
            {
                var (schema, asked) = (data.Schema, sample);
                if (unseen is not null && columns.All(c => unseen.Schema.Find(c.Name) is not null)
                    && Sample(unseen, columns, ct) is { Count: > 0 } others)
                    (schema, asked) = (unseen.Schema, others);
                summaries.AddRange(Answers(plain.Transform, schema, columns, [.. asked.Take(MostAnswered)], predict, ct));
            }

            return plain with { Contract = contract with { Reference = summaries } };
        }
    }

    /// <summary>
    /// How the answers to some rows are spread, or nothing if the model cannot answer one of them, as a network cannot for
    /// a value far larger than the rest. Training has succeeded by then, and a summary is no reason to lose its model.
    /// </summary>
    private static List<ColumnSummary> Answers(
        ITransform transform, DataSchema schema, List<DataField> columns, List<object?[]> sample, ModelOperation predict,
        CancellationToken ct)
    {
        var names = predict.Outputs.Fields.Select(c => c.Name).ToList();
        var answers = names.ConvertAll(_ => new List<object?>());
        try
        {
            var rows = Table.From((ReadOnlySpan<(string, ColumnData)>)[.. columns.Select((c, i) => (c.Name,
                ColumnData.FromArray(sample.Select(row => row[i]).ToArray(), schema[c.Name].Type)))]);
            foreach (var batch in transform.Apply(rows).Batches(new() { Columns = names }, ct))
                using (batch)
                    for (int i = 0; i < names.Count; i++)
                        answers[i].AddRange(batch.ReadValues(names[i]));
        }
        catch (InvalidOperationException)
        {
            return [];
        }

        return [.. names.Select((name, i) => Summarize(name, output: true, answers[i]))];
    }

    private static bool IsCostly(DataField column, ModelOperation operation)
        => column.Type.Shape.Count > 1 || column.Type.Kind == DataKind.Large
            || operation.Details.FirstOrDefault(d => d.Column == column.Name)?.Kind == ValueKind.File;

    /// <summary>Some rows, each as likely as any other, the same ones every time.</summary>
    private static List<object?[]> Sample(IDataHandle data, List<DataField> columns, CancellationToken ct)
    {
        var sample = new List<object?[]>();
        var random = new Random(0);
        long seen = 0;
        string[] names = [.. columns.Select(c => c.Name)];
        foreach (var batch in data.Batches(new() { Columns = names }, ct))
            using (batch)
                for (int at = 0; at < batch.Rows; at++)
                {
                    long place = seen++ < MostRows ? sample.Count : random.NextInt64(seen);
                    if (place >= MostRows)
                        continue;
                    var row = new object?[columns.Count];
                    for (int i = 0; i < row.Length; i++)
                        row[i] = batch[i].GetValue(at);
                    if (place == sample.Count)
                        sample.Add(row);
                    else
                        sample[(int)place] = row;
                }

        return sample;
    }

    private static ColumnSummary Summarize(string column, bool output, IEnumerable<object?> values)
    {
        var all = values.ToList();
        var there = all.Where(v => v is not (null or "" or float.NaN or double.NaN)).Select(v => v!).ToList();
        double missing = all.Count == 0 ? 0 : (double)(all.Count - there.Count) / all.Count;

        ColumnSummary Summary(SummaryOf of, IReadOnlyList<double> edges, IReadOnlyList<string> named, IReadOnlyList<double> shares)
            => new(column, output, all.Count, missing, of, edges, named, shares);

        ColumnSummary Ranged(SummaryOf of, IEnumerable<double> numbers)
        {
            var sorted = numbers.Where(double.IsFinite).Order().ToArray();
            if (sorted.Length == 0)
                return Summary(of, [], [], []);
            double[] edges = [.. Enumerable.Range(1, Ranges - 1).Select(i => sorted[(long)i * (sorted.Length - 1) / Ranges]).Distinct()];
            var shares = new double[edges.Length + 1];
            foreach (double number in sorted)
            {
                int range = Array.BinarySearch(edges, number);
                shares[range >= 0 ? range : ~range] += 1.0 / sorted.Length;
            }

            return Summary(of, edges, [], shares);
        }

        ColumnSummary? Counted(int most)
        {
            var counts = there.CountBy(v => Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)!).ToList();
            if (counts.Count > most)
                return null;
            var kept = counts.OrderByDescending(c => c.Value).ThenBy(c => c.Key, StringComparer.Ordinal).Take(ValuesKept).ToList();
            double total = there.Count;
            return Summary(
                SummaryOf.Category, [], [.. kept.Select(c => c.Key)],
                [.. kept.Select(c => c.Value / total), (total - kept.Sum(c => c.Value)) / total]);
        }

        if (there.Count == 0)
            return Summary(SummaryOf.Value, [], [], []);

        return there[0] switch
        {
            // Text that hardly repeats is what somebody wrote, so only its length is kept.
            string => (there.Count >= 2 * there.Distinct().Count() ? Counted(MostValues) : null)
                ?? Ranged(SummaryOf.Length, there.Select(v => (double)((string)v).Length)),
            byte[] => Ranged(SummaryOf.Length, there.Select(v => (double)((byte[])v).Length)),
            float[] => Ranged(SummaryOf.Norm, there.Select(v => Norm(((float[])v).Select(x => (double)x)))),
            double[] => Ranged(SummaryOf.Norm, there.Select(v => Norm((double[])v))),
            int[] => Ranged(SummaryOf.Norm, there.Select(v => Norm(((int[])v).Select(x => (double)x)))),
            bool or sbyte or byte or short or ushort or int or uint or long or ulong
                => Counted(ValuesKept) ?? Ranged(SummaryOf.Value, there.Select(Number)),
            float or double or decimal => Ranged(SummaryOf.Value, there.Select(Number)),
            _ => Summary(SummaryOf.Value, [], [], [])
        };

        static double Number(object value) => Convert.ToDouble(value, System.Globalization.CultureInfo.InvariantCulture);
        static double Norm(IEnumerable<double> numbers) => Math.Sqrt(numbers.Sum(x => x * x));
    }
}
