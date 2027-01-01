namespace HPD.ML.NeuralNetworks;

/// <summary>
/// How a held value changes when a run has succeeded. Kernels and engines change held values in no other way.
/// </summary>
/// <param name="Weight">Which of <see cref="Graph.Weights"/>.</param>
/// <param name="Value">The new numbers, or with <paramref name="Rows"/>, the new numbers of those rows.</param>
/// <param name="Rows">
/// The numbers of the rows that are written; the others stay. A row may be named more than once, and then with the same
/// numbers each time. Null to write all.
/// </param>
/// <param name="InPlace">
/// Whether the engine may write it while the run goes on, so that a write of a slice costs only the slice. If the run
/// fails, the numbers are then lost: all are 0. Not for weights.
/// </param>
/// <param name="Donate">
/// For weights and states: the engine may give the memory of what is there to the program, which writes the new numbers
/// over the old ones, so that a run does not need room for both. An engine that does must leave the old numbers there if
/// the guard is not finite or a check fails, and if the run fails otherwise, the held value is lost: whatever reads it
/// throws, until numbers are written into it again. An engine may ignore it.
/// </param>
/// <param name="Guard">
/// Which of the outputs, a single number, must be finite for the value to be written; -1 to always write it. So a step
/// that is not applied leaves the numbers as they were, at no cost.
/// </param>
internal sealed record Update(
    int Weight, Tensor Value, Tensor? Rows = null, bool InPlace = false, int Guard = -1, bool Donate = false);

/// <summary>
/// A gradient as an optimizer takes it. Where several devices share the rows, each has a part of its sum, which is added
/// up, and cut as the weight is kept, at this value: what comes after works on that.
/// </summary>
/// <param name="Value">The value in the step.</param>
/// <param name="Weight">Which of <see cref="Graph.Weights"/> it is the gradient of.</param>
/// <param name="When">
/// A single number: where it is 0, the step does not use the gradient, the devices need not move anything, and the value
/// may be 0 for all that reads it. So nothing that is kept may read it then. Null if it is always used.
/// </param>
internal sealed record Summed(Tensor Value, int Weight, Tensor? When = null);

/// <summary>What to compute, in an order where every step comes after its inputs.</summary>
internal sealed class Graph
{
    /// <param name="inputs">What every run is given.</param>
    /// <param name="outputs">What every run gives.</param>
    /// <param name="weights">What lasts from run to run: each is frozen when prepared, or held.</param>
    /// <param name="updates">How the held ones change.</param>
    public Graph(Tensor[] inputs, Tensor[] outputs, Tensor[]? weights = null, Update[]? updates = null)
    {
        Inputs = inputs;
        Outputs = outputs;
        Weights = weights ?? [];
        Updates = updates ?? [];
        var known = inputs.Concat(Weights).ToHashSet();
        Tensor[] wanted = [.. outputs, .. Updates.Select(u => u.Value), .. Updates.Select(u => u.Rows).OfType<Tensor>()];
        Steps = Order(known, t => t.Inputs, wanted);
        if (Steps.FirstOrDefault(s => s.Op is Op.Input or Op.Weight && !known.Contains(s)) is { } unknown)
            throw new InvalidOperationException(
                $"A value here was made in another step or loop, from numbers of {unknown}. It only exists there. Let that step " +
                "give it back, and pass it to Run of this one, or let the loop give it back.");
        foreach (var update in Updates)
            Check(update);
        if (Updates.Select(u => u.Weight).Distinct().Count() < Updates.Length)
            throw new ArgumentException("Each held value can be updated once in a run.");
    }

    private void Check(Update update)
    {
        var weight = Weights[update.Weight];
        bool fits = update.Rows is not { } rows
            ? update.Value.Sizes.SequenceEqual(weight.Sizes)
            : weight.Sizes.Length > 0 && update.Value.Sizes.SequenceEqual([rows.Length, .. weight.Sizes[1..]]);
        if (update.Guard >= 0 && (Outputs[update.Guard].Length != 1 || update.InPlace))
            throw new ArgumentException($"{Outputs[update.Guard]} cannot guard the update of {weight}.");
        if (!fits || update.Value.Type != weight.Type)
            throw new ArgumentException($"{update.Value} does not fit into {weight}.");
    }

    public Tensor[] Inputs { get; }
    public Tensor[] Outputs { get; }
    public Tensor[] Weights { get; }
    public Update[] Updates { get; }
    public Tensor[] Steps { get; }

    /// <summary>The gradients that the optimizers take, which tells several devices where to add them up.</summary>
    public Summed[] Summed { get; init; } = [];

    /// <summary>The inputs that pick lines of a table, and how many lines the smallest of these tables has.</summary>
    public Dictionary<Tensor, int> TableSizes()
    {
        var sizes = new Dictionary<Tensor, int>();
        foreach (var step in Steps.Where(s => s.Op == Op.Take))
        {
            var ids = step.Inputs[1];
            while (ids.Op is Op.Reshape or Op.Permute or Op.Broadcast)
                ids = ids.Inputs[0];
            if (ids.Op == Op.Input)
                sizes[ids] = Math.Min(step.Inputs[0].Sizes[0], sizes.GetValueOrDefault(ids, int.MaxValue));
        }
        return sizes;
    }

    /// <summary>Everything the outputs need, inputs first. It does not look behind the tensors in stop.</summary>
    public static Tensor[] Order(HashSet<Tensor> stop, Func<Tensor, IEnumerable<Tensor>> links, params Tensor[] outputs)
    {
        // Without recursion, because a network recorded by a long C# loop would overflow the stack.
        var order = new List<Tensor>();
        var seen = new HashSet<Tensor>();
        var open = new Stack<(Tensor Tensor, IEnumerator<Tensor> Links)>();

        void Visit(Tensor tensor)
        {
            if (seen.Add(tensor))
                open.Push((tensor, (stop.Contains(tensor) ? [] : links(tensor)).GetEnumerator()));
        }

        foreach (var output in outputs)
        {
            Visit(output);
            while (open.TryPeek(out var top))
            {
                if (top.Links.MoveNext())
                    Visit(top.Links.Current);
                else
                    order.Add(open.Pop().Tensor);
            }
        }
        return [.. order];
    }

    /// <summary>The same computation with some values replaced.</summary>
    public static Tensor[] Replace(Dictionary<Tensor, Tensor> values, params Tensor[] roots)
    {
        var done = new Dictionary<Tensor, Tensor>(values);
        foreach (var tensor in Order([.. values.Keys], t => t.Links, roots))
        {
            if (done.ContainsKey(tensor))
                continue;
            Tensor[] inputs = [.. tensor.Inputs.Select(i => done[i])];
            if (tensor.Links.All(x => done[x] == x))
                done[tensor] = tensor;
            else if (tensor.Custom is not { } custom)
                done[tensor] = tensor.With(inputs, null);
            else
                // What the gradient uses besides g belongs to the old computation too.
                done[tensor] = tensor.With(
                    inputs,
                    ([.. custom.Of.Select(x => done[x])], g => Replace(new(done) { [g] = g }, custom.Back(g))));
        }
        return [.. roots.Select(r => done[r])];
    }
}
