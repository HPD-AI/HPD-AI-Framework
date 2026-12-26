namespace HPD.ML.NeuralNetworks;

/// <summary>
/// How a loss changes with each weight. It is only more recorded steps, so it can be used in further math.
/// </summary>
public sealed class Gradients
{
    private Gradients(Dictionary<Weight, Tensor> byWeight, Tensor loss) => (ByWeight, Loss) = (byWeight, loss);

    internal Dictionary<Weight, Tensor> ByWeight { get; }

    /// <summary>What they are the gradients of, for the progress of a fit.</summary>
    internal Tensor Loss { get; }

    /// <summary>The same gradients with something done to each, such as clipping.</summary>
    public Gradients Each(Func<Tensor, Tensor> change)
        => new(ByWeight.ToDictionary(p => p.Key, p => change(p.Value)), Loss);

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
        var total = SquareSum(ByWeight.Values);
        // total * 0 is 0, or NaN when total is not finite.
        var factor = FactorFor(total, limit) + total * 0f;
        return Each(g => g * factor);
    }

    /// <summary>The sum of the squares of all numbers.</summary>
    internal static Tensor SquareSum(IEnumerable<Tensor> gradients)
        => gradients.Select(g => Tensor.Sum(g * g)).Aggregate((a, b) => a + b) is var sum ? Tensor.Reshape(sum) : null!;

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

        var all = Core(loss, [.. seen.Values]);
        var found = seen.Where(p => all.ContainsKey(p.Value)).ToDictionary(p => p.Key, p => all[p.Value]);
        return found.Count > 0
            ? new(found, loss)
            : throw new InvalidOperationException(
                $"The loss does not change with any weight{(network is null ? "" : " of " + network.GetType().Name)}. " +
                "Compute it from what the network gives, and not only through StopGradient or a comparison.");
    }

    /// <summary>What the gradient of a tensor goes on to.</summary>
    private static Tensor[] Links(Tensor tensor) => tensor.Custom is { } custom ? custom.Of : tensor.Inputs;

    /// <summary>The gradient for each target that the loss changes with. It does not look behind the targets.</summary>
    internal static Dictionary<Tensor, Tensor> Core(Tensor loss, HashSet<Tensor> targets)
    {
        if (loss.Length != 1)
            throw new ArgumentException($"A loss is one number, not {loss}. Use Mean or Sum.");

        var steps = Graph.Order(targets, Links, loss);
        var needed = new HashSet<Tensor>();
        foreach (var step in steps)
            if (targets.Contains(step) || (step.Op != Op.IsPositive && Links(step).Any(needed.Contains)))
                needed.Add(step);

        var totals = new Dictionary<Tensor, Tensor> { [loss] = Tensor.Fill(1, loss.Sizes) };

        void Add(Tensor to, Func<Tensor> part)
        {
            if (needed.Contains(to))
                totals[to] = totals.TryGetValue(to, out var sum) ? sum + part() : part();
        }

        foreach (var step in steps.Reverse())
            if (!targets.Contains(step) && needed.Contains(step) && totals.TryGetValue(step, out var g))
                Spread(step, g, needed.Contains, Add);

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

        if (t.Op == Op.While)
        {
            foreach (var (to, part) in Loop.Gradient(t, g, needed))
                add(to, () => part);
            return;
        }

        Tensor a = t.Inputs[0], b = t.Inputs[^1];
        switch (t.Op)
        {
            case Op.Add:
                add(a, () => g);
                add(b, () => g);
                break;
            case Op.Subtract:
                add(a, () => g);
                add(b, () => -g);
                break;
            case Op.Multiply:
                add(a, () => g * b);
                add(b, () => g * a);
                break;
            case Op.Divide:
                add(a, () => g / b);
                add(b, () => -(g * t / b));
                break;
            case Op.Scale:
                add(a, () => g * t.Value);
                break;
            case Op.Cos:
                add(a, () => g * Tensor.Cos(a + MathF.PI / 2));
                break;
            case Op.Exp:
                add(a, () => g * t);
                break;
            case Op.Log:
                add(a, () => g / a);
                break;
            case Op.Sqrt:
                add(a, () => g / t * 0.5f);
                break;
            case Op.Sigmoid:
                add(a, () => g * (t - t * t));
                break;
            case Op.Tanh:
                add(a, () => g * (1f - t * t));
                break;
            case Op.Relu:
                // t is above 0 where a is, and then nobody needs a any more.
                add(a, () => Tensor.Where(t, g, 0f));
                break;
            case Op.Sum:
                add(a, () => Tensor.Expand(g, a.Sizes));
                break;
            case Op.Max:
                // Numbers that share the first place share the gradient.
                var top = 1f - (t > a);
                add(a, () => top / Tensor.Sum(top, t.Args) * g);
                break;
            case Op.Broadcast:
                int[] repeated = [.. Enumerable.Range(0, a.Sizes.Length).Where(i => a.Sizes[i] != t.Sizes[i])];
                add(a, () => Tensor.Sum(g, repeated));
                break;
            case Op.Reshape:
                add(a, () => Tensor.Reshape(g, a.Sizes));
                break;
            case Op.Permute:
                int[] back = [.. Enumerable.Range(0, t.Args.Length).OrderBy(i => t.Args[i])];
                add(a, () => Tensor.Permute(g, back));
                break;
            case Op.Slice:
                int after = a.Sizes[t.Args[0]] - t.Args[1] - t.Sizes[t.Args[0]];
                add(a, () => Tensor.Pad(g, t.Args[0], t.Args[1], after));
                break;
            case Op.Pad:
                add(a, () => Tensor.Slice(g, t.Args[0], t.Args[1], a.Sizes[t.Args[0]]));
                break;
            case Op.MatMul:
                add(a, () => Tensor.MatMul(g, Tensor.Transpose(b)));
                add(b, () => Tensor.MatMul(Tensor.Transpose(a), g));
                break;

            // All three are plain products, so their gradients are the same three operations again.
            case Op.Conv:
                add(a, () => new(Op.ConvInput, a.Sizes, [g, b], t.Args));
                add(b, () => new(Op.ConvWeight, b.Sizes, [a, g], t.Args));
                break;
            case Op.ConvInput:
                add(a, () => new(Op.Conv, a.Sizes, [g, b], t.Args));
                add(b, () => new(Op.ConvWeight, b.Sizes, [g, a], t.Args));
                break;
            case Op.ConvWeight:
                add(a, () => new(Op.ConvInput, a.Sizes, [b, g], t.Args));
                add(b, () => new(Op.Conv, b.Sizes, [a, g], t.Args));
                break;

            case Op.MaxPool:
                add(a, () => new(Op.MaxPoolBack, a.Sizes, [a, t, g], t.Args));
                break;
            case Op.MaxPoolBack:
                // Each number got its share of the square's gradient. Which one is the largest does not change.
                add(b, () =>
                {
                    var share = new Tensor(Op.MaxPoolBack, t.Sizes, [a, t.Inputs[1], Tensor.Fill(1, b.Sizes)], t.Args) * g;
                    int size = t.Args[0];
                    return Tensor.Reshape(Tensor.Sum(Tensor.Reshape(share, b.Sizes[0], b.Sizes[1], b.Sizes[2], size, b.Sizes[3], size), 3, 5), b.Sizes);
                });
                break;

            case Op.Take:
                add(a, () => new(Op.AddAt, a.Sizes, [g, b]));
                break;
            case Op.AddAt:
                add(a, () => Tensor.Take(g, b));
                break;
            case Op.Put:
            {
                // With the axis in front, the written places are some rows: their gradient belongs to the values, and the
                // rest to the target. Which rows depends on the position, so it is Take and AddAt that find them.
                Tensor values = t.Inputs[1], at = t.Inputs[2];
                int axis = t.Args[0], length = values.Sizes[axis];
                int[] front = [axis, .. Enumerable.Range(0, t.Sizes.Length).Where(d => d != axis)];
                int[] home = [.. Enumerable.Range(0, front.Length).OrderBy(d => front[d])];
                int rows = t.Sizes[axis], width = t.Length / rows;
                Tensor Turned() => Tensor.Reshape(Tensor.Permute(g, front), rows, width);
                Tensor Places() => Tensor.Reshape(Tensor.Range(length) + Tensor.Reshape(at, 1), length);
                Tensor Returned(Tensor x, Tensor like) => Tensor.Permute(Tensor.Reshape(x, [.. front.Select(d => like.Sizes[d])]), home);
                add(values, () => Returned(Tensor.Take(Turned(), Places()), values));
                add(a, () => Returned(
                    Turned() * (1f - new Tensor(Op.AddAt, [rows, width], [Tensor.Fill(1, length, width), Places()])), a));
                break;
            }
            case Op.Select:
                add(t.Inputs[1], () => Tensor.Where(a, g, 0f));
                add(b, () => Tensor.Where(a, 0f, g));
                break;
            default:
                throw new NotSupportedException($"{t.Op} has no gradient.");
        }
    }
}
