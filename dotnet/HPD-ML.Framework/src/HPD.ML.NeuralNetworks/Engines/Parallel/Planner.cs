namespace HPD.ML.NeuralNetworks;

/// <summary>The declared part that a graph input plays.</summary>
internal enum Role
{
    /// <summary>Every device needs the same of it.</summary>
    Same,

    /// <summary>Its first axis is the rows of the batch, which the devices may share.</summary>
    Rows
}

/// <summary>
/// What a planned <see cref="Op.Move"/> or <see cref="Op.Clear"/> moves or clears: the sizes of the whole value, how it
/// is spread before, and how after.
/// </summary>
internal sealed record Moving(int[] Sizes, Layout From, Layout To);

/// <summary>What an operation makes of one input, or of its result, in one direction of the mesh.</summary>
internal readonly record struct Use(UseKind Kind, int Axis)
{
    public static Use Whole => default;

    public static Use Partial => new(UseKind.Partial, 0);

    /// <summary>An input that is only waited for, and is taken as it is.</summary>
    public static Use Kept => new(UseKind.Kept, 0);

    public static Use Split(int axis) => new(UseKind.Split, axis);
}

internal enum UseKind { Whole, Split, Partial, Kept }

/// <summary>
/// How an operation is computed by the devices along one direction. Every <see cref="Use.Split"/> in it, of the inputs
/// and of the result, is one and the same axis, cut in one way.
/// </summary>
internal sealed record Way(Use Result, params Use[] Inputs)
{
    /// <summary>Only if every device gets a part of the same length: there is no telling what padding does to the result.</summary>
    public bool EvenOnly { get; init; }

    /// <summary>An input whose padding must be 0 although nothing is added up along it, such as row numbers that are checked.</summary>
    public int Cleared { get; init; } = -1;

    /// <summary>
    /// Above 0, every split axis in it is made of so many blocks, such as the groups of a convolution, and only a cut
    /// between blocks will do.
    /// </summary>
    public int Blocks { get; init; }

    /// <summary>Every device computes the whole.</summary>
    public static Way Whole(Tensor node) => new(Use.Whole, new Use[node.Inputs.Length]);
}

/// <summary>
/// Turns a step into the program that each of several devices runs, all at once. Every value has a <see cref="Layout"/>
/// on the mesh, and every operation says for each direction which layouts it can work with (<see cref="Way"/>). Where an
/// input is spread in another way than that, it is moved first (<see cref="Op.Move"/>). A weight may be kept in another
/// layout than operations get it in (<see cref="Placed"/>): they are told the one they get, and it is moved to what they
/// ask for from what is kept. So a plan gives the numbers that
/// one device gives, up to the order of sums: what is split decides how fast it is, never what comes out.
/// </summary>
internal sealed class Planner
{
    private readonly Mesh _mesh;
    private readonly Dictionary<Tensor, (Tensor Value, Layout Layout)> _planned = [];
    private readonly Dictionary<(Tensor, Layout, bool Cleared), Tensor> _moved = [];
    private readonly Dictionary<Tensor, Layout> _used = []; // of weights that operations get in another layout than kept

    private Planner(Mesh mesh) => _mesh = mesh;

    /// <param name="graph">The step as one device runs it.</param>
    /// <param name="mesh">The devices that run it together.</param>
    /// <param name="roles">What each input is. Those with rows are split along <paramref name="rows"/>. Null: none has.</param>
    /// <param name="weights">How each weight is placed among the devices. Null: each has all of every weight.</param>
    /// <param name="rows">The direction along which rows are shared, or -1 for none: then each device computes all.</param>
    /// <returns>
    /// What each device runs, and how the inputs of the step and the kept weights are spread: a device gets its part of
    /// each, and gives whole outputs, the same on every device, and new weights in the layouts that the old ones were in.
    /// </returns>
    /// <param name="computed">
    /// Where given, is filled with how what is written into each weight comes out of the program, before it is moved to how
    /// the weight is kept.
    /// </param>
    public static (Graph Graph, Layout[] Inputs, Layout[] Weights) Plan(
        Graph graph, Mesh mesh, Role[]? roles = null, Placed[]? weights = null, int rows = Mesh.Data, Layout?[]? computed = null)
    {
        var planner = new Planner(mesh);
        var whole = Layout.Whole(mesh);
        var spread = new Layout[graph.Inputs.Length];
        var inputs = new Tensor[graph.Inputs.Length];
        for (int i = 0; i < inputs.Length; i++)
        {
            var input = graph.Inputs[i];
            spread[i] = roles?[i] == Role.Rows && rows >= 0 && mesh.Size(rows) > 1 && input.Sizes.Length > 0 && input.Sizes[0] > 1
                ? whole.With(rows, Entry.Split(0, Cut.Of(input.Sizes[0], mesh.Size(rows))))
                : whole;
            inputs[i] = spread[i].IsWhole ? input : new Tensor(Op.Input, spread[i].Sizes(input.Sizes)) { Type = input.Type };
            planner._planned[input] = (inputs[i], spread[i]);
        }
        var stored = new Tensor[graph.Weights.Length];
        Layout[] layouts = [.. graph.Weights.Select((_, i) => weights?[i].Stored ?? whole)];
        for (int i = 0; i < stored.Length; i++)
        {
            var weight = graph.Weights[i];
            stored[i] = layouts[i].IsWhole ? weight : weight.Resized(layouts[i].Sizes(weight.Sizes), weight.Inputs, weight.Args);
            planner._planned[weight] = (stored[i], layouts[i]);
            if (weights is not null && !weights[i].Used.Equals(layouts[i]))
                planner._used[weight] = weights[i].Used;
        }
        // Gradients that optimizers take, which are added up and cut as their weights are kept.
        var taken = new Dictionary<Tensor, (Layout Kept, Tensor? When)>();
        foreach (var one in graph.Summed)
            taken.TryAdd(one.Value, (layouts[one.Weight], one.When));
        // What says whether a gradient is used comes first: the move of the gradient reads it.
        foreach (var step in Graph.Order([.. graph.Inputs, .. graph.Weights], t => t.Inputs, [.. graph.Summed.Select(s => s.When).OfType<Tensor>()])
                     .Concat(graph.Steps))
        {
            if (planner._planned.ContainsKey(step))
                continue;
            // What it takes to run a step belongs to the call that the step belongs to.
            using (ScopeExit.As(step))
            {
                planner._planned[step] = planner.Step(step);
                if (taken.TryGetValue(step, out var at))
                    planner._planned[step] = (planner.Moved(step, at.Kept, when: at.When), at.Kept);
            }
        }

        Tensor[] outputs = [.. graph.Outputs.Select(o => planner.Moved(o, whole))];
        var updates = new Update[graph.Updates.Length];
        for (int i = 0; i < updates.Length; i++)
        {
            var update = graph.Updates[i];
            var layout = layouts[update.Weight];
            if (update.Rows is not null && Enumerable.Range(0, mesh.Rank).Any(d => layout[d].On(0)))
                throw new NotSupportedException(
                    $"The table {graph.Weights[update.Weight]} is split or stored by its rows, and an optimizer with OnlyUsedRows " +
                    "writes single rows of it. Split or store it by its columns (axis 1), or leave OnlyUsedRows out.");
            if (computed is not null)
                computed[update.Weight] = planner._planned[update.Value].Layout;
            // The new numbers are in the parts that the old ones are in.
            updates[i] = update with
            {
                Value = planner.Moved(update.Value, layout), Rows = update.Rows is { } written ? planner.Moved(written, whole) : null
            };
        }
        return (new Graph(inputs, outputs, stored, updates), spread, layouts);
    }

    /// <summary>
    /// Places the weights from <paramref name="first"/> on, which are caches, as what is written into them: a cache of an
    /// attention that is split keeps each device's heads, and one of a shared batch each device's rows. What is written in
    /// parts of a sum is kept whole. A cache that nothing is written into stays whole.
    /// </summary>
    public static Placed[] Carried(Graph graph, Mesh mesh, Role[] roles, Placed[] weights, int rows, int first)
    {
        var computed = new Layout?[graph.Weights.Length];
        Plan(graph, mesh, roles, weights, rows, computed);
        Placed[] placed = [.. weights];
        for (int i = first; i < placed.Length; i++)
            if (computed[i] is { } layout)
            {
                for (int d = 0; d < mesh.Rank; d++)
                    if (layout[d].Holds == Holds.Partial)
                        layout = layout.With(d, Entry.Whole);
                placed[i] = layout;
            }
        return placed;
    }

    /// <summary>A planned value in this layout, moved there if it is in another.</summary>
    /// <param name="when">
    /// Where this number is 0 the value is not used. A move that adds up then moves nothing, and gives zeros.
    /// </param>
    private Tensor Moved(Tensor original, Layout to, bool cleared = false, Tensor? when = null)
    {
        var (value, from) = _planned[original];
        cleared &= to.Padded;
        if (from.Equals(to) && !cleared)
            return value;
        if (_moved.TryGetValue((original, to, cleared), out var moved))
            return moved;
        // Moving the numbers belongs to the call that made them, not to whichever reads them first.
        using var scope = ScopeExit.As(original);
        if (cleared)
            moved = new Tensor(Op.Clear, to.Sizes(original.Sizes), [Moved(original, to)])
            {
                Type = value.Type, Moving = new(original.Sizes, to, to)
            };
        else if (original.Op == Op.Fill && !to.IsPartial())
            // A number that is everywhere the same needs no moving.
            moved = Tensor.Fill(original.Value, to.Sizes(original.Sizes));
        else
            moved = new Tensor(Op.Move, to.Sizes(original.Sizes), when is not null && from.IsPartial() ? [value, Moved(when, Layout.Whole(_mesh))] : [value])
            {
                Type = value.Type, Moving = new(original.Sizes, from, to)
            };
        return _moved[(original, to, cleared)] = moved;
    }

    private (Tensor, Layout) Step(Tensor t)
    {
        int count = t.Inputs.Length;
        // A weight that is waited for stays as it is kept, and is moved to how it is used only after that: so this use
        // has a copy of its own, apart from that of other uses.
        if (t.Op == Op.Reshape && count > 1 && _used.TryGetValue(t.Inputs[0], out var used))
        {
            var (kept0, layout) = _planned[t.Inputs[0]];
            _used[t] = used;
            return (t.Resized(kept0.Sizes, [kept0, .. t.Inputs.Skip(1).Select(x => _planned[x].Value)], t.Args), layout);
        }
        var result = Layout.Whole(_mesh);
        var targets = new Layout[count];
        Array.Fill(targets, result);
        var kept = new bool[count];
        var cleared = new bool[count];
        // Arithmetic on each number of a weight alone, such as an optimizer's, is done on the pieces that are kept: only
        // what has to compute with the weight whole has it put together.
        bool each = t.Op is Op.Add or Op.Subtract or Op.Multiply or Op.Divide or Op.Scale or Op.Select;
        Layout[] now =
        [
            .. t.Inputs.Select(x => each && x.Sizes.SequenceEqual(t.Sizes) ? _planned[x].Layout
                : _used.GetValueOrDefault(x) ?? _planned[x].Layout)
        ];
        var held = new Entry[count];
        for (int d = 0; d < _mesh.Rank; d++)
        {
            if (_mesh.Size(d) == 1 || count == 0)
                continue;
            for (int i = 0; i < count; i++)
                held[i] = now[i][d];
            var way = t.Operation.Plan(t, held);
            var (cuts, inResult) = Cuts(t, way, d, targets, result, held);
            if (cuts is null)
                (way, cuts, inResult) = (
                    new(Use.Whole, [.. way.Inputs.Select(u => u.Kind == UseKind.Kept ? u : Use.Whole)]), new Cut?[count], null);
            for (int i = 0; i < count; i++)
            {
                var use = way.Inputs[i];
                kept[i] |= use.Kind == UseKind.Kept;
                targets[i] = targets[i].With(d, use.Kind switch
                {
                    UseKind.Split => Entry.Split(use.Axis, cuts[i]!),
                    UseKind.Partial => Entry.Partial,
                    _ => Entry.Whole
                });
                // What is added up must not hold padding that is not 0.
                if (use.Kind == UseKind.Split && (way.Result.Kind == UseKind.Partial || way.Cleared == i))
                    cleared[i] = true;
            }
            result = result.With(d, way.Result.Kind switch
            {
                UseKind.Split => Entry.Split(way.Result.Axis, inResult!),
                UseKind.Partial => Entry.Partial,
                _ => Entry.Whole
            });
        }
        Tensor[] inputs = [.. t.Inputs.Select((x, i) => kept[i] ? _planned[x].Value : Moved(x, targets[i], cleared[i]))];
        // A matrix in bytes whose rows are split: the engine takes of the other's bytes those that go with them.
        var cut = t.Op == Op.ByteMatMul && Enumerable.Range(0, _mesh.Rank).Any(d => targets[1][d].On(0))
            ? new Moving(t.Inputs[1].Sizes, Layout.Whole(_mesh), targets[1])
            : null;
        return (t.Resized(result.Sizes(t.Sizes), inputs, t.Operation.ArgsOn(t, inputs), cut), result);
    }

    // The cut of each split input, and of the result, along one direction; null if there is no cut that suits all.
    private (Cut?[]? Inputs, Cut? Result) Cuts(Tensor t, Way way, int direction, Layout[] targets, Layout result, Entry[] held)
    {
        var cuts = new Cut?[t.Inputs.Length];
        // How long the axis is on each of those, after the directions before this one.
        var extents = new List<(int Input, int Extent)>();
        for (int i = 0; i < cuts.Length; i++)
            if (way.Inputs[i] is { Kind: UseKind.Split, Axis: var axis })
                extents.Add((i, targets[i].Sizes(t.Inputs[i].Sizes)[axis]));
        if (extents.Count == 0)
            return way.Result.Kind == UseKind.Split ? (null, null) : (cuts, null);

        // How many blocks there are in what is left to cut here: an earlier direction may have cut the same axis.
        int blocks = 0;
        if (way.Blocks > 0)
        {
            var (input, extent) = extents[0];
            blocks = extent / (t.Inputs[input].Sizes[way.Inputs[input].Axis] / way.Blocks);
        }

        // The cut that an input already has, so that it need not move; else parts as equal as can be.
        Cut? one = null;
        foreach (var (i, extent) in extents)
            if (held[i].On(way.Inputs[i].Axis) && held[i].Cut!.Extent == extent
                && (blocks == 0 || held[i].Cut!.Scaled(blocks) is not null))
            {
                one = held[i].Cut;
                break;
            }
        one ??= Cut.Of(blocks > 0 ? blocks : extents.Min(e => e.Extent), _mesh.Size(direction));
        if (way.EvenOnly && one.Padded)
            return (null, null);
        foreach (var (i, extent) in extents)
            if ((cuts[i] = one.Scaled(extent)) is null)
                return (null, null);
        if (way.Result.Kind != UseKind.Split)
            return (cuts, null);
        var inResult = one.Scaled(result.Sizes(t.Sizes)[way.Result.Axis]);
        return inResult is null ? (null, null) : (cuts, inResult);
    }
}

internal static class Layouts
{
    public static bool IsPartial(this Layout layout)
    {
        for (int d = 0; d < layout.Rank; d++)
            if (layout[d].Holds == Holds.Partial)
                return true;
        return false;
    }
}
