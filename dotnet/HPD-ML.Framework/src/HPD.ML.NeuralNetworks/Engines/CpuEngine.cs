namespace HPD.ML.NeuralNetworks;

using System.Buffers;

/// <summary>
/// The built-in engine: a memory plan, threads and a list of kernels (<see cref="Kernels.All"/>). It does one operation
/// after another, each on as many cores as it is worth. <see cref="PlainKernel"/> says what every operation means, and
/// other kernels and engines are checked against it.
/// </summary>
/// <param name="kernels">The kernels to choose from, or null for <see cref="Kernels.InUse"/>.</param>
internal sealed class CpuEngine(IKernel[]? kernels = null) : IEngine
{
    public int Devices => 1;

    public ICompiled Compile(Plan plan) => new Compiled(plan.Alone(), kernels);

    public IHeldValue Hold(ElementType type, int length)
        => type == ElementType.Float32
            ? new CpuHeld(length)
            : throw new NotSupportedException($"The built-in engine does not hold {type} numbers yet.");

    // What depends on the numbers of the frozen weights, or on which they are, waits until they are known.
    private sealed class Compiled(Graph graph, IKernel[]? kernels) : ICompiled
    {
        public Graph Graph => graph;
        public IPrepared Prepare(Weights frozen)
        {
            var program = new Program(Fused(graph), frozen, kernels);
            if (Environment.GetEnvironmentVariable(Kernels.Show) == "1")
                foreach (var (node, kernel) in program.Kernels)
                    Console.WriteLine($"HPD-ML: {node.Op} {node} with the {kernel} kernel");
            return program;
        }
    }

    /// <summary>
    /// The graph in which MatMul, MatMulTransposed and Take read a stored matrix in 8 or 4 bits as it is, where they
    /// would read the floats that Widen makes of it.
    /// </summary>
    private static Graph Fused(Graph graph)
    {
        if (!graph.Steps.Any(t => t.Op == Op.Widen))
            return graph;
        var done = new Dictionary<Tensor, Tensor>();
        foreach (var step in graph.Steps)
        {
            Tensor[] inputs = [.. step.Inputs.Select(i => done[i])];
            int at = step.Op is Op.MatMul or Op.MatMulTransposed ? 1 : step.Op == Op.Take ? 0 : -1;
            if (at >= 0 && step.Inputs[at] is { Op: Op.Widen } widened
                && SmallWeights.ByRows(widened.Inputs[0]) == (step.Op != Op.MatMul))
                inputs[at] = widened.Inputs[0];
            done[step] = inputs.SequenceEqual(step.Inputs) ? step : step.With(inputs, step.Custom);
        }
        return new(
            graph.Inputs, [.. graph.Outputs.Select(x => done[x])], graph.Weights,
            [.. graph.Updates.Select(u => u with { Value = done[u.Value], Rows = u.Rows is null ? null : done[u.Rows] })]);
    }

    /// <summary>
    /// Every value has its place before anything runs: in one block of memory that is borrowed for each run, in the
    /// array of an output, or in a held value. So a run makes no new arrays.
    /// </summary>
    internal sealed class Program : IPrepared
    {
        /// <summary>How many numbers the block has that each run borrows: what the memory tests measure.</summary>
        internal int BlockSize => _size;

        private readonly int[] _given;       // the step of each graph input, or -1 if nothing uses it
        private readonly (int Weight, int Step)[] _held; // the weights that are not frozen, and their steps, or -1
        private readonly int[][] _inputs;    // the steps that each step reads
        private readonly (int[] Steps, Chain? Chain)[] _work; // the steps to do in every run, alone or as a chain
        private readonly float[]?[] _fixed;  // the numbers of the steps that no input changes, worked out once
        private readonly int[] _places;      // where the numbers of each step are in the block, or -1 if they are elsewhere
        private readonly int[] _targets;     // the steps whose numbers are wanted: the outputs, then the values and rows of the updates
        private readonly int[] _written;     // the step that writes straight into each target, or -1 if it is copied
        private readonly (Update Update, int Value, int Rows, bool InPlace)[] _updates; // and where their targets are
        private readonly IKernelPlan?[] _plans;
        private readonly ReadOnlyMemory<byte>[] _prepared; // the weight that a step reads in its kernel's layout
        private readonly (int Scratch, int Tiles, byte Reads)[] _sizes; // what its kernel said, in numbers, and which inputs it reads
        private readonly LoopProgram?[] _loops;
        private readonly (int Step, int Weight)[] _keeps; // products with a held weight that this program leaves as it is
        private readonly long[] _scratch;    // where in the block a step has room to work in
        private readonly int _size;          // how large the block is
        private readonly Held _noHeld = new(0);

        public Program(Graph graph, Weights frozen, IKernel[]? among)
        {
            Graph = graph;
            var steps = graph.Steps;
            var index = steps.Index().ToDictionary(s => s.Item, s => s.Index);
            var constant = graph.Weights.Where(w => frozen.TryGet(w, out _)).ToHashSet();
            var given = graph.Inputs.Concat(graph.Weights).Where(x => !constant.Contains(x)).ToHashSet();
            _given = [.. graph.Inputs.Select(x => index.GetValueOrDefault(x, -1))];
            _held = [.. graph.Weights.Index().Where(w => !constant.Contains(w.Item)).Select(w => (w.Index, index.GetValueOrDefault(w.Item, -1)))];
            _inputs = [.. steps.Select(s => given.Contains(s) ? [] : s.Inputs.Select(x => index[x]).ToArray())];
            _plans = new IKernelPlan?[steps.Length];
            _prepared = new ReadOnlyMemory<byte>[steps.Length];
            _loops = new LoopProgram?[steps.Length];
            _fixed = new float[]?[steps.Length];
            _scratch = new long[steps.Length];
            _sizes = new (int, int, byte)[steps.Length];
            var preparedInput = new int[steps.Length];
            var takes = new (string Kernel, bool Has)[steps.Length];

            // Such a weight is often the same from run to run, as when predicting, and is then worth laying out.
            var keepable = _held.Where(h => h.Step >= 0 && graph.Updates.All(u => u.Weight != h.Weight)).ToDictionary(h => h.Step, h => h.Weight);
            var keeps = new List<(int Step, int Weight)>();

            var work = new List<int>();
            for (int i = 0; i < steps.Length; i++)
            {
                preparedInput[i] = -1;
                if (given.Contains(steps[i]))
                    continue;
                if (constant.Contains(steps[i]))
                {
                    frozen.TryGet(steps[i], out var stored);
                    // Only a kernel reads other numbers than floats, in the form it prepares from them.
                    if (stored.Format == ElementType.Float32)
                        _fixed[i] = stored.Floats();
                    continue;
                }
                bool changes = _inputs[i].Any(x => _fixed[x] is null);
                if (steps[i].Loop is { } loop)
                {
                    IKernel[] inLoop = [.. (among ?? NeuralNetworks.Kernels.InUse).Where(k => k.SameBits)];
                    _loops[i] = new(new(loop.Going, Weights.None, inLoop), new(loop.Body, Weights.None, inLoop));
                    changes = true;
                }
                else if (steps[i].Op != Op.Reshape)
                {
                    var kernel = NeuralNetworks.Kernels.For(steps[i], among);
                    // A weight that will not change is laid out for the kernel once.
                    int ready = changes ? kernel.Prepares(steps[i]) : -1;
                    int weight = -1; // the held one that it may keep a layout of
                    if (ready >= 0 && !constant.Contains(steps[i].Inputs[ready]))
                    {
                        if (!keepable.TryGetValue(_inputs[i][ready], out weight))
                            weight = -1;
                        ready = -1;
                    }
                    var plan = _plans[i] = kernel.Plan(steps[i], Cores.Count * 2, ready >= 0);
                    if (weight >= 0 && plan.Layout is not null)
                        keeps.Add((i, weight));
                    if (ready >= 0)
                        (preparedInput[i], _prepared[i]) = (ready, frozen.Prepared(steps[i].Inputs[ready], kernel, plan));
                    byte reads = 0;
                    for (int input = 0; input < _inputs[i].Length; input++)
                        if (input != preparedInput[i] && plan.Reads(input))
                            reads |= (byte)(1 << input);
                    _sizes[i] = (checked((int)((plan.Sizes.Scratch + 3) / sizeof(float))), plan.Sizes.Tiles, reads);
                    takes[i] = (kernel.Name, true);
                }

                if (changes)
                    work.Add(i);
                else
                    _fixed[i] = Fixed(i);
            }
            _work = [.. Chain.Find(work, steps, _inputs, among)];
            // A step of a chain has a plan of its own.
            var alone = _work.Where(w => w.Chain is null).Select(w => w.Steps[0]).ToHashSet();
            _keeps = [.. keeps.Where(k => alone.Contains(k.Step))];
            Kernels = [.. _work.SelectMany(w => w.Chain?.Taken ?? w.Steps.Where(i => takes[i].Has).Select(i => (steps[i], takes[i].Kernel)))
                .Concat(_loops.OfType<LoopProgram>().SelectMany(l => l.Kernels))];

            // A reshape changes nothing that is stored: its numbers are those of the step before it.
            int Owner(int step)
            {
                while (_plans[step] is null && _loops[step] is null && _fixed[step] is null && _inputs[step].Length > 0)
                    step = _inputs[step][0];
                return step;
            }

            bool IsComputed(int step) => _fixed[step] is null && !given.Contains(steps[step]);

            _targets =
            [
                .. graph.Outputs.Select(x => index[x]),
                .. graph.Updates.Select(u => index[u.Value]),
                .. graph.Updates.Select(u => u.Rows).OfType<Tensor>().Select(x => index[x])
            ];
            var updates = new List<(Update, int, int, bool)>();
            int rowsAt = graph.Outputs.Length + graph.Updates.Length;
            foreach (var (u, update) in graph.Updates.Index())
                if (!constant.Contains(graph.Weights[update.Weight]))
                {
                    int rows = update.Rows is null ? -1 : rowsAt;
                    updates.Add((update, graph.Outputs.Length + u, rows, update.InPlace && rows < 0 && CanWriteInPlace(update)));
                    rowsAt += rows < 0 ? 0 : 1;
                }
                else
                    throw new ArgumentException("A frozen weight cannot be updated. Prepare without it, and give it as a held value.");
            _updates = [.. updates];

            // Whether a slice may be written straight into the held value: nothing may need what was there after that.
            bool CanWriteInPlace(Update update)
            {
                var weight = graph.Weights[update.Weight];
                if (!index.TryGetValue(weight, out int held) || !index.TryGetValue(update.Value, out int value)
                    || steps[value].Op != Op.Put || _inputs[value][0] != held)
                    return false;
                if (_targets.Any(t => Owner(t) == held))
                    return false;
                bool written = false;
                foreach (int i in _work.SelectMany(w => w.Steps))
                {
                    if (written && _inputs[i].Any(x => Owner(x) == held))
                        return false;
                    written |= i == value;
                }
                return written && _inputs[value].Skip(1).All(x => Owner(x) != held);
            }

            // Which targets a step writes straight into. Rows are read after everything else, so their numbers stay in the block.
            var taken = new HashSet<int>();
            _written = new int[_targets.Length];
            Array.Fill(_written, -1);
            var byRows = _updates.Where(u => u.Rows >= 0).SelectMany(u => new[] { u.Value, u.Rows }).ToHashSet();
            foreach (var update in _updates.Where(u => u.InPlace))
                taken.Add(_written[update.Value] = _targets[update.Value]);
            for (int t = 0; t < _targets.Length; t++)
                if (_written[t] < 0 && !byRows.Contains(t) && Owner(_targets[t]) is var owner && IsComputed(owner) && taken.Add(owner))
                    _written[t] = owner;
            if (byRows.Any(t => graph.Weights.Contains(steps[Owner(_targets[t])])))
                throw new ArgumentException("Rows and their numbers must be computed, not a held value itself: it changes as they are written.");

            // The last step that reads the numbers of each step. Outputs are not in the block, so nothing can take their place.
            var last = new Dictionary<int, int>();
            foreach (int i in _work.SelectMany(w => w.Steps))
                foreach (int input in _inputs[i])
                    last[Owner(input)] = i;
            foreach (int t in byRows)
                last[Owner(_targets[t])] = -1;

            var memory = new MemoryPlan();
            var at = new long[steps.Length];
            Array.Fill(at, -1);
            foreach (var (together, chain) in _work)
            {
                // In a chain, one core may be at the end while another is at the start. So nothing in it is free before all is done.
                var done = new List<int>();
                HashSet<int> whole = [.. (chain?.Whole ?? []).Select(Owner)];
                foreach (int i in together.Where(i => Owner(i) == i))
                    Place(i, chain, whole, done);
                if (chain is not null)
                {
                    _scratch[together[0]] = memory.Take(chain.Scratch);
                    memory.Free(_scratch[together[0]], chain.Scratch);
                }
                foreach (int x in done)
                    memory.Free(at[x], steps[x].Length);
            }

            void Place(int i, Chain? chain, HashSet<int> whole, List<int> done)
            {
                long length = steps[i].Length;
                int[] over = [.. _inputs[i].Select(Owner).Distinct().Where(x => at[x] >= 0 && last.GetValueOrDefault(x, -1) == i)];
                int replaced = -1;
                if (!taken.Contains(i))
                {
                    // Numbers that are read here for the last time can be written over, one by one.
                    for (int j = 0; j < _inputs[i].Length && replaced < 0 && _plans[i] is { } kernel; j++)
                        if (kernel.WritesOver(j) && Owner(_inputs[i][j]) is var x && over.Contains(x) && steps[x].Length == length && IsReadInOrder(x))
                            replaced = x;
                    at[i] = replaced >= 0 ? at[replaced] : memory.Take(length);
                }
                if (chain is null && ScratchFor(i) is > 0 and var scratch)
                {
                    _scratch[i] = memory.Take(scratch);
                    memory.Free(_scratch[i], scratch);
                }
                done.AddRange(over.Where(x => x != replaced));

                // Each row of it is written over when the same row has been read. In a chain, that is too early if another row needs all of it.
                bool IsReadInOrder(int x) => !whole.Contains(x);
            }
            _size = memory.Size;
            _places = [.. at.Select(a => (int)a)];

            // Of the fixed numbers, only those that a run reads are needed from here on.
            var read = _work.SelectMany(w => w.Steps)
                .SelectMany(i => _inputs[i].Where((_, input) => input != preparedInput[i] && (_plans[i]?.Reads(input) ?? true)))
                .Concat(_targets).ToHashSet();
            for (int i = 0; i < _fixed.Length; i++)
                if (!read.Contains(i))
                    _fixed[i] = null;
        }

        public Graph Graph { get; }

        public IReadOnlyList<(Tensor Node, string Kernel)> Kernels { get; }

        /// <summary>Nothing to do: the memory of this engine is freed by .NET, when nothing uses the program any more.</summary>
        public void Dispose() { }

        public Held Hold() => Graph.Weights.Length == 0 ? _noHeld : new(Graph.Weights.Length);

        private long ScratchFor(int step)
            => _loops[step]?.SizeFor(Graph.Steps[step].Length) ?? (_plans[step]!.Sizes.Scratch + 3) / sizeof(float);

        public void Run(IReadOnlyList<float[]> inputs, Held held, float[][] outputs)
        {
            for (int i = 0; i < _given.Length; i++)
                if (inputs[i].Length != Graph.Inputs[i].Length)
                    throw new ArgumentException($"Input {i} is {Graph.Inputs[i]}, but got {inputs[i].Length} numbers.");
            // Checked before anything is written.
            foreach (var (weight, _) in _held)
                if (held[weight] is not CpuHeld value || value.Length != Graph.Weights[weight].Length)
                    throw new ArgumentException($"The held value {weight} must be {Graph.Weights[weight]}, held by this engine.");

            float[] block = ArrayPool<float>.Shared.Rent(_size);
            var values = Borrow(block, 0);
            var prepared = _prepared;
            try
            {
                for (int i = 0; i < _given.Length; i++)
                    SetInput(values, i, inputs[i]);
                // Before the numbers are looked up: writing in place may move those that someone keeps out of the way.
                foreach (var (update, value, _, inPlace) in _updates)
                    if (inPlace)
                        SetTarget(values, value, ((CpuHeld)held[update.Weight]!).Writable());
                foreach (var (weight, step) in _held)
                    if (step >= 0)
                        values[step] = ((CpuHeld)held[weight]!).Now;
                for (int i = 0; i < outputs.Length; i++)
                    SetTarget(values, i, outputs[i]);
                foreach (var (update, value, rows, inPlace) in _updates)
                    if (rows < 0 && !inPlace)
                        SetTarget(values, value, ((CpuHeld)held[update.Weight]!).Spare());

                try
                {
                    if (_keeps.Length > 0)
                    {
                        prepared = ArrayPool<ReadOnlyMemory<byte>>.Shared.Rent(_prepared.Length);
                        _prepared.CopyTo(prepared, 0);
                        foreach (var (step, weight) in _keeps)
                            prepared[step] = ((CpuHeld)held[weight]!).Laid(_plans[step]!);
                    }
                    Work(values, block, 0, prepared);
                    for (int i = 0; i < outputs.Length; i++)
                        CopyTarget(values, i, outputs[i]);
                    foreach (var (update, value, rows, inPlace) in _updates)
                        if (rows < 0 && !inPlace)
                            CopyTarget(values, value, ((CpuHeld)held[update.Weight]!).Spare());
                    Commit(values, held, outputs);
                }
                catch
                {
                    // What was written in place is lost.
                    foreach (var (update, _, _, inPlace) in _updates)
                        if (inPlace)
                            ((CpuHeld)held[update.Weight]!).Clear();
                    throw;
                }
            }
            finally
            {
                Return(values);
                ArrayPool<float>.Shared.Return(block);
                if (prepared != _prepared)
                    ArrayPool<ReadOnlyMemory<byte>>.Shared.Return(prepared, clearArray: true);
            }
        }

        /// <summary>All has succeeded, so the held values change.</summary>
        private void Commit(ArraySegment<float>[] values, Held held, float[][] outputs)
        {
            // All row numbers are checked, and every array that rows are written into is there, before any row is written.
            foreach (var (update, _, rows, _) in _updates)
                if (rows >= 0)
                {
                    foreach (float row in values[_targets[rows]])
                        PlainPlan.LineOf(row, Graph.Weights[update.Weight].Sizes[0]);
                    ((CpuHeld)held[update.Weight]!).Writable();
                }

            foreach (var (update, value, rows, inPlace) in _updates)
            {
                var target = (CpuHeld)held[update.Weight]!;
                if (update.Guard >= 0 && !float.IsFinite(outputs[update.Guard][0]))
                    continue;
                if (rows >= 0)
                {
                    int[] sizes = Graph.Weights[update.Weight].Sizes;
                    int width = target.Length / sizes[0];
                    var numbers = values[_targets[value]];
                    var now = target.Writable();
                    var at = values[_targets[rows]];
                    for (int r = 0; r < at.Count; r++)
                        numbers.AsSpan(r * width, width).CopyTo(now.AsSpan((int)at[r] * width));
                }
                else if (!inPlace)
                    target.TakeSpare();
            }
        }

        private float[] Fixed(int step)
        {
            var tensor = Graph.Steps[step];
            if (_plans[step] is not { } plan)
                return _fixed[_inputs[step][0]]!;
            if (tensor.Op == Op.Constant)
                return tensor.Data!;
            var numbers = new float[tensor.Length];
            var room = new MemoryPlan();
            room.Take((plan.Sizes.Scratch + 3) / sizeof(float));
            NeuralNetworks.Kernels.Call(plan, new(Numbers(0), Numbers(1), Numbers(2), (ArraySegment<float>)numbers, new float[room.Size], D: Numbers(3)));
            return numbers;

            KernelValue Numbers(int input)
                => input < _inputs[step].Length && plan.Reads(input) ? (ArraySegment<float>)_fixed[_inputs[step][input]]! : default(ArraySegment<float>);
        }

        /// <summary>A list with the numbers of every step, as far as they are known before a run.</summary>
        private ArraySegment<float>[] Borrow(float[] block, int start)
        {
            var values = ArrayPool<ArraySegment<float>>.Shared.Rent(_places.Length);
            for (int i = 0; i < _places.Length; i++)
                if (_places[i] >= 0)
                    values[i] = new(block, start + _places[i], Graph.Steps[i].Length);
                else if (_fixed[i] is { } numbers)
                    values[i] = numbers;
            return values;
        }

        // Cleared, so that the pool does not keep the arrays of a network alive.
        private static void Return(ArraySegment<float>[] values) => ArrayPool<ArraySegment<float>>.Shared.Return(values, clearArray: true);

        private void SetInput(ArraySegment<float>[] values, int input, ArraySegment<float> numbers)
        {
            if (_given[input] >= 0)
                values[_given[input]] = numbers;
        }

        private void SetTarget(ArraySegment<float>[] values, int target, ArraySegment<float> numbers)
        {
            if (_written[target] >= 0)
                values[_written[target]] = numbers;
        }

        private void CopyTarget(ArraySegment<float>[] values, int target, ArraySegment<float> numbers)
        {
            if (_written[target] < 0)
                values[_targets[target]].AsSpan().CopyTo(numbers);
        }

        private void Work(ArraySegment<float>[] values, float[] block, int start, ReadOnlyMemory<byte>[] prepared)
        {
            foreach (var (steps, chain) in _work)
            {
                int i = steps[0];
                if (chain is not null)
                {
                    foreach (int step in steps)
                        if (_plans[step] is null)
                            values[step] = values[_inputs[step][0]];
                    chain.Compute(values, new(block, start + (int)_scratch[i], (int)chain.Scratch));
                    continue;
                }
                int[] x = _inputs[i];
                if (_plans[i] is { } plan)
                {
                    var (scratch, tiles, reads) = _sizes[i];
                    var call = new KernelCall(
                        Numbers(values, x, 0, reads), Numbers(values, x, 1, reads), Numbers(values, x, 2, reads), values[i],
                        new(block, start + (int)_scratch[i], scratch), prepared[i], D: Numbers(values, x, 3, reads));
                    plan.Setup(call);
                    Cores.Run(plan, tiles, call);
                    plan.Finish(call);
                }
                else if (_loops[i] is { } loop)
                    loop.Run(values, x, values[i], block, start + (int)_scratch[i]);
                else
                    values[i] = values[x[0]];
            }
        }

        // A prepared or unneeded input is not handed over.
        private static KernelValue Numbers(ArraySegment<float>[] values, int[] inputs, int input, byte reads)
            => (reads & (1 << input)) != 0 ? values[inputs[input]] : default(ArraySegment<float>);

        /// <summary>A loop. Its list goes back and forth between two places: a round reads one and writes the other.</summary>
        private sealed class LoopProgram(Program going, Program body)
        {
            public IEnumerable<(Tensor Node, string Kernel)> Kernels => going.Kernels.Concat(body.Kernels);

            // The second place for the list, whether to go on, and what the two programs need, which never run together.
            public long SizeFor(int list) => (long)list + 1 + Math.Max(going._size, body._size);

            public void Run(ArraySegment<float>[] values, int[] inputs, ArraySegment<float> result, float[] block, int place)
            {
                ArraySegment<float> now = result, next = new(block, place, result.Count), goOn = new(block, place + result.Count, 1);
                values[inputs[0]].AsSpan().CopyTo(now);

                int inner = place + result.Count + 1;
                var (goingValues, bodyValues) = (going.Borrow(block, inner), body.Borrow(block, inner));
                try
                {
                    for (int i = 1; i < inputs.Length; i++)
                    {
                        going.SetInput(goingValues, i, values[inputs[i]]);
                        body.SetInput(bodyValues, i, values[inputs[i]]);
                    }
                    while (Round(going, goingValues, now, goOn) is var answer && answer[0] > 0)
                    {
                        Round(body, bodyValues, now, next);
                        (now, next) = (next, now);
                    }
                }
                finally
                {
                    Return(goingValues);
                    Return(bodyValues);
                }
                if (now != result)
                    now.AsSpan().CopyTo(result);

                ArraySegment<float> Round(Program program, ArraySegment<float>[] all, ArraySegment<float> list, ArraySegment<float> output)
                {
                    program.SetInput(all, 0, list);
                    program.SetTarget(all, 0, output);
                    program.Work(all, block, inner, program._prepared);
                    program.CopyTarget(all, 0, output);
                    return output;
                }
            }
        }
    }
}
