namespace HPD.ML.NeuralNetworks;

/// <summary>In which memory a value is kept from run to run.</summary>
internal enum Memory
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
internal readonly record struct Blocks(int Axis, int Count);

/// <summary>Where a stored value lives from run to run, said before there is a mesh.</summary>
/// <param name="Split">
/// The axis along which the devices of <see cref="Mesh.Model"/> each have a part, to keep it and to compute with it, or
/// null if each of them has all.
/// </param>
/// <param name="Pieces">
/// The axis along which a weight is cut among all devices that <paramref name="Split"/> does not already tell apart, to
/// keep it only: they are put together before an operation computes with it, its gradient is added up and cut, and the
/// optimizer works on the piece. Null to keep it as it is computed with.
/// </param>
/// <param name="Memory">In which memory.</param>
/// <param name="Summed">
/// Whether it is a sum that each device may have a part of until it is read, as the added up gradients of several
/// batches. Not for what is kept in pieces, which would take the memory of the whole.
/// </param>
/// <param name="Blocks">
/// What the module that made the weight says about one of its axes, whatever it is split along.
/// </param>
internal readonly record struct Home(
    int? Split = null, int? Pieces = null, Memory Memory = Memory.Device, bool Summed = false, Blocks Blocks = default)
{
    /// <summary>How a value of this shape is spread on a mesh.</summary>
    /// <param name="weight">What stands for it in the step.</param>
    /// <param name="used">
    /// Whether operations of the step compute with it, and so get it whole where it is in pieces. What an optimizer
    /// remembers is only read by the update, which works on the piece.
    /// </param>
    public Placed On(Tensor weight, Mesh mesh, bool used)
    {
        var split = Layout.Declared(weight, Split ?? -1, mesh, Blocks);
        var stored = split;
        if (Pieces is { } axis)
        {
            if (axis < 0 || axis >= weight.Sizes.Length)
                throw new ArgumentException($"{weight} has no axis {axis} to keep it in pieces along.");
            // One direction after another: each cuts what those before it have left.
            int[] held = [.. weight.Sizes];
            stored = Layout.Whole(mesh);
            for (int d = 0; d < mesh.Rank; d++)
            {
                var along = split[d];
                if (mesh.Size(d) == 1)
                    continue;
                int cut = along.Holds == Holds.Split ? along.Axis : axis;
                var entry = Entry.Split(cut, Cut.Of(held[cut], mesh.Size(d)));
                stored = stored.With(d, entry);
                held[cut] = entry.Cut!.Longest;
            }
        }
        else if (Summed && mesh.Size(Mesh.Data) > 1)
            stored = split = stored.With(Mesh.Data, Entry.Partial);
        return new(stored, used ? split : stored, Memory);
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
