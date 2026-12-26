namespace HPD.ML.NeuralNetworks;

using System.Globalization;

/// <summary>
/// Something done again and again with a network. The code in it runs once for every new input shape: it is recorded,
/// compiled, and then repeated without looking at C# variables again.
/// </summary>
/// <remarks>
/// Run a step from one thread at a time: two at once are an error. Several steps may use one network at once, as long as none of them changes it.
/// Random numbers are computed from the seed and from how often the step has run; inside the loop of a fit, from the epoch
/// and how often it has run in it.
/// A <see cref="Cache"/> keeps what it holds from run to run, except inside a fit: there every run starts with empty ones.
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

    private readonly List<Recorded> _recorded = [];
    private readonly Random _random = new(seed); // for first weights only
    private readonly Dictionary<Cache, (Tensor Shape, IHeldValue Value)> _caches = []; // this step's own
    private object? _scope; // the epoch of a fit whose runs are counted
    private long _runs;
    private int _running;

    /// <summary>Forgets what its caches hold, such as to start a new text. All their numbers are 0 again.</summary>
    public void ClearCaches()
    {
        Enter();
        try
        {
            foreach (var (_, value) in _caches.Values)
                value.Clear();
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private void Enter()
    {
        // Its arrays are used again by the next run, so two at once would mix up their numbers.
        if (Interlocked.Exchange(ref _running, 1) == 1)
            throw new InvalidOperationException(
                "This step is already running, in another thread or because it runs itself. Create one step for each thread.");
    }

    /// <summary>
    /// Runs it with these numbers, which the body gets in the same order. When it is done, weights and states hold what the step gave them.
    /// </summary>
    public Values[] Run(params Values[] inputs)
    {
        Enter();
        try
        {
            var step = _recorded.Find(r => r.Fits(inputs));
            if (step is null)
                lock (OneRecording)
                    _recorded.Add(step = Record(inputs));
            try
            {
                return Run(step, inputs);
            }
            finally
            {
                // Only the arrays for random numbers belong to the step. It must not keep the others in memory.
                step.Inputs.AsSpan(0, inputs.Length).Clear();
                step.Outputs.AsSpan().Clear();
            }
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private Values[] Run(Recorded step, Values[] inputs)
    {
        foreach (var (input, lines) in step.TableSizes)
            foreach (float id in inputs[input].Data)
                if (!Tensor.IsLine(id, lines))
                    throw new ArgumentException(
                        $"Input {input} has the number {id}, but the network looks it up in a table of {lines} lines, " +
                        "numbered from 0. Make the table larger, or check the numbers.");

        // The arrays for random numbers and those of the weights stay from run to run. What the step gives is new each time.
        for (int i = 0; i < inputs.Length; i++)
            step.Inputs[i] = inputs[i].Data;
        var run = TrainingData.Running ?? Array.Find(step.Used, s => s.Run is not null)?.Run;
        if (run?.Checkpointing == true && step.Changed.Length > 0)
            run.CheckChanged(step.Changed);
        if (run?.Scope != _scope)
            (_scope, _runs) = (run?.Scope, 0);
        // Which run this is: the epoch of the fit, if there is one, and how many runs came before in it.
        ulong number = ((ulong)(run?.RandomEpoch ?? 0) << 32) + (ulong)_runs;
        for (int i = 0; i < step.Randoms.Length; i++)
            Draw(step.Inputs[inputs.Length + i], step.Randoms[i].Normal, SeededRandom.Draw(seed, number, (ulong)i));
        for (int i = 0; i < step.Used.Length; i++)
            step.Held[i] = step.Used[i].Value;
        for (int i = 0; i < step.Caches.Length; i++)
            step.Held[step.Used.Length + i] = CacheOf(step, i, inFit: run is not null);
        for (int i = 0; i < step.Shapes.Length; i++)
            step.Outputs[i] = new float[Tensor.Count(step.Shapes[i])];

        step.Program.Run(step.Inputs, step.Held, step.Outputs);
        _runs++;

        // First what the body gives, then what it prints.
        int given = step.Shapes.Length - step.Prints.Length;
        for (int i = 0; i < step.Prints.Length; i++)
            Print(step.Prints[i], step.Shapes[given + i], step.Outputs[given + i]);
        var results = new Values[given];
        for (int i = 0; i < given; i++)
            results[i] = new(step.Outputs[i], [.. step.Shapes[i]]);
        return results;
    }

    /// <summary>
    /// What a cache holds before this run. Inside a fit it is empty before every run, as it is before every row that the
    /// model predicts, so a batch may have any size, and a run that goes on from a checkpoint has nothing to bring back.
    /// </summary>
    private IHeldValue CacheOf(Recorded step, int index, bool inFit)
    {
        var (cache, leaf) = step.Caches[index];
        if (inFit)
        {
            var empty = step.InFit[index] ??= Engine.Current.Hold(leaf.Type, leaf.Length);
            empty.Clear();
            return empty;
        }
        if (!_caches.TryGetValue(cache, out var held))
        {
            held = (leaf, Engine.Current.Hold(leaf.Type, leaf.Length));
            held.Value.Clear();
            _caches[cache] = held;
        }
        return held.Shape.Sizes.SequenceEqual(leaf.Sizes)
            ? held.Value
            : throw new InvalidOperationException(
                $"A cache of this step holds {held.Shape}, and now would be {leaf}. Give it the same shape in every run.");
    }

    private Recorded Record(Values[] inputs)
    {
        using var recording = new Recording(training);
        Tensor[] x = [.. inputs.Select(v => new Tensor(Op.Input, [.. v.Shape]))];
        Tensor[] outputs = [.. Body(x), .. recording.Prints.Select(p => p.Value)];
        Stored[] used = [.. recording.Now.Keys];
        var caches = recording.Caches.ToArray();

        // What it reads and what lasts: the weights and states, and then the caches.
        Tensor[] weights = [.. used.Select(s => s.Leaf!), .. caches.Select(c => c.Value.Leaf)];
        int[] changed = [.. used.Index().Where(s => recording.Now[s.Item] != s.Item.Leaf).Select(s => s.Index)];
        Update[] updates =
        [
            .. changed.Select(i => new Update(i, recording.Now[used[i]])),
            .. caches.Index().Where(c => c.Item.Value.Now != c.Item.Value.Leaf)
                .Select(c => new Update(used.Length + c.Index, c.Item.Value.Now, InPlace: true))
        ];
        var graph = new Graph([.. x, .. recording.Randoms.Select(r => r.Numbers)], outputs, weights, updates);
        var program = Engine.Current.Compile(graph).Prepare(Weights.None);
        var tableSizes = graph.TableSizes();

        foreach (var stored in used.Where(s => s.Value is null))
            stored.Initialize(_random);
        recording.Complete();
        return new(
            [.. inputs.Select(v => v.Shape.ToArray())],
            program,
            program.Hold(),
            [.. x.Select(_ => Array.Empty<float>()), .. recording.Randoms.Select(r => new float[r.Numbers.Length])],
            new float[outputs.Length][],
            [.. recording.Randoms],
            used,
            [.. caches.Select(c => (c.Key, c.Value.Leaf))],
            new IHeldValue?[caches.Length],
            [.. changed.Select(i => used[i])],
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

    /// <summary>Goes on as if it had run this many times in the epoch that is running.</summary>
    internal void Resume(TrainingData run, int runs) => (_scope, _runs) = (run.Scope, runs);

    private static void Draw(float[] numbers, bool normal, ulong draw)
    {
        for (int i = 0; i < numbers.Length; i++)
            numbers[i] = normal ? SeededRandom.Normal(draw, (ulong)i) : SeededRandom.Uniform(draw, (ulong)i);
    }

    private static void Print(string name, int[] shape, float[] numbers)
    {
        static string Short(float number) => number.ToString("G3", CultureInfo.InvariantCulture);

        Console.WriteLine(
            $"{name} {Tensor.Describe(shape)}: lowest {Short(numbers.Min())}, average {Short(numbers.Average())}, " +
            $"highest {Short(numbers.Max())}; {string.Join(" ", numbers.Take(6).Select(Short))}{(numbers.Length > 6 ? " ..." : "")}");
    }

    /// <param name="For">The shapes of the inputs that it was recorded for.</param>
    /// <param name="Program">What was recorded.</param>
    /// <param name="Held">What lasts from run to run: the weights and states in the order of Used, then the caches.</param>
    /// <param name="Inputs">Its arrays: what Run gets, and the random numbers.</param>
    /// <param name="Outputs">Its arrays: what Run gives and what it prints.</param>
    /// <param name="Randoms">Which random numbers it needs.</param>
    /// <param name="Used">The weights and states that it reads.</param>
    /// <param name="Caches">The caches that it reads, and what stands for what each held before the run.</param>
    /// <param name="InFit">What they are given inside a fit: emptied before every run.</param>
    /// <param name="Changed">Those that it changes.</param>
    /// <param name="Prints">The names of what it prints.</param>
    /// <param name="Shapes">The shapes of what it gives and prints.</param>
    /// <param name="TableSizes">The inputs that pick lines of a table, and how many lines that has.</param>
    private sealed record Recorded(
        int[][] For,
        IPrepared Program,
        Held Held,
        float[][] Inputs,
        float[][] Outputs,
        (Tensor Numbers, bool Normal)[] Randoms,
        Stored[] Used,
        (Cache Cache, Tensor Leaf)[] Caches,
        IHeldValue?[] InFit,
        Stored[] Changed,
        string[] Prints,
        int[][] Shapes,
        (int Input, int Lines)[] TableSizes)
    {
        public bool Fits(Values[] inputs)
        {
            if (inputs.Length != For.Length)
                return false;
            for (int i = 0; i < inputs.Length; i++)
                if (!inputs[i].Shape.AsSpan().SequenceEqual(For[i]))
                    return false;
            return true;
        }
    }
}
