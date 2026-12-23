namespace HPD.ML.NeuralNetworks;

using System.Buffers;

/// <summary>
/// The built-in engine: one operation after another, on one core. <see cref="SimpleOperation"/> says what every
/// operation means, and other engines are checked against it.
/// </summary>
internal sealed class SimpleEngine : IEngine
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
        private readonly int[] _work;        // the steps to do in every run
        private readonly float[]?[] _fixed;  // the numbers of the steps that no input changes, worked out once
        private readonly int[] _places;      // where the numbers of each step are in the block, or -1 if they are elsewhere
        private readonly int[] _written;     // the step that writes straight into each output, or -1 if it is copied
        private readonly int[] _outputs;
        private readonly SimpleOperation?[] _operations;
        private readonly LoopProgram?[] _loops;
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
            _operations = new SimpleOperation?[steps.Length];
            _loops = new LoopProgram?[steps.Length];
            _fixed = new float[]?[steps.Length];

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
            _work = [.. work];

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
            foreach (int i in _work)
                foreach (int input in _inputs[i])
                    last[Owner(input)] = i;

            var plan = new MemoryPlan();
            var at = new long[steps.Length];
            Array.Fill(at, -1);
            foreach (int i in _work.Where(i => Owner(i) == i))
            {
                long length = steps[i].Length;
                int[] over = [.. _inputs[i].Select(Owner).Distinct().Where(x => at[x] >= 0 && last[x] == i)];
                int replaced = -1;
                if (!taken.Contains(i))
                {
                    // Numbers that are read here for the last time can be written over, one by one.
                    if (_operations[i] is { WorksInPlace: true })
                        replaced = Array.Find([.. over, -1], x => x < 0 || steps[x].Length == length);
                    at[i] = replaced >= 0 ? at[replaced] : plan.Take(length);
                }
                if (_loops[i] is { } loop)
                {
                    long extra = loop.SizeFor(steps[i].Length);
                    loop.Place = plan.Take(extra);
                    plan.Free(loop.Place, extra);
                }
                foreach (int x in over.Where(x => x != replaced))
                    plan.Free(at[x], steps[x].Length);
            }
            _size = plan.Size;
            _places = [.. at.Select(a => (int)a)];

            // Of the fixed numbers, only those that a run reads are needed from here on.
            var read = _work.SelectMany(i => _inputs[i]).Concat(_outputs).ToHashSet();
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
            operation.Compute(Numbers(0), Numbers(1), Numbers(2), numbers);
            return numbers;

            float[]? Numbers(int input) => input < _inputs[step].Length ? _fixed[_inputs[step][input]] : null;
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
            foreach (int i in _work)
            {
                int[] x = _inputs[i];
                if (_operations[i] is { } operation)
                    operation.Compute(values[x[0]], x.Length > 1 ? values[x[1]] : default, x.Length > 2 ? values[x[2]] : default, values[i]);
                else if (_loops[i] is { } loop)
                    loop.Run(values, x, values[i], block, start);
                else
                    values[i] = values[x[0]];
            }
        }

        /// <summary>A loop. Its list goes back and forth between two places: a round reads one and writes the other.</summary>
        private sealed class LoopProgram(Program going, Program body)
        {
            /// <summary>Where its own part of the block is.</summary>
            public long Place { get; set; }

            // The second place for the list, whether to go on, and what the two programs need, which never run together.
            public long SizeFor(int list) => (long)list + 1 + Math.Max(going._size, body._size);

            public void Run(ArraySegment<float>[] values, int[] inputs, ArraySegment<float> result, float[] block, int start)
            {
                int place = start + (int)Place;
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
