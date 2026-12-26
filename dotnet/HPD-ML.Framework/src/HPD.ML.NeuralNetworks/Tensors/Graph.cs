namespace HPD.ML.NeuralNetworks;

/// <summary>What to compute, in an order where every step comes after its inputs.</summary>
internal sealed class Graph
{
    public Graph(Tensor[] inputs, Tensor[] outputs)
    {
        Inputs = inputs;
        Outputs = outputs;
        var known = inputs.ToHashSet();
        Steps = Order(known, t => t.Inputs, outputs);
        if (Steps.FirstOrDefault(s => s.Op is Op.Input or Op.Weight && !known.Contains(s)) is { } unknown)
            throw new InvalidOperationException(
                $"A value here was made in another step or loop, from numbers of {unknown}. It only exists there. Let that step " +
                "give it back, and pass it to Run of this one, or let the loop give it back.");
    }

    public Tensor[] Inputs { get; }
    public Tensor[] Outputs { get; }
    public Tensor[] Steps { get; }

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
