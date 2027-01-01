namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Rewrites a recorded step so that some values are made again where they are read, instead of being kept: those of the
/// parts that a placement says to recompute, and weights that are put together from pieces.
/// </summary>
/// <remarks>
/// Only the recorded graph changes, and no C# runs again. So the same inputs give the same numbers, the random ones too,
/// which are inputs of the step; and what a step writes is computed from the first values, once. A value that is made
/// again reads what it is made of through <see cref="Tensor.After"/>, which waits for the gradient that needs it: without
/// that a compiler sees one calculation twice, does it once and keeps the result.
/// </remarks>
internal static class Recomputing
{
    /// <param name="parts">The modules whose values are not kept from the forward to the backward pass.</param>
    /// <param name="pieces">Of each weight, whether it is kept in pieces and put together to be computed with. Or null.</param>
    public static Graph Apply(Graph graph, IReadOnlySet<Module> parts, bool[]? pieces = null)
    {
        if (parts.Count > 0)
        {
            int levels = graph.Steps.Select(s => Around(s, parts).Count).DefaultIfEmpty(0).Max();
            // The outer parts first: what they make again is then made again once more for the parts inside them.
            for (int level = 0; level < levels; level++)
                graph = Level(graph, parts, level);
        }
        return pieces is not null && pieces.Contains(true) ? Regather(graph, pieces) : graph;
    }

    /// <summary>The calls of recomputed parts that a value was made in, the outermost first.</summary>
    private static List<Scope> Around(Tensor tensor, IReadOnlySet<Module> parts)
    {
        var around = new List<Scope>();
        for (var scope = tensor.Scope; scope is not null; scope = scope.Parent)
            if (parts.Contains(scope.Module))
                around.Add(scope);
        around.Reverse();
        return around;
    }

    // A number that is written into the program is nobody's to keep.
    private static bool Written(Tensor t) => t.Op is Op.Fill or Op.Constant;

    private static Graph Level(Graph graph, IReadOnlySet<Module> parts, int level)
    {
        var owner = new Dictionary<Tensor, Scope?>();
        Scope? Part(Tensor t)
        {
            if (!owner.TryGetValue(t, out var part))
            {
                var around = Written(t) ? null : Around(t, parts);
                owner[t] = part = around is not null && around.Count > level ? around[level] : null;
            }
            return part;
        }

        var targets = Targets(graph);
        // What leaves a part, to what comes after it, is kept as any value is; the rest of it is not.
        var leaves = new HashSet<Tensor>(targets);
        var users = new Dictionary<Tensor, List<Tensor>>();
        foreach (var step in graph.Steps)
            foreach (var input in step.Inputs)
            {
                if (!users.TryGetValue(input, out var all))
                    users[input] = all = [];
                all.Add(step);
                if (!step.IsBackward && Part(input) is { } part && Part(step) != part)
                    leaves.Add(input);
            }
        Scope? Lost(Tensor t) => !t.IsBackward && !leaves.Contains(t) ? Part(t) : null;

        // The steps of the backward pass that read what is no longer there, and of which calls.
        var needs = new Dictionary<Tensor, Scope[]>();
        var order = new List<Scope>();
        foreach (var step in graph.Steps.Where(s => s.IsBackward))
        {
            var lost = step.Inputs.Select(Lost).OfType<Scope>().Distinct().ToArray();
            if (lost.Length == 0)
                continue;
            needs[step] = lost;
            order.AddRange(lost.Where(p => !order.Contains(p)));
        }
        if (order.Count == 0)
            return graph;

        // What the values of each call are made again after: the gradient that arrives there, and what the backward pass
        // of the part it comes from leaves behind, so that two parts are not held together.
        var waits = order.ToDictionary(p => p, _ => new List<Tensor>());
        IEnumerable<Tensor> Before(Tensor t)
            => needs.TryGetValue(t, out var lost) ? t.Inputs.Concat(lost.SelectMany(p => waits[p])) : t.Inputs;

        bool Reaches(Tensor from, Func<Tensor, bool> what)
        {
            var seen = new HashSet<Tensor>();
            var open = new Stack<Tensor>([from]);
            while (open.TryPop(out var t))
            {
                if (what(t))
                    return true;
                foreach (var input in Before(t))
                    if (seen.Add(input))
                        open.Push(input);
            }
            return false;
        }

        var exits = new Dictionary<Scope, List<Tensor>>();
        foreach (var step in graph.Steps.Where(s => s.IsBackward && !Written(s)))
            if (Part(step) is { } part
                && (targets.Contains(step) || users.TryGetValue(step, out var all) && all.Any(u => Part(u) != part)))
            {
                if (!exits.TryGetValue(part, out var found))
                    exits[part] = found = [];
                found.Add(step);
            }

        foreach (var call in order)
        {
            var backward = graph.Steps.Where(
                s => s.IsBackward && (Part(s) == call || needs.TryGetValue(s, out var lost) && lost.Contains(call))).ToHashSet();
            var incoming = backward.SelectMany(s => s.Inputs)
                .Where(g => g.IsBackward && Part(g) != call && !Written(g)).Distinct().ToList();

            var candidates = new List<Tensor>(incoming);
            // A gradient that does not depend on what the call made, such as that of a sum, says nothing about when.
            if (!incoming.Any(g => Reaches(g, t => !t.IsBackward && Part(t) == call)))
                candidates.AddRange(graph.Steps.Where(s => !s.IsBackward && Part(s) == call && leaves.Contains(s)));

            // The parts that the gradient comes from.
            var seen = new HashSet<Tensor>();
            var open = new Stack<Tensor>(incoming);
            var later = new List<Scope>();
            while (open.TryPop(out var g))
                if (Part(g) is { } other && other != call)
                {
                    if (!later.Contains(other))
                        later.Add(other);
                }
                else
                    foreach (var input in g.Inputs)
                        if (input.IsBackward && seen.Add(input))
                            open.Push(input);
            foreach (var other in later)
                candidates.AddRange(exits.GetValueOrDefault(other) ?? []);

            // Waiting for what comes after would be a circle.
            foreach (var one in candidates.Distinct())
                if (!Reaches(one, t => t.IsBackward && needs.TryGetValue(t, out var lost) && lost.Contains(call)))
                    waits[call].Add(one);
        }

        var made = new Dictionary<Tensor, Tensor>();
        Tensor Now(Tensor t) => made.GetValueOrDefault(t, t);

        var again = new Dictionary<(Tensor, Scope), Tensor>();
        var read = new Dictionary<(Tensor, Scope), Tensor>();
        Tensor Read(Tensor t, Scope call)
        {
            if (Written(t))
                return Now(t);
            if (!read.TryGetValue((t, call), out var value))
                read[(t, call)] = value = Waiting(Now(t), [.. waits[call].Select(Now)]);
            return value;
        }

        Tensor Again(Tensor wanted, Scope call)
        {
            if (!again.ContainsKey((wanted, call)))
                // Without recursion, as a part may be a long chain of steps.
                foreach (var t in Graph.Order([], x => x.Inputs.Where(i => Lost(i) == call), wanted))
                    if (!again.ContainsKey((t, call)))
                        again[(t, call)] = t.With([.. t.Inputs.Select(i => Lost(i) == call ? again[(i, call)] : Read(i, call))], null);
            return again[(wanted, call)];
        }

        foreach (var step in Graph.Order([.. graph.Inputs, .. graph.Weights], Before, [.. graph.Steps]))
        {
            var lost = needs.GetValueOrDefault(step);
            Tensor[] inputs =
            [
                .. step.Inputs.Select(i => lost is not null && Lost(i) is { } call && lost.Contains(call) ? Again(i, call) : Now(i))
            ];
            if (!inputs.SequenceEqual(step.Inputs))
                made[step] = step.With(inputs, null);
        }
        return Rebuilt(graph, Now);
    }

    private static HashSet<Tensor> Targets(Graph graph)
        => [.. graph.Outputs, .. graph.Updates.Select(u => u.Value), .. graph.Updates.Select(u => u.Rows).OfType<Tensor>()];

    private static Graph Rebuilt(Graph graph, Func<Tensor, Tensor> now)
        => new(
            graph.Inputs, [.. graph.Outputs.Select(now)], graph.Weights,
            [.. graph.Updates.Select(u => u with { Value = now(u.Value), Rows = u.Rows is { } rows ? now(rows) : null })])
        {
            Summed = [.. graph.Summed.Select(s => s with { Value = now(s.Value), When = s.When is { } when ? now(when) : null })]
        };

    // It belongs to no call, so that it is never taken for a value of a part.
    private static Tensor Waiting(Tensor x, Tensor[] earlier)
    {
        using var outside = ScopeExit.Outside();
        return Tensor.After(x, earlier);
    }

    // Another way to read the numbers of a weight, which costs nothing to do again.
    private static bool Reads(Tensor t) => t.Inputs.Length == 1 && t.Op is Op.Reshape or Op.Permute or Op.Slice or Op.Widen;

    /// <summary>
    /// Each use of a weight that is kept in pieces reads it through a value of its own, so that what is put together for
    /// one use is let go after it, and put together again for the next, such as for the backward pass.
    /// </summary>
    private static Graph Regather(Graph graph, bool[] pieces)
    {
        // Not one number for each of an axis, such as a bias: keeping that costs next to nothing.
        var kept = graph.Weights.Where((w, i) => pieces[i] && w.Sizes.Count(size => size > 1) > 1).ToHashSet();
        // Of a weight in 8 or 4 bits it is the floats that it stands for that wait, as only they can.
        var apart = kept.Where(w => w.Type == ElementType.Float32)
            .Concat(graph.Steps.Where(s => s.Op == Op.Widen && kept.Contains(s.Inputs[0]))).ToHashSet();
        if (apart.Count == 0)
            return graph;
        var of = new Dictionary<Tensor, Tensor>();
        foreach (var weight in apart)
            of[weight] = weight;
        foreach (var step in graph.Steps)
            if (Reads(step) && of.TryGetValue(step.Inputs[0], out var weight))
                of[step] = weight;

        var made = new Dictionary<Tensor, Tensor>();
        Tensor Now(Tensor t) => made.GetValueOrDefault(t, t);
        var copies = new Dictionary<(Tensor Weight, Scope? Scope, bool Backward, Tensor? After), Tensor>();
        Tensor From(Tensor read, Tensor weight, Tensor copy)
            => read == weight ? copy : read.With([From(read.Inputs[0], weight, copy)], null);

        foreach (var step in graph.Steps)
        {
            if (of.TryGetValue(step, out var root) && root != step)
                continue;
            // A step that is only waited for by others is not a use.
            Tensor[] computed =
                [.. step.Inputs.Where(i => !of.ContainsKey(i) && i.Op is not (Op.Input or Op.Weight) && !Written(i))];
            var after = computed.FirstOrDefault();
            Tensor[] inputs =
            [
                .. step.Inputs.Select(i =>
                {
                    if (!of.TryGetValue(i, out var weight) || step.Op == Op.Reshape && step.Inputs.Length > 1)
                        return Now(i);
                    var use = (weight, step.Scope, step.IsBackward, after);
                    if (!copies.TryGetValue(use, out var copy))
                        // It waits for what it is computed with, so that no compiler puts all of them together at the
                        // start: what nothing is computed with yet reads the weight as it is.
                        copies[use] = copy = computed.Length == 0 ? weight : Waiting(weight, [.. computed.Select(Now)]);
                    return copy == weight ? i : From(i, weight, copy);
                })
            ];
            if (!inputs.SequenceEqual(step.Inputs))
                made[step] = step.With(inputs, null);
        }
        // An output or new number that reads a weight as it is keeps reading it.
        return Rebuilt(graph, Now);
    }
}
