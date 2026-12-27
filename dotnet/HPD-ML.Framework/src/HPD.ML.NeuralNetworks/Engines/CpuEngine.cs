namespace HPD.ML.NeuralNetworks;

using System.Buffers;

/// <summary>
/// The built-in engine: one operation after another, each on as many cores as it is worth. <see cref="CpuOperation"/> says what every
/// operation means, and other engines are checked against it.
/// </summary>
internal sealed class CpuEngine : IEngine
{
    public ICompiled Compile(Graph graph) => new Program(graph);

    /// <summary>
    /// Every value has its place before anything runs: in one block of memory that is borrowed for each run, or in the
    /// array of an output. So a run makes no new arrays.
    /// </summary>
    private sealed class Program : ICompiled
    {
        private readonly int[] _given;       // the step of each graph input, or -1 if nothing uses it
        private readonly int[][] _inputs;    // the steps that each step reads
        private readonly (int[] Steps, Chain? Chain)[] _work; // the steps to do in every run, alone or as a chain
        private readonly float[]?[] _fixed;  // the numbers of the steps that no input changes, worked out once
        private readonly int[] _places;      // where the numbers of each step are in the block, or -1 if they are elsewhere
        private readonly int[] _written;     // the step that writes straight into each output, or -1 if it is copied
        private readonly int[] _outputs;
        private readonly CpuOperation?[] _operations;
        private readonly LoopProgram?[] _loops;
        private readonly long[] _scratch;    // where in the block a step has room to work in
        private readonly int _size;          // how large the block is

        public Program(Graph graph)
        {
            Graph = graph;
            var steps = graph.Steps;
            var given = graph.Inputs.ToHashSet();
            var index = steps.Index().ToDictionary(s => s.Item, s => s.Index);
            _given = [.. graph.Inputs.Select(x => index.GetValueOrDefault(x, -1))];
            _inputs = [.. steps.Select(s => given.Contains(s) ? [] : s.Inputs.Select(x => index[x]).ToArray())];
            _outputs = [.. graph.Outputs.Select(x => index[x])];
            _operations = new CpuOperation?[steps.Length];
            _loops = new LoopProgram?[steps.Length];
            _fixed = new float[]?[steps.Length];
            _scratch = new long[steps.Length];

            var work = new List<int>();
            for (int i = 0; i < steps.Length; i++)
            {
                if (given.Contains(steps[i]))
                    continue;
                if (steps[i].Loop is { } loop)
                    _loops[i] = new(new(loop.Going), new(loop.Body));
                else if (steps[i].Op != Op.Reshape)
                    _operations[i] = new(steps[i]);

                if (_loops[i] is not null || _inputs[i].Any(x => _fixed[x] is null))
                    work.Add(i);
                else
                    _fixed[i] = Fixed(i);
            }
            _work = [.. Chain.Find(work, steps, _inputs)];

            // A reshape changes nothing that is stored: its numbers are those of the step before it.
            int Owner(int step)
            {
                while (_operations[step] is null && _loops[step] is null && _fixed[step] is null && _inputs[step].Length > 0)
                    step = _inputs[step][0];
                return step;
            }

            bool IsComputed(int step) => _fixed[step] is null && !given.Contains(steps[step]);

            var taken = new HashSet<int>();
            _written = [.. _outputs.Select(o => Owner(o) is var owner && IsComputed(owner) && taken.Add(owner) ? owner : -1)];

            // The last step that reads the numbers of each step. Outputs are not in the block, so nothing can take their place.
            var last = new Dictionary<int, int>();
            foreach (int i in _work.SelectMany(w => w.Steps))
                foreach (int input in _inputs[i])
                    last[Owner(input)] = i;

            var plan = new MemoryPlan();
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
                    _scratch[together[0]] = plan.Take(chain.Scratch);
                    plan.Free(_scratch[together[0]], chain.Scratch);
                }
                foreach (int x in done)
                    plan.Free(at[x], steps[x].Length);
            }

            void Place(int i, Chain? chain, HashSet<int> whole, List<int> done)
            {
                long length = steps[i].Length;
                int[] over = [.. _inputs[i].Select(Owner).Distinct().Where(x => at[x] >= 0 && last[x] == i)];
                int replaced = -1;
                if (!taken.Contains(i))
                {
                    // Numbers that are read here for the last time can be written over, one by one.
                    if (_operations[i] is { WorksInPlace: true })
                        replaced = Array.Find([.. over, -1], x => x < 0 || (steps[x].Length == length && IsReadInOrder(x)));
                    at[i] = replaced >= 0 ? at[replaced] : plan.Take(length);
                }
                if (chain is null && (_loops[i]?.SizeFor(steps[i].Length) ?? _operations[i]!.Scratch) is > 0 and var scratch)
                {
                    _scratch[i] = plan.Take(scratch);
                    plan.Free(_scratch[i], scratch);
                }
                done.AddRange(over.Where(x => x != replaced));

                // Each row of it is written over when the same row has been read. In a chain, that is too early if another row needs all of it.
                bool IsReadInOrder(int x) => !whole.Contains(x);
            }
            _size = plan.Size;
            _places = [.. at.Select(a => (int)a)];

            // Of the fixed numbers, only those that a run reads are needed from here on.
            var read = _work.SelectMany(w => w.Steps).SelectMany(i => _inputs[i].Where((_, input) => _operations[i]?.Reads(input) ?? true)).Concat(_outputs).ToHashSet();
            for (int i = 0; i < _fixed.Length; i++)
                if (!read.Contains(i))
                    _fixed[i] = null;
        }

        public Graph Graph { get; }

        public void Run(IReadOnlyList<float[]> inputs, float[][] outputs)
        {
            for (int i = 0; i < _given.Length; i++)
                if (inputs[i].Length != Graph.Inputs[i].Length)
                    throw new ArgumentException($"Input {i} is {Graph.Inputs[i]}, but got {inputs[i].Length} numbers.");

            float[] block = ArrayPool<float>.Shared.Rent(_size);
            var values = Borrow(block, 0);
            try
            {
                for (int i = 0; i < _given.Length; i++)
                    SetInput(values, i, inputs[i]);
                for (int i = 0; i < _outputs.Length; i++)
                    SetOutput(values, i, outputs[i]);
                Work(values, block, 0);
                for (int i = 0; i < _outputs.Length; i++)
                    CopyOutput(values, i, outputs[i]);
            }
            finally
            {
                Return(values);
                ArrayPool<float>.Shared.Return(block);
            }
        }

        private float[] Fixed(int step)
        {
            var tensor = Graph.Steps[step];
            if (_operations[step] is not { } operation)
                return _fixed[_inputs[step][0]]!;
            if (tensor.Op == Op.Constant)
                return tensor.Data!;
            var numbers = new float[tensor.Length];
            var plan = new MemoryPlan();
            plan.Take(operation.Scratch);
            operation.Compute(new(Numbers(0), Numbers(1), Numbers(2), numbers, new float[plan.Size]));
            return numbers;

            ArraySegment<float> Numbers(int input) => input < _inputs[step].Length ? new(_fixed[_inputs[step][input]]!) : default;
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

        private void SetOutput(ArraySegment<float>[] values, int output, ArraySegment<float> numbers)
        {
            if (_written[output] >= 0)
                values[_written[output]] = numbers;
        }

        private void CopyOutput(ArraySegment<float>[] values, int output, ArraySegment<float> numbers)
        {
            if (_written[output] < 0)
                values[_outputs[output]].AsSpan().CopyTo(numbers);
        }

        private void Work(ArraySegment<float>[] values, float[] block, int start)
        {
            foreach (var (steps, chain) in _work)
            {
                int i = steps[0];
                if (chain is not null)
                {
                    foreach (int step in steps)
                        if (_operations[step] is null)
                            values[step] = values[_inputs[step][0]];
                    chain.Compute(values, new(block, start + (int)_scratch[i], (int)chain.Scratch));
                    continue;
                }
                int[] x = _inputs[i];
                if (_operations[i] is { } operation)
                    operation.Compute(new(
                        values[x[0]], x.Length > 1 ? values[x[1]] : default, x.Length > 2 ? values[x[2]] : default, values[i],
                        new(block, start + (int)_scratch[i], (int)operation.Scratch)));
                else if (_loops[i] is { } loop)
                    loop.Run(values, x, values[i], block, start + (int)_scratch[i]);
                else
                    values[i] = values[x[0]];
            }
        }

        /// <summary>A loop. Its list goes back and forth between two places: a round reads one and writes the other.</summary>
        private sealed class LoopProgram(Program going, Program body)
        {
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
                    program.SetOutput(all, 0, output);
                    program.Work(all, block, inner);
                    program.CopyOutput(all, 0, output);
                    return output;
                }
            }
        }
    }
}
