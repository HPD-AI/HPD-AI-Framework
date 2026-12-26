namespace HPD.ML.NeuralNetworks;

using System.Collections.Concurrent;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Predicts with a trained network, many rows at a time. Several threads may use it at once.</summary>
internal sealed class NetworkTransform : ITransform, IRequiresColumns
{
    private readonly ConcurrentDictionary<string, Lazy<IPrepared>> _compiled = new();
    private readonly Tensor[] _leaves;
    private readonly Weights _weights = new(); // frozen, and what kernels prepared of them

    /// <summary>Takes the numbers the network has now. Training it further does not change this transform.</summary>
    public NetworkTransform(Module network, Signature signature, NetworkParameters? parameters = null)
    {
        Network = network;
        Signature = signature;
        Numbers = [.. network.Numbers().Select(n => (n.Name, n.Stored.Leaf, n.Stored.Keep()))];
        Parameters = parameters ?? new(
            Numbers.Where(n => n.Data is not null).ToDictionary(n => n.Name, IReadOnlyList<float> (n) => Array.AsReadOnly(n.Data!)).AsReadOnly());
        var frozen = Numbers.Where(n => n is { Leaf: not null, Data: not null }).ToArray();
        _leaves = [.. frozen.Select(n => n.Leaf!).Distinct()];
        foreach (var (_, leaf, data) in frozen)
            _weights.Add(leaf!, data!);
    }

    public Module Network { get; }
    public Signature Signature { get; }
    public NetworkParameters Parameters { get; }

    /// <summary>Every weight and state. One that never got a shape or numbers, because nothing uses it, has null.</summary>
    public (string Name, Tensor? Leaf, float[]? Data)[] Numbers { get; }

    public TransformProperties Properties => new() { PreservesRowCount = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => Signature.Features.Select(f => new ColumnRequirement(f.Name));

    public ISchema GetOutputSchema(ISchema inputSchema)
    {
        foreach (var feature in Signature.Features)
            Feature.Find(inputSchema, feature.Name);
        return Signature.OutputSchema(inputSchema, Signature.Answer, Signature.Outputs);
    }

    public IDataHandle Apply(IDataHandle input)
        => new ColumnsDataHandle(input, GetOutputSchema(input.Schema), new Answers(this));

    /// <summary>The columns that the network adds.</summary>
    private sealed class Answers(NetworkTransform transform) : ComputedColumns([.. transform.Signature.Features.Select(f => f.Name)])
    {
        public override IReadOnlyCollection<string> Names { get; } = transform.Signature.Answer switch
        {
            Answer.YesNo => ["Score", "Probability", "PredictedLabel"],
            Answer.Class => ["Score", "PredictedLabel"],
            _ => ["Score"]
        };

        public override IRowCursor Cursor(IRowCursor input, ISchema schema, Dictionary<string, string> kept, string[] names)
            => new NetworkCursor(transform, schema, [.. kept.Keys.Union(Reads)], input);

        public override Dictionary<string, Array> Fill(
            InMemoryDataHandle input, ISchema schema, string[] names, Action? beforeEachRow)
        {
            using var cursor = new NetworkCursor(transform, schema, [], input.GetCursor(Reads));
            var answers = Materializer.ReadRows(cursor, schema, names, beforeEachRow);
            return names.ToDictionary(name => name, answers.Column);
        }
    }

    /// <summary>
    /// What the network gives for these rows, one after another: for classes, their probabilities, and for amounts, the
    /// units of the label.
    /// </summary>
    public float[] Predict(ArraySegment<float[][]> rows)
    {
        // Rows of one shape go together. A list of words is only filled up as far as it would be alone, because a
        // network that does not skip the zeros gives other results with more of them.
        var all = Enumerable.Range(0, rows.Count);
        IEnumerable<IEnumerable<int>> shapes = !Signature.Features.Any(f => f.IsWords) ? [all] : all.GroupBy(row => string.Join(",",
            rows[row].Where((_, i) => Signature.Features[i].IsWords).Select(words => Feature.FilledLength(words.Length))));

        int outputs = Signature.Outputs;
        var answers = new float[rows.Count * outputs];
        foreach (var shape in shapes)
        {
            int[] together = [.. shape];
            // In powers of two, so that there are few shapes to compile.
            for (int at = 0, count; at < together.Length; at += count)
            {
                count = 1 << int.Log2(together.Length - at);
                var part = together.AsSpan(at, count);
                float[] numbers = Run(Signature.Batch(rows, part));
                for (int i = 0; i < count; i++)
                    numbers.AsSpan(i * outputs, outputs).CopyTo(answers.AsSpan(part[i] * outputs));
            }
        }
        return answers;
    }

    private float[] Run(Values[] inputs)
    {
        // Lazy, so that threads that need the same shape at once compile it once.
        var program = _compiled.GetOrAdd(
            string.Join(";", inputs.Select(v => string.Join(",", v.Shape))),
            _ => new(() => Compile([.. inputs.Select(v => v.Shape)]))).Value;
        float[][] outputs = [.. program.Graph.Outputs.Select(o => new float[o.Length])];
        // All weights are frozen, so nothing is held, and threads can share the place for it.
        program.Run([.. inputs.Select(v => v.Data)], program.Hold(), outputs);
        return outputs[0];
    }

    private IPrepared Compile(int[][] shapes)
    {
        using var recording = new Recording(training: false);
        var (inputs, output) = Signature.Record(Network, shapes);
        recording.Complete();
        var answer = Signature.Answer == Answer.Class ? Tensor.Softmax(output) : Signature.Scaling?.ToLabel(output) ?? output;
        // Every row is predicted as if nothing had been read before: what caches held at first is a frozen 0.
        Tensor[] caches = [.. recording.Caches.Values.Select(c => c.Leaf)];
        foreach (var cache in caches)
            _weights.Add(cache, new float[cache.Length]);
        return Engine.Current.Compile(new(inputs, [answer], [.. _leaves, .. caches])).Prepare(_weights);
    }
}
