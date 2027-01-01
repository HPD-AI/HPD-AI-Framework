namespace HPD.ML.NeuralNetworks;

/// <summary>In which memory a weight is kept from run to run.</summary>
public enum Memory
{
    /// <summary>That of the device which computes with it.</summary>
    Device,

    /// <summary>The computer's, from where it goes to the device for each run that uses it.</summary>
    Host
}

/// <summary>
/// An axis of a weight that is made of equal blocks, one after another, such as the heads of attention or the groups of a
/// convolution. A split of that axis falls between blocks, so that each device has whole ones and nothing has to move.
/// </summary>
/// <param name="Axis">The axis.</param>
/// <param name="Count">How many blocks it is made of; below 2 it says nothing.</param>
public readonly record struct Blocks(int Axis, int Count);

/// <summary>One direction of a mesh along which a weight is cut.</summary>
/// <param name="Direction">The direction.</param>
/// <param name="Axis">The axis of the weight, or -1 to let the cut be chosen.</param>
/// <param name="Like">
/// The weight this one is added to, where the split follows that one: its parts then begin where that one's do.
/// </param>
/// <param name="LikeAxis">Which of its axes.</param>
internal readonly record struct Along(int Direction, int Axis, Stored? Like = null, int LikeAxis = 0);

/// <summary>Where a stored value lives from run to run, as a placement says it, said before there is a mesh.</summary>
/// <param name="Split">The directions along which the devices each have a part, to keep it and to compute with it.</param>
/// <param name="Pieces">
/// The directions along which the devices each have a part to keep only: the parts are put together before an operation
/// computes with it, its gradient is added up and cut, and the optimizer works on the piece. A direction that is also in
/// <paramref name="Split"/> adds nothing.
/// </param>
/// <param name="Memory">In which memory.</param>
internal sealed record Home(Along[]? Split = null, Along[]? Pieces = null, Memory Memory = Memory.Device)
{
    public static Home Whole { get; } = new();

    /// <summary>How a value of this shape is spread on a mesh.</summary>
    /// <param name="weight">What stands for it in the step.</param>
    /// <param name="used">
    /// Whether operations of the step compute with it, and so get it whole where it is in pieces. What an optimizer
    /// remembers is only read by the update, which works on the piece.
    /// </param>
    /// <param name="blocks">What the module that made it says about one of its axes, whatever it is split along.</param>
    /// <param name="summed">
    /// Whether it is a sum that each device may have a part of until it is read, as the added up gradients of several
    /// batches. Not for what is kept in pieces, which would take the memory of the whole.
    /// </param>
    /// <param name="rows">The direction the rows are shared along, or -1 for none.</param>
    /// <param name="byRows">Whether single rows of it are read and written, so that pieces are cut along its columns.</param>
    public Placed On(
        Tensor weight, Mesh mesh, bool used, Blocks blocks = default, bool summed = false, int rows = Mesh.Data, bool byRows = false)
    {
        var along = new Along?[mesh.Rank];
        foreach (var one in Split ?? [])
            if (mesh.Size(one.Direction) > 1)
                along[one.Direction] = one;
        var split = Layout.Whole(mesh);
        foreach (var one in along.OfType<Along>())
        {
            var cut = Cut.Of(Extent(weight, one.Axis), mesh.Size(one.Direction), Align(weight, one, blocks));
            split = split.With(one.Direction, Entry.Split(one.Axis, cut));
        }
        var stored = split;
        if (Pieces is { Length: > 0 } pieces && weight.Sizes.Length > 0)
        {
            // One direction after another: each cuts what those before it have left.
            int[] held = [.. weight.Sizes];
            stored = Layout.Whole(mesh);
            for (int d = 0; d < mesh.Rank; d++)
            {
                var piece = pieces.FirstOrDefault(p => p.Direction == d, new(-1, -1));
                if (mesh.Size(d) == 1 || along[d] is null && piece.Direction < 0)
                    continue;
                int axis = along[d]?.Axis ?? (piece.Axis >= 0 ? piece.Axis
                    : byRows && weight.Sizes.Length > 1 ? 1
                    : Array.IndexOf(weight.Sizes, weight.Sizes.Max()));
                // A split that is the first cut of its axis is made as for computing.
                var cut = along[d] is not null && held[axis] == Extent(weight, axis)
                    ? split[d].Cut!
                    : Cut.Of(held[axis], mesh.Size(d));
                stored = stored.With(d, Entry.Split(axis, cut));
                held[axis] = cut.Longest;
            }
        }
        else if (summed && rows >= 0 && mesh.Size(rows) > 1)
            stored = split = stored.With(rows, Entry.Partial);
        return new(stored, used ? split : stored, Memory);
    }

    private static int Extent(Tensor weight, int axis)
        => axis < weight.Sizes.Length
            ? weight.Sizes[axis]
            : throw new ArgumentException($"{weight} has no axis {axis} to split it along.");

    /// <summary>At multiples of what a part may begin, for its own form and blocks and for those of the one it follows.</summary>
    public static int Align(Tensor weight, Along along, Blocks blocks, bool form = true)
    {
        int align = Layout.Align(weight, along.Axis, blocks, form);
        if (along.Like is { Leaf: { } like } other && along.LikeAxis < like.Sizes.Length
            && like.Sizes[along.LikeAxis] == weight.Sizes[along.Axis])
            align = Layout.Both(align, Layout.Align(like, along.LikeAxis, other.Blocks, form), weight.Sizes[along.Axis]);
        return align;
    }
}

/// <summary>How one weight of a program is placed.</summary>
/// <param name="Stored">What each device keeps of it from run to run, which new numbers are put back into.</param>
/// <param name="Used">What the operations of the step get of it, moved there from what is kept.</param>
/// <param name="Memory">Where it is kept.</param>
internal sealed record Placed(Layout Stored, Layout Used, Memory Memory = Memory.Device)
{
    /// <summary>Kept and computed with in one layout, on the device.</summary>
    public static implicit operator Placed(Layout layout) => new(layout, layout);
}
