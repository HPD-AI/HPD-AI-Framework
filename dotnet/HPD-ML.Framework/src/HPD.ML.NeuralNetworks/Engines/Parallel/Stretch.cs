namespace HPD.ML.NeuralNetworks;

/// <summary>
/// A piece of one device's program that runs as a program of its own, so that a weight which is kept in the computer's
/// memory is on the device only while the pieces that read it run. A device's memory holds the arguments of a program for
/// as long as it runs, so that is the only way every engine can let go of one: copy it there, run what needs it, free it.
/// </summary>
/// <param name="Steps">What it computes, in order.</param>
/// <param name="Takes">What it is given: inputs and weights of the whole, and what earlier stretches made.</param>
/// <param name="Gives">What it gives: what later stretches take, and outputs and new numbers of the whole.</param>
/// <param name="Waits">For each step that waits for others (<see cref="Tensor.After"/>), those of them made in this one.</param>
internal sealed record Stretch(Tensor[] Steps, Tensor[] Takes, Tensor[] Gives, IReadOnlyDictionary<Tensor, Tensor[]> Waits)
{
    /// <summary>
    /// What the engine holds of another stretch's values in the computer's memory between the stretches: new numbers of
    /// weights that are kept there, and gradients of them that the next stretch does not read.
    /// </summary>
    public HashSet<Tensor> Aside { get; init; } = [];

    // What only says how to read other numbers, or costs nothing to make again. It is made in each stretch that reads it,
    // so that it is not carried from one to another. So is what puts a weight together from pieces.
    private static bool Again(Tensor t, Dictionary<Tensor, bool> ofWeights)
        => t.Op is Op.Fill or Op.Constant or Op.Reshape or Op.Permute or Op.Broadcast or Op.Slice or Op.Widen
           || t.Op is Op.Move or Op.Clear && ofWeights.GetValueOrDefault(t);

    /// <summary>
    /// Cuts a program into stretches, in an order that takes each host weight's uses together. Null if it is one: no
    /// weight that it reads is in the computer's memory, or all of them may be on the device at once.
    /// </summary>
    /// <param name="graph">What one device runs.</param>
    /// <param name="host">Of each of its weights, whether it is kept in the computer's memory.</param>
    /// <param name="floor">The fewest bytes of such weights that may be on the device at once.</param>
    public static Stretch[]? Cut(Graph graph, bool[] host, long floor)
    {
        if (!host.Contains(true))
            return null;
        static long Bytes(Tensor t) => (long)t.Length * sizeof(float);
        var away = graph.Weights.Where((_, i) => host[i]).ToHashSet();
        var leaves = graph.Inputs.Concat(graph.Weights).ToHashSet();

        var ofWeights = new Dictionary<Tensor, bool>();
        foreach (var weight in graph.Weights)
            ofWeights[weight] = true;
        foreach (var t in graph.Steps.Where(t => !leaves.Contains(t)))
            ofWeights[t] = t.Inputs.Length > 0 && (ofWeights.GetValueOrDefault(t.Inputs[0]))
                           && t.Op is Op.Reshape or Op.Permute or Op.Broadcast or Op.Slice or Op.Widen or Op.Move or Op.Clear;
        bool Cheap(Tensor t) => !leaves.Contains(t) && Again(t, ofWeights);

        // The values that a step reads, through those that are made again: of a step that waits, only its first.
        var data = new Dictionary<Tensor, Tensor[]>();
        // And all that must have been computed before it, the waited for included.
        var deps = new Dictionary<Tensor, Tensor[]>();
        Tensor[] Read(Tensor t) => Cheap(t) ? data[t] : [t];
        Tensor[] Follows(Tensor t) => Cheap(t) ? deps[t] : leaves.Contains(t) ? [] : [t];
        var work = new List<Tensor>();
        var after = new HashSet<Tensor>(); // what depends on the backward pass, such as the optimizer's math
        foreach (var t in graph.Steps.Where(t => !leaves.Contains(t)))
        {
            bool waits = t.Op == Op.Reshape && t.Inputs.Length > 1;
            data[t] = [.. (waits ? t.Inputs.Take(1) : t.Inputs).SelectMany(Read).Distinct()];
            deps[t] = [.. t.Inputs.SelectMany(Follows).Distinct()];
            if (t.IsBackward || t.Inputs.Any(after.Contains))
                after.Add(t);
            if (!Cheap(t))
                work.Add(t);
        }

        Tensor[] Needed(Tensor t) => [.. data[t].Where(away.Contains)];
        long window = Math.Max(floor, work.Select(t => Needed(t).Sum(Bytes)).DefaultIfEmpty(0).Max());
        // Targets that are made again count too: they are read at the end.
        Tensor[] targets =
        [
            .. graph.Outputs, .. graph.Updates.Select(u => u.Value), .. graph.Updates.Select(u => u.Rows).OfType<Tensor>()
        ];
        var read = work.SelectMany(Needed).Concat(targets.SelectMany(t => leaves.Contains(t) ? [t] : Read(t)).Where(away.Contains));
        if (read.Distinct().Sum(Bytes) <= window)
            return null;

        // Orders the steps: first whatever needs no other weight than is there already, then what finishes the
        // optimizer's work, then the rest, each in the order in which it was written.
        var waiting = new Dictionary<Tensor, int>();
        var users = new Dictionary<Tensor, List<Tensor>>();
        var ready = new SortedSet<int>();
        var at = new Dictionary<Tensor, int>();
        for (int i = 0; i < work.Count; i++)
        {
            at[work[i]] = i;
            waiting[work[i]] = deps[work[i]].Length;
            foreach (var before in deps[work[i]])
            {
                if (!users.TryGetValue(before, out var all))
                    users[before] = all = [];
                all.Add(work[i]);
            }
            if (deps[work[i]].Length == 0)
                ready.Add(i);
        }

        var cuts = new List<List<Tensor>> { new() };
        var there = new HashSet<Tensor>();
        long held = 0;
        while (ready.Count > 0)
        {
            int best = -1, rank = 3;
            foreach (int i in ready)
            {
                int of = Needed(work[i]).All(there.Contains) ? 0 : !work[i].IsBackward && after.Contains(work[i]) ? 1 : 2;
                if (of < rank)
                    (best, rank) = (i, of);
                if (rank == 0)
                    break;
            }
            var step = work[best];
            ready.Remove(best);
            var more = Needed(step).Where(w => !there.Contains(w)).ToArray();
            if (more.Length > 0 && held + more.Sum(Bytes) > window && cuts[^1].Count > 0)
            {
                cuts.Add([]);
                there.Clear();
                held = 0;
                more = Needed(step);
            }
            there.UnionWith(more);
            held += more.Sum(Bytes);
            cuts[^1].Add(step);
            foreach (var next in users.GetValueOrDefault(step) ?? [])
                if (--waiting[next] == 0)
                    ready.Add(at[next]);
        }

        var cutOf = new Dictionary<Tensor, int>();
        for (int c = 0; c < cuts.Count; c++)
            foreach (var step in cuts[c])
                cutOf[step] = c;

        var given = cuts.Select(_ => new List<Tensor>()).ToArray();
        var lastRead = new Dictionary<Tensor, int>();
        foreach (var step in work)
            foreach (var value in data[step].Where(v => !leaves.Contains(v)))
                if (cutOf[value] != cutOf[step])
                {
                    if (!given[cutOf[value]].Contains(value))
                        given[cutOf[value]].Add(value);
                    lastRead[value] = Math.Max(cutOf[step], lastRead.GetValueOrDefault(value));
                }
        // A target that a step computes is given by that step's stretch; the others, by the last one.
        var atEnd = new List<Tensor>();
        foreach (var target in targets)
        {
            if (cutOf.TryGetValue(target, out int where))
            {
                if (!given[where].Contains(target))
                    given[where].Add(target);
                continue;
            }
            atEnd.Add(target);
            foreach (var value in Read(target).Where(v => !leaves.Contains(v)))
                if (cutOf[value] != cuts.Count - 1 && !given[cutOf[value]].Contains(value))
                    given[cutOf[value]].Add(value);
        }
        given[^1].AddRange(atEnd.Where(t => !given[^1].Contains(t)).Distinct());

        var stretches = new Stretch[cuts.Count];
        for (int c = 0; c < cuts.Count; c++)
        {
            var steps = new List<Tensor>();
            var takes = new List<Tensor>();
            var waits = new Dictionary<Tensor, Tensor[]>();
            var here = new HashSet<Tensor>();
            void Make(Tensor t)
            {
                if (here.Contains(t))
                    return;
                if (leaves.Contains(t) || !Cheap(t) && cutOf[t] != c)
                {
                    here.Add(t);
                    takes.Add(t);
                    return;
                }
                bool waitsFor = t.Op == Op.Reshape && t.Inputs.Length > 1;
                foreach (var input in waitsFor ? t.Inputs.Take(1) : t.Inputs)
                    Make(input);
                if (waitsFor)
                    // What an earlier stretch made is there already.
                    waits[t] = [t.Inputs[0], .. t.Inputs.Skip(1).SelectMany(Follows).Where(x => cutOf[x] == c && here.Contains(x)).Distinct()];
                here.Add(t);
                steps.Add(t);
            }
            foreach (var step in cuts[c])
            {
                foreach (var input in step.Op == Op.Reshape && step.Inputs.Length > 1 ? step.Inputs.Take(1) : step.Inputs)
                    Make(input);
                here.Add(step);
                steps.Add(step);
            }
            if (c == cuts.Count - 1)
                foreach (var target in atEnd)
                    Make(target);
            stretches[c] = new(steps.ToArray(), takes.ToArray(), given[c].ToArray(), waits);
        }

        // New numbers of weights that are kept in the computer's memory go there as soon as they are made. So does what
        // is as large as one, such as its gradient, while it waits for more than the next stretch.
        var back = graph.Updates.Where(u => u.Rows is null && host[u.Weight]).Select(u => u.Value).ToHashSet();
        var sizes = away.Select(w => string.Join('x', w.Sizes)).ToHashSet();
        var aside = new HashSet<Tensor>(back.Where(v => !graph.Outputs.Contains(v) && !lastRead.ContainsKey(v)));
        for (int c = 0; c < cuts.Count - 1; c++)
            foreach (var value in given[c].Where(v => !targets.Contains(v) && sizes.Contains(string.Join('x', v.Sizes))))
                if (lastRead.GetValueOrDefault(value) > c + 1)
                    aside.Add(value);
        return [.. stretches.Select(s => s with { Aside = aside })];
    }
}
