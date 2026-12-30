namespace HPD.ML.NeuralNetworks;

/// <summary>
/// How a loss changes with each weight. It is only more recorded steps, so it can be used in further math.
/// </summary>
public sealed class Gradients
{
    // For the weights that the loss reads only as a table that lines are taken from: which lines each time, and their gradient.
    private readonly Dictionary<Weight, (Tensor Lines, Tensor Numbers)[]> _lookups;

    // What was done to the gradients since, to do it again to those that are kept as rows.
    private readonly Func<Dictionary<Weight, Gradient>, Dictionary<Weight, Gradient>>[] _changes;

    private Gradients(
        Dictionary<Weight, Tensor> byWeight, Tensor loss, Dictionary<Weight, (Tensor, Tensor)[]> lookups,
        Func<Dictionary<Weight, Gradient>, Dictionary<Weight, Gradient>>[] changes)
        => (ByWeight, Loss, _lookups, _changes) = (byWeight, loss, lookups, changes);

    /// <summary>Each gradient in the shape of its weight. Only those that something uses are computed.</summary>
    internal Dictionary<Weight, Tensor> ByWeight { get; }

    /// <summary>Whether the gradient of this weight can be kept as rows.</summary>
    internal bool HasRows(Weight weight) => _lookups.ContainsKey(weight);

    /// <summary>
    /// The gradients, in the order of <see cref="ByWeight"/>: those of the weights that byRows chooses as rows, and the
    /// others in the shape of the weight. The chosen ones must have <see cref="HasRows"/>.
    /// </summary>
    internal Dictionary<Weight, Gradient> As(Func<Weight, bool> byRows)
    {
        var all = ByWeight.ToDictionary(p => p.Key, p => new Gradient(p.Value));
        var chosen = ByWeight.Keys.Where(byRows).ToArray();
        if (chosen.Length == 0)
            return all;
        foreach (var weight in chosen)
        {
            var lookups = _lookups[weight];
            int width = weight.Leaf!.Sizes[1];
            all[weight] = Gradient.OfRows(
                Joined([.. lookups.Select(l => Tensor.Reshape(l.Lines, l.Lines.Length))]),
                Joined([.. lookups.Select(l => Tensor.Reshape(l.Numbers, l.Lines.Length, width))]));
        }
        return _changes.Aggregate(all, (now, change) => change(now));

        static Tensor Joined(Tensor[] parts) => parts.Length == 1 ? parts[0] : Tensor.Concat(0, parts);
    }

    /// <summary>What they are the gradients of, for the progress of a fit.</summary>
    internal Tensor Loss { get; }

    /// <summary>The same gradients with something done to each, such as clipping.</summary>
    /// <remarks>
    /// With <see cref="Optimizer.OnlyUsedRows"/>, the change of a table's gradient is given the used rows alone, so it
    /// must treat each number, or each row, by itself.
    /// </remarks>
    public Gradients Each(Func<Tensor, Tensor> change)
        => new(
            ByWeight.ToDictionary(p => p.Key, p => change(p.Value)), Loss, _lookups,
            [.. _changes, all => all.ToDictionary(p => p.Key, p => p.Value with { Numbers = change(p.Value.Numbers) })]);

    /// <summary>Cuts every number to between -limit and limit.</summary>
    public Gradients Clip(float limit) => Each(g => Tensor.Clamp(g, limit));

    /// <summary>
    /// If the size of all of them together, the square root of the sum of all their squares, is above the limit, makes
    /// them all smaller by one factor, so that it is the limit. A NaN or an infinity anywhere makes them all NaN.
    /// </summary>
    public Gradients ClipTotal(float limit)
    {
        if (!(limit > 0 && float.IsFinite(limit)))
            throw new ArgumentOutOfRangeException(nameof(limit), limit, "The limit for all gradients together must be above 0.");
        var factor = Factor(ByWeight.Values.Select(g => new Gradient(g)));
        return new(
            ByWeight.ToDictionary(p => p.Key, p => p.Value * factor), Loss, _lookups,
            [
                .. _changes,
                all => Factor(all.Values) is var factor
                    ? all.ToDictionary(p => p.Key, p => p.Value with { Numbers = p.Value.Numbers * factor })
                    : null!
            ]);

        Tensor Factor(IEnumerable<Gradient> gradients)
        {
            var total = SquareSum(gradients);
            // total * 0 is 0, or NaN when total is not finite.
            return FactorFor(total, limit) + total * 0f;
        }
    }

    /// <summary>The sum of the squares of all numbers.</summary>
    internal static Tensor SquareSum(IEnumerable<Gradient> gradients)
        => Tensor.Reshape(gradients
            .Select(g => Tensor.Sum(g.First is { } first ? g.Numbers * g.Numbers * first : g.Numbers * g.Numbers))
            .Aggregate((a, b) => a + b));

    /// <summary>
    /// The sum of all numbers, which is finite when each of them is, and can be added up from parts, as the squares cannot.
    /// </summary>
    internal static Tensor Sum(IEnumerable<Gradient> gradients)
        => Tensor.Reshape(gradients
            .Select(g => Tensor.Sum(g.First is { } first ? g.Numbers * first : g.Numbers))
            .Aggregate((a, b) => a + b));

    /// <summary>The factor that makes gradients with this sum of squares no larger than the limit.</summary>
    internal static Tensor FactorFor(Tensor squareSum, float limit)
    {
        var total = Tensor.Sqrt(squareSum);
        return Tensor.Where(total > limit, (Tensor)limit / total, 1f);
    }

    /// <summary>For every weight in the loss.</summary>
    public static Gradients Of(Tensor loss) => OfWeights(loss, null);

    /// <summary>Only for the weights of this network, also when the loss uses others.</summary>
    public static Gradients Of(Tensor loss, Module network) => OfWeights(loss, network);

    /// <summary>For any value the loss was computed from.</summary>
    public static Tensor Of(Tensor loss, Tensor x)
        => Core(loss, [x]).TryGetValue(x, out var g)
            ? g
            : throw new ArgumentException(
                $"The loss {loss} does not change with this {x}. Use the very tensor that the loss was computed from, " +
                "not one behind StopGradient or a comparison.");

    private static Gradients OfWeights(Tensor loss, Module? network)
    {
        var recording = Recording.Need("Gradients.Of");
        var wanted = network?.Numbers().Select(n => n.Stored).ToHashSet();
        var inLoss = Graph.Order([], Links, loss).ToHashSet();

        // A weight that was updated in this step: as the loss last saw it.
        var seen = new Dictionary<Weight, Tensor>();
        foreach (var (owner, value) in recording.History)
            if (owner is Weight weight && (wanted?.Contains(weight) ?? true) && inLoss.Contains(value))
                seen[weight] = value;

        if (seen.Keys.FirstOrDefault(w => w.Small is not null) is { } small)
            throw new InvalidOperationException(
                $"A weight of {small.Leaf} is in {small.Leaf!.Type}, which only predicts: it cannot be trained. Train the " +
                "network in floats and shrink it afterwards, or ask for the gradients of the layers that stay in floats, " +
                "with Gradients.Of(loss, layer).");

        var lookups = new Dictionary<Tensor, (Tensor, Tensor)[]>();
        var all = Core(loss, [.. seen.Values], lookups);
        var found = seen.Where(p => all.ContainsKey(p.Value)).ToDictionary(p => p.Key, p => all[p.Value]);
        return found.Count > 0
            ? new(found, loss, seen.Where(p => lookups.ContainsKey(p.Value)).ToDictionary(p => p.Key, p => lookups[p.Value]), [])
            : throw new InvalidOperationException(
                $"The loss does not change with any weight{(network is null ? "" : " of " + network.GetType().Name)}. " +
                "Compute it from what the network gives, and not only through StopGradient or a comparison.");
    }

    /// <summary>What the gradient of a tensor goes on to.</summary>
    private static Tensor[] Links(Tensor tensor) => tensor.Custom is { } custom ? custom.Of : tensor.Inputs;

    /// <summary>The gradient for each target that the loss changes with. It does not look behind the targets.</summary>
    /// <param name="lookups">
    /// Filled for each target that only lookups pass a gradient to: the lines of each, and what each of them got.
    /// </param>
    internal static Dictionary<Tensor, Tensor> Core(
        Tensor loss, HashSet<Tensor> targets, Dictionary<Tensor, (Tensor Lines, Tensor Numbers)[]>? lookups = null)
    {
        if (loss.Length != 1)
            throw new ArgumentException($"A loss is one number, not {loss}. Use Mean or Sum.");

        var steps = Graph.Order(targets, Links, loss);
        var needed = new HashSet<Tensor>();
        foreach (var step in steps)
            if (targets.Contains(step) || ((step.Custom is not null || step.Operation.HasGradient) && Links(step).Any(needed.Contains)))
                needed.Add(step);

        var totals = new Dictionary<Tensor, Tensor>();
        using (ScopeExit.Undoing(loss))
            totals[loss] = Tensor.Fill(1, loss.Sizes);

        void Add(Tensor to, Func<Tensor> part)
        {
            if (needed.Contains(to))
                totals[to] = totals.TryGetValue(to, out var sum) ? sum + part() : part();
        }

        foreach (var step in steps.Reverse())
            if (!targets.Contains(step) && needed.Contains(step) && totals.TryGetValue(step, out var g))
                using (ScopeExit.Undoing(step))
                    Spread(step, g, needed.Contains, Add);

        if (lookups is not null)
            foreach (var target in targets)
            {
                Tensor[] users = [.. steps.Where(s => !targets.Contains(s) && totals.ContainsKey(s) && Links(s).Contains(target))];
                if (users.Length > 0 && users.All(u => u.Op == Op.Take && u.Custom is null && u.Inputs[0] == target && u.Inputs[1] != target))
                    lookups[target] = [.. users.Select(u => (u.Inputs[1], totals[u]))];
            }

        return totals.Where(p => targets.Contains(p.Key)).ToDictionary();
    }

    /// <summary>Hands the gradient g of a step on to its inputs.</summary>
    private static void Spread(Tensor t, Tensor g, Func<Tensor, bool> needed, Action<Tensor, Func<Tensor>> add)
    {
        if (t.Custom is { } custom)
        {
            foreach (var (to, part) in custom.Of.Zip(custom.Back(g)))
                add(to, () => part.Sizes.SequenceEqual(to.Sizes)
                    ? part
                    : throw new ArgumentException($"Your gradient for {to} is {part}. It must have the same shape."));
            return;
        }

        t.Operation.Gradient(t, g, needed, add);
    }
}

/// <summary>
/// The gradient of one weight, as an optimizer takes it: in the shape of the weight, or as rows of a table. In rows,
/// line i of the numbers is the whole gradient of the line Lines[i] of the table. A line that is used more than once is
/// here as often, each time with the same numbers, so that nothing depends on how many different lines there are.
/// </summary>
/// <param name="Lines">Which lines of the table, or null if the numbers have the shape of the weight.</param>
/// <param name="First">For rows: 1 where a line is named for the first time and 0 where it is named again.</param>
internal sealed record Gradient(Tensor Numbers, Tensor? Lines = null, Tensor? First = null)
{
    /// <summary>Adds up what was found for the same line.</summary>
    public static Gradient OfRows(Tensor lines, Tensor numbers)
    {
        int count = lines.Length, width = numbers.Sizes[1];
        var slot = new Tensor(Op.FirstAt, [count], [lines]);
        var sums = new Tensor(Op.AddAt, [count, width], [numbers, slot]);
        var first = Tensor.Reshape(1f - (Tensor.Range(count) > slot), count, 1);
        return new(Tensor.Take(sums, slot), lines, first);
    }
}
