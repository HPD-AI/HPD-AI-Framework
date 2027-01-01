namespace HPD.ML.NeuralNetworks;

using System.Runtime.CompilerServices;

/// <summary>A part of a network that a rule of <see cref="Optimizer.For"/> names: a layer, or one weight.</summary>
public readonly struct NetworkPart
{
    private NetworkPart(Module? module, Weight? weight) => (Module, Weight) = (module, weight);

    internal Module? Module { get; }

    internal Weight? Weight { get; }

    public static implicit operator NetworkPart(Module module) => new(module, null);

    public static implicit operator NetworkPart(Weight weight) => new(null, weight);
}

/// <summary>Says which parts of a network have which optimizer: what <see cref="Optimizer.For"/> gives.</summary>
public sealed class OptimizerRules
{
    private readonly List<(Optimizer? By, NetworkPart[] Parts)> _rules = [];

    internal OptimizerRules() { }

    internal IReadOnlyList<(Optimizer? By, NetworkPart[] Parts)> Rules => _rules;

    /// <summary>These layers, with all their weights, and these weights are changed by this optimizer.</summary>
    /// <remarks>
    /// One optimizer may be given several rules. What it is set to do for all weights, such as its decay, still depends on
    /// each weight as it does by itself.
    /// </remarks>
    public void With(Optimizer optimizer, params NetworkPart[] parts)
    {
        ArgumentNullException.ThrowIfNull(optimizer);
        CheckInside(optimizer);
        Add(optimizer, parts);
    }

    /// <summary>These layers, with all their weights, and these weights are not changed.</summary>
    public void Frozen(params NetworkPart[] parts) => Add(null, parts);

    private void Add(Optimizer? by, NetworkPart[] parts)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Length == 0)
            throw new ArgumentException($"A rule for {by?.Description ?? "frozen weights"} names nothing. Name a layer or a weight.");
        if (parts.Any(p => p.Module is null && p.Weight is null))
            throw new ArgumentException(
                $"A rule for {by?.Description ?? "frozen weights"} names a part that is null, such as a bias that the layer was " +
                "made without.");
        _rules.Add((by, [.. parts]));
    }

    internal static void CheckInside(Optimizer optimizer)
    {
        if (optimizer is IRuledOptimizer)
            throw new ArgumentException(
                "An optimizer made with Optimizer.For cannot be one of the optimizers of another, or inside one. Write all rules in one.");
        if (optimizer.OnlyUsedRows)
            throw new ArgumentException(
                "Set OnlyUsedRows on the outer optimizer (onlyUsedRows of Optimizer.For), and not on one inside it: it is said once for all.");
    }
}

/// <summary>Marks the optimizers that <see cref="Optimizer.For"/> makes.</summary>
internal interface IRuledOptimizer;

/// <summary>Rules that have not met a network. It only gives the optimizer that has.</summary>
internal sealed class UnboundOptimizer<TNet>(Optimizer otherwise, Action<OptimizerRules, TNet> use)
    : Optimizer(otherwise.Given), IRuledOptimizer
    where TNet : Module
{
    // For as long as the network is there.
    private readonly ConditionalWeakTable<Module, BoundOptimizer> _bound = [];

    private protected override string Named => $"Optimizer.For<{typeof(TNet).Name}>, otherwise {otherwise.Description}";

    protected override string RecordedSettings => ""; // Named says it all

    private protected override Optimizer Bind(Module network)
    {
        if (network is not TNet net)
            throw new ArgumentException($"This optimizer is for a {typeof(TNet).Name}, not for a {network.GetType().Name}.", nameof(network));
        return _bound.GetValue(network, _ =>
        {
            var rules = new OptimizerRules();
            use(rules, net);
            return new BoundOptimizer(network, otherwise, rules) { OnlyUsedRows = OnlyUsedRows };
        });
    }

    internal override void NeedBound() => throw new InvalidOperationException(
        $"This optimizer was made with Optimizer.For<{typeof(TNet).Name}> and has not met a network, so it does not know which " +
        "weights are which. In your own loop, call Update on optimizer.Of(network).");

    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
    {
        NeedBound();
        return null!;
    }
}

/// <summary>Rules looked up in one network: every weight of it has an optimizer or is frozen.</summary>
internal sealed class BoundOptimizer : Optimizer, IRuledOptimizer
{
    private readonly Module _network;

    // Each weight once, in the order of the network, with its name and its optimizer, which is null if it is frozen.
    private readonly OrderedDictionary<Weight, (string Name, Optimizer? By)> _assigned = [];

    // Its own rate, the one told in the progress, is that of otherwise.
    public BoundOptimizer(Module network, Optimizer otherwise, OptimizerRules rules)
        : base(otherwise.Given, [.. rules.Rules.Select(r => r.By).OfType<Optimizer>().Append(otherwise).Distinct()])
    {
        _network = network;
        var parts = new ModuleParts();
        network.Describe(parts);
        var names = new OrderedDictionary<Weight, string>();
        foreach (var (name, stored) in parts.Found)
            if (stored is Weight weight)
                names.TryAdd(weight, name);

        var ruled = new Dictionary<Weight, (Optimizer? By, string Rule)>();
        foreach (var (by, named) in rules.Rules)
        {
            string what = by is null ? "frozen" : by.Description;
            foreach (var part in named)
            {
                Weight[] weights;
                string rule;
                if (part.Weight is { } one)
                {
                    if (!names.TryGetValue(one, out var name))
                        throw new ArgumentException(
                            $"A rule for {what} matches no weight: it names a weight that is not one of this {network.GetType().Name}.");
                    (weights, rule) = ([one], $"{what} for the weight '{name}'");
                }
                else
                {
                    var module = part.Module!;
                    string? name = module == network ? "" : parts.Layers.FirstOrDefault(l => l.Layer == module).Name;
                    if (name is null)
                        throw new ArgumentException(
                            $"A rule for {what} matches no weight: it names a {module.GetType().Name} that is not a layer of this " +
                            $"{network.GetType().Name}.");
                    weights = [.. module.Numbers().Select(n => n.Stored).OfType<Weight>().Distinct()];
                    rule = $"{what} for the layer '{(name.Length == 0 ? "." : name)}'";
                    if (weights.Length == 0)
                        throw new ArgumentException(
                            $"A rule for {what} matches no weight: the layer '{name}', a {module.GetType().Name}, has none.");
                }

                foreach (var weight in weights)
                    if (!ruled.TryAdd(weight, (by, rule)))
                        throw new ArgumentException(
                            $"'{names[weight]}' is named by two rules: {ruled[weight].Rule}, and {rule}. A weight has one optimizer, " +
                            "and a rule for one weight does not go over a rule for its layer. Name the other weights of that layer " +
                            "one by one instead.");
            }
        }

        foreach (var (weight, name) in names)
            _assigned.Add(weight, (name, ruled.TryGetValue(weight, out var said) ? said.By : otherwise));
    }

    /// <summary>Every weight of the network, and what a checkpoint says changes it.</summary>
    internal IEnumerable<(Weight Weight, string Name, string By)> Assignments
        => _assigned.Select(a => (a.Key, a.Value.Name, DescriptionOf(a.Key)));

    internal override string DescriptionOf(Weight weight)
        => _assigned.TryGetValue(weight, out var assigned) && assigned.By is { } by
            ? OnlyUsedRows ? by.Description + " on used rows only" : by.Description
            : "frozen";

    // The rules as they came out, in the order of the network.
    private protected override string Named
        => $"{_network.GetType().Name} with " + string.Join("; ", _assigned.Values
            .GroupBy(a => a.By?.Description ?? "frozen")
            .Select(g => $"{g.Key} for {string.Join(", ", g.Select(a => a.Name))}"));

    protected override string RecordedSettings => ""; // Named says it all

    public override string ToString()
        => string.Join(Environment.NewLine, _assigned.Select(a => $"{a.Value.Name}: {DescriptionOf(a.Key)}"));

    private protected override Optimizer Bind(Module network)
        => network == _network
            ? this
            : throw new ArgumentException(
                $"This optimizer is bound to another {_network.GetType().Name}. Call Of on the optimizer that Optimizer.For gave.",
                nameof(network));

    internal override bool Trains(Weight weight)
        => _assigned.TryGetValue(weight, out var assigned)
            ? assigned.By is not null
            : throw new InvalidOperationException(
                $"A gradient is of a weight of {weight.Leaf} that is not in the {_network.GetType().Name} that this optimizer is " +
                "bound to. Take the gradients with Gradients.Of(loss, network), and give other weights an optimizer of their own.");

    private Optimizer By(Weight weight) => _assigned[weight].By!;

    // Each weight has one of those inside, and only that one is asked.
    internal override bool CanTakeRows(Weight weight) => By(weight).CanTakeRows(weight);

    protected override Tensor Next(Tensor weight, Tensor gradient, Memory memory)
        => Next(By(memory.Weight), weight, gradient, memory);
}
