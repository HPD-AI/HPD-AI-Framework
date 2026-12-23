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
                $"The network uses numbers of {unknown} that are not known here. Keep every layer and weight in a field of its " +
                "network, and do not use a value outside the step or loop that made it.");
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
        foreach (var tensor in Order([.. values.Keys], t => t.Custom is { } c ? t.Inputs.Concat(c.Of) : t.Inputs, roots))
        {
            if (done.ContainsKey(tensor))
                continue;
            Tensor[] inputs = [.. tensor.Inputs.Select(i => done[i])];
            done[tensor] = inputs.SequenceEqual(tensor.Inputs)
                ? tensor
                : tensor.With(inputs, tensor.Custom is { } c ? ([.. c.Of.Select(x => done[x])], c.Back) : null);
        }
        return [.. roots.Select(r => done[r])];
    }
}
