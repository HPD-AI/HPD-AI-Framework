namespace HPD.ML.NeuralNetworks;

/// <summary>
/// Where each part of a network lives when several devices run it: how the rows of a batch are shared, which weights are
/// split, and which are stored in pieces or in the computer's memory. It decides how fast a run is and how much memory
/// it takes, never what comes out, and a saved model says nothing about it. Give it to <see cref="NetworkOptions.Placement"/>
/// or to a <see cref="Step"/>:
/// <code>
/// var mesh = Mesh.Over(Devices.All).Axes(2, 2, out var data, out var model);
/// var placement = Placement.For&lt;Gpt2&gt;(mesh, (p, net) =&gt;
/// {
///     p.Rows(data);
///     p.Weights(net).Store(data, Memory.Host);
///     foreach (var block in net.Blocks)
///     {
///         p.Split(block.Attention, Shard.Heads, model);
///         p.Recompute(block);
///     }
/// });
/// </code>
/// </summary>
/// <remarks>
/// Without one, a fit and a training step share the rows among all devices of the engine, which needs no choice and
/// changes no number, and every weight is whole on each; a step that predicts, a <see cref="Generator"/> and a model
/// that predicts run on one device.
/// <para>
/// One placement serves all of them: give it to <see cref="NetworkOptions.Placement"/> to train, to a
/// <see cref="Generator"/> to write, and to <c>model.On(placement)</c> to predict. Caches are spread as what is written
/// into them.
/// </para>
/// </remarks>
public abstract partial class Placement
{
    private protected Placement(Mesh mesh) => Mesh = mesh;

    /// <summary>The devices and how they are arranged.</summary>
    public Mesh Mesh { get; }

    /// <summary>
    /// A placement of networks of one class. What it says is said when it meets a network: <see cref="Of"/> gives that
    /// as data, which can be printed, compared, saved and changed.
    /// </summary>
    /// <param name="mesh">The devices.</param>
    /// <param name="place">Says where the parts of the network go. It may loop over them and depend on its settings.</param>
    public static Placement For<TNet>(Mesh mesh, Action<Placing, TNet> place) where TNet : Module
    {
        ArgumentNullException.ThrowIfNull(mesh);
        ArgumentNullException.ThrowIfNull(place);
        return new Deferred<TNet>(mesh, place);
    }

    /// <summary>
    /// A placement on one device, for what needs no other, such as recomputing and the computer's memory:
    /// <code>var placement = Placement.For&lt;Net&gt;((p, net) =&gt; p.Recompute(net.Blocks[0]));</code>
    /// </summary>
    /// <param name="place">Says where the parts of the network go.</param>
    public static Placement For<TNet>(Action<Placing, TNet> place) where TNet : Module
        => For(NeuralNetworks.Mesh.Over(NeuralNetworks.Devices.First(1)).Axis(out _), place);

    /// <summary>The rows of each batch shared among these devices, and every weight whole on each.</summary>
    public static PlacementMap Rows(Devices devices)
    {
        var mesh = Mesh.Over(devices).Axis(out _);
        return new PlacementMap(mesh, 0, null, null, []);
    }

    /// <summary>One device.</summary>
    public static PlacementMap OneDevice { get; } = Rows(Devices.First(1));

    /// <summary>
    /// What this placement says about this network, checked against it. A <see cref="Step"/> takes this, because it does
    /// not know which network it runs.
    /// </summary>
    public abstract PlacementMap Of(Module network);

    private sealed class Deferred<TNet>(Mesh mesh, Action<Placing, TNet> place) : Placement(mesh) where TNet : Module
    {
        public override PlacementMap Of(Module network)
        {
            ArgumentNullException.ThrowIfNull(network);
            if (network is not TNet net)
                throw new ArgumentException($"This placement is for a {typeof(TNet).Name}, not for a {network.GetType().Name}.");
            var placing = new Placing(Mesh, net);
            place(placing, net);
            return placing.Map().Of(network);
        }

        public override string ToString() => $"A placement of {typeof(TNet).Name} on {Mesh}; Of(network) says what it places where.";
    }
}

/// <summary>
/// One thing that a placement says. A split has a <see cref="Shard"/> or an <see cref="Axis"/>; one with
/// <see cref="Recompute"/> says what is computed again; anything else says how weights are stored.
/// </summary>
/// <param name="Part">The layer or weight, by the name it is saved under, and "" for the whole network.</param>
/// <param name="Shard">The way the layer is split, or null.</param>
/// <param name="Axis">The axis the weight is split along, or null.</param>
/// <param name="Direction">The direction of the mesh, or null for weights that are stored whole.</param>
/// <param name="Memory">Where they are stored, of a rule that stores.</param>
/// <param name="Recompute">Whether the layer's values are computed again for the backward pass instead of kept.</param>
public sealed record PlacementRule(
    string Part, Shard? Shard = null, int? Axis = null, int? Direction = null, Memory? Memory = null, bool Recompute = false)
{
    /// <summary>Whether it splits weights for computing, rather than saying how they are stored.</summary>
    public bool IsSplit => Shard is not null || Axis is not null;

    private string Name => Part.Length == 0 ? "." : Part;

    public override string ToString()
        => Recompute ? $"recompute {Name}"
            : Shard is not null ? $"split {Name} by {Shard} along {Direction}"
            : Axis is not null ? $"split {Name} axis {Axis} along {Direction}"
            : $"store {Name} in {(Memory == NeuralNetworks.Memory.Host ? "host" : "device")}{(Direction is { } d ? $" along {d}" : "")}";

    internal static PlacementRule Parse(string line)
    {
        static string Part(string name) => name == "." ? "" : name;
        static int Number(string text) => int.Parse(text, System.Globalization.CultureInfo.InvariantCulture);
        static Memory In(string text) => text switch
        {
            "host" => NeuralNetworks.Memory.Host,
            "device" => NeuralNetworks.Memory.Device,
            _ => throw new FormatException($"'{text}' is no memory: write host or device.")
        };

        return line.Split(' ', StringSplitOptions.RemoveEmptyEntries) switch
        {
            ["recompute", var part] => new(Part(part), Recompute: true),
            ["split", var part, "by", var way, "along", var d] => new(Part(part), new Shard(way), Direction: Number(d)),
            ["split", var part, "axis", var axis, "along", var d] => new(Part(part), Axis: Number(axis), Direction: Number(d)),
            ["store", var part, "in", var memory] => new(Part(part), Memory: In(memory)),
            ["store", var part, "in", var memory, "along", var d] => new(Part(part), Direction: Number(d), Memory: In(memory)),
            _ => throw new FormatException($"'{line}' is not a line of a placement.")
        };
    }
}

/// <summary>
/// A placement as data: a mesh, the direction rows are shared along, and a list of rules that name parts as their
/// weights are saved. <see cref="ToString"/> writes it as text, which <see cref="Parse"/> reads again.
/// </summary>
public sealed class PlacementMap : Placement, IEquatable<PlacementMap>
{
    private readonly string? _network, _settings;

    internal PlacementMap(
        Mesh mesh, int? rows, string? network, string? settings, IReadOnlyList<PlacementRule> rules, Placements? bound = null)
        : base(mesh)
    {
        RowsAlong = rows;
        (_network, _settings) = (network, settings);
        Rules = rules;
        Bound = bound;
    }

    /// <summary>The direction of the mesh that the rows of a batch are shared along, or null: each device computes all.</summary>
    public int? RowsAlong { get; }

    /// <summary>
    /// Why <c>Placement.Suggest</c> chose this placement, or null for one that was written by hand, read or changed.
    /// </summary>
    public PlacementSuggestion? Suggestion { get; internal set; }

    /// <summary>What it says, in the order in which it was said.</summary>
    public IReadOnlyList<PlacementRule> Rules { get; }

    /// <summary>What it says about the network it has met, or null before <see cref="Of"/>.</summary>
    internal Placements? Bound { get; }

    public override PlacementMap Of(Module network)
    {
        ArgumentNullException.ThrowIfNull(network);
        if (Rules.Count == 0)
        {
            for (int d = 0; d < Mesh.Rank; d++)
                if (Mesh.Shape[d] != 1 && RowsAlong != d)
                    throw Placements.Unused(Mesh, d);
            return this;
        }
        var (name, settings) = (network.GetType().FullName!, Convert.ToHexString(network.Options()));
        if (name != _network || settings != _settings)
            throw new ArgumentException(
                $"This placement was made for a {_network}{(name == _network ? " with other settings" : "")}, and is asked about a " +
                $"{name}. Make it again for this network, with Placement.For.");
        return new(Mesh, RowsAlong, _network, _settings, Rules, Placements.Of(this, network)) { Suggestion = Suggestion };
    }

    /// <summary>This placement without what it says about a part and about everything inside it.</summary>
    /// <param name="part">A name as in <see cref="Rules"/>.</param>
    public PlacementMap Without(string part)
    {
        ArgumentNullException.ThrowIfNull(part);
        PlacementRule[] left =
        [
            .. Rules.Where(r => !(part.Length == 0 || r.Part == part
                || r.Part.StartsWith(part, StringComparison.Ordinal) && r.Part[part.Length] is '.' or '['))
        ];
        return new(Mesh, RowsAlong, left.Length == 0 ? null : _network, left.Length == 0 ? null : _settings, left);
    }

    /// <summary>This placement and what <paramref name="place"/> adds to it, for this network.</summary>
    /// <remarks>Take away first, with <see cref="Without"/>, what you want to say in another way.</remarks>
    public PlacementMap Change<TNet>(TNet network, Action<Placing, TNet> place) where TNet : Module
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(place);
        _ = Of(network);
        var placing = new Placing(Mesh, network, RowsAlong, Rules);
        place(placing, network);
        return placing.Map().Of(network);
    }

    /// <summary>Reads what <see cref="ToString"/> wrote.</summary>
    public static PlacementMap Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var lines = new Queue<string>(text.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));
        string Next() => lines.Count > 0 ? lines.Dequeue() : throw new FormatException("This is not a whole placement.");
        if (Next() != "placement")
            throw new FormatException("A placement begins with the line 'placement'.");

        if (Next().Split(' ', 4) is not ["mesh", var shape, "over", var devices])
            throw new FormatException("The second line of a placement says its mesh, such as 'mesh 2x2 over all'.");
        var mesh = new Mesh(
            [.. shape.Split('x').Select(s => s == "*" ? Mesh.Rest : int.Parse(s, System.Globalization.CultureInfo.InvariantCulture))],
            NeuralNetworks.Devices.Parse(devices));

        int? rows = null;
        string? network = null, settings = null;
        var rules = new List<PlacementRule>();
        while (lines.Count > 0)
        {
            string line = Next();
            if (line.Split(' ') is ["rows", "along", var d])
                rows = int.Parse(d, System.Globalization.CultureInfo.InvariantCulture);
            else if (line.Split(' ') is ["network", var type, var bytes])
                (network, settings) = (type, bytes == "-" ? "" : bytes);
            else
                rules.Add(PlacementRule.Parse(line));
        }
        if (rows is { } along && (along < 0 || along >= mesh.Rank))
            throw new FormatException($"The mesh {mesh} has no direction {along}.");
        return new(mesh, rows, network, settings, rules);
    }

    /// <summary>Writes it to a text file.</summary>
    public void Save(string path) => File.WriteAllText(path, ToString());

    /// <summary>Reads a file that <see cref="Save"/> wrote.</summary>
    public static PlacementMap Load(string path) => Parse(File.ReadAllText(path));

    /// <summary>Whether both say the same, in whatever order.</summary>
    public bool Equals(PlacementMap? other)
        => other is not null && Mesh.Equals(other.Mesh) && RowsAlong == other.RowsAlong && _network == other._network
           && _settings == other._settings && Rules.ToHashSet().SetEquals(other.Rules);

    public override bool Equals(object? other) => Equals(other as PlacementMap);

    public override int GetHashCode() => HashCode.Combine(Mesh, RowsAlong, _network, Rules.Distinct().Count());

    public override string ToString()
    {
        var text = new System.Text.StringBuilder("placement\n").Append($"mesh {Mesh} over {Mesh.Chosen}\n");
        if (_network is not null)
            text.Append($"network {_network} {(_settings is { Length: > 0 } ? _settings : "-")}\n");
        if (RowsAlong is { } rows)
            text.Append($"rows along {rows}\n");
        foreach (var rule in Rules)
            text.Append($"{rule}\n");
        return text.ToString();
    }
}

/// <summary>What the function given to <see cref="Placement.For"/> says where things go with.</summary>
public sealed class Placing
{
    private readonly Mesh _mesh;
    private readonly Module _network;
    private readonly ModuleParts _parts = new();
    private readonly List<PlacementRule> _rules;
    private int? _rows;

    internal Placing(Mesh mesh, Module network, int? rows = null, IEnumerable<PlacementRule>? rules = null)
    {
        (_mesh, _network, _rows) = (mesh, network, rows);
        _rules = [.. rules ?? []];
        network.Describe(_parts);
    }

    /// <summary>Shares the rows of each batch among the devices along this direction.</summary>
    public void Rows(Direction direction)
    {
        int index = Index(direction);
        if (_rows is { } other && other != index)
            throw new ArgumentException($"The rows are shared along direction {other} already. Rows go along one direction.");
        _rows = index;
    }

    /// <summary>All weights of a layer and of the layers inside it, or of the whole network.</summary>
    public PlacedWeights Weights(Module part) => new(this, Name(part));

    /// <summary>One weight.</summary>
    public PlacedWeights Weights(Weight weight) => new(this, Name(weight));

    /// <summary>
    /// Splits a layer in one of the ways it names, such as attention by <see cref="Shard.Heads"/>: each device along the
    /// direction stores its part and computes with it.
    /// </summary>
    public void Split(Module part, Shard way, Direction direction)
    {
        ArgumentNullException.ThrowIfNull(way);
        _rules.Add(new(Name(part), way, Direction: Index(direction)));
    }

    /// <summary>Splits one weight or state along an axis of it.</summary>
    public void Split(Stored numbers, int axis, Direction direction)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(axis);
        _rules.Add(new(Name(numbers), Axis: axis, Direction: Index(direction)));
    }

    /// <summary>
    /// Does not keep what a layer computes on the way from the forward to the backward pass, but computes it again there.
    /// It takes the memory of one call of the layer less for each call, and the time of computing it once more, and changes
    /// no number: random ones, such as those of dropout, are the same again, and what the layer writes, such as the
    /// averages of <see cref="BatchNorm"/>, is written once. What goes into the layer is still kept, and so is what comes
    /// out of it where the backward pass of what follows reads it. So say it for each of a network's blocks, not for the
    /// whole network, which would have nothing left to save.
    /// </summary>
    /// <param name="part">A layer of the network, or the network. Layers inside it may be said too.</param>
    public void Recompute(Module part)
    {
        var rule = new PlacementRule(Name(part), Recompute: true);
        if (!_rules.Contains(rule))
            _rules.Add(rule);
    }

    internal void Store(string part, Direction? direction, Memory memory)
        => _rules.Add(new(part, Direction: direction is null ? null : Index(direction), Memory: memory));

    internal PlacementMap Map()
        => new(_mesh, _rows, _rules.Count == 0 ? null : _network.GetType().FullName,
            _rules.Count == 0 ? null : Convert.ToHexString(_network.Options()), [.. _rules]);

    private int Index(Direction direction)
    {
        ArgumentNullException.ThrowIfNull(direction);
        return direction.Mesh.Equals(_mesh)
            ? direction.Index
            : throw new ArgumentException($"This is {direction}, but the placement is on a mesh of {_mesh}. Take directions from that mesh.");
    }

    private string Name(Module part)
    {
        ArgumentNullException.ThrowIfNull(part);
        if (part == _network)
            return "";
        return _parts.Layers.FirstOrDefault(p => p.Layer == part).Name
               ?? throw new ArgumentException(
                   $"This {part.GetType().Name} is not a part of the network that is placed. Take it from the net that the function is given.");
    }

    private string Name(Stored numbers)
    {
        ArgumentNullException.ThrowIfNull(numbers);
        return _parts.Found.FirstOrDefault(p => p.Stored == numbers).Name
               ?? throw new ArgumentException(
                   "These numbers are not of the network that is placed. Take them from the net that the function is given.");
    }
}

/// <summary>Weights that a placement says how to store.</summary>
public sealed class PlacedWeights
{
    private readonly Placing _placing;
    private readonly string _part;

    internal PlacedWeights(Placing placing, string part) => (_placing, _part) = (placing, part);

    /// <summary>
    /// Each device along the direction keeps its part of every weight, and what the optimizer remembers of it, and they
    /// are put together on each to compute with: for each use, such as again for the backward pass, and let go after it.
    /// It takes less memory and moves more numbers.
    /// </summary>
    public void Store(Direction direction, Memory memory = Memory.Device)
    {
        ArgumentNullException.ThrowIfNull(direction);
        _placing.Store(_part, direction, memory);
    }

    /// <summary>
    /// Keeps them, and what the optimizer remembers of them, in this memory. In the computer's memory they are taken to
    /// the device only near where a run uses them, frozen ones too, by running it in several pieces one after another;
    /// <see cref="PlacementReport.Stretches"/> says how many. It costs the copying. An engine with one memory, such as
    /// the built-in one, has nothing to move.
    /// </summary>
    public void Store(Memory memory) => _placing.Store(_part, null, memory);
}

/// <summary>A placement laid on one network: where each of its weights and states goes.</summary>
internal sealed class Placements
{
    private Placements() { }

    public Dictionary<Stored, Home> Homes { get; } = [];

    /// <summary>The layers whose values are computed again instead of kept.</summary>
    public HashSet<Module> Recomputed { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The name of each of the network's layers, "" for the network itself.</summary>
    public Dictionary<Module, string> Parts { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The name of each of the network's weights and states.</summary>
    public Dictionary<Stored, string> Names { get; } = [];

    public static ArgumentException Unused(Mesh mesh, int direction)
        => new($"Nothing is placed along direction {direction} of the mesh {mesh}, so its devices would all do the same. " +
               "Share the rows or split weights along it, or leave it out of the mesh.");

    public static Placements Of(PlacementMap map, Module network)
    {
        var parts = new ModuleParts();
        network.Describe(parts);
        var layers = new Dictionary<string, Module> { [""] = network };
        foreach (var (name, layer) in parts.Layers)
            layers.TryAdd(name, layer);
        var numbers = new Dictionary<string, Stored>();
        var placed = new Placements();
        foreach (var (name, layer) in layers)
            placed.Parts.TryAdd(layer, name);
        foreach (var (name, stored) in parts.Found)
        {
            numbers.TryAdd(name, stored);
            placed.Names.TryAdd(stored, name);
        }

        var split = new Dictionary<Stored, List<Along>>();
        var pieces = new Dictionary<Stored, HashSet<int>>();
        var memories = new Dictionary<Stored, Memory>();

        int Checked(int direction)
            => direction >= 0 && direction < map.Mesh.Rank
                ? direction
                : throw new ArgumentException($"The mesh {map.Mesh} has no direction {direction}.");

        void Cut(Stored stored, Along along)
        {
            if (!split.TryGetValue(stored, out var all))
                split[stored] = all = [];
            foreach (var other in all)
            {
                if (other.Direction == along.Direction && other.Axis == along.Axis)
                {
                    if (along.Like is not null)
                        all[all.IndexOf(other)] = along;
                    return;
                }
                if (other.Direction == along.Direction || other.Axis == along.Axis)
                    throw new ArgumentException(
                        $"'{placed.Names.GetValueOrDefault(stored)}' is given two placements that disagree: axis {other.Axis} along " +
                        $"direction {other.Direction}, and axis {along.Axis} along direction {along.Direction}. A weight that several " +
                        "layers share, or that another is added to, has one placement.");
            }
            all.Add(along);
        }

        int? rows = map.RowsAlong is { } r ? Checked(r) : null;
        foreach (var rule in map.Rules)
        {
            string name = rule.Part.Length == 0 ? "the network" : $"'{rule.Part}'";
            if (rule.Recompute)
                placed.Recomputed.Add(layers.GetValueOrDefault(rule.Part)
                                      ?? throw new ArgumentException($"The network has no layer {name}, which '{rule}' names."));
            else if (rule.IsSplit)
            {
                int d = Checked(rule.Direction ?? throw new ArgumentException($"'{rule}' names no direction."));
                if (d == rows)
                    throw new ArgumentException(
                        $"'{rule}' splits weights along the direction that shares the rows. Give the mesh another direction for it: " +
                        "Mesh.Over(devices).Axes(2, 2, out var data, out var model).");
                if (rule.Shard is { } way)
                {
                    if (way == Shard.Positions)
                        throw new NotSupportedException("Splitting positions among devices is not built yet.");
                    var layer = layers.GetValueOrDefault(rule.Part)
                                ?? throw new ArgumentException($"The network has no layer {name}, which '{rule}' names.");
                    var says = layer.SplitRules();
                    if (says.Refused.FirstOrDefault(x => x.Way == way) is { Why: { } why })
                        throw new ArgumentException($"{name} cannot be split by {way}. {why}");
                    var cut = says.Ways.Where(x => x.Way == way).ToList();
                    if (cut.Count == 0)
                        throw new ArgumentException(
                            $"A {layer.GetType().Name} ({name}) has no split called {way}. " +
                            (says.Ways.Count > 0
                                ? $"It has: {string.Join(", ", says.Ways.Select(x => x.Way).Distinct())}."
                                : "It names none: split the layers inside it, or a weight by its axis."));
                    foreach (var (_, stored, axis) in cut)
                        Cut(stored, new(d, axis));
                }
                else
                    Cut(numbers.GetValueOrDefault(rule.Part)
                        ?? throw new ArgumentException($"The network has no weight {name}, which '{rule}' names."), new(d, rule.Axis!.Value));
            }
            else
            {
                Stored[] stores = numbers.TryGetValue(rule.Part, out var one)
                    ? [one]
                    : layers.ContainsKey(rule.Part)
                        ?
                        [
                            .. parts.Found
                                .Where(f => f.Stored is Weight && (rule.Part.Length == 0 || f.Name.StartsWith(rule.Part, StringComparison.Ordinal)
                                    && f.Name[rule.Part.Length] is '.' or '['))
                                .Select(f => f.Stored).Distinct()
                        ]
                        : throw new ArgumentException($"The network has nothing named {name}, which '{rule}' names.");
                if (stores.Length == 0)
                    throw new ArgumentException($"{name} has no weights to store.");
                foreach (var stored in stores)
                {
                    var memory = rule.Memory ?? Memory.Device;
                    if (memories.TryGetValue(stored, out var other) && other != memory)
                        throw new ArgumentException(
                            $"'{placed.Names[stored]}' is stored in two memories, {other} and {memory}. A weight has one placement.");
                    memories[stored] = memory;
                    if (rule.Direction is { } direction)
                    {
                        if (!pieces.TryGetValue(stored, out var along))
                            pieces[stored] = along = [];
                        along.Add(Checked(direction));
                    }
                }
            }
        }

        // What is added to a split weight is split with it.
        foreach (var layer in layers.Values.Distinct())
            foreach (var (added, axis, to, of) in layer.SplitRules().Added)
                if (split.TryGetValue(to, out var all))
                    foreach (var along in all.Where(a => a.Axis == of).ToList())
                        Cut(added, new(along.Direction, axis, to, of));

        for (int d = 0; d < map.Mesh.Rank; d++)
            if (map.Mesh.Shape[d] != 1 && rows != d && !split.Values.Any(a => a.Any(x => x.Direction == d))
                && !pieces.Values.Any(p => p.Contains(d)))
                throw Unused(map.Mesh, d);

        foreach (var stored in split.Keys.Union(pieces.Keys).Union(memories.Keys))
            placed.Homes[stored] = new(
                split.TryGetValue(stored, out var cuts) ? [.. cuts] : null,
                pieces.TryGetValue(stored, out var kept) ? [.. kept.Select(d => new Along(d, -1))] : null,
                memories.GetValueOrDefault(stored));
        return placed;
    }
}
