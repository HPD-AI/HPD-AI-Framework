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
/// <para>
/// A run that fails because of what it was given, such as a class number that is no class, changes no weight and no state.
/// Neither does any other run that fails, on the processor and MLX engines. The PJRT engine, which GPUs use, writes the
/// new weights, states and what optimizers remember over the old ones, so that a device does not need room for both. If
/// a run fails there for another reason after it has started to write, such as a device that fails, they are lost: the
/// error says so, and reading, saving or training them throws until they are loaded again, such as with
/// <see cref="TrainingState.Load"/>. Make the step with <c>keepOnFailure: true</c> to have every failed run change
/// nothing, for the memory of a second copy of all that it changes.
/// </para>
/// <para>A run that fails and was to write into a cache empties all caches of the step.</para>
/// With several devices, each holds its part of it, such as the heads of an attention that is split.
/// A run whose gradients are not finite is not applied: the weights, states and what optimizers remember stay what they
/// were, though the rest of that run already saw the new ones. After 10 such updates in a row, <see cref="Run(Values[])"/> throws.
/// To stop a loop of your own and go on later, save its steps with a <see cref="TrainingState"/>.
/// </remarks>
/// <param name="body">Takes the inputs of Run, and gives what Run gives back.</param>
/// <param name="training">False to predict: layers such as <see cref="Dropout"/> then do nothing.</param>
/// <param name="seed">
/// For the random numbers, and for weights that have no numbers yet (see <see cref="Start"/>). It is 0 unless you give
/// another, so two equal networks in steps of their own start with equal weights. To train several and combine them, give
/// each its own seed.
/// </param>
/// <param name="precision">In how many bits an engine may compute matrix products.</param>
/// <param name="placement">
/// Which devices run it together, and where the weights of its network go. A placement that names parts of a network is
/// given as <c>placement.Of(network)</c>. If not given: all devices share the rows to train, and one predicts, or writes
/// with caches.
/// </param>
/// <param name="repeatable">
/// Whether every run of the same numbers must give the same bits, which it does unless you say false. On a GPU, the PJRT
/// engine is then slower: XLA adds up in a fixed order. With false, the last bits of a result may differ from one run to
/// the next, and so, over many updates, the weights: of two fits with one seed, of steps that are computed again, and of
/// runs on one device and on several. The other engines give the same bits either way.
/// </param>
/// <param name="keepOnFailure">
/// Whether a run that fails always leaves weights, states and what optimizers remember as they were. With false, as it is
/// unless you say true, the PJRT engine writes the new numbers over the old ones, which saves the memory of a second copy
/// of them, and a run that fails after it has started to write loses them: see the remarks. The other engines keep them
/// either way.
/// </param>
public sealed class Step(
    Func<Tensor[], Tensor[]> body, bool training = true, int seed = 0, Precision precision = Precision.Float32,
    Placement? placement = null, bool repeatable = true, bool keepOnFailure = false)
{
    private readonly PlacementMap? _placement = Bound(placement);
    // Two threads may be the first to use a network, and only one may decide the shapes and the first weights.
    private static readonly Lock OneRecording = new();

    private readonly List<Recorded> _recorded = [];
    private int _loose; // first numbers given to weights outside all modules
    // What it has used and changed, over all that it has recorded.
    private readonly HashSet<Optimizer> _optimizers = [];
    private readonly HashSet<Stored> _changes = [];
    private readonly Dictionary<Cache, (Tensor Shape, IHeldValue Value)> _caches = []; // this step's own
    // Where each cache is, as the last recording that has it placed it, and the programs that reorder them.
    private readonly Dictionary<Cache, (Mesh Mesh, int[] Devices, int Rows, Placed Placed)> _where = [];
    private readonly Dictionary<string, IPrepared> _reorders = [];
    private object? _scope; // the epoch of a fit whose runs are counted
    private long _runs;
    private int _running;
    private int _skippedInARow;
    /// <summary>Told once, before anything of the step runs, what it takes. Inside a fit.</summary>
    internal Action<PlacementReport>? Planned { get; set; }

    /// <summary>How many times an update of this step was not applied, because a gradient was not finite.</summary>
    public int Skipped { get; private set; }

    /// <summary>Whether a gradient of the last run was not finite.</summary>
    internal bool LastNotFinite { get; private set; }

    /// <summary>
    /// The longest text, in positions, that the network of this step can be fed bit by bit, known once it has run;
    /// <see cref="int.MaxValue"/> if nothing in it counts or remembers positions.
    /// </summary>
    internal int Room { get; private set; } = int.MaxValue;

    /// <summary>Whether an attention in it remembers nothing, known once it has run.</summary>
    internal bool Forgets { get; private set; }

    /// <summary>After so many updates in a row that were not applied, training stops.</summary>
    internal const int MostSkippedInARow = 10;

    internal static InvalidOperationException StoppedFor(string where) => new(
        $"Training stopped{where}: the gradients of {MostSkippedInARow} updates in a row were not finite, so none of them was " +
        "applied, and the weights are as they were before them. Look for numbers in the data that are not finite or far too " +
        "large, or lower the Rate.");

    private static PlacementMap? Bound(Placement? placement) => placement switch
    {
        null => null,
        PlacementMap map when map.Rules.Count == 0 || map.Bound is not null => map,
        _ => throw new ArgumentException(
            "This placement names parts of a network, and a step does not know which network it runs. Give placement.Of(network).",
            nameof(placement))
    };

    /// <summary>
    /// What the step would take on each device with inputs of these shapes, without running it, compiling anything or
    /// changing anything. It refuses, as <see cref="Run(Values[])"/> would, a placement that cannot be carried out.
    /// </summary>
    public PlacementReport Report(params Values[] inputs)
    {
        Enter();
        try
        {
            lock (OneRecording)
            {
                using var recording = new Recording(training) { Precision = precision };
                return Build(inputs, recording).Report;
            }
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>
    /// The report, after making the program ready on the engine as a first run would, without running it or changing
    /// anything: what an engine refuses only then, it refuses here.
    /// </summary>
    internal PlacementReport Ready(Values[] inputs)
    {
        Enter();
        try
        {
            lock (OneRecording)
            {
                using var recording = new Recording(training) { Precision = precision };
                var built = Build(inputs, recording);
                var report = built.Report;
                if (report.Problem is null)
                    Engine.Current.Compile(PlanOf(built.Laid)).Prepare(built.Frozen).Dispose();
                return report;
            }
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>What its caches hold, as the engine has it: for the tests.</summary>
    internal IEnumerable<IHeldValue> CacheValues => _caches.Values.Select(c => c.Value);

    /// <summary>Forgets what its caches hold, such as to start a new text. All their numbers are 0 again.</summary>
    public void ClearCaches()
    {
        Enter();
        try
        {
            Empty();
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    private void Empty()
    {
        foreach (var (_, value) in _caches.Values)
            value.Clear();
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
            // A weight may have been shrunk, or loaded in floats again, since a step was recorded.
            _recorded.RemoveAll(static r => r.Outdated);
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
        int next = inputs.Length + step.Randoms.Length;
        foreach (var (waiting, _) in step.Waiting)
            if (waiting.Room > 0)
                waiting.Memory.Waiting(step.Inputs[next++], step.Inputs[next++]);
        for (int i = 0; i < step.Used.Length; i++)
            step.Held[i] = step.Used[i].Value;
        for (int i = 0; i < step.Caches.Length; i++)
            step.Held[step.Used.Length + i] = CacheOf(step, i, inFit: run is not null);
        for (int i = 0; i < step.Shapes.Length; i++)
            step.Outputs[i] = new float[Tensor.Count(step.Shapes[i])];
        // What is only looked at here stays from run to run, so that looking costs no new arrays.
        step.Watched.CopyTo(step.Outputs, step.Shapes.Length);

        try
        {
            step.Program.Run(step.Inputs, step.Held, step.Outputs);
        }
        catch when (step.Program.Graph.Updates.Any(u => u.Weight >= step.Used.Length))
        {
            // What it wrote into a cache may be lost, and what counts what is in it may not: all start again together.
            Empty();
            throw;
        }
        _runs++;
        foreach (var (waiting, at) in step.Waiting)
        {
            bool used = waiting.NewLines is not null;
            waiting.Memory.Ran(step.Outputs[at][0] > 0, used ? step.Outputs[at + 1] : null, used ? step.Outputs[at + 2] : null);
        }
        LastNotFinite = false;
        if (step.Watched.Length > 0)
            Watch(step.Watched, run);

        // First what the body gives, then what it prints.
        int given = step.Shapes.Length - step.Prints.Length;
        for (int i = 0; i < step.Prints.Length; i++)
            Print(step.Prints[i], step.Shapes[given + i], step.Outputs[given + i]);
        var results = new Values[given];
        for (int i = 0; i < given; i++)
            results[i] = new(step.Outputs[i], [.. step.Shapes[i]]);
        return results;
    }

    /// <summary>Sees whether the updates of a run were applied.</summary>
    private void Watch(float[][] watched, TrainingData? run)
    {
        float given = watched[0][0], due = watched[1][0], used = watched[2][0];
        LastNotFinite = !float.IsFinite(given);
        bool skipped = due > 0 && !(float.IsFinite(given) && float.IsFinite(used));
        if (skipped)
            Skipped++;
        if (run is not null)
            run.Observe(LastNotFinite, due > 0, skipped, watched[3][0], used, watched[4][0]);
        else if (due > 0 && (_skippedInARow = skipped ? _skippedInARow + 1 : 0) >= MostSkippedInARow)
        {
            _skippedInARow = 0;
            throw StoppedFor("");
        }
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

    /// <summary>
    /// Gives each row of every cache what another row held: row i holds afterwards what row <c>rows[i]</c> held before.
    /// So a search that goes on from the best of several texts, such as beam search, takes their memory with it. Caches
    /// with <see cref="Cache.PerRow"/> false, such as counts of what was read, stay. Each device keeps its part.
    /// </summary>
    /// <param name="rows">For each row, which row it takes, from 0. As many as the batch has.</param>
    public void ReorderCaches(params int[] rows)
    {
        ArgumentNullException.ThrowIfNull(rows);
        Enter();
        try
        {
            var moved = _caches.Where(c => c.Key.PerRow && c.Value.Shape.Sizes.Length > 0).ToArray();
            if (moved.Length == 0)
                return;
            foreach (var (_, (shape, _)) in moved)
                if (shape.Sizes[0] != rows.Length)
                    throw new ArgumentException(
                        $"A cache holds {shape}, which has {shape.Sizes[0]} rows, and {rows.Length} were given. Give one for each " +
                        "row, or say PerRow = false for a cache whose first axis is not the rows.", nameof(rows));
            if (rows.Any(r => r < 0 || r >= rows.Length))
                throw new ArgumentException($"A row is a number from 0 to {rows.Length - 1}.", nameof(rows));

            // One program for the caches that are on the same devices: all of them, unless the engine was changed.
            foreach (var on in moved.GroupBy(c => (c.Value.Value.GetType(), _where[c.Key].Mesh, string.Join(',', _where[c.Key].Devices))))
            {
                var caches = on.ToArray();
                var (mesh, devices, along, _) = _where[caches[0].Key];
                string key = $"{on.Key}|{along}|{rows.Length}|{string.Join(';', caches.Select(c => $"{c.Value.Shape}{_where[c.Key].Placed.Stored}"))}";
                if (!_reorders.TryGetValue(key, out var program))
                    lock (OneRecording)
                    {
                        using var recording = new Recording(training: false);
                        var ids = new Tensor(Op.Input, [rows.Length]);
                        Tensor[] held = [.. caches.Select(c => c.Value.Shape)];
                        // A table of one line for each row, so that a part of an axis after the first stays where it is.
                        var moving = held.Select(cache => Tensor.Reshape(
                            Tensor.Take(Tensor.Reshape(cache, rows.Length, cache.Length / rows.Length), ids), cache.Sizes));
                        var graph = new Graph([ids], [], held, [.. moving.Select((value, i) => new Update(i, value))]);
                        _reorders[key] = program = Engine.Current
                            .Compile(Plan.On(
                                graph, mesh, [Role.Rows], [.. caches.Select(c => _where[c.Key].Placed)], devices, along))
                            .Prepare(Weights.None);
                    }
                var values = program.Hold();
                for (int i = 0; i < caches.Length; i++)
                    values[i] = caches[i].Value.Value;
                try
                {
                    program.Run([Array.ConvertAll(rows, r => (float)r)], values, []);
                }
                catch
                {
                    // Some rows may have moved and others not.
                    Empty();
                    throw;
                }
            }
        }
        finally
        {
            Volatile.Write(ref _running, 0);
        }
    }

    /// <summary>A step as recorded, with where everything of it goes, before an engine has seen it.</summary>
    private sealed record Built(
        Laid Laid, Weights Frozen, KeyValuePair<Cache, (Tensor Leaf, Tensor Now)>[] Caches, int[] Changed, Tensor[] Earlier,
        int Shown, List<(Waiting, int)> Waiting, List<Tensor> Outputs, Tensor[] Inputs, Func<PlacementReport> Describe)
    {
        public PlacementReport Report => Describe();
    }

    private Built Build(Values[] inputs, Recording recording)
    {
        Tensor[] x = [.. inputs.Select(v => new Tensor(Op.Input, [.. v.Shape]))];
        List<Tensor> outputs = [.. Body(x), .. recording.Prints.Select(p => p.Value)];
        int shown = outputs.Count;
        var guards = Guards(recording, outputs);
        // After what is watched: for the rows that wait, what this batch adds to them.
        var waiting = new List<(Waiting, int)>();
        foreach (var one in recording.Waiting)
        {
            waiting.Add((one, outputs.Count));
            outputs.Add(one.Apply);
            if (one.NewLines is not null)
                outputs.AddRange([one.NewLines, one.NewNumbers!]);
        }
        Stored[] used = [.. recording.Now.Keys];
        var caches = recording.Caches.ToArray();

        // What it reads and what lasts: the weights and states, and then the caches.
        Tensor[] weights = [.. used.Select(s => s.Leaf!), .. caches.Select(c => c.Value.Leaf)];
        int[] changed = [.. used.Index().Where(s => recording.Now[s.Item] != s.Item.Leaf).Select(s => s.Index)];
        Update[] updates =
        [
            .. changed.Select(i =>
                recording.ByRows.TryGetValue(used[i], out var rows) && rows.All == recording.Now[used[i]]
                    ? new Update(i, rows.Numbers, rows.Lines, Guard: GuardOf(used[i]))
                    : new Update(i, recording.Now[used[i]], Guard: GuardOf(used[i]), Donate: !keepOnFailure)),
            .. caches.Index().Where(c => c.Item.Value.Now != c.Item.Value.Leaf)
                .Select(c => new Update(used.Length + c.Index, c.Item.Value.Now, InPlace: true))
        ];
        Tensor[] earlier = [.. recording.Waiting.Where(w => w.Room > 0).SelectMany(w => new[] { w.Lines!, w.Numbers! })];
        var graph = new Graph([.. x, .. recording.Randoms.Select(r => r.Numbers), .. earlier], [.. outputs], weights, updates)
        {
            Summed =
            [
                .. recording.Updates.SelectMany(
                    u => u.Gradients.Select(g => new Summed(g.Gradient, Array.IndexOf(used, g.Weight), u.Apply)))
            ]
        };
        // Small forms do not change, so the program is given them once, and the step holds nothing for them.
        var frozen = Weights.None;
        foreach (var stored in used)
            if (stored.Small is { } small)
                frozen.Add(stored.Leaf!, small);

        // Random numbers are drawn for rows; the rows of an optimizer that wait are rows of a table, not of the batch.
        Role[] roles =
        [
            .. inputs.Select(v => v.PerRow ? Role.Rows : Role.Same), .. recording.Randoms.Select(_ => Role.Rows),
            .. earlier.Select(_ => Role.Same)
        ];
        var engine = Engine.Current;
        // Sharing the rows to learn changes no number and needs no choice.
        var laid = Laid.Out(
            graph, _placement, engine, used, roles, Laid.NameCaches(recording), shareRows: training && caches.Length == 0);

        return new(laid, frozen, caches, changed, earlier, shown, waiting, outputs, x, () => laid.Report(engine));

        // A weight or what is remembered about it, a state of the network, or gradients that are being added up.
        int GuardOf(Stored stored)
            => guards.TryGetValue(stored, out int guard) ? guard
                : recording.Updates.Count == 0 || stored.IsMemory ? -1
                : shown;
    }

    private Plan PlanOf(Laid laid)
        => Plan.On(laid.Graph, laid.Mesh, laid.Roles, laid.Placed, laid.Devices, laid.Rows, repeatable);

    private Recorded Record(Values[] inputs)
    {
        using var recording = new Recording(training) { Precision = precision };
        var built = Build(inputs, recording);
        // Refused before anything is made or run.
        if (_placement is not null || Planned is not null)
        {
            var report = built.Report;
            var told = Planned;
            Planned = null;
            told?.Invoke(report);
            if (report.Problem is { } problem)
                throw new InvalidOperationException(problem);
        }
        var laid = built.Laid;
        var (graph, used, caches, outputs, shown) = (laid.Graph, laid.Used, built.Caches, built.Outputs, built.Shown);
        var program = Engine.Current.Compile(PlanOf(laid)).Prepare(built.Frozen);
        for (int i = 0; i < caches.Length; i++)
            _where[caches[i].Key] = (laid.Mesh, laid.Devices, laid.Rows, laid.Placed[used.Length + i]);
        var tableSizes = graph.TableSizes();

        IEnumerable<Module> networks = recording.Network is { } network ? [network, .. recording.Calls.Keys] : recording.Calls.Keys;
        Start.Give(used.Where(s => !s.HasNumbers), seed, networks, ref _loose);
        recording.Complete();
        _optimizers.UnionWith(recording.Updates.Select(u => u.By));
        _changes.UnionWith(built.Changed.Select(i => used[i]).Where(s => !s.IsMemory));
        Room = Math.Min(Room, recording.Room);
        Forgets |= recording.Forgets;
        return new(
            [.. inputs.Select(v => v.Shape.ToArray())],
            [.. inputs.Select(v => v.PerRow)],
            program,
            program.Hold(),
            [
                .. built.Inputs.Select(_ => Array.Empty<float>()), .. recording.Randoms.Select(r => new float[r.Numbers.Length]),
                .. built.Earlier.Select(e => new float[e.Length])
            ],
            new float[outputs.Count][],
            [.. outputs.Skip(shown).Select(o => new float[o.Length])],
            [.. recording.Randoms],
            used,
            [.. caches.Select(c => (c.Key, c.Value.Leaf))],
            new IHeldValue?[caches.Length],
            [.. built.Changed.Select(i => used[i])],
            [.. recording.Prints.Select(p => p.Name)],
            [.. outputs.Take(shown).Select(o => o.Sizes)],
            [.. built.Inputs.Index().Where(i => tableSizes.ContainsKey(i.Item)).Select(i => (i.Index, tableSizes[i.Item]))],
            [.. built.Waiting],
            [.. recording.Updates.Where(u => u.Apply is not null).Select(u => (u.By, u.By.Loads, u.By.AddingWeights))]);
    }

    /// <summary>
    /// Adds to the outputs what says whether the updates of a step are applied: first, for every step with an update, the
    /// sum of the squares of all its gradients, whether one is to change the weights, the sum of those that do, the loss
    /// and the rate. Then a guard for each update that adds up gradients. Gives the guard of everything they write.
    /// </summary>
    private static Dictionary<Stored, int> Guards(Recording recording, List<Tensor> outputs)
    {
        var guards = new Dictionary<Stored, int>();
        var updates = recording.Updates;
        if (updates.Count == 0)
            return guards;

        int at = outputs.Count;
        var given = updates.Select(u => u.Given).Aggregate((a, b) => a + b);
        outputs.Add(given);
        outputs.Add(updates.Select(u => u.Apply ?? 1f).Aggregate((a, b) => a + b));
        outputs.Add(updates.Select(u => u.Apply is { } now ? Tensor.Where(now, u.Used, 0f) : u.Used).Aggregate((a, b) => a + b));
        outputs.Add(updates[0].Loss);
        outputs.Add(updates[0].Rate ?? float.NaN);
        foreach (var update in updates)
        {
            int guard = at;
            if (update.Apply is { } now)
            {
                guard = outputs.Count;
                // Not finite when it only adds up, when the added up ones are not, or when any gradient of the step is not.
                outputs.Add(given + Tensor.Where(now, update.Used, float.NaN));
            }
            foreach (var stored in update.Written)
                guards[stored] = guard;
            foreach (var (written, due) in update.Late)
            {
                int late = outputs.Count;
                outputs.Add(given + Tensor.Where(due, update.Used, float.NaN));
                foreach (var stored in written)
                    guards[stored] = late;
            }
        }
        return guards;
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

    // ── For TrainingState ─────────────────────────────

    internal int Seed => seed;

    /// <summary>How often it has run since its count last started at 0.</summary>
    internal long Runs => _runs;

    internal int SkippedInARow => _skippedInARow;

    /// <summary>The optimizers whose Update it has recorded.</summary>
    internal IReadOnlyCollection<Optimizer> Optimizers => _optimizers;

    /// <summary>The weights and states that it changes, without what optimizers remember.</summary>
    internal IReadOnlyCollection<Stored> Changes => _changes;

    /// <summary>Keeps it from running until <see cref="Release"/>, and throws if it is running.</summary>
    internal void Hold() => Enter();

    internal void Release() => Volatile.Write(ref _running, 0);

    /// <summary>Goes on as the step that was saved: what it counted, and with empty caches. Held by the caller.</summary>
    internal void GoOn(long runs, int skipped, int skippedInARow)
    {
        (_scope, _runs) = (TrainingData.Running?.Scope, runs);
        (Skipped, _skippedInARow, LastNotFinite) = (skipped, skippedInARow, false);
        Empty();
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
    /// <param name="PerRow">And which of them had rows.</param>
    /// <param name="Program">What was recorded.</param>
    /// <param name="Held">What lasts from run to run: the weights and states in the order of Used, then the caches.</param>
    /// <param name="Inputs">Its arrays: what Run gets, and the random numbers.</param>
    /// <param name="Outputs">Its arrays: what Run gives, what it prints and what is watched.</param>
    /// <param name="Watched">The arrays of the outputs that say how the updates went, which stay from run to run.</param>
    /// <param name="Randoms">Which random numbers it needs.</param>
    /// <param name="Used">The weights and states that it reads.</param>
    /// <param name="Caches">The caches that it reads, and what stands for what each held before the run.</param>
    /// <param name="InFit">What they are given inside a fit: emptied before every run.</param>
    /// <param name="Changed">Those that it changes.</param>
    /// <param name="Prints">The names of what it prints.</param>
    /// <param name="Shapes">The shapes of what it gives and prints, without what is watched.</param>
    /// <param name="TableSizes">The inputs that pick lines of a table, and how many lines that has.</param>
    /// <param name="Waiting">The optimizer rows that wait, and where the outputs of what to add to them start.</param>
    /// <param name="Adding">
    /// The optimizers that add up batches in it, how often each had been loaded, and for how many weights each added up
    /// when it was made.
    /// </param>
    private sealed record Recorded(
        int[][] For,
        bool[] PerRow,
        IPrepared Program,
        Held Held,
        float[][] Inputs,
        float[][] Outputs,
        float[][] Watched,
        (Tensor Numbers, bool Normal)[] Randoms,
        Stored[] Used,
        (Cache Cache, Tensor Leaf)[] Caches,
        IHeldValue?[] InFit,
        Stored[] Changed,
        string[] Prints,
        int[][] Shapes,
        (int Input, int Lines)[] TableSizes,
        (Waiting Rows, int At)[] Waiting,
        (Optimizer By, int Loads, int Weights)[] Adding)
    {
        public bool Outdated
        {
            get
            {
                for (int i = 0; i < Used.Length; i++)
                    if (Used[i].Leaf != Program.Graph.Weights[i])
                        return true;
                // An optimizer adds up the gradients of a weight that this step does not know of, and could not change.
                // Or what it remembers has been loaded anew.
                foreach (var (by, loads, weights) in Adding)
                    if (by.Loads != loads || by.AddingWeights != weights)
                        return true;
                return false;
            }
        }

        public bool Fits(Values[] inputs)
        {
            if (inputs.Length != For.Length)
                return false;
            for (int i = 0; i < inputs.Length; i++)
                if (!inputs[i].Shape.AsSpan().SequenceEqual(For[i]) || inputs[i].PerRow != PerRow[i])
                    return false;
            // And there is room for just as many rows that wait as there are now.
            foreach (var (rows, _) in Waiting)
                if (Optimizer.Memory.RoomFor(rows.Memory.WaitingRows) != rows.Room)
                    return false;
            return true;
        }
    }
}
