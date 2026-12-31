namespace HPD.ML.NeuralNetworks;

/// <summary>
/// How a step runs: programs, each for a group of the engine's devices, and the numbers that go from one to another, in
/// an order in which each program comes after those it takes numbers from. All updates of the held values are made
/// after the last program, and only if every one has succeeded.
/// </summary>
internal sealed class Plan
{
    /// <param name="graph">The whole step: what every run is given and gives, what lasts, and how that changes.</param>
    public Plan(Graph graph, params GroupProgram[] programs)
    {
        (Graph, Programs) = (graph, programs);
        Check();
    }

    public Graph Graph { get; }

    public GroupProgram[] Programs { get; }

    /// <summary>
    /// Whether a run must give the same bits as another run of the same numbers. An engine whose arithmetic is faster
    /// without that may use it where this is false; the others give the same bits either way.
    /// </summary>
    public bool Repeatable { get; init; } = true;

    /// <summary>One program for the whole step, on the devices of the mesh.</summary>
    /// <param name="graph">The step.</param>
    /// <param name="mesh">The devices that run it. Null: one.</param>
    /// <param name="roles">What each input is. Null: none has rows that can be shared.</param>
    /// <param name="weights">How each weight is placed. Null: each device has all of every one.</param>
    /// <param name="devices">The engine's number of each. Null: the first so many.</param>
    /// <param name="rows">The direction of the mesh that the rows are shared along, or -1 for none.</param>
    /// <param name="repeatable">See <see cref="Repeatable"/>.</param>
    public static Plan On(
        Graph graph, Mesh? mesh = null, Role[]? roles = null, Placed[]? weights = null, int[]? devices = null, int rows = Mesh.Data,
        bool repeatable = true)
    {
        mesh ??= new(1);
        return new(graph, new GroupProgram(
            graph, devices ?? [.. Enumerable.Range(0, mesh.Devices)], mesh, roles, weights,
            [.. graph.Inputs.Select((_, i) => new Source(Source.Step, i))],
            [.. Enumerable.Range(0, graph.Weights.Length)], [.. Enumerable.Range(0, graph.Outputs.Length)], rows))
            { Repeatable = repeatable };
    }

    public static implicit operator Plan(Graph graph) => On(graph);

    /// <summary>The step, of a plan that is one program on the first device: all that an engine for one device runs.</summary>
    public Graph Alone()
        => Programs is [{ Devices: [0] } only] && only.Graph == Graph
            ? Graph
            : throw new NotSupportedException("This engine runs one program on one device.");

    private void Check()
    {
        var given = new bool[Graph.Outputs.Length];
        var updated = new bool[Graph.Weights.Length];
        for (int p = 0; p < Programs.Length; p++)
        {
            var program = Programs[p];
            if (program.Mesh.Devices != program.Devices.Length || program.Devices.Distinct().Count() != program.Devices.Length)
                throw new ArgumentException($"Program {p} has a mesh of {program.Mesh} on {program.Devices.Length} devices.");
            var graph = program.Graph;
            if (program.From.Length != graph.Inputs.Length || program.Weights.Length != graph.Weights.Length
                                                          || program.Gives.Length != graph.Outputs.Length)
                throw new ArgumentException($"Program {p} does not say where all its numbers come from and go to.");
            for (int i = 0; i < program.From.Length; i++)
            {
                var (from, index) = program.From[i];
                if (from >= p)
                    throw new ArgumentException($"Program {p} takes numbers from one that does not come before it.");
                var source = from == Source.Step ? Graph.Inputs[index] : Programs[from].Graph.Outputs[index];
                if (!source.Sizes.SequenceEqual(graph.Inputs[i].Sizes) || source.Type != graph.Inputs[i].Type)
                    throw new ArgumentException($"Input {i} of program {p} is {graph.Inputs[i]}, but gets {source}.");
            }
            for (int i = 0; i < program.Weights.Length; i++)
                if (!graph.Weights[i].Sizes.SequenceEqual(Graph.Weights[program.Weights[i]].Sizes))
                    throw new ArgumentException($"Weight {i} of program {p} is not that of the step.");
            foreach (var update in graph.Updates)
            {
                if (updated[program.Weights[update.Weight]])
                    throw new ArgumentException("Two programs change one held value.");
                updated[program.Weights[update.Weight]] = true;
            }
            for (int i = 0; i < program.Gives.Length; i++)
                if (program.Gives[i] is >= 0 and var output)
                {
                    if (given[output] || !graph.Outputs[i].Sizes.SequenceEqual(Graph.Outputs[output].Sizes))
                        throw new ArgumentException($"Output {output} of the step is given twice, or in another shape.");
                    given[output] = true;
                }
        }
        if (given.Contains(false) || updated.Count(u => u) != Graph.Updates.Length)
            throw new ArgumentException("The programs do not give all that the step gives, or do not change what it changes.");
    }
}

/// <summary>What each device of one group runs.</summary>
/// <param name="Graph">What the group computes, on whole values: the engine plans how its devices share it.</param>
/// <param name="Devices">Which of the engine's devices, in the order of the mesh.</param>
/// <param name="Mesh">How they are arranged.</param>
/// <param name="Roles">What each input of the graph is. Null: none has rows that can be shared.</param>
/// <param name="Placed">How each weight of the graph is placed. Null: each device has all of every one.</param>
/// <param name="From">Where each input of the graph comes from.</param>
/// <param name="Weights">Which held value of the step each weight of the graph is.</param>
/// <param name="Gives">Which output of the step each output of the graph is, or -1 if it only goes to later programs.</param>
/// <param name="Rows">The direction of the mesh that the rows are shared along, or -1 for none.</param>
internal sealed record GroupProgram(
    Graph Graph, int[] Devices, Mesh Mesh, Role[]? Roles, Placed[]? Placed, Source[] From, int[] Weights, int[] Gives,
    int Rows = Mesh.Data);

/// <summary>Where a program's input comes from. One that names another program is a transfer between their devices.</summary>
/// <param name="Program">The program that gives it, or <see cref="Step"/> for an input of the whole step.</param>
/// <param name="Index">Which of its outputs, or which input of the step.</param>
internal readonly record struct Source(int Program, int Index)
{
    public const int Step = -1;
}
