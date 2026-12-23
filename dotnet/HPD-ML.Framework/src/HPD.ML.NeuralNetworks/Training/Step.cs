namespace HPD.ML.NeuralNetworks;

using System.Globalization;

/// <summary>
/// Something done again and again with a network. The code in it runs once for every new input shape: it is recorded,
/// compiled, and then repeated without looking at C# variables again.
/// </summary>
/// <remarks>
/// Run a step from one thread at a time. Several steps may use one network at once, as long as none of them changes it.
/// </remarks>
/// <param name="body">Takes the inputs of Run, and gives what Run gives back.</param>
/// <param name="training">False to predict: layers such as <see cref="Dropout"/> then do nothing.</param>
/// <param name="seed">
/// For the random numbers, and for weights that have no numbers yet. It is 0 unless you give another, so two equal networks
/// start with equal weights. To train several and combine them, give each its own seed.
/// </param>
public sealed class Step(Func<Tensor[], Tensor[]> body, bool training = true, int seed = 0)
{
    // Two threads may be the first to use a network, and only one may decide the shapes and the first weights.
    private static readonly Lock OneRecording = new();

    private readonly Dictionary<string, Recorded> _recorded = [];
    private readonly Random _random = new(seed);

    /// <summary>
    /// Runs it with these numbers, which the body gets in the same order. When it is done, weights and states hold what the step gave them.
    /// </summary>
    public Values[] Run(params Values[] inputs)
    {
        string shapes = string.Join(";", inputs.Select(v => string.Join(",", v.Shape)));
        if (!_recorded.TryGetValue(shapes, out var step))
            lock (OneRecording)
                _recorded[shapes] = step = Record(inputs);

        foreach (var (input, lines) in step.TableSizes)
        {
            float[] ids = inputs[input].Data;
            int wrong = Array.FindIndex(ids, id => !Tensor.IsLine(id, lines));
            if (wrong >= 0)
                throw new ArgumentException(
                    $"Input {input} has the number {ids[wrong]}, but the network looks it up in a table of {lines} lines, " +
                    "numbered from 0. Make the table larger, or check the numbers.");
        }

        var results = step.Program.Run(
        [
            .. inputs.Select(v => v.Data),
            .. step.Randoms.Select(r => Draw(r.Numbers.Length, r.Normal)),
            .. step.Used.Select(s => s.Data!)
        ]);

        // First what the body gives, then what it prints, then the new weights and states.
        int given = step.Outputs.Length - step.Prints.Length;
        for (int i = 0; i < step.Prints.Length; i++)
            Print(step.Prints[i], step.Outputs[given + i], results[given + i]);
        for (int i = 0; i < step.Changed.Length; i++)
            step.Changed[i].Data = results[step.Outputs.Length + i];
        return [.. step.Outputs.Take(given).Select((shape, i) => new Values(results[i], [.. shape]))];
    }

    private Recorded Record(Values[] inputs)
    {
        using var recording = new Recording(training);
        Tensor[] x = [.. inputs.Select(v => new Tensor(Op.Input, [.. v.Shape]))];
        Tensor[] outputs = [.. Body(x), .. recording.Prints.Select(p => p.Value)];
        Stored[] used = [.. recording.Now.Keys];
        Stored[] changed = [.. used.Where(s => recording.Now[s] != s.Leaf)];
        var graph = new Graph(
            [.. x, .. recording.Randoms.Select(r => r.Numbers), .. used.Select(s => s.Leaf!)],
            [.. outputs, .. changed.Select(s => recording.Now[s])]);
        var program = Engine.Current.Compile(graph);
        var tableSizes = graph.TableSizes();

        foreach (var stored in used.Where(s => s.Data is null))
            stored.Initialize(_random);
        recording.Complete();
        return new(
            program,
            [.. recording.Randoms],
            used,
            changed,
            [.. recording.Prints.Select(p => p.Name)],
            [.. outputs.Select(o => o.Sizes)],
            [.. x.Index().Where(i => tableSizes.ContainsKey(i.Item)).Select(i => (i.Index, tableSizes[i.Item]))]);
    }

    private Tensor[] Body(Tensor[] x)
    {
        Tensor[]? outputs;
        try
        {
            outputs = body(x);
        }
        catch (IndexOutOfRangeException error)
        {
            throw new ArgumentException(
                $"Run got {x.Length} input(s), and the step probably reads more of them. Give Run a value for every x[...] in the step.", error);
        }
        return outputs is not null && outputs.All(o => o is not null)
            ? outputs
            : throw new InvalidOperationException("The step gives null. Return the tensors you want to have, or [] if there are none.");
    }

    private float[] Draw(int count, bool normal)
    {
        var numbers = new float[count];
        for (int i = 0; i < count; i++)
            numbers[i] = normal
                ? MathF.Sqrt(-2 * MathF.Log(1 - _random.NextSingle())) * MathF.Cos(MathF.Tau * _random.NextSingle())
                : _random.NextSingle();
        return numbers;
    }

    private static void Print(string name, int[] shape, float[] numbers)
    {
        static string Short(float number) => number.ToString("G3", CultureInfo.InvariantCulture);

        Console.WriteLine(
            $"{name} {Tensor.Describe(shape)}: lowest {Short(numbers.Min())}, average {Short(numbers.Average())}, " +
            $"highest {Short(numbers.Max())}; {string.Join(" ", numbers.Take(6).Select(Short))}{(numbers.Length > 6 ? " ..." : "")}");
    }

    private sealed record Recorded(
        ICompiled Program,
        (Tensor Numbers, bool Normal)[] Randoms,
        Stored[] Used,
        Stored[] Changed,
        string[] Prints,
        int[][] Outputs,
        (int Input, int Lines)[] TableSizes);
}
