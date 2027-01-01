namespace HPD.ML.NeuralNetworks;

using System.Collections.Concurrent;
using System.Numerics.Tensors;
using System.Runtime.ExceptionServices;
using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Predicts with a trained network, many rows at a time. Several threads may use it at once.</summary>
internal sealed class NetworkTransform : ITransform, IRequiresColumns
{
    private readonly ConcurrentDictionary<string, Once<IPrepared>> _compiled = new();
    private readonly Tensor[] _leaves;
    private readonly Stored[] _stored; // whose numbers each of those is
    private readonly Weights _weights = new(); // frozen, and what kernels prepared of them
    private readonly PlacementMap? _placement; // where it runs, or null for one device
    private readonly DataField[] _added;
    private const int RowsAtOnce = 256;        // that go through the network together
    private const int MostNumbers = 1 << 16;   // only a few large photos are in memory at once

    /// <summary>
    /// Takes the numbers the network has now. Training it further does not change this transform. Its ternary weights
    /// are taken over: they are packed, and the network keeps no floats of them, so that it only predicts from here on.
    /// </summary>
    public NetworkTransform(Module network, Signature signature, NetworkParameters? parameters = null)
    {
        Network = network;
        Signature = signature;
        _added = Signature.NewColumns(signature.Answer, signature.Outputs);
        var numbers = network.Numbers();
        // Each once, also one that two layers share.
        var taken = new Dictionary<Stored, IReadOnlyList<float>?>();
        foreach (var (name, stored) in numbers)
        {
            if (taken.ContainsKey(stored))
                continue;
            // What a saved model holds of a ternary weight comes packed already, and is taken as it is.
            if (parameters is not null && parameters.Weights.TryGetValue(name, out var saved) && saved is TernaryNumbers packed)
                taken[stored] = packed;
            else if (stored is Weight { Format: WeightFormat.Ternary } && stored.Data is { } hidden)
                taken[stored] = new TernaryNumbers(Ternary.Pack(hidden, stored.Leaf!.Sizes[0]), hidden.Length);
            else
                taken[stored] = stored.Keep() is { } data ? Array.AsReadOnly(data) : null;
            if (taken[stored] is TernaryNumbers ternary)
            {
                stored.Freeze(ternary.Weight);
                _weights.Add(stored.Leaf!, ternary.Weight);
            }
            else if (stored.Keep() is { } data)
                _weights.Add(stored.Leaf!, data);
        }
        Numbers = [.. numbers.Select(n => (n.Name, n.Stored.Leaf, taken[n.Stored]))];
        Parameters = parameters ?? new(
            Numbers.Where(n => n.Values is not null).ToDictionary(n => n.Name, n => n.Values!).AsReadOnly());
        _stored = [.. numbers.Where(n => taken[n.Stored] is not null).Select(n => n.Stored).Distinct()];
        _leaves = [.. _stored.Select(s => s.Leaf!)];
    }

    // The same model, run elsewhere. It takes over the frozen numbers, so that an engine has them once.
    private NetworkTransform(NetworkTransform of, PlacementMap placement)
    {
        (Network, Signature, Parameters, Numbers, _added) = (of.Network, of.Signature, of.Parameters, of.Numbers, of._added);
        (_stored, _leaves, _weights, _placement) = (of._stored, of._leaves, of._weights, placement);
    }

    /// <summary>This model predicting on the devices of a placement.</summary>
    public NetworkTransform On(Placement placement) => new(this, placement.Of(Network));

    public Module Network { get; }
    public Signature Signature { get; }
    public NetworkParameters Parameters { get; }

    /// <summary>Every weight and state. One that never got a shape or numbers, because nothing uses it, has null.</summary>
    public (string Name, Tensor? Leaf, IReadOnlyList<float>? Values)[] Numbers { get; }

    public TransformProperties Properties => new() { PreservesRowCount = true, RowsIndependent = true };

    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns
        => Signature.Features.Select(f => new ColumnRequirement(f.Name));

    public DataSchema GetOutputSchema(DataSchema inputSchema)
    {
        foreach (var feature in Signature.Features)
            Feature.Find(inputSchema, feature.Name);
        return inputSchema.With(_added);
    }

    public IDataHandle Apply(IDataHandle input)
    {
        GetOutputSchema(input.Schema);
        return input.Compute(_added, [.. Signature.Features.Select(f => f.Name)], Answers);
    }

    /// <summary>The columns that the network adds to a batch. Its rows are predicted in parts.</summary>
    private ColumnData[] Answers(ColumnBatch batch)
    {
        var columns = Signature.Bind(batch);
        bool late = columns.Any(c => c.IsLarge);
        var parts = new List<(int From, int Count)>();
        int all = 0;
        for (int row = 0, from = 0, numbers = 0; row < batch.Rows; row++)
        {
            foreach (var column in columns)
            {
                column.Check(row, Place(row), checkSize: false, checkLarge: false);
                numbers += column.IsLarge ? Math.Max(1, Tensor.Count(column.Feature.Shape)) : column.Row(row).Length;
            }
            int count = row + 1 - from;
            // At least as many photos as can be read at once.
            if (row + 1 == batch.Rows || count == RowsAtOnce || (numbers >= MostNumbers && (!late || count >= Cores.Count)))
            {
                parts.Add((from, count));
                all = (int)Math.Min((long)all + numbers, int.MaxValue);
                (from, numbers) = (row + 1, 0);
            }
        }

        int outputs = Signature.Outputs;
        var scores = new float[batch.Rows * outputs];
        void Do(int part)
        {
            var (from, count) = parts[part];
            if (late && Cores.ForEach(count, i =>
                {
                    foreach (var column in columns)
                        column.Load(from + i, Place(from + i), checkSize: false);
                }) is { } failed)
                ExceptionDispatchInfo.Throw(failed.Error);
            Predict(columns, from, count, scores);
            for (int i = from; i < from + count; i++)
                foreach (var column in columns)
                    column.Unload(i);
        }
        if (parts.Count > 1 && !late && all < 2 * MostNumbers)
        {
            if (Cores.ForEach(parts.Count, Do) is { } failed)
                ExceptionDispatchInfo.Throw(failed.Error);
        }
        else
            for (int part = 0; part < parts.Count; part++)
                Do(part);

        if (Feature.FirstMissing(scores) is >= 0 and var wrong)
            throw new InvalidOperationException(
                $"The network gives no number for {Place(wrong / outputs)}, but {scores[wrong]}. " +
                "Its values are probably far larger than those it was trained on. Check the row, or normalize the columns before training.");
        return Made(scores, batch.Rows);

        RowPlace Place(int row) => new(batch.Sources[row].Row + 1);
    }

    private ColumnData[] Made(float[] scores, int rows)
    {
        int outputs = Signature.Outputs;
        var score = ColumnData.From<float>(scores, _added[0].Type);
        switch (Signature.Answer)
        {
            case Answer.YesNo:
                return
                [
                    score,
                    ColumnData.From<float>(Array.ConvertAll(scores, s => 1 / (1 + MathF.Exp(-s)))),
                    ColumnData.From<bool>(Array.ConvertAll(scores, s => s > 0))
                ];
            case Answer.Class:
                var classes = new uint[rows];
                for (int i = 0; i < rows; i++)
                {
                    var of = scores.AsSpan(i * outputs, outputs);
                    classes[i] = (uint)of.IndexOf(TensorPrimitives.Max<float>(of));
                }
                return [score, ColumnData.From<uint>(classes)];
            default:
                return [score];
        }
    }

    /// <summary>
    /// What the network gives for some rows that follow one another: for classes, their probabilities, and for amounts,
    /// the units of the label.
    /// </summary>
    private void Predict(FeatureColumn[] columns, int from, int rows, float[] answers)
    {
        // Rows of one shape go together. A list of words is only filled up as far as it would be alone, because a
        // network that does not skip the zeros gives other results with more of them.
        var all = Enumerable.Range(from, rows);
        IEnumerable<IEnumerable<int>> shapes = !Signature.Features.Any(f => f.IsWords) ? [all] : all.GroupBy(row => string.Join(",",
            columns.Where(c => c.Feature.IsWords).Select(c => Feature.FilledLength(c.Row(row).Length))));

        int outputs = Signature.Outputs;
        foreach (var shape in shapes)
        {
            int[] together = [.. shape];
            // In powers of two, so that there are few shapes to compile.
            for (int at = 0, count; at < together.Length; at += count)
            {
                count = 1 << int.Log2(together.Length - at);
                var part = together.AsSpan(at, count);
                float[] numbers = Run(Signature.Batch(columns, part));
                for (int i = 0; i < count; i++)
                    numbers.AsSpan(i * outputs, outputs).CopyTo(answers.AsSpan(part[i] * outputs));
            }
        }
    }

    private float[] Run(Values[] inputs)
    {
        // Once, so that threads that need the same shape at once compile it once.
        var program = _compiled.GetOrAdd(
            string.Join(";", inputs.Select(v => string.Join(",", v.Shape))),
            _ => new()).Get(() => Compile([.. inputs.Select(v => v.Shape)]));
        float[][] outputs = [.. program.Graph.Outputs.Select(o => new float[o.Length])];
        // All weights are frozen, so the place for held values stays empty.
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
        var caches = recording.Caches.Values.ToArray();
        foreach (var (cache, _) in caches)
            _weights.Add(cache, new float[cache.Length]);
        var engine = Engine.Current;
        // What is written into the caches is not kept, but it says how they are spread.
        var whole = new Graph(
            inputs, [answer], [.. _leaves, .. caches.Select(c => c.Leaf)],
            [
                .. caches.Index().Where(c => c.Item.Now != c.Item.Leaf)
                    .Select(c => new Update(_leaves.Length + c.Index, c.Item.Now, InPlace: true))
            ]);
        var laid = Laid.Out(
            whole, _placement, engine, _stored, [.. inputs.Select(_ => Role.Rows)], Laid.NameCaches(recording), shareRows: false);
        if (_placement is not null && laid.Report(engine).Problem is { } problem)
            throw new InvalidOperationException(problem);
        var graph = new Graph(laid.Graph.Inputs, laid.Graph.Outputs, laid.Graph.Weights);
        return engine.Compile(Plan.On(graph, laid.Mesh, laid.Roles, laid.Placed, laid.Devices, laid.Rows)).Prepare(_weights);
    }
}
