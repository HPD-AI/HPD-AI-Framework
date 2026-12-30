namespace HPD.ML.NeuralNetworks.Mlx;

using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using HPD.ML.NeuralNetworks.Mlx.Native;
using static HPD.ML.NeuralNetworks.Mlx.Native.MlxMethods;

/// <summary>
/// Runs a step with MLX. A step is made into a compiled function of MLX, which builds it once and runs it as often as
/// asked; a loop is run from here, round by round, with its condition and its body each compiled once. Held values and
/// frozen weights are arrays of MLX and stay with it. Random numbers are inputs, drawn by HPD ML, the same ones as for
/// every engine.
/// </summary>
/// <param name="library">libmlxc or its folder, or null to look for it at the first step.</param>
internal sealed unsafe class MlxEngine(string? library = null) : IEngine
{
    // Frozen weights as arrays, so that the programs for several shapes of a network share them.
    private readonly ConditionalWeakTable<StoredWeight, Frozen> _frozen = [];
    private readonly ConcurrentDictionary<(string Table, int Rows), Lazy<MlxSegment>> _writers = new();
    private MlxLibrary? _library;

    internal MlxLibrary Library => _library ??= MlxLibrary.Load(library);

    // A Mac has one graphics processor.
    public int Devices => 1;

    public ICompiled Compile(Graph graph, Together together = default) => new Compiled(this, graph);

    public IHeldValue Hold(ElementType type, int length)
        => type == ElementType.Float32
            ? new MlxHeld(Library, length)
            : throw new NotSupportedException($"The MLX engine does not hold {type} numbers yet.");

    /// <summary>How many times a function was built: for the tests.</summary>
    internal int Builds;

    private MlxSegment RowWriter(int[] table, int rows)
        => _writers.GetOrAdd((string.Join('x', table), rows), _ => new(() => MlxSegment.Writer(this, table, rows))).Value;

    /// <summary>A frozen weight: its numbers, and for a ternary one, its scale.</summary>
    private sealed class Frozen(MlxLibrary library, mlx_array_ numbers, mlx_array_ scale)
    {
        public readonly mlx_array_ Numbers = numbers, Scale = scale;

        ~Frozen()
        {
            library.Discard(Numbers);
            library.Discard(Scale);
        }
    }

    private Frozen Upload(Tensor weight, StoredWeight stored)
        => _frozen.GetValue(stored, _ =>
        {
            float[] numbers;
            if (stored.Format == ElementType.Float32)
                numbers = stored.Floats();
            else if (stored.Format == ElementType.Ternary)
            {
                numbers = new float[weight.Length];
                for (int i = 0; i < numbers.Length; i++)
                    numbers[i] = Ternary.At(stored.Values.Span, i);
            }
            else if (SmallWeights.Is(stored.Format))
                numbers = SmallWeights.Expand(weight, stored);
            else
                throw new NotSupportedException($"The MLX engine does not take {stored.Format} weights yet.");
            mlx_array_ values = default, scale = default;
            Library.Run(() =>
            {
                values = Array(numbers);
                if (stored.Format == ElementType.Ternary)
                    scale = mlx_array_new_float32(stored.Scales.Span[0]);
            });
            return new(Library, values, scale);
        });

    /// <summary>A copy of these numbers as an array with one axis. On the thread of MLX.</summary>
    internal static mlx_array_ Array(float[] numbers)
    {
        int length = numbers.Length;
        fixed (float* data = numbers)
        {
            var array = mlx_array_new_data(data, &length, 1, mlx_dtype_.MLX_FLOAT32);
            MlxLibrary.Check(array.ctx == null ? 1 : 0, "make an array");
            return array;
        }
    }

    private sealed class Compiled(MlxEngine engine, Graph graph) : ICompiled
    {
        public Graph Graph => graph;

        public IPrepared Prepare(Weights frozen) => new Program(engine, graph, frozen);
    }

    /// <summary>
    /// The arguments of the program are the graph inputs, then the weights in their order, then the scales of ternary
    /// ones. Its results are the outputs, then for each update its numbers and, for one by rows, the row numbers.
    /// </summary>
    private sealed class Program : IPrepared, IMlxJob
    {
        private readonly MlxEngine _engine;
        private readonly MlxLibrary _library;
        private readonly MlxFunction _function;
        private readonly List<string> _checks = [];
        private readonly Frozen?[] _weights; // the frozen ones
        private readonly (Update Update, int Value, int Rows, bool InPlace, MlxSegment? Writer)[] _updates; // and their results
        private readonly mlx_array_[] _arguments, _results;
        private readonly Held _noHeld = new(0);
        private readonly Lock _running = new();
        private IReadOnlyList<float[]>? _inputs; // of the run that goes on
        private Held? _held;
        private float[][]? _outputs;
        private bool _disposed;

        public Program(MlxEngine engine, Graph graph, Weights frozen)
        {
            (_engine, _library, Graph) = (engine, engine.Library, graph);
            _weights = new Frozen?[graph.Weights.Length];
            for (int i = 0; i < _weights.Length; i++)
                if (frozen.TryGet(graph.Weights[i], out var stored))
                    _weights[i] = engine.Upload(graph.Weights[i], stored);
                else if (graph.Weights[i].Type != ElementType.Float32)
                    throw new NotSupportedException($"The MLX engine takes {graph.Weights[i].Type} weights only frozen.");

            var scales = new Dictionary<Tensor, Tensor>();
            var parameters = new List<Tensor>([.. graph.Inputs, .. graph.Weights]);
            foreach (var weight in graph.Weights.Where(w => w.Type == ElementType.Ternary))
                parameters.Add(scales[weight] = new Tensor(Op.Input, []));

            var results = new List<Tensor>(graph.Outputs);
            var rows = new List<(Tensor, int)>();
            var updates = new List<(Update, int, int, bool, MlxSegment?)>();
            foreach (var update in graph.Updates)
            {
                var weight = graph.Weights[update.Weight];
                if (_weights[update.Weight] is not null)
                    throw new ArgumentException("A frozen weight cannot be updated. Prepare without it, and give it as a held value.");
                int value = results.Count, at = -1;
                results.Add(update.Value);
                // A write in place may take the memory of what was there. A write by rows may not: that happens after
                // everything else has succeeded, in a function of its own.
                bool inPlace = update.InPlace && update.Rows is null;
                MlxSegment? writer = null;
                if (update.Rows is { } numbers)
                {
                    at = results.Count;
                    results.Add(numbers);
                    rows.Add((numbers, weight.Sizes[0]));
                    writer = engine.RowWriter(weight.Sizes, numbers.Length);
                }
                updates.Add((update, value, at, inPlace, writer));
            }
            _updates = [.. updates];

            _function = new MlxFunction(engine, [.. parameters], graph.Steps, [.. results], rows, scales, _checks);
            _arguments = new mlx_array_[parameters.Count];
            _results = new mlx_array_[results.Count];
            Kernels = [.. graph.Steps.Where(s => s.Inputs.Length > 0).Select(s => (s, "mlx"))];
        }

        public Graph Graph { get; }

        public IReadOnlyList<(Tensor Node, string Kernel)> Kernels { get; }

        public void Dispose()
        {
            lock (_running)
            {
                if (_disposed)
                    return;
                _disposed = true;
                _function.Discard(_library);
                GC.SuppressFinalize(this);
            }
        }

        ~Program() => _function?.Discard(_library);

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
            for (int i = 0; i < _weights.Length; i++)
                if (_weights[i] is null && (held[i] is not MlxHeld value || value.Length != Graph.Weights[i].Length))
                    throw new ArgumentException($"The held value {i} must be {Graph.Weights[i]}, held by this engine.");

            lock (_running)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                (_inputs, _held, _outputs) = (inputs, held, outputs);
                try
                {
                    _library.Run(this);
                }
                finally
                {
                    (_inputs, _held, _outputs) = (null, null, null);
                }
            }
        }

        /// <summary>A run, on the thread of MLX.</summary>
        void IMlxJob.Do()
        {
            var (inputs, held, outputs) = (_inputs!, _held!, _outputs!);
            bool ran = false, done = false;
            var wanted = mlx_vector_array_new();
            try
            {
                int next = 0;
                for (int i = 0; i < Graph.Inputs.Length; i++)
                    _arguments[next++] = Array(inputs[i]);
                for (int i = 0; i < _weights.Length; i++)
                    _arguments[next++] = Copy(_weights[i]?.Numbers ?? ((MlxHeld)held[i]!).Array);
                for (int i = 0; i < _weights.Length; i++)
                    if (Graph.Weights[i].Type == ElementType.Ternary)
                        _arguments[next++] = Copy(_weights[i]!.Scale);

                ran = true;
                var flag = _function.Run(_arguments, _results);
                // Nothing else refers to them from here on, so that MLX may write into the memory of what is let go.
                for (int i = 0; i < _arguments.Length; i++)
                    Free(ref _arguments[i]);
                foreach (var (update, _, _, inPlace, _) in _updates)
                    if (inPlace)
                        ((MlxHeld)held[update.Weight]!).Release();

                for (int i = 0; i < _results.Length; i++)
                {
                    var flat = Flat(_results[i], _function.Results[i].Length, _library.Stream);
                    Free(ref _results[i]);
                    _results[i] = flat;
                    MlxLibrary.Check(mlx_vector_array_append_value(wanted, flat), "collect the results");
                }
                if (flag.ctx != null)
                    MlxLibrary.Check(mlx_vector_array_append_value(wanted, flag), "collect the results");
                MlxLibrary.Check(mlx_eval(wanted), "run a step");
                if (flag.ctx != null)
                {
                    int code = *mlx_array_data_int32(flag);
                    mlx_array_free(flag);
                    if (code > 0)
                        throw new ArgumentOutOfRangeException(null, _checks[code - 1]);
                }
                for (int i = 0; i < Graph.Outputs.Length; i++)
                    new ReadOnlySpan<float>(mlx_array_data_float32(_results[i]), outputs[i].Length).CopyTo(outputs[i]);
                Commit(held, outputs);
                done = true;
            }
            finally
            {
                mlx_vector_array_free(wanted);
                // What was written in place is lost.
                if (ran && !done)
                    foreach (var (update, _, _, inPlace, _) in _updates)
                        if (inPlace)
                            ((MlxHeld)held[update.Weight]!).Zero();
                for (int i = 0; i < _arguments.Length; i++)
                    Free(ref _arguments[i]);
                for (int i = 0; i < _results.Length; i++)
                    Free(ref _results[i]);
                GC.KeepAlive(_weights);
                GC.KeepAlive(held);
            }
        }

        /// <summary>All has succeeded, so the held values change.</summary>
        private void Commit(Held held, float[][] outputs)
        {
            var arguments = stackalloc mlx_array_[3];
            var written = stackalloc mlx_array_[1];
            foreach (var (update, value, rows, _, writer) in _updates)
            {
                if (update.Guard >= 0 && !float.IsFinite(outputs[update.Guard][0]))
                    continue;
                var target = (MlxHeld)held[update.Weight]!;
                if (writer is null)
                {
                    // The result becomes what is held, without a copy.
                    target.Take(_results[value]);
                    _results[value] = default;
                    continue;
                }
                arguments[0] = Copy(target.Array);
                arguments[1] = _results[rows];
                arguments[2] = _results[value];
                written[0] = default;
                try
                {
                    writer.Apply(new ReadOnlySpan<mlx_array_>(arguments, 3), new Span<mlx_array_>(written, 1));
                    Free(ref arguments[0]);
                    target.Release();
                    MlxLibrary.Check(mlx_array_eval(written[0]), "write rows");
                }
                catch
                {
                    Free(ref arguments[0]);
                    Free(ref written[0]);
                    target.Zero();
                    throw;
                }
                target.Take(written[0]);
            }
        }
    }

    internal static mlx_array_ Copy(mlx_array_ array)
    {
        var copy = mlx_array_new();
        MlxLibrary.Check(mlx_array_set(&copy, array), "refer to an array");
        return copy;
    }

    internal static void Free(ref mlx_array_ array)
    {
        if (array.ctx != null)
            mlx_array_free(array);
        array = default;
    }

    /// <summary>The numbers one after another in memory, ready to be read.</summary>
    internal static mlx_array_ Flat(mlx_array_ array, int length, mlx_stream_ stream)
    {
        var shaped = mlx_array_new();
        var flat = mlx_array_new();
        MlxLibrary.Check(mlx_reshape(&shaped, array, &length, 1, stream), "reshape a result");
        int status = mlx_contiguous(&flat, shaped, false, stream);
        mlx_array_free(shaped);
        MlxLibrary.Check(status, "lay out a result");
        return flat;
    }
}

/// <summary>A float value that stays with MLX, with one axis, so that programs of any shape can share it.</summary>
internal sealed unsafe class MlxHeld(MlxLibrary library, int length) : IHeldValue
{
    private readonly Lock _reading = new();
    private mlx_array_ _array;
    private bool _written;
    private float[]? _read;  // what it holds, if that is known here
    private float[]? _spare; // an array that nobody keeps, to read into again
    private StoredWeight? _stored; // of _read

    public ElementType Type => ElementType.Float32;
    public int Length => length;

    public mlx_array_ Array => _array.ctx != null ? _array : throw new InvalidOperationException("Nothing was written into this held value yet.");

    /// <summary>New numbers. It owns the array from here on. On the thread of MLX.</summary>
    public void Take(mlx_array_ array)
    {
        // A held value is as large for as long as it lives, so .NET is told once.
        if (!_written)
        {
            GC.AddMemoryPressure((long)length * sizeof(float));
            _written = true;
        }
        Release();
        _array = array;
        (_read, _stored) = (null, null);
    }

    /// <summary>Lets go of the array, before new numbers are taken. On the thread of MLX.</summary>
    public void Release() => MlxEngine.Free(ref _array);

    /// <summary>All 0, on the thread of MLX.</summary>
    public void Zero()
    {
        var zeros = mlx_array_new();
        int size = length;
        MlxLibrary.Check(mlx_zeros(&zeros, &size, 1, mlx_dtype_.MLX_FLOAT32, library.Stream), "clear a value");
        MlxLibrary.Check(mlx_array_eval(zeros), "clear a value");
        Take(zeros);
    }

    ~MlxHeld()
    {
        if (!_written)
            return;
        library.Discard(_array);
        GC.RemoveMemoryPressure((long)length * sizeof(float));
    }

    public void Write(StoredWeight numbers)
    {
        var values = numbers.Floats();
        if (values.Length != length)
            throw new ArgumentException($"This holds {length} numbers, not {values.Length}.");
        library.Run(() => Take(MlxEngine.Array(values)));
        _read = values;
        // They are the caller's from here on, so they are not read into again.
        if (_spare == values)
            _spare = null;
    }

    public StoredWeight Read(bool keep)
    {
        lock (_reading)
        {
            if (_read is null)
            {
                var into = _spare ??= new float[length];
                library.Run(() =>
                {
                    var flat = MlxEngine.Flat(Array, length, library.Stream);
                    try
                    {
                        MlxLibrary.Check(mlx_array_eval(flat), "read numbers");
                        new ReadOnlySpan<float>(mlx_array_data_float32(flat), length).CopyTo(into);
                    }
                    finally
                    {
                        mlx_array_free(flat);
                    }
                });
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
        library.Run(Zero);
    }
}
