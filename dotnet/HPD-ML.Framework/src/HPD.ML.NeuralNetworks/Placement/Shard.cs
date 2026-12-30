namespace HPD.ML.NeuralNetworks;

/// <summary>
/// A way in which a layer's weights can be split among devices, such as by the heads of attention. A layer says what
/// each way means for its weights in <see cref="Module.Splits"/>, so a layer of your own can have ways of its own:
/// <code>public static readonly Shard Experts = new("experts");</code>
/// Two with one name are the same way.
/// </summary>
public sealed record Shard
{
    public Shard(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (name.Any(char.IsWhiteSpace))
            throw new ArgumentException($"The name of a split is one word, not '{name}'.", nameof(name));
        Name = name;
    }

    public string Name { get; }

    /// <summary>Each device holds the weights of some of the numbers that come out.</summary>
    public static Shard Outputs { get; } = new("outputs");

    /// <summary>
    /// Each device holds the weights of some of the numbers that go in. After a layer that is split by
    /// <see cref="Outputs"/> it takes what that layer left on each device, so nothing has to move between them.
    /// </summary>
    public static Shard Inputs { get; } = new("inputs");

    /// <summary>Each device holds some of the heads of attention.</summary>
    public static Shard Heads { get; } = new("heads");

    /// <summary>Each device holds the numbers of some channels, in a layer that works on each alone.</summary>
    public static Shard Channels { get; } = new("channels");

    /// <summary>Each device holds a part of the positions of a text. Not built yet: a placement that asks for it is refused.</summary>
    public static Shard Positions { get; } = new("positions");

    public override string ToString() => Name;
}

/// <summary>What a layer says in <see cref="Module.Splits"/> about splitting its weights among devices.</summary>
public sealed class SplitRules
{
    internal SplitRules() { }

    internal List<(Shard Way, Stored Numbers, int Axis)> Ways { get; } = [];
    internal List<(Shard Way, string Why)> Refused { get; } = [];
    internal List<(Stored Added, int Axis, Stored To, int Of)> Added { get; } = [];

    /// <summary>A split in this way cuts these numbers along this axis. Call it once for each of the layer's weights that are cut.</summary>
    /// <param name="numbers">A weight or state; null, such as a bias that the layer was made without, says nothing.</param>
    public void Along(Shard way, Stored? numbers, int axis)
    {
        ArgumentNullException.ThrowIfNull(way);
        ArgumentOutOfRangeException.ThrowIfNegative(axis);
        if (numbers is not null)
            Ways.Add((way, numbers, axis));
    }

    /// <summary>A split in this way is not possible as the layer is set up.</summary>
    /// <param name="why">What the user is told, with what to change.</param>
    public void Refuse(Shard way, string why) => Refused.Add((way, why));

    /// <summary>
    /// The numbers <paramref name="added"/> are added to those of <paramref name="to"/>, as the two small matrices of a
    /// low rank adapter (LoRA) are: its axis <paramref name="axis"/> runs along axis <paramref name="of"/> of that one.
    /// Where a placement splits that axis of <paramref name="to"/>, this one is split with it, at the same places.
    /// </summary>
    public void Follows(Stored? added, int axis, Stored to, int of)
    {
        ArgumentNullException.ThrowIfNull(to);
        ArgumentOutOfRangeException.ThrowIfNegative(axis);
        ArgumentOutOfRangeException.ThrowIfNegative(of);
        if (added is not null)
            Added.Add((added, axis, to, of));
    }
}
