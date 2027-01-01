namespace HPD.ML.NeuralNetworks;

using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;

/// <summary>How one weight or state lies on each device.</summary>
/// <param name="Name">The name it is saved under, followed by what an optimizer remembers of it.</param>
/// <param name="Shape">The whole of it.</param>
/// <param name="Kept">What each device keeps.</param>
/// <param name="Computes">What each device computes with.</param>
/// <param name="Memory">Where it is kept.</param>
public sealed record PlacedNumbers(string Name, IReadOnlyList<int> Shape, IReadOnlyList<int> Kept, IReadOnlyList<int> Computes, Memory Memory);

/// <summary>
/// What a step takes on each device, worked out before anything runs, from the shapes of its inputs. Every device has as
/// much as every other: a part that is shorter than the others is filled up.
/// </summary>
public sealed record PlacementReport
{
    internal PlacementReport() { }

    /// <summary>The engine's numbers of the devices.</summary>
    public required IReadOnlyList<int> Devices { get; init; }

    /// <summary>The mesh they are arranged in.</summary>
    public required string Mesh { get; init; }

    /// <summary>Weights, states, caches and what optimizers remember, in the device's memory.</summary>
    public required long WeightBytes { get; init; }

    /// <summary>
    /// The same that is kept in the computer's memory. Where the engine takes it to the device only near where it is used
    /// (<see cref="Stretches"/>), what is there of it at the worst time is in <see cref="WorkingBytes"/>.
    /// </summary>
    public required long HostBytes { get; init; }

    /// <summary>
    /// Whether the engine has one memory only, such as the processor's, where "the computer's memory" is the same one, so
    /// that <see cref="HostBytes"/> is part of <see cref="PeakBytes"/>.
    /// </summary>
    public required bool OneMemory { get; init; }

    /// <summary>The part of <see cref="WeightBytes"/> and <see cref="HostBytes"/> that caches take.</summary>
    public required long CacheBytes { get; init; }

    /// <summary>
    /// In how many pieces each device runs the step, one after another, so that weights kept in the computer's memory
    /// are on it only while they are used. 1 if it runs as one.
    /// </summary>
    public required int Stretches { get; init; }

    /// <summary>The layers whose values are computed again instead of kept, by the names of their weights.</summary>
    public required IReadOnlyList<string> Recomputed { get; init; }

    /// <summary>The device's part of what a run is given.</summary>
    public required long InputBytes { get; init; }

    /// <summary>
    /// What a run gives, such as new weights, which has its place from the start, and what it makes on the way, at the
    /// most at one time, together with what is then on the device of the weights in the computer's memory. It is an estimate
    /// of how XLA lays a program out, which errs on the high side: another engine, or another version of it, may need less
    /// or more.
    /// </summary>
    public required long WorkingBytes { get; init; }

    /// <summary>What the device holds at the worst time: the weights it keeps, the inputs and the working memory.</summary>
    public long PeakBytes => WeightBytes + (OneMemory ? HostBytes : 0) + InputBytes + WorkingBytes;

    /// <summary>
    /// How many bytes each device receives from others in one run, with an ideal ring for each sum and gathering. A move
    /// inside a loop counts once.
    /// </summary>
    public required long MovedBytes { get; init; }

    /// <summary>What a device has for numbers, or null if the engine cannot say.</summary>
    public required long? DeviceLimit { get; init; }

    /// <summary>Why the step does not fit, or null. Then <see cref="Step.Run(Values[])"/> refuses with this.</summary>
    public required string? Problem { get; init; }

    public bool Fits => Problem is null;

    /// <summary>Each weight, state and cache.</summary>
    public required IReadOnlyList<PlacedNumbers> Numbers { get; init; }

    // What a run takes in time, for Placement.Suggest, which compares placements by it.
    internal double Seconds { get; init; }

    /// <summary>What is worth knowing, such as a device that has no part of a split weight.</summary>
    public required IReadOnlyList<string> Notes { get; init; }

    internal static string Size(long bytes)
        => bytes < 10_000 ? $"{bytes} B"
            : bytes < 10_000_000 ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e3:F1} kB")
            : bytes < 10_000_000_000 ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e6:F1} MB")
            : string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e9:F1} GB");

    public override string ToString()
    {
        var text = new StringBuilder()
            .Append($"Mesh {Mesh}, devices {string.Join(", ", Devices)}. On each device, about {Size(PeakBytes)}")
            .AppendLine(DeviceLimit is { } limit ? $" of {Size(limit)}:" : ":")
            .AppendLine($"  weights {Size(WeightBytes)}{(CacheBytes > 0 ? $", caches of them {Size(CacheBytes)}" : "")}, inputs {Size(InputBytes)}, working {Size(WorkingBytes)} (an estimate); " +
                        $"{Size(HostBytes)} of weights in the computer's memory")
            .AppendLine($"  receives {Size(MovedBytes)} from others in each run");
        foreach (var numbers in Numbers)
            text.AppendLine(
                $"  {numbers.Name} {Tensor.Describe(numbers.Shape)}: keeps {Tensor.Describe(numbers.Kept)}, computes with " +
                $"{Tensor.Describe(numbers.Computes)}{(numbers.Memory == Memory.Host ? ", in the computer's memory" : "")}");
        foreach (string part in Recomputed)
            text.AppendLine($"  computes {(part.Length == 0 ? "the network" : part)} again for the backward pass");
        if (Stretches > 1)
            text.AppendLine($"  runs in {Stretches} pieces, so that weights in the computer's memory come to the device one after another");
        foreach (string note in Notes)
            text.AppendLine($"  Note: {note}");
        if (Problem is not null)
            text.AppendLine($"  Does not fit: {Problem}");
        return text.ToString();
    }

    /// <summary>
    /// Works out what a step takes, and refuses a split that cannot do what was asked: one that leaves a device with all
    /// of a weight because of the form it is kept in, or one whose weight is put together again before it is used.
    /// </summary>
    /// <param name="graph">The step as one device runs it.</param>
    /// <param name="homes">Where a placement puts each weight of the graph, or null.</param>
    internal static PlacementReport Of(
        Graph graph, Mesh mesh, int[] devices, Role[] roles, Placed[] placed, int rows, Home?[] homes, Blocks[] blocks,
        string[] names, int caches, long? limit, long? window, IReadOnlySet<Module> parts, IReadOnlyList<string> recomputed)
    {
        var whole = Layout.Whole(mesh);
        var (each, spread, stored) = mesh.Devices > 1
            ? Planner.Plan(graph, mesh, roles, placed, rows)
            : (graph, [.. graph.Inputs.Select(_ => whole)], [.. graph.Weights.Select(_ => whole)]);

        var notes = new List<string>();
        for (int i = 0; i < graph.Weights.Length; i++)
            Check(graph.Weights[i], each, i, mesh, placed[i], homes[i], blocks[i], names[i], notes);

        var numbers = new List<PlacedNumbers>();
        long held = 0, host = 0, cached = 0;
        for (int i = 0; i < graph.Weights.Length; i++)
        {
            var sizes = graph.Weights[i].Sizes;
            long bytes = Bytes(stored[i], sizes);
            if (placed[i].Memory == Memory.Host)
                host += bytes;
            else
                held += bytes;
            if (i >= graph.Weights.Length - caches)
                cached += bytes;
            numbers.Add(new(names[i], sizes, stored[i].Sizes(sizes), placed[i].Used.Sizes(sizes), placed[i].Memory));
        }
        long inputs = graph.Inputs.Select((x, i) => Bytes(spread[i], x.Sizes)).Sum();
        bool[] away = [.. placed.Select(p => p.Memory == Memory.Host)];
        var stretches = window is { } floor ? Stretch.Cut(each, away, floor) : null;
        var (working, largest, written) = stretches is null ? Working(each) : Working(each, stretches, away);
        working += Overlap(each, parts);
        // A table of which rows are written has a second array on a device, and the rows of the last write are kept to
        // bring it up to date: see the engines that hold it.
        working += graph.Updates.Where(u => u.Rows is not null && !away[u.Weight])
            .Sum(u => Bytes(stored[u.Weight], graph.Weights[u.Weight].Sizes)
                      + u.Rows!.Length * sizeof(float) + u.Value.Length * sizeof(float));
        // Where there are no stretches but there is a device's memory to take them to, they are there for the whole run.
        if (stretches is null && window is not null)
            (working, largest) = (working + host, largest + host);
        long moved = (stretches?.SelectMany(s => s.Steps) ?? each.Steps)
            .Where(s => s.Op == Op.Move).Sum(s => Received(s.Moving!, mesh));
        int moves = (stretches?.SelectMany(s => s.Steps) ?? each.Steps).Count(s => s.Op == Op.Move && Received(s.Moving!, mesh) > 0);
        double seconds = Time(Products(each), written, moved, window is null ? 0 : Copied(each, stretches, away, host))
                         + moves * SecondsPerMove;
        // A step that learns nothing keeps nothing for later, so there is nothing to compute again.
        if (recomputed.Count > 0 && !graph.Steps.Any(s => s.IsBackward))
        {
            recomputed = [];
            notes.Add("recomputing does nothing where nothing is learned.");
        }

        // What must be there at once, whatever an engine does with the rest.
        long least = held + (window is null ? host : 0) + inputs + largest;
        string? problem = limit is { } has && least > has
            ? $"Each device needs at least {least} bytes, for the weights it keeps ({held}), its inputs ({inputs}) and the " +
              $"largest single operation with what it reads ({largest}), and has {has}. Split weights or keep them in the " +
              "computer's memory, recompute parts of the network, use more devices, or make the batch smaller."
            : null;
        return new()
        {
            Devices = devices, Mesh = mesh.ToString(), WeightBytes = held, HostBytes = host, OneMemory = window is null,
            CacheBytes = cached, InputBytes = inputs, WorkingBytes = working, Stretches = stretches?.Length ?? 1, Recomputed = recomputed,
            MovedBytes = moved, Seconds = seconds, DeviceLimit = limit, Problem = problem, Numbers = numbers, Notes = notes
        };
    }

    private static void Check(
        Tensor weight, Graph each, int index, Mesh mesh, Placed placed, Home? home, Blocks blocks, string name, List<string> notes)
    {
        foreach (var along in home?.Split ?? [])
        {
            int d = along.Direction;
            if (mesh.Size(d) == 1 || placed.Used[d].Holds != Holds.Split)
                continue;
            var cut = placed.Used[d].Cut!;
            var parts = Enumerable.Range(0, cut.Parts).Select(cut.Length).ToArray();
            if (parts.Max() == cut.Extent)
            {
                int free = Home.Align(weight, along, blocks, form: false);
                if (Cut.Of(cut.Extent, cut.Parts, free).Longest < cut.Extent)
                    throw new ArgumentException(
                        $"'{name}' {weight} in {weight.Type} cannot be split among {cut.Parts} devices along axis {along.Axis}: a cut " +
                        $"may only fall at a multiple of {Home.Align(weight, along, blocks)}, which keeps whole both the blocks of " +
                        $"{(weight.Type == ElementType.Ternary ? 4 : SmallWeights.Block)} numbers of its form and its own of {free}, " +
                        "so one device would have all of it. Keep this weight in floats, give the layer another number of heads or " +
                        "groups, or do not split it.");
            }
            if (parts.Contains(0))
                notes.Add($"'{name}' cuts {cut.Extent} into {string.Join(" + ", parts)}: some devices have none of it.");
        }

        // One number for each of an axis, such as a bias or the scale of a normalization, costs next to nothing to put
        // together, and some layers must: that is no reason to refuse.
        if (mesh.Devices == 1 || home?.Split is not { } splits || weight.Sizes.Count(size => size > 1) < 2)
            return;
        var leaf = each.Weights[index];
        foreach (var step in each.Steps)
        {
            if (step.Op != Op.Move)
                continue;
            var from = step.Inputs[0];
            while (from.Op is Op.Reshape or Op.Permute)
                from = from.Inputs[0];
            if (from != leaf)
                continue;
            foreach (var along in splits)
                if (mesh.Size(along.Direction) > 1 && step.Moving!.From[along.Direction].Holds == Holds.Split
                    && step.Moving.To[along.Direction].Holds == Holds.Whole
                    && each.Steps.FirstOrDefault(s => s.Inputs.Contains(step)) is { } user)
                    throw new ArgumentException(
                        $"'{name}' is split along axis {along.Axis}, but {user.Function ?? user.Operation.Name} needs it whole, so " +
                        "every device would put it together for each use and the split would save nothing. Split it along another " +
                        "axis, or store it in pieces with p.Weights(...).Store(direction), which says that this is what you want. " +
                        "For an operation of your own, declare in 'adds' or in its output the axes that may be cut.");
        }
    }

    private static long Bytes(Layout layout, int[] sizes)
    {
        long count = Tensor.Count(sizes);
        for (int d = 0; d < layout.Rank; d++)
            if (layout[d] is { Holds: Holds.Split, Cut: { Extent: > 0 } cut })
                count = count / cut.Extent * cut.Longest;
        return count * sizeof(float);
    }

    // Arithmetic that takes each number by itself.
    private static bool Each(Op op)
        => op is Op.Add or Op.Subtract or Op.Multiply or Op.Divide or Op.Scale or Op.Exp or Op.Log or Op.Sqrt or Op.Sigmoid
            or Op.Tanh or Op.Relu or Op.IsPositive or Op.Cos or Op.Sin or Op.Power or Op.IsEqual or Op.Select or Op.Round;

    // Other ways to read numbers that are there already.
    private static bool View(Op op) => op is Op.Reshape or Op.Permute or Op.Broadcast or Op.Slice or Op.Widen;

    // Whether whoever reads a value can compute it as part of what it does itself, so that it needs no place.
    private static bool Takes(Tensor reader, Tensor value, HashSet<Tensor> absorbed)
        => View(reader.Op)
            ? absorbed.Contains(reader)
            : Each(reader.Op)
              || reader.Op == Op.Sum && !View(value.Op)
              // A matrix product reads its matrices turned the other way as they are.
              || reader.Op == Op.MatMul && value.Op == Op.Permute;

    // Everything counts as floats, which is what the engines for several devices make of small forms too.
    private static long Size(Tensor t) => (long)t.Length * sizeof(float);

    // A program that runs as one: it has its inputs and weights from outside, and gives its targets at the end.
    private static (long Peak, long Largest, long Written) Working(Graph graph)
        => Working(
            graph.Steps, [.. graph.Inputs, .. graph.Weights], graph.Outputs.Concat(graph.Updates.Select(u => u.Value)),
            Over(graph));

    // What is written into a part of a cache goes over what is there: it has its place among the weights, and only what
    // is written is written.
    private static HashSet<Tensor> Over(Graph graph)
        =>
        [
            .. graph.Updates.Where(u => u.InPlace && u.Value.Op == Op.Put && u.Value.Inputs[0] == graph.Weights[u.Weight])
                .Select(u => u.Value)
        ];

    // One stretch after another. Each has what it takes, and beside it what an earlier one made for a later one. While one
    // runs, the next one's weights are already on their way from the computer's memory, and the engine starts no third.
    private static (long Peak, long Largest, long Written) Working(Graph graph, Stretch[] stretches, bool[] away)
    {
        var host = graph.Weights.Where((_, i) => away[i]).ToHashSet();
        var leaves = graph.Inputs.Concat(graph.Weights).ToHashSet();
        var lastTaken = new Dictionary<Tensor, int>();
        for (int c = 0; c < stretches.Length; c++)
            foreach (var value in stretches[c].Takes.Where(v => !leaves.Contains(v)))
                lastTaken[value] = c;
        // What the step gives stays until it is read, unless it is put aside.
        var targets = graph.Outputs.Concat(graph.Updates.Select(u => u.Value)).ToHashSet();
        var over = Over(graph);

        long peak = 0, largest = 0, before = 0, written = 0;
        var resident = new HashSet<Tensor>();
        for (int c = 0; c < stretches.Length; c++)
        {
            var stretch = stretches[c];
            long taken = stretch.Takes.Where(v => host.Contains(v) || stretch.Aside.Contains(v)).Sum(Size);
            var given = stretch.Gives.ToHashSet();
            var (within, one, wrote) = Working(stretch.Steps, [.. stretch.Takes], given, over);
            written += wrote;
            // What the one before had may not be let go yet when this one gets what it takes and makes.
            peak = Math.Max(peak, before + taken + within);
            before = taken + resident.Sum(Size) + within;
            peak = Math.Max(peak, before);
            largest = Math.Max(largest, one + stretch.Takes.Where(host.Contains).Sum(Size));
            resident.RemoveWhere(v => lastTaken.GetValueOrDefault(v, -1) <= c && !targets.Contains(v));
            resident.UnionWith(given.Where(v => !stretch.Aside.Contains(v) && !over.Contains(v)));
        }
        return (peak, largest, written);
    }

    // XLA does one calculation once: of steps that compute the same from the same, the later read the first one's result.
    private static (Tensor[] Steps, Func<Tensor, Tensor> Same) Once(Tensor[] steps, HashSet<Tensor> outside)
    {
        var same = new Dictionary<Tensor, Tensor>();
        Tensor Same(Tensor t) => same.GetValueOrDefault(t, t);
        var seen = new Dictionary<(Op, string), Tensor>();
        var left = new List<Tensor>();
        foreach (var t in steps)
        {
            if (!outside.Contains(t) && (Each(t.Op) || View(t.Op) || t.Op is Op.Sum or Op.MatMul))
            {
                var key = (t.Op, $"{string.Join('x', t.Sizes)};{string.Join(',', t.Args)};{t.Value};" +
                                 string.Join(',', t.Inputs.Select(i => RuntimeHelpers.GetHashCode(Same(i)))));
                if (seen.TryGetValue(key, out var first) && first.Inputs.Length == t.Inputs.Length
                    && first.Inputs.Zip(t.Inputs).All(p => Same(p.First) == Same(p.Second)))
                {
                    same[t] = first;
                    continue;
                }
                seen[key] = t;
            }
            left.Add(t);
        }
        return ([.. left], Same);
    }

    // The values that are computed as part of what reads them.
    private static HashSet<Tensor> Absorbed(Tensor[] steps, HashSet<Tensor> outside, HashSet<Tensor> given, Func<Tensor, Tensor> same)
    {
        var users = new Dictionary<Tensor, List<Tensor>>();
        foreach (var step in steps)
        {
            if (outside.Contains(step))
                continue;
            // What a step only waits for, it does not read (Tensor.After).
            foreach (var input in (step.Op == Op.Reshape ? step.Inputs.Take(1) : step.Inputs).Select(same))
            {
                if (!users.TryGetValue(input, out var all))
                    users[input] = all = [];
                all.Add(step);
            }
        }
        var absorbed = new HashSet<Tensor>();
        for (int i = steps.Length - 1; i >= 0; i--)
        {
            var t = steps[i];
            if (!given.Contains(t) && !outside.Contains(t) && (Each(t.Op) || View(t.Op)) && users.TryGetValue(t, out var all)
                // A sum adds up as it computes only what nothing else reads.
                && all.All(u => Takes(u, t, absorbed) && (u.Op != Op.Sum || all.All(other => other == u))))
                absorbed.Add(t);
        }
        return absorbed;
    }

    /// <summary>
    /// The most that a program holds at once, beside what it is given, as XLA lays one out: a value that is read by
    /// arithmetic alone, or only says how to read another, is computed as part of what reads it and has no place; and a
    /// step that lets go of more than it makes, such as the update of a weight, which frees its gradient, is run as soon as
    /// it can be, on one device. Every result has a place of its own, though XLA often writes one over what is read for the last time, so
    /// this errs on the high side.
    /// </summary>
    private static (long Peak, long Largest, long Written) Working(
        Tensor[] steps, HashSet<Tensor> outside, IEnumerable<Tensor> targets, HashSet<Tensor>? over = null)
    {
        over ??= [];
        (steps, var same) = Once(steps, outside);
        var given = targets.Select(same).ToHashSet();
        var absorbed = Absorbed(steps, outside, given, same);

        // Of each step: the values with a place that it reads, and the steps with one that it comes after. A reshape of a
        // value with a place is that value in another shape, and no step of its own.
        var reads = new Dictionary<Tensor, Tensor[]>();
        var follows = new Dictionary<Tensor, Tensor[]>();
        var alias = new Dictionary<Tensor, Tensor>();
        Tensor Root(Tensor t) => alias.GetValueOrDefault(t, t);
        var nodes = new List<Tensor>();
        foreach (var t in steps)
        {
            if (outside.Contains(t) || t.Op == Op.Fill)
                continue;
            var read = new HashSet<Tensor>();
            var after = new HashSet<Tensor>();
            for (int k = 0; k < t.Inputs.Length; k++)
            {
                var input = same(t.Inputs[k]);
                bool data = !(t.Op == Op.Reshape && k > 0);
                // What it only waits for may be made after it, where it is not made in this program.
                if (reads.ContainsKey(input) && (absorbed.Contains(input) || alias.ContainsKey(input)))
                {
                    if (data)
                        read.UnionWith(absorbed.Contains(input) ? reads[input] : [Root(input)]);
                    after.UnionWith(follows[input]);
                }
                else if (reads.ContainsKey(input))
                {
                    if (data)
                        read.Add(input);
                    after.Add(input);
                }
                else if (data && !outside.Contains(input) && input.Op != Op.Fill)
                    read.Add(input); // made before this program
            }
            read.RemoveWhere(outside.Contains);
            reads[t] = [.. read];
            follows[t] = [.. after];
            if (t.Op == Op.Reshape && !absorbed.Contains(t))
            {
                alias[t] = Root(same(t.Inputs[0]));
                if (reads.ContainsKey(alias[t]) && !follows[t].Contains(alias[t]))
                    follows[t] = [.. follows[t], alias[t]];
            }
            else if (!absorbed.Contains(t))
                nodes.Add(t);
        }

        // What a program gives has its place for as long as it runs.
        var kept = given.Select(Root).Where(t => !outside.Contains(t) && t.Op != Op.Fill).ToHashSet();
        long New(Tensor t) => kept.Contains(t) || over.Contains(t) ? 0 : Size(t);
        long Own(Tensor t) => over.Contains(t) ? 0 : Size(t);

        var left = new Dictionary<Tensor, List<Tensor>>(); // of each value, the steps that are still to read it
        var next = new Dictionary<Tensor, List<Tensor>>();
        var waiting = new Dictionary<Tensor, int>();
        foreach (var node in nodes)
        {
            waiting[node] = follows[node].Length;
            foreach (var before in follows[node])
            {
                if (!next.TryGetValue(before, out var all))
                    next[before] = all = [];
                all.Add(node);
            }
            foreach (var value in reads[node])
            {
                if (!left.TryGetValue(value, out var all))
                    left[value] = all = [];
                all.Add(node);
            }
        }

        // Attention is one step here and many in the program, which holds the shares of its queries while it runs. The
        // backward pass computes them once more, and where it computes them from the very same queries and keys, XLA keeps
        // the first ones for it instead: the shares and the logarithms they are made of.
        var inside = new Dictionary<Tensor, long>();
        var keeps = new Dictionary<Tensor, long>(); // from this step on
        var frees = new Dictionary<Tensor, long>(); // until this one
        // A convolution runs in the order of axes that the device is fastest with: what it reads is copied into that
        // order while it runs, and what it gives may stay there beside the copy in ours.
        foreach (var node in nodes.Where(n => n.Op is Op.Conv or Op.ConvInput or Op.ConvWeight))
        {
            inside[node] = reads[node].Sum(Size);
            keeps[node] = Size(node);
        }
        foreach (var node in nodes.Where(n => n.Op == Op.Attend))
        {
            Tensor query = node.Inputs[0], key = node.Inputs[1];
            var blocks = Tensor.QueryBlocks(query, key);
            long shares = (long)(query.Length / query.Sizes[^1] / query.Sizes[^2]) * blocks[0].Count * key.Sizes[^2] * sizeof(float);
            inside[node] = 2 * shares;
            if (blocks.Count == 1 && nodes.FirstOrDefault(n => n.Op == Op.MatMul && n.IsBackward && same(n.Inputs[0]) == same(query)
                    && n.Inputs[1] is { Op: Op.Permute } turned && same(turned.Inputs[0]) == same(key)) is { } again)
            {
                keeps[node] = 2 * shares;
                frees[again] = frees.GetValueOrDefault(again) + 2 * shares;
            }
        }

        var done = new HashSet<Tensor>();
        var check = new Stack<Tensor>(); // values whose last readers may be able to run
        long live = kept.Sum(Own), peak = live, largest = 0;

        void Run(Tensor node)
        {
            done.Add(node);
            live += New(node);
            peak = Math.Max(peak, live + inside.GetValueOrDefault(node));
            live += keeps.GetValueOrDefault(node) - frees.GetValueOrDefault(node);
            largest = Math.Max(largest, Own(node) + reads[node].Sum(Own) + inside.GetValueOrDefault(node));
            foreach (var value in reads[node])
            {
                var readers = left[value];
                readers.Remove(node);
                if (readers.Count == 0 && !kept.Contains(value))
                    live -= Own(value);
                else
                    check.Push(value);
            }
            if (!left.ContainsKey(node))
                live -= New(node);
            foreach (var later in next.GetValueOrDefault(node) ?? [])
                if (--waiting[later] == 0)
                    foreach (var value in reads[later])
                        check.Push(value);
        }

        // Among devices XLA starts what moves between them early, and keeps what that gives, so there nothing is assumed
        // to be run sooner than it is written.
        bool sooner = !steps.Any(s => s.Op == Op.Move);
        int at = 0;
        while (true)
        {
            while (check.TryPop(out var value))
            {
                if (kept.Contains(value) || left[value] is not { Count: > 0 and <= 8 } last || last.Any(u => waiting[u] > 0))
                    continue;
                Tensor[] together = [.. last];
                long made = together.Sum(New);
                long freed = together.SelectMany(u => reads[u]).Distinct()
                    .Where(x => !kept.Contains(x) && left[x].All(together.Contains)).Sum(Own);
                if (sooner && freed > 0 && freed >= made)
                    foreach (var node in together)
                        if (!done.Contains(node))
                            Run(node);
            }
            while (at < nodes.Count && done.Contains(nodes[at]))
                at++;
            if (at == nodes.Count)
                return (peak, largest, nodes.Sum(n => over.Contains(n) ? Size(n.Inputs[1]) : Size(n)));
            Run(nodes[at]);
        }
    }

    /// <summary>
    /// What one call of a recomputed part makes on the way forward, at the most. An engine may begin to make the values of
    /// a part again while it still holds those of the part before, which a graph does not forbid; on a GPU it does.
    /// </summary>
    private static long Overlap(Graph each, IReadOnlySet<Module> recomputed)
    {
        if (recomputed.Count == 0)
            return 0;
        var outside = each.Inputs.Concat(each.Weights).ToHashSet();
        var (steps, same) = Once(each.Steps, outside);
        var absorbed = Absorbed(steps, outside, [.. each.Outputs.Concat(each.Updates.Select(u => u.Value)).Select(same)], same);
        var again = new HashSet<Tensor>(); // what comes after the backward pass has begun, so also what is made again
        var of = new Dictionary<Scope, long>();
        foreach (var step in steps)
        {
            if (step.IsBackward || step.Inputs.Any(again.Contains))
            {
                again.Add(step);
                continue;
            }
            if (outside.Contains(step) || absorbed.Contains(step) || step.Op == Op.Fill || View(step.Op))
                continue;
            Scope? call = null;
            for (var scope = step.Scope; scope is not null; scope = scope.Parent)
                if (recomputed.Contains(scope.Module))
                    call = scope;
            if (call is not null)
                of[call] = of.GetValueOrDefault(call) + Size(step);
        }
        return of.Values.DefaultIfEmpty(0).Max();
    }

    // Rough speeds, of the order of a middle-sized GPU, fitted to nothing finer than the steps measured on NVIDIA T4s.
    // What matters for comparing placements is that moving numbers between devices, or to and from the computer's memory,
    // is some twenty times slower than a device's own memory.
    private const double ProductsPerSecond = 4e12, MemoryPerSecond = 2e11, BetweenDevicesPerSecond = 5e9, FromHostPerSecond = 8e9;

    // What it costs to start moving numbers between devices, however few. It decides where a step is small, such as writing
    // one word.
    private const double SecondsPerMove = 2e-5;

    private static double Time(double products, long written, long moved, long copied)
        // What is written was mostly read from as much again, twice.
        => products / ProductsPerSecond + 3.0 * written / MemoryPerSecond + moved / BetweenDevicesPerSecond + copied / FromHostPerSecond;

    // The multiplications and additions of the matrix products, convolutions and attention of one device's program.
    private static double Products(Graph graph)
        => graph.Steps.Sum(t => t.Op switch
        {
            Op.MatMul or Op.MatMulTransposed or Op.ByteMatMul => 2.0 * t.Length * t.Inputs[0].Sizes[^1],
            // As if each number that comes out or goes in were made of 3x3 numbers of 16 channels.
            Op.Conv or Op.ConvInput or Op.ConvWeight => 2.0 * Math.Max(t.Length, t.Inputs[0].Length) * 144,
            Op.Attend => 4.0 * t.Inputs[0].Length * t.Inputs[1].Sizes[^2],
            _ => 0.0
        });

    // What one run copies between the computer's memory and the device's.
    private static long Copied(Graph graph, Stretch[]? stretches, bool[] away, long host)
    {
        if (stretches is null)
            return host > 0 ? 2 * host : 0;
        var there = graph.Weights.Where((_, i) => away[i]).ToHashSet();
        return stretches.Sum(s => s.Takes.Where(v => there.Contains(v) || s.Aside.Contains(v)).Sum(Size)
                                  + s.Gives.Where(s.Aside.Contains).Sum(Size))
               // New numbers that did not go back as they were made go back at the end.
               + graph.Updates.Where(u => away[u.Weight] && !stretches.Any(s => s.Aside.Contains(u.Value)))
                   .Sum(u => Size(graph.Weights[u.Weight]));
    }

    private static long Received(Moving moving, Mesh mesh)
    {
        long total = 0;
        var now = moving.From;
        for (int d = 0; d < mesh.Rank; d++)
        {
            Entry was = now[d], then = moving.To[d];
            int n = mesh.Size(d);
            if (n == 1 || was.Equals(then))
                continue;
            long before = Bytes(now, moving.Sizes);
            now = now.With(d, then);
            long after = Bytes(now, moving.Sizes);
            total += (was.Holds, then.Holds) switch
            {
                // The parts that the others have.
                (Holds.Split, Holds.Whole) => Math.Max(0, after - before),
                // Around the ring once to add up, and once to hand out.
                (Holds.Partial, Holds.Whole) => 2 * before * (n - 1) / n,
                (Holds.Partial, Holds.Split) => before * (n - 1) / n,
                (Holds.Split, Holds.Split) => after * (n - 1) / n,
                _ => 0
            };
        }
        return total;
    }
}
