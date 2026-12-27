namespace HPD.ML.NeuralNetworks.Pjrt;

using System.Buffers;
using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.ML.NeuralNetworks.Pjrt.Native;

/// <summary>
/// Runs a step with XLA: it is written as StableHLO, compiled once, and then run as often as asked. Held values and
/// frozen weights stay on the device. Random numbers are inputs, drawn by HPD ML, the same ones as for every engine.
/// </summary>
/// <param name="plugin">The plugin file, or null to look for it at the first step.</param>
/// <param name="cache">Where compiled steps are kept, or null for what the environment says.</param>
internal sealed class PjrtEngine(string? plugin = null, ProgramCache? cache = null) : IEngine
{
    private readonly ProgramCache _cache = cache ?? ProgramCache.FromEnvironment();

    // Frozen weights on the device, so that the programs for several shapes of a network share them.
    private readonly ConditionalWeakTable<StoredWeight, Frozen> _frozen = [];
    private readonly ConcurrentDictionary<(string Table, int Rows), Lazy<PjrtExecutable>> _writers = new();
    private PjrtLibrary? _library;

    private PjrtLibrary Library => _library ??= PjrtLibrary.Load(plugin);

    public ICompiled Compile(Graph graph) => new Compiled(this, graph);

    public IHeldValue Hold(ElementType type, int length)
        => type == ElementType.Float32
            ? new PjrtHeld(Library, length)
            : throw new NotSupportedException($"The PJRT engine does not hold {type} numbers yet.");

    /// <summary>How many programs were made ready, whether compiled or loaded: for the tests.</summary>
    internal int Programs;

    private PjrtExecutable Executable(string module)
    {
        Interlocked.Increment(ref Programs);
        var library = Library;
        var version = typeof(PjrtEngine).Assembly.GetName().Version;
        return _cache.Get(
            ProgramCache.Key($"{version}\n{library.Identity}", PjrtLibrary.CompileOptions, module),
            bytes => library.Deserialize(bytes), () => library.Compile(module), library.Serialize);
    }

    private PjrtExecutable RowWriter(int[] table, int rows)
        => _writers.GetOrAdd((string.Join('x', table), rows), _ => new(() => Executable(StableHlo.WriteRows(table, rows).Text))).Value;

    /// <summary>A frozen weight on the device: its numbers, and for a ternary one, its scale.</summary>
    private sealed record Frozen(PjrtBuffer Numbers, PjrtBuffer? Scale);

    private Frozen Upload(Tensor weight, StoredWeight stored)
        => _frozen.GetValue(stored, _ =>
        {
            if (stored.Format == ElementType.Float32)
                return new(Library.Buffer(stored.Floats(), [weight.Length]), null);
            if (SmallWeights.Is(stored.Format))
                return new(Library.Buffer(SmallWeights.Expand(weight, stored), [weight.Length]), null);
            if (stored.Format != ElementType.Ternary)
                throw new NotSupportedException($"The PJRT engine does not take {stored.Format} weights yet.");
            var numbers = new float[weight.Length];
            for (int i = 0; i < numbers.Length; i++)
                numbers[i] = Ternary.At(stored.Values.Span, i);
            return new(Library.Buffer(numbers, [weight.Length]), Library.Buffer(stored.Scales.Span, [1]));
        });

    // The program says the same for frozen and held weights, so it does not depend on which are frozen, save for the
    // memory that writes in place take.
    private sealed class Compiled(PjrtEngine engine, Graph graph) : ICompiled
    {
        public Graph Graph => graph;

        public IPrepared Prepare(Weights frozen) => new Program(engine, graph, frozen);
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
        private readonly Frozen?[] _weights; // the frozen ones
        private readonly (Update Update, int Value, int Rows, bool InPlace, PjrtExecutable? Writer)[] _updates; // and their results
        private readonly int _arguments, _results;
        private readonly Held _noHeld = new(0);

        public Program(PjrtEngine engine, Graph graph, Weights frozen)
        {
            (_engine, _library, Graph) = (engine, engine.Library, graph);
            _weights = new Frozen?[graph.Weights.Length];
            for (int i = 0; i < _weights.Length; i++)
                if (frozen.TryGet(graph.Weights[i], out var stored))
                    _weights[i] = engine.Upload(graph.Weights[i], stored);
                else if (graph.Weights[i].Type != ElementType.Float32)
                    throw new NotSupportedException($"The PJRT engine takes {graph.Weights[i].Type} weights only frozen.");

            var scales = new Dictionary<Tensor, Tensor>();
            var parameters = new List<StableHlo.Parameter>();
            parameters.AddRange(graph.Inputs.Select(x => new StableHlo.Parameter(x)));
            parameters.AddRange(graph.Weights.Select(w => new StableHlo.Parameter(w)));
            foreach (var weight in graph.Weights.Where(w => w.Type == ElementType.Ternary))
                parameters.Add(new(scales[weight] = new Tensor(Op.Input, [])));

            var results = new List<(Tensor, bool)>(graph.Outputs.Select(o => (o, false)));
            var rows = new List<(Tensor, int)>();
            var updates = new List<(Update, int, int, bool, PjrtExecutable?)>();
            foreach (var update in graph.Updates)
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
                    writer = engine.RowWriter(weight.Sizes, numbers.Length);
                }
                else if (inPlace)
                    parameters[graph.Inputs.Length + update.Weight] = new(weight, Alias: value);
                updates.Add((update, value, at, inPlace, writer));
            }
            _updates = [.. updates];

            var module = StableHlo.Write(parameters, results, graph.Steps, rows, scales);
            _checks = module.Checks;
            _arguments = parameters.Count;
            _results = results.Count + (_checks.Count > 0 ? 1 : 0);
            _executable = engine.Executable(module.Text);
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
            var arguments = ArrayPool<nint>.Shared.Rent(_arguments);
            var results = ArrayPool<nint>.Shared.Rent(_results);
            Array.Clear(arguments);
            Array.Clear(results);
            bool ran = false, done = false;
            try
            {
                int next = 0;
                for (int i = 0; i < Graph.Inputs.Length; i++)
                    arguments[next++] = _library.Send(inputs[i], [inputs[i].Length]);
                for (int i = 0; i < _weights.Length; i++)
                    arguments[next++] = _weights[i]?.Numbers.DangerousGetHandle() ?? ((PjrtHeld)held[i]!).Buffer;
                for (int i = 0; i < _weights.Length; i++)
                    if (Graph.Weights[i].Type == ElementType.Ternary)
                        arguments[next++] = _weights[i]!.Scale!.DangerousGetHandle();

                ran = true;
                fixed (nint* a = arguments, r = results)
                    _library.Execute(_executable, (PJRT_Buffer**)a, _arguments, (PJRT_Buffer**)r);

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
                for (int i = 0; i < Graph.Inputs.Length; i++)
                    if (arguments[i] != 0)
                        _library.Destroy(arguments[i]);
                foreach (var result in results)
                    if (result != 0)
                        _library.Destroy(result);
                ArrayPool<nint>.Shared.Return(arguments);
                ArrayPool<nint>.Shared.Return(results);
                GC.KeepAlive(held);
                GC.KeepAlive(this);
            }
        }

        /// <summary>All has succeeded, so the held values change.</summary>
        private unsafe void Commit(Held held, float[][] outputs, nint[] results)
        {
            nint* arguments = stackalloc nint[3];
            foreach (var (update, value, rows, _, writer) in _updates)
            {
                if (update.Guard >= 0 && !float.IsFinite(outputs[update.Guard][0]))
                    continue;
                var target = (PjrtHeld)held[update.Weight]!;
                if (writer is null)
                {
                    // The result becomes what is held, without leaving the device.
                    target.Take(results[value]);
                    results[value] = 0;
                    continue;
                }
                arguments[0] = target.Buffer;
                arguments[1] = results[rows];
                arguments[2] = results[value];
                nint written = 0;
                try
                {
                    _library.Execute(writer, (PJRT_Buffer**)arguments, 3, (PJRT_Buffer**)&written);
                }
                catch
                {
                    target.Clear();
                    throw;
                }
                target.Take(written);
            }
        }
    }
}

/// <summary>A float value on the device, with one axis, so that programs of any shape can share it.</summary>
internal sealed class PjrtHeld(PjrtLibrary library, int length) : IHeldValue
{
    private readonly Lock _reading = new();
    private nint _buffer;
    private float[]? _read;  // what it holds, if that is known here
    private float[]? _spare; // an array that nobody keeps, to read into again
    private StoredWeight? _stored; // of _read

    public ElementType Type => ElementType.Float32;
    public int Length => length;

    public nint Buffer => _buffer != 0 ? _buffer : throw new InvalidOperationException("Nothing was written into this held value yet.");

    /// <summary>New numbers, which are on the device already. It owns them from here on.</summary>
    public void Take(nint buffer)
    {
        // A held value is as large for as long as it lives, so .NET is told once.
        if (_buffer == 0)
            GC.AddMemoryPressure((long)length * sizeof(float));
        else
            library.Destroy(_buffer);
        _buffer = buffer;
        (_read, _stored) = (null, null);
    }

    ~PjrtHeld()
    {
        if (_buffer == 0)
            return;
        library.Destroy(_buffer);
        GC.RemoveMemoryPressure((long)length * sizeof(float));
    }

    public void Write(StoredWeight numbers)
    {
        var values = numbers.Floats();
        if (values.Length != length)
            throw new ArgumentException($"This holds {length} numbers, not {values.Length}.");
        Take(library.Send(values, [length]));
        _read = values;
        // They are the caller's from here on, so they are not read into again.
        if (_spare == values)
            _spare = null;
    }

    public unsafe StoredWeight Read(bool keep)
    {
        lock (_reading)
        {
            if (_read is null)
            {
                var into = _spare ??= new float[length];
                library.Read<float>(Buffer, into);
                _read = into;
            }
            // Numbers that someone keeps are never written over.
            if (keep && _read == _spare)
                _spare = null;
            return _stored ??= StoredWeight.Of(_read);
        }
    }

    public void Clear()
    {
        var zeros = ArrayPool<float>.Shared.Rent(length);
        try
        {
            zeros.AsSpan(0, length).Clear();
            Take(library.Send(zeros.AsSpan(0, length), [length]));
        }
        finally
        {
            ArrayPool<float>.Shared.Return(zeros);
        }
    }
}
