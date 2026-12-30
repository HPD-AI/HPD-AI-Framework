namespace HPD.ML.NeuralNetworks.Pjrt;

using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.ML.NeuralNetworks.Pjrt.Native;

/// <summary>
/// Runs a step with XLA: it is written as StableHLO, compiled once, and then run as often as asked. Held values and
/// frozen weights stay on the device. Random numbers are inputs, drawn by HPD ML, the same ones as for every engine.
/// With more than one device, XLA runs one program on all of them at once, the one <see cref="Planner"/> makes.
/// </summary>
/// <param name="plugin">The plugin file, or null to look for it at the first step.</param>
/// <param name="cache">Where compiled steps are kept, or null for what the environment says.</param>
internal sealed class PjrtEngine(string? plugin = null, ProgramCache? cache = null) : IEngine
{
    private readonly ProgramCache _cache = cache ?? ProgramCache.FromEnvironment();

    // Frozen weights on the device, so that the programs for several shapes of a network share them.
    private readonly ConditionalWeakTable<StoredWeight, Frozen?[]> _frozen = [];
    private readonly ConcurrentDictionary<(string Table, int Rows, int Devices), Lazy<PjrtExecutable>> _writers = new();
    private PjrtLibrary? _library;

    private PjrtLibrary Library => _library ??= PjrtLibrary.Load(plugin);

    public int Devices => Library.Devices;

    public ICompiled Compile(Graph graph, Together together = default) => new Compiled(this, graph, together);

    public IHeldValue Hold(ElementType type, int length)
        => type == ElementType.Float32
            ? new PjrtHeld(Library, length)
            : throw new NotSupportedException($"The PJRT engine does not hold {type} numbers yet.");

    /// <summary>How many programs were made ready, whether compiled or loaded: for the tests.</summary>
    internal int Programs;

    private PjrtExecutable Executable(string module, int devices)
    {
        Interlocked.Increment(ref Programs);
        var library = Library;
        var version = typeof(PjrtEngine).Assembly.GetName().Version;
        return _cache.Get(
            ProgramCache.Key($"{version}\n{library.Identity}", PjrtLibrary.CompileOptions(devices), module),
            bytes => library.Deserialize(bytes), () => library.Compile(module, devices), library.Serialize);
    }

    private PjrtExecutable RowWriter(int[] table, int rows, int devices)
        => _writers.GetOrAdd(
            (string.Join('x', table), rows, devices),
            _ => new(() => Executable(StableHlo.WriteRows(table, rows, devices).Text, devices))).Value;

    /// <summary>A frozen weight on the device: its numbers, and for a ternary one, its scale.</summary>
    private sealed record Frozen(PjrtBuffer Numbers, PjrtBuffer? Scale);

    private Frozen Upload(Tensor weight, StoredWeight stored, int device)
    {
        var onDevices = _frozen.GetValue(stored, _ => new Frozen?[Library.Devices]);
        lock (onDevices)
            return onDevices[device] ??= Send();

        Frozen Send()
        {
            if (stored.Format == ElementType.Float32)
                return new(Library.Buffer(stored.Floats(), [weight.Length], device), null);
            if (SmallWeights.Is(stored.Format))
                return new(Library.Buffer(SmallWeights.Expand(weight, stored), [weight.Length], device), null);
            if (stored.Format != ElementType.Ternary)
                throw new NotSupportedException($"The PJRT engine does not take {stored.Format} weights yet.");
            var numbers = new float[weight.Length];
            for (int i = 0; i < numbers.Length; i++)
                numbers[i] = Ternary.At(stored.Values.Span, i);
            return new(Library.Buffer(numbers, [weight.Length], device), Library.Buffer(stored.Scales.Span, [1], device));
        }
    }

    // The program says the same for frozen and held weights, so it does not depend on which are frozen, save for the
    // memory that writes in place take.
    private sealed class Compiled(PjrtEngine engine, Graph graph, Together together) : ICompiled
    {
        public Graph Graph => graph;

        public IPrepared Prepare(Weights frozen) => new Program(engine, graph, together, frozen);
    }

    /// <summary>
    /// The arguments of the program are the graph inputs, then the weights in their order, then the scales of ternary
    /// ones. Its results are the outputs, then for each update its numbers and, for one by rows, the row numbers, and
    /// last the flag of the checks.
    /// </summary>
    private sealed class Program : IPrepared
    {
        private readonly PjrtEngine _engine;
        private readonly PjrtLibrary _library;
        private readonly PjrtExecutable _executable;
        private readonly IReadOnlyList<string> _checks;
        private readonly Frozen?[]?[] _weights; // the frozen ones, on each device
        private readonly int _devices;
        private readonly bool[] _split; // the inputs that each device gets its share of
        private readonly (Update Update, int Value, int Rows, bool InPlace, PjrtExecutable? Writer)[] _updates; // and their results
        private readonly int _arguments, _results;
        private readonly Held _noHeld = new(0);

        public Program(PjrtEngine engine, Graph graph, Together together, Weights frozen)
        {
            (_engine, _library, Graph) = (engine, engine.Library, graph);
            _devices = Math.Max(together.Devices, 1);
            // What each device runs. It has the weights of the whole step, and may have smaller inputs.
            var (each, split) = _devices > 1
                ? Planner.Plan(graph, _devices, together.Rows)
                : (graph, new bool[graph.Inputs.Length]);
            _split = split;
            _weights = new Frozen?[graph.Weights.Length][];
            for (int i = 0; i < _weights.Length; i++)
                if (frozen.TryGet(graph.Weights[i], out var stored))
                    _weights[i] = [.. Enumerable.Range(0, _devices).Select(d => engine.Upload(graph.Weights[i], stored, d))];
                else if (graph.Weights[i].Type != ElementType.Float32)
                    throw new NotSupportedException($"The PJRT engine takes {graph.Weights[i].Type} weights only frozen.");

            var scales = new Dictionary<Tensor, Tensor>();
            var parameters = new List<StableHlo.Parameter>();
            parameters.AddRange(each.Inputs.Select(x => new StableHlo.Parameter(x)));
            parameters.AddRange(graph.Weights.Select(w => new StableHlo.Parameter(w)));
            foreach (var weight in graph.Weights.Where(w => w.Type == ElementType.Ternary))
                parameters.Add(new(scales[weight] = new Tensor(Op.Input, [])));

            var results = new List<(Tensor, bool)>(each.Outputs.Select(o => (o, false)));
            var rows = new List<(Tensor, int)>();
            var updates = new List<(Update, int, int, bool, PjrtExecutable?)>();
            foreach (var update in each.Updates)
            {
                var weight = graph.Weights[update.Weight];
                if (_weights[update.Weight] is not null)
                    throw new ArgumentException("A frozen weight cannot be updated. Prepare without it, and give it as a held value.");
                int value = results.Count, at = -1;
                results.Add((update.Value, true));
                // A write in place may take the memory of what was there. A write by rows may not: that happens after
                // everything else has succeeded, in a program of its own.
                bool inPlace = update.InPlace && update.Rows is null;
                PjrtExecutable? writer = null;
                if (update.Rows is { } numbers)
                {
                    at = results.Count;
                    results.Add((numbers, true));
                    rows.Add((numbers, weight.Sizes[0]));
                    writer = engine.RowWriter(weight.Sizes, numbers.Length, _devices);
                }
                else if (inPlace)
                    parameters[graph.Inputs.Length + update.Weight] = new(weight, Alias: value);
                updates.Add((update, value, at, inPlace, writer));
            }
            _updates = [.. updates];

            var module = StableHlo.Write(parameters, results, each.Steps, rows, scales, _devices);
            _checks = module.Checks;
            _arguments = parameters.Count;
            _results = results.Count + (_checks.Count > 0 ? 1 : 0);
            _executable = engine.Executable(module.Text, _devices);
            Kernels = [.. graph.Steps.Where(s => s.Inputs.Length > 0).Select(s => (s, "xla"))];
        }

        public Graph Graph { get; }

        public IReadOnlyList<(Tensor Node, string Kernel)> Kernels { get; }

        public void Dispose() => _executable.Dispose();

        public Held Hold() => Graph.Weights.Length == 0 ? _noHeld : new(Graph.Weights.Length);

        public unsafe void Run(IReadOnlyList<float[]> inputs, Held held, float[][] outputs)
        {
            // All is checked before anything is written.
            for (int i = 0; i < Graph.Inputs.Length; i++)
                if (inputs[i].Length != Graph.Inputs[i].Length)
                    throw new ArgumentException($"Input {i} is {Graph.Inputs[i]}, but got {inputs[i].Length} numbers.");
            for (int i = 0; i < Graph.Outputs.Length; i++)
                if (outputs[i].Length != Graph.Outputs[i].Length)
                    throw new ArgumentException($"Output {i} is {Graph.Outputs[i]}, but its array has {outputs[i].Length} numbers.");
            for (int i = 0; i < _weights.Length; i++)
                if (_weights[i] is null && (held[i] is not PjrtHeld value || value.Length != Graph.Weights[i].Length))
                    throw new ArgumentException($"The held value {i} must be {Graph.Weights[i]}, held by this engine.");

            // Lists from the pool, so that a run leaves as little behind as it can. What is past their length is not ours.
            // Both hold those of one device after those of the one before.
            int taken = _devices * _arguments, made = _devices * _results;
            var arguments = ArrayPool<nint>.Shared.Rent(taken);
            var results = ArrayPool<nint>.Shared.Rent(made);
            Array.Clear(arguments);
            Array.Clear(results);
            bool ran = false, done = false;
            try
            {
                for (int d = 0; d < _devices; d++)
                {
                    int next = d * _arguments;
                    for (int i = 0; i < Graph.Inputs.Length; i++)
                    {
                        int length = _split[i] ? inputs[i].Length / _devices : inputs[i].Length;
                        arguments[next++] = _library.Send(inputs[i].AsSpan(_split[i] ? d * length : 0, length), [length], d);
                    }
                    for (int i = 0; i < _weights.Length; i++)
                        arguments[next++] = _weights[i]?[d]!.Numbers.DangerousGetHandle() ?? ((PjrtHeld)held[i]!).On(d);
                    for (int i = 0; i < _weights.Length; i++)
                        if (Graph.Weights[i].Type == ElementType.Ternary)
                            arguments[next++] = _weights[i]![d]!.Scale!.DangerousGetHandle();
                }

                ran = true;
                fixed (nint* a = arguments, r = results)
                    _library.Execute(_executable, _devices, a, _arguments, r, _results);

                // Every device gives the same, so the first is read.
                if (_checks.Count > 0)
                {
                    int code = 0;
                    _library.Read(results[_results - 1], new Span<int>(ref code));
                    if (code > 0)
                        throw new ArgumentOutOfRangeException(null, _checks[code - 1]);
                }
                for (int i = 0; i < Graph.Outputs.Length; i++)
                    _library.Read<float>(results[i], outputs[i]);
                Commit(held, outputs, results);
                done = true;
            }
            finally
            {
                // What was written in place is lost.
                if (ran && !done)
                    foreach (var (update, _, _, inPlace, _) in _updates)
                        if (inPlace)
                            ((PjrtHeld)held[update.Weight]!).Clear();
                // Only the buffers of the inputs were made for this run.
                for (int d = 0; d < _devices; d++)
                    for (int i = 0; i < Graph.Inputs.Length; i++)
                        if (arguments[d * _arguments + i] != 0)
                            _library.Destroy(arguments[d * _arguments + i]);
                for (int i = 0; i < made; i++)
                    if (results[i] != 0)
                        _library.Destroy(results[i]);
                ArrayPool<nint>.Shared.Return(arguments);
                ArrayPool<nint>.Shared.Return(results);
                GC.KeepAlive(held);
                GC.KeepAlive(this);
            }
        }

        /// <summary>All has succeeded, so the held values change.</summary>
        private unsafe void Commit(Held held, float[][] outputs, nint[] results)
        {
            nint* arguments = stackalloc nint[3 * _devices];
            nint* written = stackalloc nint[_devices];
            var taken = new Span<nint>(written, _devices);
            foreach (var (update, value, rows, _, writer) in _updates)
            {
                if (update.Guard >= 0 && !float.IsFinite(outputs[update.Guard][0]))
                    continue;
                var target = (PjrtHeld)held[update.Weight]!;
                if (writer is null)
                {
                    // The results become what is held, without leaving the devices.
                    for (int d = 0; d < _devices; d++)
                    {
                        written[d] = results[d * _results + value];
                        results[d * _results + value] = 0;
                    }
                    target.Take(taken);
                    continue;
                }
                for (int d = 0; d < _devices; d++)
                {
                    arguments[3 * d] = target.On(d);
                    arguments[3 * d + 1] = results[d * _results + rows];
                    arguments[3 * d + 2] = results[d * _results + value];
                }
                taken.Clear();
                try
                {
                    _library.Execute(writer, _devices, arguments, 3, written, 1);
                }
                catch
                {
                    foreach (nint buffer in taken)
                        if (buffer != 0)
                            _library.Destroy(buffer);
                    target.Clear();
                    throw;
                }
                target.Take(taken);
            }
        }
    }
}

/// <summary>
/// A float value on the devices, with one axis, so that programs of any shape can share it. A device that a program did
/// not run on gets the numbers when one that needs them does.
/// </summary>
internal sealed class PjrtHeld(PjrtLibrary library, int length) : IHeldValue
{
    private readonly Lock _reading = new();
    private readonly nint[] _buffers = new nint[library.Devices]; // 0 where it is not, or not as it is now
    private float[]? _read;  // what it holds, if that is known here
    private float[]? _spare; // an array that nobody keeps, to read into again
    private StoredWeight? _stored; // of _read
    private bool _written;

    public ElementType Type => ElementType.Float32;
    public int Length => length;

    /// <summary>Its numbers on a device, which this goes on owning.</summary>
    public nint On(int device)
    {
        lock (_reading)
        {
            if (!_written)
                throw new InvalidOperationException("Nothing was written into this held value yet.");
            if (_buffers[device] == 0)
                Keep(device, library.Send(Numbers(), [length], device));
            return _buffers[device];
        }
    }

    /// <summary>New numbers, which are on the first devices already, one buffer each. It owns them from here on.</summary>
    public void Take(ReadOnlySpan<nint> buffers)
    {
        lock (_reading)
        {
            Free();
            for (int d = 0; d < buffers.Length; d++)
                Keep(d, buffers[d]);
            (_read, _stored, _written) = (null, null, true);
        }
    }

    // A held value is as large for as long as it lives, so .NET is told of each buffer once.
    private void Keep(int device, nint buffer)
    {
        _buffers[device] = buffer;
        GC.AddMemoryPressure((long)length * sizeof(float));
    }

    private void Free()
    {
        for (int d = 0; d < _buffers.Length; d++)
        {
            if (_buffers[d] == 0)
                continue;
            library.Destroy(_buffers[d]);
            _buffers[d] = 0;
            GC.RemoveMemoryPressure((long)length * sizeof(float));
        }
    }

    ~PjrtHeld() => Free();

    public void Write(StoredWeight numbers)
    {
        var values = numbers.Floats();
        if (values.Length != length)
            throw new ArgumentException($"This holds {length} numbers, not {values.Length}.");
        nint buffer = library.Send(values, [length]);
        Take([buffer]);
        _read = values;
        // They are the caller's from here on, so they are not read into again.
        if (_spare == values)
            _spare = null;
    }

    public StoredWeight Read(bool keep)
    {
        lock (_reading)
        {
            var numbers = Numbers();
            // Numbers that someone keeps are never written over.
            if (keep && numbers == _spare)
                _spare = null;
            return _stored ??= StoredWeight.Of(numbers);
        }
    }

    // Read from whichever device has them: they are the same on all.
    private float[] Numbers()
    {
        if (_read is null)
        {
            nint from = Array.Find(_buffers, b => b != 0);
            if (from == 0)
                throw new InvalidOperationException("Nothing was written into this held value yet.");
            var into = _spare ??= new float[length];
            library.Read<float>(from, into);
            _read = into;
        }
        return _read;
    }

    public void Clear()
    {
        var zeros = ArrayPool<float>.Shared.Rent(length);
        try
        {
            zeros.AsSpan(0, length).Clear();
            Take([library.Send(zeros.AsSpan(0, length), [length])]);
        }
        finally
        {
            ArrayPool<float>.Shared.Return(zeros);
        }
    }
}
