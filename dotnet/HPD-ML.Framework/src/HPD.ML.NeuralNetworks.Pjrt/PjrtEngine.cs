namespace HPD.ML.NeuralNetworks.Pjrt;

using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.ML.NeuralNetworks.Pjrt.Native;

/// <summary>
/// Runs a step with XLA: it is written as StableHLO, compiled once, and then run as often as asked. Held values and
/// frozen weights stay on the device. Random numbers are inputs, drawn by HPD ML, the same ones as for every engine.
/// With more than one device, XLA runs one program on all of them at once, the one <see cref="Planner"/> makes, on a <see cref="Mesh"/> of them.
/// </summary>
/// <param name="plugin">The plugin file, or null to look for it at the first step.</param>
/// <param name="cache">Where compiled steps are kept, or null for what the environment says.</param>
internal sealed class PjrtEngine(string? plugin = null, ProgramCache? cache = null) : IEngine
{
    private readonly ProgramCache _cache = cache ?? ProgramCache.FromEnvironment();

    // Frozen weights on the device, so that the programs for several shapes of a network share them. A weight that is
    // split is there in parts, which are those of one mesh and layout.
    private readonly ConditionalWeakTable<StoredWeight, ConcurrentDictionary<(Mesh? Mesh, Layout? Layout, int Device), Lazy<Frozen>>>
        _frozen = [];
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

    private Frozen Upload(Tensor weight, StoredWeight stored, Mesh mesh, Layout layout, int device)
    {
        var onDevices = _frozen.GetValue(stored, _ => new());
        var key = layout.IsWhole ? (null, null, device) : ((Mesh?)mesh, (Layout?)layout, device);
        return onDevices.GetOrAdd(key, _ => new(Send)).Value;

        Frozen Send()
        {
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
                numbers = layout.Part(mesh, device, weight.Sizes, numbers);
            return new(Library.Buffer(numbers, [numbers.Length], device), scale);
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
        private readonly Frozen[]?[] _weights; // the frozen ones, on each device
        private readonly int _devices;
        private readonly Mesh _mesh;
        // Of each input, on each device: how many numbers it gets, and which stretches of the input they are.
        private readonly (int Length, (int Whole, int Part, int Length)[] Runs)[][] _given;
        private readonly Layout[] _stored; // of each weight, what a device holds
        private readonly (Update Update, int Value, int Rows, bool InPlace, PjrtExecutable? Writer)[] _updates; // and their results
        private readonly int _arguments, _results;
        private readonly Held _noHeld = new(0);

        public Program(PjrtEngine engine, Graph graph, Together together, Weights frozen)
        {
            (_engine, _library, Graph) = (engine, engine.Library, graph);
            _mesh = together.Mesh ?? new Mesh(1);
            _devices = _mesh.Devices;
            // What each device runs. It has the weights of the whole step, or parts of them, and may have smaller inputs.
            Graph each;
            (each, var spread, _stored) = _devices > 1
                ? Planner.Plan(graph, _mesh, together.Inputs, together.Weights)
                : (graph, [.. graph.Inputs.Select(_ => Layout.Whole(_mesh))], [.. graph.Weights.Select(_ => Layout.Whole(_mesh))]);
            _given =
            [
                .. spread.Select((layout, i) => Enumerable.Range(0, _devices).Select(
                    d => (each.Inputs[i].Length, layout.Runs(_mesh, d, graph.Inputs[i].Sizes).ToArray())).ToArray())
            ];
            _weights = new Frozen[]?[graph.Weights.Length];
            for (int i = 0; i < _weights.Length; i++)
                if (frozen.TryGet(graph.Weights[i], out var stored))
                    _weights[i] = [.. Enumerable.Range(0, _devices).Select(d => engine.Upload(graph.Weights[i], stored, _mesh, _stored[i], d))];
                else if (graph.Weights[i].Type != ElementType.Float32)
                    throw new NotSupportedException($"The PJRT engine takes {graph.Weights[i].Type} weights only frozen.");

            var scales = new Dictionary<Tensor, Tensor>();
            var parameters = new List<StableHlo.Parameter>();
            parameters.AddRange(each.Inputs.Select(x => new StableHlo.Parameter(x)));
            parameters.AddRange(each.Weights.Select(w => new StableHlo.Parameter(w)));
            foreach (var weight in each.Weights.Where(w => w.Type == ElementType.Ternary))
                parameters.Add(new(scales[weight] = new Tensor(Op.Input, [])));

            var results = new List<(Tensor, bool)>(each.Outputs.Select(o => (o, false)));
            var rows = new List<(Tensor, int)>();
            var updates = new List<(Update, int, int, bool, PjrtExecutable?)>();
            foreach (var update in each.Updates)
            {
                var weight = each.Weights[update.Weight];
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
                    // The number of lines of the whole table, of which this is the part along the other axis.
                    rows.Add((numbers, graph.Weights[update.Weight].Sizes[0]));
                    writer = engine.RowWriter(weight.Sizes, numbers.Length, _devices);
                }
                else if (inPlace)
                    parameters[graph.Inputs.Length + update.Weight] = new(weight, Alias: value);
                updates.Add((update, value, at, inPlace, writer));
            }
            _updates = [.. updates];

            var module = StableHlo.Write(parameters, results, each.Steps, rows, scales, _mesh);
            _checks = module.Checks;
            _arguments = parameters.Count;
            _results = results.Count + (_checks.Count > 0 ? 1 : 0);
            foreach (var operation in module.Calls)
                engine.Library.TakeUserOperation(operation);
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
                        arguments[next++] = Send(inputs[i], _given[i][d], d);
                    for (int i = 0; i < _weights.Length; i++)
                        arguments[next++] = _weights[i]?[d].Numbers.DangerousGetHandle() ?? At(held, i, d);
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

        /// <summary>What a device reads of a held weight: all of it, or its part.</summary>
        private nint At(Held held, int weight, int device)
        {
            var value = (PjrtHeld)held[weight]!;
            return _stored[weight].IsWhole ? value.On(device) : value.Part(device, Graph.Weights[weight].Sizes, _mesh, _stored[weight]);
        }

        private void Taken(Held held, int weight, ReadOnlySpan<nint> buffers)
        {
            var value = (PjrtHeld)held[weight]!;
            if (_stored[weight].IsWhole)
                value.Take(buffers);
            else
                value.TakeParts(buffers, Graph.Weights[weight].Sizes, _mesh, _stored[weight]);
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
                    Taken(held, update.Weight, taken);
                    continue;
                }
                for (int d = 0; d < _devices; d++)
                {
                    arguments[3 * d] = At(held, update.Weight, d);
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
                Taken(held, update.Weight, taken);
            }
        }
    }
}

/// <summary>
/// A float value on the devices, with one axis, so that programs of any shape can share it. Each device has all of it, or
/// its part of a layout. A program that needs it in another way gets it so: the numbers are put together here first.
/// </summary>
internal sealed class PjrtHeld(PjrtLibrary library, int length) : IHeldValue
{
    /// <summary>How parts are cut: of a value of these sizes, spread like this over these devices.</summary>
    private sealed record Spread(int[] Sizes, Mesh Mesh, Layout Layout)
    {
        public int PartLength => Tensor.Count(Layout.Sizes(Sizes));

        public bool Is(int[] sizes, Mesh mesh, Layout layout)
            => Sizes.AsSpan().SequenceEqual(sizes) && Mesh.Equals(mesh) && Layout.Equals(layout);
    }

    private readonly Lock _reading = new();
    private readonly nint[] _buffers = new nint[library.Devices]; // all of it: 0 where it is not, or not as it is now
    private readonly nint[] _parts = new nint[library.Devices];
    private Spread? _spread; // how the parts are cut; null if there are none
    private float[]? _read;  // what it holds, if that is known here
    private float[]? _spare; // an array that nobody keeps, to read into again
    private StoredWeight? _stored; // of _read
    private bool _written;

    public ElementType Type => ElementType.Float32;
    public int Length => length;

    /// <summary>All its numbers on a device, which this goes on owning.</summary>
    public nint On(int device)
    {
        lock (_reading)
        {
            Written();
            if (_buffers[device] == 0)
                Keep(_buffers, device, library.Send(Numbers(), [length], device), length);
            return _buffers[device];
        }
    }

    /// <summary>The part of a device in a layout of this shape, which this goes on owning.</summary>
    public nint Part(int device, int[] sizes, Mesh mesh, Layout layout)
    {
        lock (_reading)
        {
            Written();
            if (_spread is not null && !_spread.Is(sizes, mesh, layout))
            {
                _ = Numbers(); // before the parts they may only be in are freed
                Free(_parts, _spread.PartLength);
                _spread = null;
            }
            _spread ??= new(sizes, mesh, layout);
            if (_parts[device] == 0)
            {
                var part = layout.Part(mesh, device, sizes, Numbers());
                Keep(_parts, device, library.Send(part, [part.Length], device), part.Length);
            }
            return _parts[device];
        }
    }

    private void Written()
    {
        if (!_written)
            throw new InvalidOperationException("Nothing was written into this held value yet.");
    }

    /// <summary>New numbers, all of them, on the first devices already, one buffer each. It owns them from here on.</summary>
    public void Take(ReadOnlySpan<nint> buffers)
    {
        lock (_reading)
        {
            Forget();
            for (int d = 0; d < buffers.Length; d++)
                Keep(_buffers, d, buffers[d], length);
        }
    }

    /// <summary>New numbers in parts, one on each device of the mesh. It owns them from here on.</summary>
    public void TakeParts(ReadOnlySpan<nint> buffers, int[] sizes, Mesh mesh, Layout layout)
    {
        lock (_reading)
        {
            Forget();
            _spread = new(sizes, mesh, layout);
            for (int d = 0; d < buffers.Length; d++)
                Keep(_parts, d, buffers[d], _spread.PartLength);
        }
    }

    private void Forget()
    {
        Release();
        (_read, _stored, _written) = (null, null, true);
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
            library.Destroy(where[d]);
            where[d] = 0;
            GC.RemoveMemoryPressure((long)numbers * sizeof(float));
        }
    }

    private void Release()
    {
        Free(_buffers, length);
        if (_spread is not null)
            Free(_parts, _spread.PartLength);
        _spread = null;
    }

    ~PjrtHeld() => Release();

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

    // Read from whichever device has all of them, as they are the same on all, or put together from the parts.
    private float[] Numbers()
    {
        if (_read is null)
        {
            Written();
            var into = _spare ??= new float[length];
            nint from = Array.Find(_buffers, b => b != 0);
            if (from != 0)
                library.Read<float>(from, into);
            else
            {
                var part = new float[_spread!.PartLength];
                for (int d = 0; d < _spread.Mesh.Devices; d++)
                {
                    library.Read<float>(_parts[d], part);
                    _spread.Layout.Put(_spread.Mesh, d, _spread.Sizes, part, into);
                }
            }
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
