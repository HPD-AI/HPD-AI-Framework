namespace HPD.ML.NeuralNetworks;
using System.Collections.Concurrent;
using HPD.ML.Abstractions;
using HPD.ML.Core;

public sealed record NetworkOptions { public int Epochs { get; init; } = 60; public int BatchSize { get; init; } = 32; public float LearningRate { get; init; } = 0.01f; public int Seed { get; init; }
    /// <summary>Another way to change the weights than Adam.</summary>
    public Func<Optimizer>? Optimizer { get; init; } }

public static class NetworkExtensions
{
    extension(ILearner)
    {
        /// <summary>Trains your own network. It is created anew for every fit.</summary>
        /// <param name="classes">When the label is one of several classes, numbered from 0: how many there are.</param>
        /// <param name="train">Your own training loop, in place of the ordinary one.</param>
        /// <param name="features">The columns that the network reads. "Features" if left out.</param>
        public static ILearner NeuralNetwork<T>(string label, Func<T> network, int? classes = null, NetworkOptions? options = null, Action<T, TrainingData>? train = null, params string[] features) where T : Module
            => new NeuralNetworkLearner(label, network, classes, options ?? new(), features.Length == 0 ? ["Features"] : features, train is null ? null : (n, d) => train((T)n, d));
    }
}

/// <summary>One column a network reads. A list of whole numbers (words) may differ in length per row, and is filled up with 0.</summary>
internal sealed record Feature(string Name, int[] Shape)
{
    public bool Varies => Shape is [-1];
    public static bool IsWords(IFieldType t) => t.ClrType == typeof(int[]) || t.IsVector && t.ClrType == typeof(int);
    public static Feature From(ISchema schema, string name, IRow first)
    {
        var type = schema.FindByName(name)!.Type;
        if (IsWords(type)) return new(name, [-1]);
        if (type.Dimensions is { Count: > 0 } d && d.All(s => s > 0)) return new(name, [.. d]);
        return new(name, [first.GetValue<object>(name) is float[] v ? v.Length : 1]);
    }
    public float[] Read(IRow row) => row.GetValue<object>(Name) switch
    {
        int[] words when Varies => [.. words.Select(w => (float)w)],
        float[] v when !Varies && v.Length == Shape.Aggregate(1, (a, b) => a * b) => v,
        float[] v => throw new InvalidOperationException($"The network was trained on '{Name}' of [{string.Join(", ", Shape)}], but this row has {v.Length} numbers."),
        var v => [Convert.ToSingle(v)]
    };
    /// <summary>Lengths are rounded up, so that there are few different shapes to compile.</summary>
    public (int[] Shape, float[] Data) Batch(float[][] rows)
    {
        if (!Varies) return ([rows.Length, .. Shape], [.. rows.SelectMany(r => r)]);
        int length = (int)System.Numerics.BitOperations.RoundUpToPowerOf2((uint)Math.Max(1, rows.Max(r => r.Length)));
        var data = new float[rows.Length * length];
        for (int i = 0; i < rows.Length; i++) rows[i].CopyTo(data, i * length);
        return ([rows.Length, length], data);
    }
    public static (Columns, Tensor[]) Inputs(IReadOnlyList<Feature> features, IReadOnlyList<int[]> shapes)
    {
        Tensor[] leaves = [.. shapes.Select(s => new Tensor(Op.Input, s))];
        return (new(features.Select((f, i) => (f.Name, leaves[i])).ToDictionary()), leaves);
    }
}

public sealed class NeuralNetworkLearner(string label, Func<Module> create, int? classes, NetworkOptions options, string[] features, Action<Module, TrainingData>? train = null) : ILearner, IRequiresColumns
{
    private readonly ProgressSubject _progress = new();
    public IObservable<ProgressEvent> Progress => _progress;
    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => [.. features.Select(f => new ColumnRequirement(f)), new(label)];
    public Task<IModel> FitAsync(LearnerInput input, CancellationToken ct = default) => Task.Run(() => Fit(input), ct);
    public ISchema GetOutputSchema(ISchema schema) { var (answer, outputs) = Question(schema); return NetworkTransform.Output(schema, answer, outputs); }

    /// <summary>The ordinary loop. It uses nothing that your own loop could not.</summary>
    private void Train(Module network, TrainingData data, Answer answer)
    {
        var trainer = new Trainer(answer, options.Optimizer?.Invoke() ?? new Adam(options.LearningRate));
        var step = new Step(x => [network.CallTrainStep(new Columns(features.Select((f, i) => (f, x[i])).ToDictionary()), x[^1], trainer)], seed: options.Seed);
        for (int epoch = 0; epoch < options.Epochs; epoch++)
        {
            double total = 0;
            foreach (var batch in data.Batches(options.BatchSize)) total += step.Run([.. features.Select(f => batch[f]), batch.Target])[0] * batch.Target.Shape[0];
            if (!double.IsFinite(total)) throw new InvalidOperationException($"Training broke down in round {epoch + 1}: the loss is no longer a number. Try a lower LearningRate.");
            data.Report(epoch, total / data.Rows);
        }
    }

    private (Answer, int) Question(ISchema schema)
    {
        var type = schema.FindByName(label)!.Type;
        if (classes is { } n) return n < 2 ? throw new ArgumentException("There must be at least two classes.")
            : type.ClrType == typeof(int) && !type.IsVector ? (Answer.Class, n)
            : throw new InvalidOperationException($"'{label}' holds {type.ClrType.Name}, but classes are whole numbers from 0. Use ValueToKey first.");
        if (type.ClrType == typeof(string)) throw new InvalidOperationException($"'{label}' holds text. If it is a class, use ValueToKey first and say how many classes there are.");
        if (type.ClrType == typeof(bool)) return (Answer.YesNo, 1);
        return (Answer.Amount, type.IsVector ? type.Dimensions is [> 0 and var d] ? d : throw new InvalidOperationException($"The size of '{label}' is not declared.") : 1);
    }

    public IModel Fit(LearnerInput input)
    {
        input.RefuseInitialModel(this);
        if (input.ValidationData is not null) throw new NotSupportedException("The prototype has no validation data yet.");
        var schema = input.TrainData.Schema;
        var (answer, outputs) = Question(schema);
        Feature[]? reads = null; var rows = new List<float[][]>(); var targets = new List<float[]>();
        using (var cursor = input.TrainData.GetCursor([.. features, label]))
            while (cursor.MoveNext())
            {
                var row = cursor.Current;
                reads ??= [.. features.Select(f => Feature.From(schema, f, row))];
                rows.Add([.. reads.Select(f => f.Read(row))]);
                var y = row.GetValue<object>(label);
                if (answer == Answer.Class) { int c = (int)y; if (c < 0 || c >= outputs) throw new InvalidOperationException($"'{label}' has class {c}, but with classes: {outputs} they go from 0 to {outputs - 1}."); var t = new float[outputs]; t[c] = 1; targets.Add(t); }
                else targets.Add(y as float[] ?? [Convert.ToSingle(y)]);
            }
        if (reads is null) throw new InvalidOperationException("There are no rows to train on.");

        var network = create();
        // The sizes come from the columns: recording the network once settles the shape of every weight.
        var transform = new NetworkTransform(network, reads, answer, outputs);
        transform.Settle();
        var stored = network.Stored().Select(s => s.Stored).Distinct().Where(s => s.Leaf is not null).ToArray();
        if (stored.Any(s => s.Data is not null)) throw new InvalidOperationException($"The network was already trained. Create a new one for every fit: () => new {network.GetType().Name}()");
        var random = new Random(options.Seed);
        foreach (var s in stored) s.Initialize(random);
        var data = new TrainingData(reads, rows, targets, options.Seed) { OnReport = _progress.OnNext };
        if (train is not null) train(network, data); else Train(network, data, answer);
        foreach (var (name, s) in network.Stored()) if (s.Data is { } d && !d.All(float.IsFinite)) throw new InvalidOperationException($"Training broke down: '{name}' holds numbers that are not finite. Try a lower learning rate.");
        _progress.OnCompleted();
        return new Model(transform, transform.Parameters);
    }
}

public sealed record NetworkParameters(IReadOnlyDictionary<string, float[]> Weights) : ILearnedParameters;

public sealed class NetworkTransform : ITransform, IRequiresColumns
{
    internal Module Network { get; } internal Feature[] Features { get; } internal Answer Answer { get; } internal int Outputs { get; }
    private readonly ConcurrentDictionary<string, Lazy<ICompiled>> _predict = new();
    public NetworkParameters Parameters => new(Network.Stored().Where(s => s.Stored.Data is not null).ToDictionary(s => s.Name, s => (float[])s.Stored.Data!.Clone()));
    internal NetworkTransform(Module network, Feature[] features, Answer answer, int outputs) => (Network, Features, Answer, Outputs) = (network, features, answer, outputs);

    private (Tensor[] Inputs, Tensor Output) Record(IReadOnlyList<int[]> shapes)
    {
        using var recording = new Recording(training: false);
        var (columns, x) = Feature.Inputs(Features, shapes);
        var y = Network.Forward(columns);
        return y.Sizes.SequenceEqual([shapes[0][0], Outputs]) ? (x, y) : throw new InvalidOperationException(
            Answer == Answer.Amount && y.Sizes.Length == 2 && Outputs == 1 ? $"The network gives {y.Sizes[1]} numbers per row, but the label is one. If it is a class, add 'classes: {y.Sizes[1]}'."
            : $"The network must give [{shapes[0][0]}, {Outputs}] for {shapes[0][0]} row(s), but gives {y}.");
    }
    internal void Settle() => Record([.. Features.Select(f => f.Varies ? new[] { 1, 1 } : [1, .. f.Shape])]);

    public TransformProperties Properties => new() { PreservesRowCount = true };
    IEnumerable<ColumnRequirement> IRequiresColumns.RequiredColumns => Features.Select(f => new ColumnRequirement(f.Name));
    public ISchema GetOutputSchema(ISchema schema) => Output(schema, Answer, Outputs);
    internal static ISchema Output(ISchema schema, Answer answer, int outputs) => new Schema([.. schema.Columns,
        new Column("Score", outputs == 1 ? FieldType.Scalar<float>() : FieldType.Vector<float>(outputs)),
        .. answer switch { Answer.YesNo => new[] { new Column("Probability", FieldType.Scalar<float>()), new Column("PredictedLabel", FieldType.Scalar<bool>()) },
            Answer.Class => [new Column("PredictedLabel", FieldType.Scalar<int>())], _ => [] }], schema.Level);

    internal float[] Predict(IRow row)
    {
        var read = Features.Select(f => f.Batch([f.Read(row)])).ToArray();
        var stored = Network.Stored().Select(s => s.Stored).Distinct().Where(s => s.Leaf is not null).ToArray();
        var run = _predict.GetOrAdd(string.Join(";", read.Select(r => string.Join(",", r.Shape))), _ => new(() =>
        {
            var (x, y) = Record([.. read.Select(r => r.Shape)]);
            return Engine.Current.Compile(new Graph([.. x, .. stored.Select(s => s.Leaf!)], [Answer == Answer.Class ? Tensor.Softmax(y) : y]));
        })).Value;
        return run.Run([.. read.Select(r => r.Data), .. stored.Select(s => s.Data!)])[0];
    }

    public IDataHandle Apply(IDataHandle data)
    {
        var schema = GetOutputSchema(data.Schema);
        return new CursorDataHandle(schema, columns => new MappedCursor(
            data.GetCursor(columns.Where(c => data.Schema.FindByName(c) is not null).Concat(Features.Select(f => f.Name)).Distinct()), row =>
            {
                var values = new Dictionary<string, object>();
                foreach (var c in data.Schema.Columns) if (row.TryGetValue<object>(c.Name, out var v)) values[c.Name] = v!;
                var score = Predict(row);
                values["Score"] = Outputs == 1 ? score[0] : score;
                if (Answer == Answer.YesNo) { values["Probability"] = 1 / (1 + MathF.Exp(-score[0])); values["PredictedLabel"] = score[0] > 0; }
                if (Answer == Answer.Class) values["PredictedLabel"] = score.IndexOf(score.Max());
                return new DictionaryRow(schema, values);
            }), data.RowCount, data.Ordering);
    }
}

/// <summary>A network on its own, without a pipeline.</summary>
public static class ModuleFiles
{
    public static void SaveWeights(this Module network, string path)
    {
        using var w = new BinaryWriter(File.Create(path)); var stored = network.Stored(); w.Write(network.GetType().FullName!); network.WriteOptions(w); w.Write(stored.Count);
        foreach (var (name, s) in stored) { w.Write(name); w.Write(s.Leaf?.Sizes.Length ?? 0); foreach (int n in s.Leaf?.Sizes ?? []) w.Write(n); w.Write(s.Data?.Length ?? 0); foreach (float v in s.Data ?? []) w.Write(v); }
    }
    public static T Load<T>(string path) where T : Module
    {
        using var r = new BinaryReader(File.OpenRead(path)); var network = (T)ModuleTypes.Create(r.ReadString(), r); int count = r.ReadInt32();
        foreach (var (name, s) in network.Stored())
        {
            if (r.ReadString() != name) throw new InvalidDataException($"'{name}' was not saved.");
            var shape = new int[r.ReadInt32()]; for (int i = 0; i < shape.Length; i++) shape[i] = r.ReadInt32();
            var data = new float[r.ReadInt32()]; for (int i = 0; i < data.Length; i++) data[i] = r.ReadSingle();
            if (data.Length > 0) { s.Of(shape); s.Data = data; }
        }
        return network;
    }
}
