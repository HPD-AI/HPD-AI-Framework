namespace HPD.ML.NeuralNetworks;

/// <summary>
/// The built-in engine: one operation after another, on one core. <see cref="SimpleOperations"/> says what every
/// operation means, and other engines are checked against it.
/// </summary>
internal sealed class SimpleEngine : IEngine
{
    public ICompiled Compile(Graph graph) => new Program(graph);

    private sealed class Program : ICompiled
    {
        private readonly Graph _graph;
        private readonly int[] _given;       // the step of each graph input, or -1 if nothing uses it
        private readonly int[][] _inputs;    // the steps that each step reads
        private readonly int[][] _finished;  // the steps whose numbers nothing needs after this one
        private readonly int[] _outputs;
        private readonly bool[] _copied;     // the outputs whose array also belongs to something else
        private readonly float[]?[] _fixed;  // the numbers of the steps that no input changes, worked out once
        private readonly Dictionary<Tensor, (Program Going, Program Body)> _loops;

        public Program(Graph graph)
        {
            _graph = graph;
            var given = graph.Inputs.ToHashSet();
            var index = graph.Steps.Index().ToDictionary(s => s.Item, s => s.Index);
            _given = [.. graph.Inputs.Select(x => index.GetValueOrDefault(x, -1))];
            _inputs = [.. graph.Steps.Select(s => given.Contains(s) ? [] : s.Inputs.Select(x => index[x]).ToArray())];
            _outputs = [.. graph.Outputs.Select(x => index[x])];
            _loops = graph.Steps.Where(s => s.Loop is not null && !given.Contains(s))
                .ToDictionary(s => s, s => (new Program(s.Loop!.Going), new Program(s.Loop.Body)));

            _fixed = new float[]?[graph.Steps.Length];
            for (int i = 0; i < _fixed.Length; i++)
                if (!given.Contains(graph.Steps[i]) && graph.Steps[i].Loop is null && _inputs[i].All(x => _fixed[x] is not null))
                    _fixed[i] = Compute(graph.Steps[i], [.. _inputs[i].Select(x => _fixed[x]!)]);

            var last = new Dictionary<int, int>();
            for (int i = 0; i < _inputs.Length; i++)
                foreach (int input in _inputs[i])
                    last[input] = i;
            var finished = last.Where(p => !_outputs.Contains(p.Key)).ToLookup(p => p.Value, p => p.Key);
            _finished = [.. Enumerable.Range(0, _inputs.Length).Select(i => finished[i].ToArray())];

            var owners = new HashSet<Tensor>();
            _copied = [.. graph.Outputs.Select(x =>
            {
                // These two may hand on the array they were given.
                while (!given.Contains(x) && x.Op is Op.Reshape or Op.While)
                    x = x.Inputs[0];
                return given.Contains(x) || _fixed[index[x]] is not null || !owners.Add(x);
            })];
        }

        public float[][] Run(IReadOnlyList<float[]> inputs)
        {
            float[]?[] values = [.. _fixed];
            for (int i = 0; i < _given.Length; i++)
            {
                if (inputs[i].Length != _graph.Inputs[i].Length)
                    throw new ArgumentException($"Input {i} is {_graph.Inputs[i]}, but got {inputs[i].Length} numbers.");
                if (_given[i] >= 0)
                    values[_given[i]] = inputs[i];
            }

            for (int i = 0; i < values.Length; i++)
            {
                values[i] ??= Compute(_graph.Steps[i], [.. _inputs[i].Select(x => values[x]!)]);
                foreach (int finished in _finished[i])
                    values[finished] = null;
            }
            return [.. _outputs.Select((x, i) => _copied[i] ? [.. values[x]!] : values[x]!)];
        }

        private float[] Compute(Tensor step, float[][] x)
        {
            if (step.Op != Op.While)
                return SimpleOperations.Compute(step, x);

            var (going, body) = _loops[step];
            float[][] now = [.. x];
            while (going.Run(now)[0][0] > 0)
                now[0] = body.Run(now)[0];
            return now[0];
        }
    }
}
