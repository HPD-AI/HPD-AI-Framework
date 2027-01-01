namespace HPD.ML.NeuralNetworks.Pjrt;

using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.ML.NeuralNetworks.Pjrt.Native;

/// <summary>
/// Runs a step with XLA: it is written as StableHLO, compiled once, and then run as often as asked. Held values and
/// frozen weights stay on the device. Random numbers are inputs, drawn by HPD ML, the same ones as for every engine.
/// With more than one device, XLA runs one program on all of them at once, the one <see cref="Planner"/> makes, on a <see cref="Mesh"/> of them.
/// Of a <see cref="Plan"/> with several programs, each runs on the devices of its group, one program after another, and
/// what one gives to another is copied between their devices.
/// </summary>
/// <param name="plugin">The plugin file, or null to look for it at the first step.</param>
/// <param name="cache">Where compiled steps are kept, or null for what the environment says.</param>
internal sealed class PjrtEngine(string? plugin = null, ProgramCache? cache = null) : IEngine
{
    private readonly ProgramCache _cache = cache ?? ProgramCache.FromEnvironment();

    // Frozen weights on the device, so that the programs for several shapes of a network share them. A weight that is
    // split is there in parts, which are those of one mesh and layout.
    private readonly ConditionalWeakTable<StoredWeight, ConcurrentDictionary<(Mesh? Mesh, Layout? Layout, int Replica, int Device, Memory Memory), Once<Frozen>>>
        _frozen = [];
    private readonly ConcurrentDictionary<(string Table, int Rows, string Devices, bool Repeatable), Once<PjrtExecutable>> _writers = new();
    private PjrtLibrary? _library;

    private PjrtLibrary Library => _library ??= PjrtLibrary.Load(plugin);

    public int Devices => Library.Devices;

    /// <summary>A limit in place of what the plugin says, for the tests.</summary>
    internal long? Limit { get; init; }

    public long? MemoryLimit(int device) => Limit ?? Library.MemoryLimit(device);

    /// <summary>
    /// Called before what may fail on a device: "compile", "upload" of a frozen weight, "run" of a program of a step, when
    /// what it writes over counts as taken, and "rows", a write of rows of a table. What it throws is that failure, for
    /// the tests.
    /// </summary>
    internal Action<string>? Before { get; set; }

    /// <summary>
    /// The fewest bytes of weights kept in the computer's memory that may be on a device at once. More of them are taken
    /// there in turns, each turn a program of its own, which costs a copy and a start each: so small ones go together.
    /// </summary>
    public long? HostWindow { get; init; } = 32 << 20;

    /// <summary>
    /// Counts the buffers on the devices from here on, until the result is disposed: for the tests. All engines of one
    /// plugin share the count.
    /// </summary>
    internal (PjrtLibrary.Meter Meter, IDisposable Stop) Measure()
    {
        var meter = Library.Metered = new();
        return (meter, new Stopping(Library));
    }

    private sealed class Stopping(PjrtLibrary library) : IDisposable
    {
        public void Dispose() => library.Metered = null;
    }

    public ICompiled Compile(Plan plan) => new Compiled(this, plan);

    public IHeldValue Hold(ElementType type, int length)
        => type == ElementType.Float32
            ? new PjrtHeld(Library, length)
            : throw new NotSupportedException($"The PJRT engine does not hold {type} numbers yet.");

    /// <summary>How many programs were made ready, whether compiled or loaded: for the tests.</summary>
    internal int Programs;

    /// <summary>Told each program that is made ready: for the tests, which ask it what memory it takes.</summary>
    internal Action<PjrtExecutable>? MadeReady { get; set; }

    /// <summary>The bytes that XLA says a run of the program takes for its own, beside what it is given and gives.</summary>
    internal long TemporaryBytes(PjrtExecutable executable) => Library.TemporaryBytes(executable);

    internal string Platform => Library.Platform;

    private PjrtExecutable Executable(string module, int[] devices, bool repeatable)
    {
        var made = Loaded(module, devices, repeatable);
        MadeReady?.Invoke(made);
        return made;
    }

    private PjrtExecutable Loaded(string module, int[] devices, bool repeatable)
    {
        Before?.Invoke("compile");
        Interlocked.Increment(ref Programs);
        var library = Library;
        var version = typeof(PjrtEngine).Assembly.GetName().Version;
        // A step with a move under a condition is not kept. The CPU plugin of the tests, when it loads one that holds an
        // operation among devices under a condition, writes past its memory: the process then dies, now or later.
        if (module.Contains("\"stablehlo.if\"", StringComparison.Ordinal))
            return library.Compile(module, devices, repeatable);
        return _cache.Get(
            ProgramCache.Key($"{version}\n{library.Identity(devices)}", library.CompileOptions(devices, repeatable), module),
            bytes => library.Deserialize(bytes), () => library.Compile(module, devices, repeatable), library.Serialize);
    }

    private PjrtExecutable RowWriter(int[] table, int rows, int[] devices, bool repeatable)
        => _writers.GetOrAdd(
            (string.Join('x', table), rows, string.Join(',', devices), repeatable),
            _ => new()).Get(() => Executable(StableHlo.WriteRows(table, rows, devices.Length).Text, devices, repeatable));

    /// <summary>A frozen weight: its numbers where it is kept, and for a ternary one, its scale on the device.</summary>
    private sealed record Frozen(PjrtBuffer Numbers, PjrtBuffer? Scale);

    private Frozen Upload(Tensor weight, StoredWeight stored, Mesh mesh, Layout layout, int replica, int device, Memory memory)
    {
        var onDevices = _frozen.GetValue(stored, _ => new());
        var key = layout.IsWhole ? (null, null, 0, device, memory) : ((Mesh?)mesh, (Layout?)layout, replica, device, memory);
        return onDevices.GetOrAdd(key, _ => new()).Get(Send);

        Frozen Send()
        {
            Before?.Invoke("upload");
            float[] numbers;
            PjrtBuffer? scale = null;
            if (stored.Format == ElementType.Float32)
                numbers = stored.Floats();
            else if (SmallWeights.Is(stored.Format))
                numbers = SmallWeights.Expand(weight, stored);
            else if (stored.Format == ElementType.Ternary)
            {
                numbers = new float[weight.Length];
                for (int i = 0; i < numbers.Length; i++)
                    numbers[i] = Ternary.At(stored.Values.Span, i);
                scale = Library.Buffer(stored.Scales.Span, [1], device);
            }
            else
                throw new NotSupportedException($"The PJRT engine does not take {stored.Format} weights yet.");
            if (!layout.IsWhole)
                numbers = layout.Part(mesh, replica, weight.Sizes, numbers);
            return new(Library.Buffer(numbers, [numbers.Length], device, memory), scale);
        }
    }

    // The program says the same for frozen and held weights, so it does not depend on which are frozen, save for the
    // memory that writes in place take.
    private sealed class Compiled(PjrtEngine engine, Plan plan) : ICompiled
    {
        public Graph Graph => plan.Graph;

        public IPrepared Prepare(Weights frozen) => new Prepared(engine, plan, frozen);
    }

    /// <summary>
    /// A plan that is ready to run. Its programs run one after another, in their order. The held values change after the
    /// last one, when every program has succeeded.
    /// </summary>
    private sealed class Prepared : IPrepared
    {
        private readonly PjrtLibrary _library;
        private readonly Group[] _groups;
        private readonly bool[] _held; // of the step's weights, which are given to every run
        private readonly Held _noHeld = new(0);

        public Prepared(PjrtEngine engine, Plan plan, Weights frozen)
        {
            (_library, Graph) = (engine.Library, plan.Graph);
            foreach (var program in plan.Programs)
                if (program.Devices.Any(d => d < 0 || d >= _library.Devices))
                    throw new ArgumentException($"A program is for devices {string.Join(", ", program.Devices)}, and there are {_library.Devices}.");
            _held = new bool[Graph.Weights.Length];
            foreach (var program in plan.Programs)
                foreach (int weight in program.Weights)
                    _held[weight] = !frozen.TryGet(Graph.Weights[weight], out _);
            // From the last to the first: what may fail after a weight has been written over decides whether it may be.
            _groups = new Group[plan.Programs.Length];
            var later = new Later();
            for (int p = _groups.Length - 1; p >= 0; p--)
                _groups[p] = new(engine, plan, plan.Programs[p], frozen, later);
            Kernels = [.. _groups.SelectMany(g => g.Kernels)];
        }

        public Graph Graph { get; }

        public IReadOnlyList<(Tensor Node, string Kernel)> Kernels { get; }

        public void Dispose()
        {
            foreach (var group in _groups)
                group.Dispose();
        }

        public Held Hold() => Graph.Weights.Length == 0 ? _noHeld : new(Graph.Weights.Length);

        public void Run(IReadOnlyList<float[]> inputs, Held held, float[][] outputs)
        {
            // All is checked before anything is written.
            for (int i = 0; i < Graph.Inputs.Length; i++)
                if (inputs[i].Length != Graph.Inputs[i].Length)
                    throw new ArgumentException($"Input {i} is {Graph.Inputs[i]}, but got {inputs[i].Length} numbers.");
            for (int i = 0; i < Graph.Outputs.Length; i++)
                if (outputs[i].Length != Graph.Outputs[i].Length)
                    throw new ArgumentException($"Output {i} is {Graph.Outputs[i]}, but its array has {outputs[i].Length} numbers.");
            for (int i = 0; i < _held.Length; i++)
                if (_held[i] && (held[i] is not PjrtHeld value || value.Length != Graph.Weights[i].Length))
                    throw new ArgumentException($"The held value {i} must be {Graph.Weights[i]}, held by this engine.");

            var made = new nint[_groups.Length][]; // the results of each program, for each of its devices
            var ready = new nint[_groups.Length][]; // and what each of them will put into the held values
            for (int i = 0; i < _held.Length; i++)
                if (_held[i])
                    ((PjrtHeld)held[i]!).Enter();
            try
            {
                for (int p = 0; p < _groups.Length; p++)
                    _groups[p].Execute(inputs, held, outputs, _groups, made, p);
                // All that can fail is done for every program before the first held value changes.
                for (int p = 0; p < _groups.Length; p++)
                    _groups[p].Prepare(held, outputs, made[p], ready[p] = _groups[p].Room());
                for (int p = 0; p < _groups.Length; p++)
                    _groups[p].Commit(held, made[p], ready[p]);
            }
            catch (Exception error)
            {
                // What was written in place is lost.
                bool lost = false;
                for (int p = 0; p < _groups.Length; p++)
                    if (made[p] is not null)
                        lost |= _groups[p].Lose(held);
                if (lost)
                    throw new PjrtException($"{error.Message} {PjrtHeld.Lost}", error);
                throw;
            }
            finally
            {
                for (int p = 0; p < _groups.Length; p++)
                {
                    if (ready[p] is { } prepared)
                        _groups[p].Discard(prepared);
                    if (made[p] is not { } results)
                        continue;
                    for (int i = 0; i < _groups[p].Made; i++)
                        if (results[i] != 0)
                            _library.Destroy(results[i]);
                    ArrayPool<nint>.Shared.Return(results);
                }
                for (int i = 0; i < _held.Length; i++)
                    if (_held[i])
                        ((PjrtHeld)held[i]!).Leave();
                GC.KeepAlive(held);
                GC.KeepAlive(this);
            }
        }
    }

    /// <summary>What runs after the program that is being made ready, while the programs of a plan are made.</summary>
    private sealed class Later
    {
        /// <summary>Whether a check or a user's operation may still refuse the run.</summary>
        public bool MayRefuse;

        /// <summary>The held values of the step that are read.</summary>
        public readonly HashSet<int> Reads = [];
    }

    /// <summary>
    /// One program of a plan, ready for its group of devices: one program of XLA, or one for each <see cref="Stretch"/>
    /// of it, run one after another. The arguments of a whole one are the graph inputs, then the weights in their order,
    /// then the scales of ternary ones. What a run makes has a place for each device: first the outputs, then for each
    /// update its numbers and, for one by rows, the row numbers, and then what one stretch carries to another.
    /// </summary>
    private sealed class Group : IDisposable
    {
        /// <summary>Where an argument of a program comes from: an input of the graph, a weight, its scale, or a place.</summary>
        private enum From { Input, Weight, Scale, Made }

        /// <param name="Arguments">What it is given.</param>
        /// <param name="Results">The place of each result, without the flag of the checks, which is last if there are any.</param>
        /// <param name="Done">The places that nothing reads after it.</param>
        /// <param name="Donated">
        /// The arguments whose memory it takes: the weights, by the update that writes each, and the result that is there
        /// afterwards.
        /// </param>
        private sealed record Program(
            PjrtExecutable Executable, (From From, int Index)[] Arguments, int[] Results, IReadOnlyList<string> Checks, int[] Done,
            (int Argument, int Update, int Result)[] Donated);

        private readonly bool _repeatable;
        private readonly PjrtEngine _engine;
        private readonly PjrtLibrary _library;
        private readonly GroupProgram _program;
        private readonly Graph _graph;
        private readonly Program[] _programs;
        private readonly Frozen[]?[] _weights; // the frozen ones, on each device
        private readonly int[] _devices; // the engine's number of each, in the order of the mesh
        private readonly Mesh _mesh;
        // Of each input, on each device: how many numbers it gets, and which stretches of the input they are.
        private readonly (int Length, (int Whole, int Part, int Length)[] Runs)[][] _given;
        private readonly Layout[] _stored; // of each weight, what a device keeps
        private readonly Memory[] _memory; // and where
        // And their places; for one by rows, the writer and the sizes of the part of the table that it writes.
        private readonly (Update Update, int Value, int Rows, bool InPlace, bool Donated, int[] Part, PjrtExecutable? Writer)[] _updates;
        private readonly bool[] _aside; // of each place, whether what is put there goes to the computer's memory until read
        private readonly int _places;

        public Group(PjrtEngine engine, Plan plan, GroupProgram program, Weights frozen, Later later)
        {
            (_engine, _library, _program, _graph, _repeatable) = (engine, engine.Library, program, program.Graph, plan.Repeatable);
            (_mesh, _devices) = (program.Mesh, program.Devices);
            var graph = _graph;
            int count = _devices.Length;
            // What each device runs. It has the weights of the whole step, or parts of them, and may have smaller inputs.
            Graph each;
            (each, var spread, _stored) = count > 1
                ? Planner.Plan(graph, _mesh, program.Roles, program.Placed, program.Rows)
                : (graph, [.. graph.Inputs.Select(_ => Layout.Whole(_mesh))], [.. graph.Weights.Select(_ => Layout.Whole(_mesh))]);
            _memory = [.. graph.Weights.Select((_, i) => program.Placed?[i].Memory ?? Memory.Device)];
            for (int i = 0; i < spread.Length; i++)
                if (program.From[i].Program != Source.Step && !spread[i].IsWhole)
                    throw new NotSupportedException("What one program gives to another arrives whole: give such an input no rows.");
            _given =
            [
                .. spread.Select((layout, i) => Enumerable.Range(0, count).Select(
                    d => (each.Inputs[i].Length, layout.Runs(_mesh, d, graph.Inputs[i].Sizes).ToArray())).ToArray())
            ];
            _weights = new Frozen[]?[graph.Weights.Length];
            for (int i = 0; i < _weights.Length; i++)
                if (frozen.TryGet(plan.Graph.Weights[program.Weights[i]], out var stored))
                    _weights[i] =
                    [
                        .. Enumerable.Range(0, count).Select(
                            d => engine.Upload(graph.Weights[i], stored, _mesh, _stored[i], d, _devices[d], _memory[i]))
                    ];
                else if (graph.Weights[i].Type != ElementType.Float32)
                    throw new NotSupportedException($"The PJRT engine takes {graph.Weights[i].Type} weights only frozen.");

            // The weights that may be written over. Not those kept in the computer's memory, of which a device has only a
            // copy for the run, nor those that a later program reads.
            bool[] donate =
            [
                .. each.Updates.Select(u => u.Donate && u.Rows is null && _weights[u.Weight] is null
                    && _memory[u.Weight] == Memory.Device && u.Value != each.Weights[u.Weight]
                    && !later.Reads.Contains(program.Weights[u.Weight]))
            ];
            each = Gated(each, donate);

            // What the program as a whole gives, each in its place.
            var targets = new List<Tensor>(each.Outputs);
            var updates = new List<(Update Update, int Value, int Rows, PjrtExecutable? Writer)>();
            var rows = new Dictionary<Tensor, int>(); // and the lines of the table that they name
            foreach (var update in each.Updates)
            {
                var weight = each.Weights[update.Weight];
                if (_weights[update.Weight] is not null)
                    throw new ArgumentException("A frozen weight cannot be updated. Prepare without it, and give it as a held value.");
                int value = targets.Count, at = -1;
                targets.Add(update.Value);
                PjrtExecutable? writer = null;
                // A write by rows happens after everything else has succeeded, in a program of its own.
                if (update.Rows is { } numbers)
                {
                    at = targets.Count;
                    targets.Add(numbers);
                    // The number of lines of the whole table, of which this is the part along the other axis.
                    rows[numbers] = graph.Weights[update.Weight].Sizes[0];
                    writer = engine.RowWriter(weight.Sizes, numbers.Length, _devices, _repeatable);
                }
                updates.Add((update, value, at, writer));
            }

            var stretches = engine.HostWindow is { } window
                ? Stretch.Cut(each, [.. _memory.Select(m => m == Memory.Host)], window)
                : null;
            stretches ??=
            [
                new(each.Steps, [.. each.Inputs, .. each.Weights], [.. targets.Distinct()], new Dictionary<Tensor, Tensor[]>())
            ];

            var inputs = each.Inputs.Index().ToDictionary(p => p.Item, p => p.Index);
            var weights = each.Weights.Index().ToDictionary(p => p.Item, p => p.Index);
            var place = new Dictionary<Tensor, int>(); // where a value that was made is read
            foreach (var (i, target) in targets.Index())
                place.TryAdd(target, i);
            int places = targets.Count;
            foreach (var given in stretches.SelectMany(s => s.Gives))
                if (place.TryAdd(given, places))
                    places++;
            _places = places;
            _aside = new bool[places];
            foreach (var value in stretches[0].Aside)
                _aside[place[value]] = true;

            var inPlace = new bool[updates.Count];
            var donated = new bool[updates.Count];
            var written = new (StableHlo.Module Module, (From, int)[] Arguments, int[] Results, int[] Done, (int, int, int)[] Donated)[stretches.Length];
            var calls = new HashSet<UserOperation>();
            // From the last to the first, as in Later.
            for (int s = stretches.Length - 1; s >= 0; s--)
            {
                var stretch = stretches[s];
                var parameters = new List<StableHlo.Parameter>();
                var arguments = new List<(From, int)>();
                var scales = new Dictionary<Tensor, Tensor>();
                foreach (var taken in stretch.Takes)
                {
                    parameters.Add(new(taken));
                    arguments.Add(inputs.TryGetValue(taken, out int i) ? (From.Input, i)
                        : weights.TryGetValue(taken, out int w) ? (From.Weight, w)
                        : (From.Made, place[taken]));
                }
                foreach (var weight in stretch.Takes.Where(w => w.Type == ElementType.Ternary && weights.ContainsKey(w)))
                {
                    parameters.Add(new(scales[weight] = new Tensor(Op.Input, [])));
                    arguments.Add((From.Scale, weights[weight]));
                }

                var results = new List<(Tensor, bool)>();
                var into = new List<int>();
                foreach (var given in stretch.Gives)
                {
                    bool target = false;
                    for (int t = 0; t < targets.Count; t++)
                        if (targets[t] == given)
                        {
                            results.Add((given, true));
                            into.Add(t);
                            target = true;
                        }
                    if (!target)
                    {
                        results.Add((given, true));
                        into.Add(place[given]);
                    }
                }
                // A write in place may take the memory of what was there, if nothing reads it after this program.
                for (int u = 0; u < updates.Count; u++)
                {
                    var (update, value, _, _) = updates[u];
                    var weight = each.Weights[update.Weight];
                    int result = into.IndexOf(value), argument = parameters.FindIndex(p => p.Tensor == weight);
                    if (!update.InPlace || update.Rows is not null || result < 0 || argument < 0
                        || stretches.Skip(s + 1).Any(later => later.Takes.Contains(weight)))
                        continue;
                    parameters[argument] = new(weight, Alias: result);
                    inPlace[u] = true;
                }

                var taking = new List<(int Argument, int Update, int Result)>();
                var whole = parameters.ToList();
                if (!later.MayRefuse)
                    for (int u = 0; u < updates.Count; u++)
                    {
                        var (update, value, _, _) = updates[u];
                        var weight = each.Weights[update.Weight];
                        int result = into.IndexOf(value), argument = parameters.FindIndex(p => p.Tensor == weight);
                        if (!donate[u] || result < 0 || argument < 0 || _aside[value]
                            || stretches.Skip(s + 1).Any(after => after.Takes.Contains(weight)))
                            continue;
                        parameters[argument] = new(weight, Alias: result, Keep: true);
                        taking.Add((argument, u, result));
                    }

                StableHlo.Module Write(IReadOnlyList<StableHlo.Parameter> given) => StableHlo.Write(
                    given, results, stretch.Steps, [.. stretch.Gives.Where(rows.ContainsKey).Select(r => (r, rows[r]))],
                    scales, _mesh, stretch.Waits);
                var module = Write(parameters);
                // A user's operation may refuse the numbers while the program runs: then nothing is written over.
                if (module.Calls.Count > 0 && taking.Count > 0)
                {
                    module = Write(whole);
                    taking.Clear();
                }
                foreach (var (_, u, _) in taking)
                    donated[u] = true;
                later.MayRefuse |= module.Checks.Count > 0 || module.Calls.Count > 0;
                calls.UnionWith(module.Calls);
                foreach (var operation in module.Calls)
                    engine.Library.TakeUserOperation(operation);
                // What no later program takes, and is no target, is let go after this one.
                int[] done =
                [
                    .. stretch.Takes.Concat(stretch.Gives).Distinct()
                        .Where(t => place.TryGetValue(t, out int at) && at >= targets.Count
                                    && !stretches.Skip(s + 1).Any(later => later.Takes.Contains(t)))
                        .Select(t => place[t])
                ];
                written[s] = (module, [.. arguments], [.. into], done, [.. taking]);
            }
            later.Reads.UnionWith(program.Weights);
            _programs =
            [
                .. written.Select(w => new Program(
                    engine.Executable(w.Module.Text, _devices, plan.Repeatable), w.Arguments, w.Results, w.Module.Checks, w.Done,
                    w.Donated))
            ];
            _updates =
            [
                .. updates.Select((u, i) => (u.Update, u.Value, u.Rows, inPlace[i], donated[i], each.Weights[u.Update.Weight].Sizes, u.Writer))
            ];
            Kernels = [.. graph.Steps.Where(s => s.Inputs.Length > 0).Select(s => (s, "xla"))];
        }

        public IEnumerable<(Tensor Node, string Kernel)> Kernels { get; }

        /// <summary>For how many buffers a run has places, for all devices.</summary>
        public int Made => _devices.Length * _places;

        public void Dispose()
        {
            foreach (var program in _programs)
                program.Executable.Dispose();
        }

        /// <summary>
        /// Runs the programs, puts what they make at <paramref name="made"/> of <paramref name="index"/>, and gives the
        /// outputs of the step that they have.
        /// </summary>
        public void Execute(
            IReadOnlyList<float[]> inputs, Held held, float[][] outputs, Group[] groups, nint[][] made, int index)
        {
            var results = ArrayPool<nint>.Shared.Rent(Made);
            Array.Clear(results);
            try
            {
                Program? before = null;
                foreach (var program in _programs)
                {
                    Execute(program, before, inputs, held, groups, made, index, results);
                    before = program;
                    foreach (int place in program.Done)
                        for (int d = 0; d < _devices.Length; d++)
                            if (results[d * _places + place] is not 0 and var buffer)
                            {
                                _library.Destroy(buffer);
                                results[d * _places + place] = 0;
                            }
                }
                for (int i = 0; i < _program.Gives.Length; i++)
                    if (_program.Gives[i] >= 0)
                        _library.Read<float>(results[i], outputs[_program.Gives[i]]);
            }
            finally
            {
                if (made[index] is null)
                {
                    foreach (nint buffer in results.AsSpan(0, Made))
                        if (buffer != 0)
                            _library.Destroy(buffer);
                    ArrayPool<nint>.Shared.Return(results);
                }
            }
        }

        /// <param name="before">The stretch that ran before this one, or null.</param>
        private unsafe void Execute(
            Program program, Program? before, IReadOnlyList<float[]> inputs, Held held, Group[] groups, nint[][] made, int index, nint[] results)
        {
            // Lists from the pool, so that a run leaves as little behind as it can. What is past their length is not ours.
            // Both hold those of one device after those of the one before. Of the arguments, those that are also in
            // owned were made for this run.
            int count = program.Arguments.Length, gives = program.Results.Length + (program.Checks.Count > 0 ? 1 : 0);
            int taken = _devices.Length * count, gotten = _devices.Length * gives;
            var arguments = ArrayPool<nint>.Shared.Rent(taken);
            var owned = ArrayPool<nint>.Shared.Rent(taken);
            var got = ArrayPool<nint>.Shared.Rent(gotten);
            Array.Clear(owned);
            Array.Clear(got);
            try
            {
                // Whether each weight that is written over is this run's alone. If another run reads it, the program gets a
                // copy to write over, and what is held stays for that one.
                Span<bool> alone = stackalloc bool[program.Donated.Length];
                for (int i = 0; i < alone.Length; i++)
                    alone[i] = Target(held, program.Donated[i].Update).Give();

                for (int d = 0; d < _devices.Length; d++)
                    for (int a = 0; a < count; a++)
                    {
                        int next = d * count + a;
                        var (kind, i) = program.Arguments[a];
                        switch (kind)
                        {
                            case From.Input:
                                var (from, at) = _program.From[i];
                                if (from == Source.Step)
                                    arguments[next] = owned[next] = Send(inputs[at], _given[i][d], _devices[d]);
                                else if (Array.IndexOf(groups[from]._devices, _devices[d]) is >= 0 and var there)
                                    arguments[next] = made[from][there * groups[from]._places + at];
                                else
                                    // Every device of a program has the same outputs.
                                    arguments[next] = owned[next] = _library.CopyToDevice(made[from][at], _devices[d]);
                                break;
                            case From.Weight when _weights[i] is { } frozen:
                                nint kept = frozen[d].Numbers.DangerousGetHandle();
                                arguments[next] = _memory[i] == Memory.Device
                                    ? kept
                                    : owned[next] = _library.Copy(kept, _devices[d], Memory.Device);
                                break;
                            case From.Weight:
                                arguments[next] = At(held, i, d, out owned[next]);
                                for (int k = 0; k < alone.Length; k++)
                                    if (program.Donated[k].Argument == a && !alone[k])
                                        arguments[next] = owned[next] = _library.Copy(arguments[next], _devices[d], Memory.Device);
                                break;
                            case From.Scale:
                                arguments[next] = _weights[i]![d].Scale!.DangerousGetHandle();
                                break;
                            default:
                                nint value = results[d * _places + i];
                                arguments[next] = _aside[i] ? owned[next] = _library.Copy(value, _devices[d], Memory.Device) : value;
                                break;
                        }
                    }

                // The arguments of this one are on their way while the one before runs. That one finishes before this one
                // is started, so that a device never has more than two of them on it: see PlacementReport.
                foreach (int place in before?.Results ?? [])
                    for (int d = 0; d < _devices.Length; d++)
                        if (results[d * _places + place] is not 0 and var given)
                            _library.Ready(given);

                // From here on, what is written in place may be lost.
                made[index] = results;
                for (int i = 0; i < alone.Length; i++)
                    if (alone[i])
                        Target(held, program.Donated[i].Update).Spend();
                _engine.Before?.Invoke("run");
                fixed (nint* a = arguments, r = got)
                    _library.Execute(program.Executable, _devices.Length, a, count, r, gives);

                // Every device gives the same, so the first is read.
                if (program.Checks.Count > 0)
                {
                    int code = 0;
                    _library.Read(got[gives - 1], new Span<int>(ref code));
                    if (code > 0)
                    {
                        // What was written over holds what it held, and goes back.
                        Span<nint> back = stackalloc nint[_devices.Length];
                        for (int i = 0; i < alone.Length; i++)
                        {
                            if (!alone[i])
                                continue;
                            for (int d = 0; d < _devices.Length; d++)
                                (back[d], got[d * gives + program.Donated[i].Result]) = (got[d * gives + program.Donated[i].Result], 0);
                            Take(held, _updates[program.Donated[i].Update].Update.Weight, back);
                        }
                        throw new ArgumentOutOfRangeException(null, program.Checks[code - 1]);
                    }
                }
                for (int d = 0; d < _devices.Length; d++)
                    for (int r = 0; r < program.Results.Length; r++)
                    {
                        int place = program.Results[r];
                        ref nint buffer = ref got[d * gives + r];
                        if (_aside[place])
                        {
                            results[d * _places + place] = _library.Copy(buffer, _devices[d], Memory.Host);
                            _library.Destroy(buffer);
                        }
                        else
                            results[d * _places + place] = buffer;
                        buffer = 0;
                    }
            }
            finally
            {
                for (int i = 0; i < taken; i++)
                    if (owned[i] != 0)
                        _library.Destroy(owned[i]);
                // The flag, and what was not taken over after a failure.
                for (int i = 0; i < gotten; i++)
                    if (got[i] != 0)
                        _library.Destroy(got[i]);
                ArrayPool<nint>.Shared.Return(arguments);
                ArrayPool<nint>.Shared.Return(owned);
                ArrayPool<nint>.Shared.Return(got);
            }
        }

        /// <summary>
        /// Where an update that is written over is not to be applied, the program itself gives the old numbers. What is
        /// computed from such new numbers for another update of the same guard, such as a weight from what Adam remembers
        /// of it, is computed from what is kept: that is the same where both are applied, and discarded where not. So the
        /// new numbers need no room of their own beside the old ones.
        /// </summary>
        private static Graph Gated(Graph graph, bool[] donate)
        {
            var updates = graph.Updates.ToArray();
            var order = graph.Steps.Index().ToDictionary(s => s.Item, s => s.Index);
            var kept = new Dictionary<int, Dictionary<Tensor, Tensor>>(); // by guard
            foreach (int i in Enumerable.Range(0, updates.Length).Where(i => donate[i] && updates[i].Guard >= 0)
                         .OrderBy(i => order.GetValueOrDefault(updates[i].Value, -1)))
            {
                var update = updates[i];
                if (!kept.TryGetValue(update.Guard, out var done))
                    kept[update.Guard] = done = [];
                var value = done.Count == 0 || done.ContainsKey(update.Value) ? update.Value : Graph.Replace(done, update.Value)[0];
                var guard = graph.Outputs[update.Guard];
                // 0 times a number is 0, or NaN where it is not finite.
                updates[i] = update with { Value = Tensor.Where(Tensor.Equal(guard * 0f, 0f), value, graph.Weights[update.Weight]) };
                done.TryAdd(update.Value, updates[i].Value);
            }
            return new(graph.Inputs, graph.Outputs, graph.Weights, updates) { Summed = graph.Summed };
        }

        private PjrtHeld Target(Held held, int update) => (PjrtHeld)held[_program.Weights[_updates[update].Update.Weight]]!;

        /// <summary>New numbers of a weight, all of them or its parts, which its held value owns from here on.</summary>
        private void Take(Held held, int weight, ReadOnlySpan<nint> buffers)
        {
            var target = (PjrtHeld)held[_program.Weights[weight]]!;
            var layout = _stored[weight];
            var memory = _memory[weight];
            if (layout.IsWhole)
                target.Take(buffers, _devices, memory, memory);
            else
                target.TakeParts(buffers, _graph.Weights[weight].Sizes, _mesh, layout, _devices, memory, memory);
        }

        /// <summary>
        /// After a run that failed: empties what was written in place, and gives up the weights that it had started to
        /// write over. Whether any of those were lost.
        /// </summary>
        public bool Lose(Held held)
        {
            bool lost = false;
            for (int u = 0; u < _updates.Length; u++)
            {
                if (_updates[u].InPlace)
                    Target(held, u).Clear();
                if (_updates[u].Donated)
                    lost |= Target(held, u).LoseIfSpent();
            }
            return lost;
        }

        /// <summary>A device's part of an input, with 0 in its padding.</summary>
        private nint Send(float[] input, (int Length, (int Whole, int Part, int Length)[] Runs) given, int device)
        {
            var (length, runs) = given;
            // All of it, or a stretch of it, as of rows: nothing to put together.
            if (runs is [var one] && one.Part == 0 && one.Length == length)
                return _library.Send(input.AsSpan(one.Whole, length), [length], device);
            var part = ArrayPool<float>.Shared.Rent(length);
            try
            {
                part.AsSpan(0, length).Clear();
                foreach (var (whole, here, count) in runs)
                    input.AsSpan(whole, count).CopyTo(part.AsSpan(here));
                return _library.Send(part.AsSpan(0, length), [length], device);
            }
            finally
            {
                ArrayPool<float>.Shared.Return(part);
            }
        }

        /// <summary>What a device reads of a held weight: all of it, or its part, in the device's memory.</summary>
        /// <param name="made">What was made for this, which the caller frees, or 0.</param>
        private nint At(Held held, int weight, int replica, out nint made)
        {
            var value = (PjrtHeld)held[_program.Weights[weight]]!;
            int device = _devices[replica];
            nint kept = _stored[weight].IsWhole
                ? value.On(device, _memory[weight])
                : value.Part(replica, _graph.Weights[weight].Sizes, _mesh, _stored[weight], _devices, _memory[weight]);
            made = _memory[weight] == Memory.Device ? 0 : _library.Copy(kept, device, Memory.Device);
            return made != 0 ? made : kept;
        }

        /// <summary>Places for what <see cref="Prepare"/> makes: one for each update and device.</summary>
        public nint[] Room()
        {
            var room = ArrayPool<nint>.Shared.Rent(_updates.Length * _devices.Length);
            Array.Clear(room);
            return room;
        }

        public void Discard(nint[] ready)
        {
            foreach (nint buffer in ready.AsSpan(0, _updates.Length * _devices.Length))
                if (buffer != 0)
                    _library.Destroy(buffer);
            ArrayPool<nint>.Shared.Return(ready);
        }

        /// <summary>
        /// Makes what the held values will hold, and changes none of them: the new numbers of each update, on their devices
        /// and in the memory that they are kept in. An update that is not applied keeps its places 0.
        /// </summary>
        public unsafe void Prepare(Held held, float[][] outputs, nint[] results, nint[] ready)
        {
            int count = _devices.Length;
            for (int u = 0; u < _updates.Length; u++)
            {
                var (update, value, rows, _, donated, part, writer) = _updates[u];
                // What was written over holds the old numbers where the update is not applied, and always goes back.
                if (!donated && update.Guard >= 0 && !float.IsFinite(Guard(update.Guard, outputs, results)))
                    continue;
                var made = ready.AsSpan(u * count, count);
                var there = _aside[value] ? Memory.Host : Memory.Device;
                if (writer is null)
                {
                    // The results become what is held.
                    for (int d = 0; d < count; d++)
                    {
                        made[d] = results[d * _places + value];
                        results[d * _places + value] = 0;
                    }
                }
                else
                {
                    WriteRows(held, update.Weight, part, writer, update.Rows!.Length, results, rows, value, made);
                    there = Memory.Device;
                }
                if (there != _memory[update.Weight])
                    for (int d = 0; d < count; d++)
                    {
                        nint moved = _library.Copy(made[d], _devices[d], _memory[update.Weight]);
                        _library.Destroy(made[d]);
                        made[d] = moved;
                    }
            }
        }

        /// <summary>
        /// The table with the rows in it, in an array of its own: what holds it now is not written over, so that nothing is
        /// lost if this or anything after it fails. Instead, the array that held it before the last write of rows is brought
        /// up to date and written into, which costs as many rows as were written and not as many as the table has. There is
        /// none the first time, so the table is copied then.
        /// </summary>
        private unsafe void WriteRows(
            Held held, int weight, int[] part, PjrtExecutable writer, int writes, nint[] results, int rows, int value,
            Span<nint> made)
        {
            int count = _devices.Length;
            var target = (PjrtHeld)held[_program.Weights[weight]]!;
            nint* arguments = stackalloc nint[3 * count];
            nint* from = stackalloc nint[count]; // what is written into, and given up to the writer
            var start = new Span<nint>(from, count);
            start.Clear();
            PjrtHeld.Behind? behind = null;
            try
            {
                for (int d = 0; d < count; d++)
                {
                    // Of a value that is kept in the computer's memory, a copy for this, which may be written into.
                    nint kept = At(held, weight, d, out from[d]);
                    arguments[3 * d] = kept;
                }
                if (from[0] == 0)
                {
                    behind = target.TakeBehind(_graph.Weights[weight].Sizes, _mesh, _stored[weight], _devices);
                    if (behind is null)
                        for (int d = 0; d < count; d++)
                            from[d] = _library.Copy(arguments[3 * d], _devices[d], Memory.Device);
                    else
                    {
                        // The last write was of this step, and of as many rows, as a rule.
                        var earlier = behind.Rows == writes ? writer : _engine.RowWriter(part, behind.Rows, _devices, _repeatable);
                        for (int d = 0; d < count; d++)
                        {
                            arguments[3 * d] = behind.Tables[d];
                            arguments[3 * d + 1] = behind.Lines[d];
                            arguments[3 * d + 2] = behind.Values[d];
                        }
                        _library.Execute(earlier, count, arguments, 3, from, 1);
                    }
                }
                for (int d = 0; d < count; d++)
                {
                    arguments[3 * d] = from[d];
                    arguments[3 * d + 1] = results[d * _places + rows];
                    arguments[3 * d + 2] = results[d * _places + value];
                }
                _engine.Before?.Invoke("rows");
                fixed (nint* into = made)
                    _library.Execute(writer, count, arguments, 3, into, 1);
            }
            finally
            {
                foreach (nint buffer in start)
                    if (buffer != 0)
                        _library.Destroy(buffer);
                if (behind is not null)
                    target.Drop(behind);
            }
        }

        /// <summary>
        /// All has succeeded, so the held values change. Nothing here asks a device for memory or runs a program.
        /// </summary>
        public void Commit(Held held, nint[] results, nint[] ready)
        {
            int count = _devices.Length;
            Span<nint> lines = stackalloc nint[count], numbers = stackalloc nint[count];
            for (int u = 0; u < _updates.Length; u++)
            {
                var (update, value, rows, _, _, _, writer) = _updates[u];
                var made = ready.AsSpan(u * count, count);
                if (made[0] == 0)
                    continue;
                var target = (PjrtHeld)held[_program.Weights[update.Weight]]!;
                var layout = _stored[update.Weight];
                var sizes = _graph.Weights[update.Weight].Sizes;
                var memory = _memory[update.Weight];
                if (writer is not null && memory == Memory.Device)
                {
                    // What was held is kept, with these rows that it lacks, to be written into the next time.
                    for (int d = 0; d < count; d++)
                    {
                        (lines[d], numbers[d]) = (results[d * _places + rows], results[d * _places + value]);
                        (results[d * _places + rows], results[d * _places + value]) = (0, 0);
                    }
                    target.TakeRows(made, sizes, _mesh, layout, _devices, lines, numbers, update.Rows!.Length);
                }
                else
                    Take(held, update.Weight, made);
                made.Clear();
            }
        }

        private float Guard(int output, float[][] outputs, nint[] results)
        {
            if (_program.Gives[output] is >= 0 and var given)
                return outputs[given][0];
            float number = 0;
            _library.Read(results[output], new Span<float>(ref number));
            return number;
        }
    }
}

/// <summary>
/// A float value on the devices, with one axis, so that programs of any shape can share it. Each device has all of it, or
/// its part of a layout. A program that needs it in another way gets it so: the numbers are put together here first. It
/// is kept in the devices' memory, or in the computer's, as the last program that changed or read it said.
/// </summary>
internal sealed class PjrtHeld(PjrtLibrary library, int length) : IHeldValue
{
    /// <summary>How parts are cut: of a value of these sizes, spread like this over these devices.</summary>
    public sealed record Spread(int[] Sizes, Mesh Mesh, Layout Layout, int[] Devices)
    {
        public int PartLength => Tensor.Count(Layout.Sizes(Sizes));

        public bool Is(int[] sizes, Mesh mesh, Layout layout, int[] devices)
            => Sizes.AsSpan().SequenceEqual(sizes) && Mesh.Equals(mesh) && Layout.Equals(layout)
               && Devices.AsSpan().SequenceEqual(devices);
    }

    /// <summary>What is said of weights that are lost.</summary>
    public const string Lost =
        "The run that failed had started to write over the weights, states and what optimizers remember, so these are " +
        "lost. Load them again from a file, such as with TrainingState.Load or Module.Load, or start a new network and " +
        "optimizer. A step made with keepOnFailure: true keeps them when a run fails, and needs more memory.";

    private readonly object _reading = new();
    private int _runs; // how many are reading what is here
    private int _giver; // the thread of the run that a program writes over these buffers for, or 0
    private bool _spent; // a program has been started that takes them
    private bool _lost;
    private readonly nint[] _buffers = new nint[library.Devices]; // all of it: 0 where it is not, or not as it is now
    private readonly nint[] _parts = new nint[library.Devices];
    private Spread? _spread; // how the parts are cut; null if there are none
    private Memory _memory;  // where the buffers are
    private float[]? _read;  // what it holds, if that is known here
    private float[]? _spare; // an array that nobody keeps, to read into again
    private StoredWeight? _stored; // of _read
    private bool _written;
    private bool _zero;      // it holds zeros, which no buffer or array need say until one is asked for
    private readonly List<nint> _retired = []; // let go of while another run may still be starting with them
    private Behind? _behind; // what held the numbers before the last write of rows

    /// <summary>
    /// The arrays that held the numbers before rows were written into them, one for each device of the mesh, and those rows,
    /// which they lack. So the next write of rows can write into these, and leaves what is held untouched.
    /// </summary>
    /// <param name="Of">How the value is spread over the devices.</param>
    /// <param name="Rows">How many rows the last write had.</param>
    public sealed class Behind(int devices)
    {
        public Spread? Of;
        public readonly nint[] Tables = new nint[devices], Lines = new nint[devices], Values = new nint[devices];
        public int Rows;
    }

    private Behind? _shell; // of one that is done with, to be filled again, so that a run makes no new objects

    /// <summary>Gives away what lags behind, if it is spread like this. The caller drops it.</summary>
    public Behind? TakeBehind(int[] sizes, Mesh mesh, Layout layout, int[] devices)
    {
        lock (_reading)
        {
            if (_behind is not { } behind || !behind.Of!.Is(sizes, mesh, layout, devices))
                return null;
            _behind = null;
            return behind;
        }
    }

    /// <summary>Lets go of arrays that lag behind, or of the rows of one whose table a program has taken.</summary>
    public void Drop(Behind behind)
    {
        lock (_reading)
        {
            // A table that a program wrote into is gone with it; its handle is destroyed all the same.
            int tables = 0;
            for (int d = 0; d < behind.Tables.Length; d++)
            {
                if (behind.Tables[d] != 0)
                {
                    Retire(behind.Tables[d]);
                    tables++;
                }
                library.Destroy(behind.Lines[d]);
                library.Destroy(behind.Values[d]);
                (behind.Tables[d], behind.Lines[d], behind.Values[d]) = (0, 0, 0);
            }
            GC.RemoveMemoryPressure((long)behind.Of!.PartLength * sizeof(float) * tables);
            _shell = behind;
        }
    }

    /// <summary>
    /// New numbers that differ from the old ones in some rows, in the devices' memory. The old arrays stay, as
    /// <see cref="Behind"/> says, with the rows, which are one buffer on each device and its own from here on.
    /// </summary>
    public void TakeRows(
        ReadOnlySpan<nint> buffers, int[] sizes, Mesh mesh, Layout layout, int[] devices, ReadOnlySpan<nint> lines,
        ReadOnlySpan<nint> values, int rows)
    {
        lock (_reading)
        {
            var where = layout.IsWhole ? _buffers : _parts;
            var behind = _shell is { } shell && shell.Tables.Length == devices.Length ? shell : new(devices.Length);
            _shell = null;
            bool all = true;
            for (int d = 0; d < devices.Length; d++)
            {
                (behind.Tables[d], where[devices[d]]) = (where[devices[d]], 0);
                all &= behind.Tables[d] != 0;
            }
            if (layout.IsWhole)
                Take(buffers, devices, Memory.Device);
            else
                TakeParts(buffers, sizes, mesh, layout, devices, Memory.Device);
            if (behind.Of?.Is(sizes, mesh, layout, devices) != true)
                behind.Of = new(sizes, mesh, layout, devices);
            behind.Rows = rows;
            lines.CopyTo(behind.Lines);
            values.CopyTo(behind.Values);
            // While another run may be reading the old ones, they are not to be written into.
            if (_runs > 1 || !all)
                Drop(behind);
            else
                _behind = behind;
        }
    }

    public ElementType Type => ElementType.Float32;
    public int Length => length;

    /// <summary>From here on to <see cref="Leave"/>, a run may read what this holds.</summary>
    public void Enter()
    {
        lock (_reading)
        {
            while (_giver != 0)
                Monitor.Wait(_reading);
            _runs++;
        }
    }

    public void Leave()
    {
        lock (_reading)
            if (--_runs == 0)
            {
                Retired();
                if (_giver != 0)
                {
                    _giver = 0;
                    Monitor.PulseAll(_reading);
                }
            }
    }

    /// <summary>
    /// For a run that has entered, and whose program writes over these buffers: whether no other run reads them. If so,
    /// none does until it has left.
    /// </summary>
    public bool Give()
    {
        lock (_reading)
        {
            if (_runs > 1)
                return false;
            _giver = Environment.CurrentManagedThreadId;
            return true;
        }
    }

    /// <summary>A program that takes the buffers is being started: they count again once new numbers are given.</summary>
    public void Spend()
    {
        lock (_reading)
            _spent = true;
    }

    /// <summary>Gives up the numbers if a program has been started that takes them, and none were given back.</summary>
    public bool LoseIfSpent()
    {
        lock (_reading)
        {
            if (!_spent)
                return false;
            Forget();
            _lost = true;
            return true;
        }
    }

    private void Retired()
    {
        foreach (nint buffer in _retired)
            library.Destroy(buffer);
        _retired.Clear();
    }

    // Several may run at once, and one of them may have been handed this buffer and not have started yet.
    private void Retire(nint buffer)
    {
        if (_runs > 1)
            _retired.Add(buffer);
        else
            library.Destroy(buffer);
    }

    /// <summary>In which memory it is kept now.</summary>
    public Memory Memory => _memory;

    /// <summary>How many numbers the buffers of each device hold: all, a part, or both. For the tests.</summary>
    public int[] Kept
    {
        get
        {
            lock (_reading)
                return [.. _buffers.Select((b, d) => (b != 0 ? length : 0) + (_parts[d] != 0 ? _spread!.PartLength : 0))];
        }
    }

    /// <summary>All its numbers on a device, or in the computer's memory for it, which this goes on owning.</summary>
    public nint On(int device, Memory memory)
    {
        lock (_reading)
        {
            Written();
            Stay(memory);
            if (_buffers[device] == 0)
                Keep(_buffers, device, library.Send(Numbers(), [length], device, _memory), length);
            return _buffers[device];
        }
    }

    /// <summary>The part of a device of the mesh in a layout of this shape, which this goes on owning.</summary>
    /// <param name="replica">Which device of the mesh.</param>
    /// <param name="devices">The engine's number of each device of the mesh.</param>
    public nint Part(int replica, int[] sizes, Mesh mesh, Layout layout, int[] devices, Memory memory)
    {
        lock (_reading)
        {
            Written();
            Stay(memory);
            // A whole copy, such as of an earlier step on one device, does not stay beside the parts: a device may only
            // have room for its own. Not while a run may be reading it.
            if (!_zero && _runs <= 1 && Array.Exists(_buffers, b => b != 0))
            {
                _ = Numbers();
                Free(_buffers, length);
            }
            if (_spread is not null && !_spread.Is(sizes, mesh, layout, devices))
            {
                if (!_zero)
                    _ = Numbers(); // before the parts they may only be in are freed
                Free(_parts, _spread.PartLength);
                _spread = null;
            }
            _spread ??= new(sizes, mesh, layout, devices);
            int device = devices[replica];
            if (_parts[device] == 0)
            {
                // Of parts of a sum, the first device holds the numbers, and the others 0.
                int held = _spread.PartLength;
                if (!_zero && layout.First(mesh, replica, Holds.Partial))
                    Keep(_parts, device, library.Send(layout.Part(mesh, replica, sizes, Numbers()), [held], device, _memory), held);
                else
                {
                    // Such as a cache that was cleared: its whole is never made.
                    var zeros = ArrayPool<float>.Shared.Rent(held);
                    zeros.AsSpan(0, held).Clear();
                    Keep(_parts, device, library.Send(zeros.AsSpan(0, held), [held], device, _memory), held);
                    ArrayPool<float>.Shared.Return(zeros);
                }
            }
            return _parts[device];
        }
    }

    private void Written()
    {
        if (_lost)
            throw new InvalidOperationException(Lost);
        if (!_written)
            throw new InvalidOperationException("Nothing was written into this held value yet.");
    }

    // Moves what there is to this memory.
    private void Stay(Memory memory)
    {
        if (memory == _memory)
            return;
        DropBehind();
        foreach (var buffers in new[] { _buffers, _parts })
            for (int d = 0; d < buffers.Length; d++)
                if (buffers[d] != 0)
                {
                    nint moved = library.Copy(buffers[d], d, memory);
                    Retire(buffers[d]);
                    buffers[d] = moved;
                }
        _memory = memory;
    }

    /// <summary>New numbers, all of them, in the memory of these devices, one buffer each. It owns them from here on.</summary>
    /// <param name="there">The memory that the buffers are in already.</param>
    public void Take(ReadOnlySpan<nint> buffers, ReadOnlySpan<int> devices, Memory memory, Memory there = Memory.Device)
    {
        lock (_reading)
        {
            Forget();
            _memory = there;
            for (int d = 0; d < buffers.Length; d++)
                Keep(_buffers, devices[d], buffers[d], length);
            Stay(memory);
        }
    }

    /// <summary>New numbers in parts, one in the memory of each device of the mesh. It owns them from here on.</summary>
    public void TakeParts(
        ReadOnlySpan<nint> buffers, int[] sizes, Mesh mesh, Layout layout, int[] devices, Memory memory,
        Memory there = Memory.Device)
    {
        lock (_reading)
        {
            Forget();
            _memory = there;
            _spread = new(sizes, mesh, layout, devices);
            for (int d = 0; d < buffers.Length; d++)
                Keep(_parts, devices[d], buffers[d], _spread.PartLength);
            Stay(memory);
        }
    }

    private void Forget()
    {
        Release();
        (_read, _stored, _written, _zero, _spent, _lost) = (null, null, true, false, false, false);
    }

    // A held value is as large for as long as it lives, so .NET is told of each buffer once.
    private static void Keep(nint[] where, int device, nint buffer, int numbers)
    {
        where[device] = buffer;
        GC.AddMemoryPressure((long)numbers * sizeof(float));
    }

    private void Free(nint[] where, int numbers)
    {
        for (int d = 0; d < where.Length; d++)
        {
            if (where[d] == 0)
                continue;
            Retire(where[d]);
            where[d] = 0;
            GC.RemoveMemoryPressure((long)numbers * sizeof(float));
        }
    }

    private void DropBehind()
    {
        if (_behind is { } behind)
        {
            _behind = null;
            Drop(behind);
        }
    }

    private void Release()
    {
        DropBehind();
        Free(_buffers, length);
        if (_spread is not null)
            Free(_parts, _spread.PartLength);
        _spread = null;
    }

    ~PjrtHeld()
    {
        _runs = 0;
        Release();
        Retired();
    }

    public void Write(StoredWeight numbers)
    {
        var values = numbers.Floats();
        if (values.Length != length)
            throw new ArgumentException($"This holds {length} numbers, not {values.Length}.");
        lock (_reading)
        {
            // Nothing goes to a device until a program asks: all of it, or only a part, which may be all that fits.
            Forget();
            _read = values;
            // They are the caller's from here on, so they are not read into again.
            if (_spare == values)
                _spare = null;
        }
    }

    public StoredWeight Read(bool keep)
    {
        lock (_reading)
        {
            // Not while a program of another thread writes over them.
            while (_giver != 0 && _giver != Environment.CurrentManagedThreadId)
                Monitor.Wait(_reading);
            var numbers = Numbers();
            // Numbers that someone keeps are never written over.
            if (keep && numbers == _spare)
                _spare = null;
            return _stored ??= StoredWeight.Of(numbers);
        }
    }

    // Read from whichever device has all of them, as they are the same on all, or put together from the parts.
    private float[] Numbers()
    {
        if (_read is null)
        {
            Written();
            var into = _spare ??= new float[length];
            if (_zero)
            {
                into.AsSpan().Clear();
                return _read = into;
            }
            nint from = Array.Find(_buffers, b => b != 0);
            if (from != 0)
                library.Read<float>(from, into);
            else
            {
                var spread = _spread!;
                var part = new float[spread.PartLength];
                spread.Layout.Join(spread.Mesh, spread.Sizes, replica =>
                {
                    library.Read<float>(_parts[spread.Devices[replica]], part);
                    return part;
                }, into);
            }
            _read = into;
        }
        return _read;
    }

    public void Clear()
    {
        lock (_reading)
        {
            Forget();
            _zero = true;
        }
    }
}
