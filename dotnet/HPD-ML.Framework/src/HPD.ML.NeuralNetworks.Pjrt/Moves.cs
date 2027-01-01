namespace HPD.ML.NeuralNetworks.Pjrt;

// What moves numbers between devices. A device's number is its replica's, and its coordinates are those of the mesh.

internal sealed partial class StableHlo
{
    /// <summary>
    /// A value from one layout to another, direction by direction, with what each change needs and no more: nothing for
    /// a part of what a device already has whole, an exchange of all with all from one split axis to another, a reduce
    /// and cut from parts of a sum to parts of an axis, and a gather only where every device needs all of an axis.
    /// </summary>
    private string Move(string x, Moving moving)
    {
        var (sizes, now, to) = moving;
        var from = now;
        int rank = _mesh.Rank;

        // A later direction that splits an axis cuts the part that an earlier one left. So when an earlier one changes
        // how that axis lies, the later one has to be undone and done again.
        var changes = new bool[rank];
        for (int d = 0; d < rank; d++)
            changes[d] = !from[d].Equals(to[d]) || Under(d);
        bool Shares(int e, int d)
            => new[] { from[e], to[e] }.Any(a => a.Holds == Holds.Split && (from[d].On(a.Axis) || to[d].On(a.Axis)));
        bool Under(int d) => Enumerable.Range(0, d).Any(e => changes[e] && Shares(e, d));

        // What has to be undone, the last cut first.
        for (int d = rank - 1; d >= 0; d--)
        {
            if (!changes[d] || now[d].Holds != Holds.Split)
                continue;
            int axis = now[d].Axis;
            bool free = !Under(d);
            // From one axis to another, which is done in one exchange below.
            if (free && to[d].Holds == Holds.Split && to[d].Axis != axis)
                continue;
            // To parts of a sum, or to other parts of the same axis, which a reduce and cut then makes of them.
            if (to[d].Holds == Holds.Partial || (free && to[d].On(axis)))
            {
                x = Placed(x, now.Sizes(sizes), d, now[d]);
                now = now.With(d, Entry.Partial);
            }
            else
            {
                x = Gathered(x, now.Sizes(sizes), d, now[d]);
                now = now.With(d, Entry.Whole);
            }
        }

        // Sums that every device needs whole, all at once.
        int[] added = [.. Enumerable.Range(0, rank).Where(d => now[d].Holds == Holds.Partial && to[d].Holds == Holds.Whole)];
        if (added.Length > 0)
        {
            x = AmongDevices(x, now.Sizes(sizes), "add", _mesh.Groups(added));
            foreach (int d in added)
                now = now.With(d, Entry.Whole);
        }

        // And what has to be done, the first cut first.
        for (int d = 0; d < rank; d++)
        {
            Entry was = now[d], then = to[d];
            if (was.Equals(then))
                continue;
            int[] held = now.Sizes(sizes);
            x = (was.Holds, then.Holds) switch
            {
                (Holds.Whole, Holds.Split) => Mine(x, held, d, then),
                (Holds.Whole, Holds.Partial) => FirstOnly(x, held, d),
                (Holds.Split, Holds.Split) => Exchanged(x, held, d, was, then),
                (Holds.Partial, Holds.Split) => AddedAndCut(x, held, d, then),
                _ => throw new InvalidOperationException($"There is no move from {from} to {to}.")
            };
            now = now.With(d, then);
        }
        return x;
    }

    /// <summary>
    /// A move that is only made where a number is not 0, and gives zeros elsewhere. The number is the same on every
    /// device, so all of them take the same way.
    /// </summary>
    private string MoveWhen(string x, int[] sizes, string when, Moving moving)
    {
        string taken = Compare("NE", when, Number(0), []);
        string result = $"%{_last++}";
        _code.Append($"{result} = \"stablehlo.if\"({taken}) ({{\n");
        string moved = Move(x, moving);
        _code.Append($"\"stablehlo.return\"({moved}) : ({Type(sizes)}) -> ()\n}}, {{\n");
        string none = Number(0, sizes);
        _code.Append($"\"stablehlo.return\"({none}) : ({Type(sizes)}) -> ()\n}}) : (tensor<i1>) -> {Type(sizes)}\n");
        return result;
    }

    private static int[] With(int[] sizes, int axis, int size)
    {
        int[] changed = [.. sizes];
        changed[axis] = size;
        return changed;
    }

    /// <summary>A number of this device's own, out of one for each.</summary>
    private string OfDevice(IEnumerable<int> numbers) => Row($"[{List(numbers)}]", [], "i32");

    /// <summary>This device's line of a table that has one for each device.</summary>
    private string Row(string numbers, int[] line, string element)
    {
        string table = Let($"stablehlo.constant dense<{numbers}> : {Type([_mesh.Devices, .. line], element)}");
        string device = Convert(Let("\"stablehlo.replica_id\"() : () -> tensor<ui32>"), [], "ui32", "i32");
        string zero = Int(0);
        int[] one = [1, .. line];
        string row = Let(
            $"stablehlo.dynamic_slice {table}, {List(one.Select((_, d) => d == 0 ? device : zero))}, sizes = [{List(one)}] : " +
            $"({Type([_mesh.Devices, .. line], element)}, {List(one.Select(_ => "tensor<i32>"))}) -> {Type(one, element)}");
        return Reshape(row, one, line, element);
    }

    private string Joined(List<(string Value, int[] Sizes)> parts, int axis, int[] sizes)
        => parts.Count == 1
            ? parts[0].Value
            : Let($"stablehlo.concatenate {List(parts.Select(p => p.Value))}, dim = {axis} : " +
                  $"({List(parts.Select(p => Type(p.Sizes)))}) -> {Type(sizes)}");

    private string Stretch(string x, int[] sizes, int axis, int start, int length)
        => Part(x, sizes, With([.. sizes.Select(_ => 0)], axis, start), With(sizes, axis, length));

    // Room after the last number of an axis, so that a part that runs past the end can be taken.
    private (string, int[]) WithRoom(string x, int[] sizes, int axis, Cut cut)
    {
        if (Enumerable.Range(0, cut.Parts).All(k => cut.Begin(k) + cut.Longest <= cut.Extent))
            return (x, sizes);
        int[] none = [.. sizes.Select(_ => 0)];
        return (Padded(x, sizes, none, With(none, axis, cut.Longest)), With(sizes, axis, sizes[axis] + cut.Longest));
    }

    /// <summary>The part of a whole axis that this device has, along one direction.</summary>
    private string Mine(string x, int[] sizes, int direction, Entry to)
    {
        var (axis, cut) = (to.Axis, to.Cut!);
        var (all, shape) = WithRoom(x, sizes, axis, cut);
        string start = OfDevice(Enumerable.Range(0, _mesh.Devices).Select(d => cut.Begin(_mesh.At(d, direction))));
        string zero = Int(0);
        int[] part = With(sizes, axis, cut.Longest);
        return Let(
            $"stablehlo.dynamic_slice {all}, {List(part.Select((_, d) => d == axis ? start : zero))}, sizes = [{List(part)}] : " +
            $"({Type(shape)}, {List(part.Select(_ => "tensor<i32>"))}) -> {Type(part)}");
    }

    // The parts, which lie one after another in slots of the length of the longest, put together.
    private string Together(string x, int[] slots, int axis, Cut cut)
    {
        var used = Enumerable.Range(0, cut.Parts).Where(k => cut.Length(k) > 0).ToArray();
        if (used.All(k => cut.Begin(k) == k * cut.Longest))
            return Stretch(x, slots, axis, 0, cut.Extent);
        return Joined(
            [.. used.Select(k => (Stretch(x, slots, axis, k * cut.Longest, cut.Length(k)), With(slots, axis, cut.Length(k))))],
            axis, With(slots, axis, cut.Extent));
    }

    /// <summary>All of the axis again on every device along one direction.</summary>
    private string Gathered(string x, int[] sizes, int direction, Entry from)
    {
        var (axis, cut) = (from.Axis, from.Cut!);
        int[] slots = With(sizes, axis, sizes[axis] * cut.Parts);
        string all = Let(
            $"\"stablehlo.all_gather\"({x}) {{all_gather_dim = {axis} : i64, replica_groups = {Groups(_mesh.Groups(direction))}}} : " +
            $"({Type(sizes)}) -> {Type(slots)}");
        return Together(all, slots, axis, cut);
    }

    /// <summary>A part as a part of a sum: in its places of the whole axis, with 0 elsewhere. Nothing moves.</summary>
    private string Placed(string x, int[] sizes, int direction, Entry from)
    {
        var (axis, cut) = (from.Axis, from.Cut!);
        if (cut.Padded)
        {
            string valid = OfDevice(Enumerable.Range(0, _mesh.Devices).Select(d => cut.Length(_mesh.At(d, direction))));
            string places = Spread(Let($"stablehlo.iota dim = 0 : {Type([cut.Longest], "i32")}"), [cut.Longest], sizes, [axis], "i32");
            string mine = Compare("LT", places, Spread(valid, [], sizes, [], "i32"), sizes, "i32");
            x = Select(mine, x, Number(0, sizes), sizes);
        }
        int[] room = With(sizes, axis, cut.Extent + cut.Longest);
        string zeros = Number(0, room), start = OfDevice(Enumerable.Range(0, _mesh.Devices).Select(d => cut.Begin(_mesh.At(d, direction))));
        string zero = Int(0);
        string placed = Let(
            $"stablehlo.dynamic_update_slice {zeros}, {x}, {List(sizes.Select((_, d) => d == axis ? start : zero))} : " +
            $"({Type(room)}, {Type(sizes)}, {List(sizes.Select(_ => "tensor<i32>"))}) -> {Type(room)}");
        return Stretch(placed, room, axis, 0, cut.Extent);
    }

    private string FirstOnly(string x, int[] sizes, int direction)
    {
        string where = OfDevice(Enumerable.Range(0, _mesh.Devices).Select(d => _mesh.At(d, direction)));
        string first = Spread(Compare("EQ", where, Int(0), [], "i32"), [], sizes, [], "i1");
        return Select(first, x, Number(0, sizes), sizes);
    }

    // The parts of a cut of an axis, each with room for the longest, one behind another along a new first axis.
    private (string Value, int[] Sizes) Slots(string x, int[] sizes, int axis, Cut cut)
    {
        var (all, shape) = WithRoom(x, sizes, axis, cut);
        int[] one = [1, .. With(sizes, axis, cut.Longest)], slots = [cut.Parts, .. one[1..]];
        List<(string, int[])> parts =
        [
            .. Enumerable.Range(0, cut.Parts).Select(k => (Reshape(Stretch(all, shape, axis, cut.Begin(k), cut.Longest), one[1..], one), one))
        ];
        return (Joined(parts, 0, slots), slots);
    }

    /// <summary>From parts of one axis to parts of another: each device sends each other one what that one now holds.</summary>
    private string Exchanged(string x, int[] sizes, int direction, Entry from, Entry to)
    {
        var (axis, cut) = (from.Axis, from.Cut!);
        var (slots, shape) = Slots(x, sizes, to.Axis, to.Cut!);
        string received = Let(
            $"\"stablehlo.all_to_all\"({slots}) {{split_dimension = 0 : i64, concat_dimension = 0 : i64, split_count = {cut.Parts} : i64, " +
            $"replica_groups = {Groups(_mesh.Groups(direction))}}} : ({Type(shape)}) -> {Type(shape)}");
        // Slot k is from device k: its part of the axis that was split.
        List<(string, int[])> parts = [];
        for (int k = 0; k < cut.Parts; k++)
        {
            if (cut.Length(k) == 0)
                continue;
            int[] taken = With(With(shape, 0, 1), axis + 1, cut.Length(k));
            parts.Add((Part(received, shape, With([.. shape.Select(_ => 0)], 0, k), taken), taken));
        }
        int[] whole = With(With(shape, 0, 1), axis + 1, cut.Extent);
        return Reshape(Joined(parts, axis + 1, whole), whole, whole[1..]);
    }

    /// <summary>From parts of a sum to parts of an axis: each device gets the sum of its own part only.</summary>
    private string AddedAndCut(string x, int[] sizes, int direction, Entry to)
    {
        var (slots, shape) = Slots(x, sizes, to.Axis, to.Cut!);
        int[] one = With(shape, 0, 1);
        string sum = Let(
            $"\"stablehlo.reduce_scatter\"({slots}) ({{\n^bb0(%x: tensor<f32>, %y: tensor<f32>):\n" +
            "%z = stablehlo.add %x, %y : tensor<f32>\nstablehlo.return %z : tensor<f32>\n}) " +
            $"{{scatter_dimension = 0 : i64, replica_groups = {Groups(_mesh.Groups(direction))}}} : ({Type(shape)}) -> {Type(one)}");
        return Reshape(sum, one, one[1..]);
    }

    /// <summary>The value with 0 in the places of padding.</summary>
    private string Cleared(string x, int[] sizes, Moving moving)
    {
        var (whole, _, layout) = moving;
        string result = x;
        for (int axis = 0; axis < whole.Length; axis++)
        {
            if (!Enumerable.Range(0, layout.Rank).Any(d => layout[d].On(axis) && layout[d].Cut!.Padded))
                continue;
            int held = sizes[axis];
            var lines = Enumerable.Range(0, _mesh.Devices).Select(
                device => $"[{List(layout.Places(_mesh, device, axis, whole[axis]).Select(place => place >= 0 ? "true" : "false"))}]");
            string valid = Row($"[{List(lines)}]", [held], "i1");
            result = Select(Spread(valid, [held], sizes, [axis], "i1"), result, Number(0, sizes), sizes);
        }
        return result;
    }
}
