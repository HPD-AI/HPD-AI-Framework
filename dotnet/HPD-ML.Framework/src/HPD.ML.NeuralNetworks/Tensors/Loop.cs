namespace HPD.ML.NeuralNetworks;

/// <summary>
/// A loop on one list of numbers. Inputs of both graphs: that list, then everything used from outside.
/// </summary>
internal sealed record Loop(Graph Going, Graph Body, int Max)
{
    /// <summary>
    /// Records a loop. By custom the list ends with the number of rounds so far, which body must count up and going
    /// must compare with max.
    /// </summary>
    public static Tensor Run(Tensor start, int max, Func<Tensor, Tensor> going, Func<Tensor, Tensor> body)
    {
        var list = new Tensor(Op.Input, start.Sizes);
        var (go, next) = Recording.InLoop(() => (going(list), body(list)));

        var inside = new HashSet<Tensor> { list };
        foreach (var tensor in Graph.Order([list], t => t.Links, go, next))
            if (tensor.Links.Any(inside.Contains))
                inside.Add(tensor);

        // Whatever does not depend on the round is computed once, before the loop.
        Tensor[] outside =
        [
            .. inside.Where(t => t != list).SelectMany(t => t.Links).Append(go).Append(next)
                .Where(t => !inside.Contains(t) && t.Op is not (Op.Fill or Op.Constant)).Distinct()
        ];
        return new(Op.While, start.Sizes, [start, .. outside])
        {
            Loop = new(new([list, .. outside], [go]), new([list, .. outside], [next]), max)
        };
    }

    /// <summary>
    /// The gradient g of a loop, for each of its inputs that needs one. It goes through the rounds backwards, and is
    /// two more loops, so an engine needs nothing extra.
    /// </summary>
    public static IEnumerable<(Tensor To, Tensor Part)> Gradient(Tensor loop, Tensor g, Func<Tensor, bool> needed)
    {
        var (going, body, max) = loop.Loop!;
        int length = loop.Length;
        Tensor[] outside = loop.Inputs[1..];
        int[] used = [.. Enumerable.Range(0, outside.Length).Where(i => needed(outside[i]))];

        Dictionary<Tensor, Tensor> At(Tensor list)
        {
            var values = new Dictionary<Tensor, Tensor> { [going.Inputs[0]] = list, [body.Inputs[0]] = list };
            for (int i = 0; i < outside.Length; i++)
                values[body.Inputs[i + 1]] = outside[i];
            return values;
        }

        var (rounds, count) = Remember(loop, At);

        // One round backwards, recorded once and then used for every round.
        var gOfRound = new Tensor(Op.Input, [length]);
        var parts = Gradients.Core(
            Tensor.Sum(body.Outputs[0] * gOfRound), [body.Inputs[0], .. used.Select(i => body.Inputs[i + 1])]);
        Tensor[] pieces =
        [
            .. used.Select(i => body.Inputs[i + 1]).Prepend(body.Inputs[0])
                .Select(x => Tensor.Reshape(parts.GetValueOrDefault(x) ?? Tensor.Fill(0, x.Sizes), -1))
        ];

        // The list: g, the rounds still to go back, the sums for everything used from outside, the rounds gone back.
        int total = used.Sum(i => outside[i].Length);
        var start = Tensor.Concat(0, [g, count, .. total > 0 ? [Tensor.Fill(0, total)] : Array.Empty<Tensor>(), Tensor.Fill(0, 1)]);
        var back = Run(start, max, list => Tensor.Slice(list, 0, length, 1), list =>
        {
            var round = Tensor.Slice(list, 0, length, 1) - 1f;
            var values = At(Tensor.Reshape(Tensor.Take(rounds, round), length));
            values[gOfRound] = Tensor.Slice(list, 0, 0, length);
            var now = Graph.Replace(values, pieces);
            var gone = Tensor.Slice(list, 0, list.Length - 1, 1) + 1f;
            return total == 0
                ? Tensor.Concat(0, now[0], round, gone)
                : Tensor.Concat(0, now[0], round, Tensor.Slice(list, 0, length + 1, total) + Tensor.Concat(0, now[1..]), gone);
        });

        yield return (loop.Inputs[0], Tensor.Slice(back, 0, 0, length));
        int at = length + 1;
        foreach (int i in used)
        {
            yield return (outside[i], Tensor.Reshape(Tensor.Slice(back, 0, at, outside[i].Length), outside[i].Sizes));
            at += outside[i].Length;
        }
    }

    /// <summary>Runs the loop again, and gives the list before every round, one per line, and the number of rounds.</summary>
    private static (Tensor Rounds, Tensor Count) Remember(Tensor loop, Func<Tensor, Dictionary<Tensor, Tensor>> at)
    {
        var (going, body, max) = loop.Loop!;
        int length = loop.Length;
        if ((long)max * length + length > Array.MaxLength)
            throw new ArgumentException(
                $"A gradient through While remembers every round, and max is {max}: with {length} numbers per round, that is more " +
                "than memory can hold. Make max smaller.");
        int kept = max * length;

        // The list: a line for every possible round, then the list of the loop itself, which ends with its count.
        var all = Run(Tensor.Concat(0, Tensor.Fill(0, kept), loop.Inputs[0]), max,
            list => Graph.Replace(at(Tensor.Slice(list, 0, kept, length)), going.Outputs)[0],
            list =>
            {
                var now = Tensor.Slice(list, 0, kept, length);
                var line = new Tensor(Op.AddAt, [max, length], [Tensor.Reshape(now, 1, length), Tensor.Slice(now, 0, length - 1, 1)]);
                return Tensor.Concat(0,
                    Tensor.Slice(list, 0, 0, kept) + Tensor.Reshape(line, -1), Graph.Replace(at(now), body.Outputs)[0]);
            });
        return (Tensor.Reshape(Tensor.Slice(all, 0, 0, kept), max, length), Tensor.Slice(all, 0, kept + length - 1, 1));
    }
}
