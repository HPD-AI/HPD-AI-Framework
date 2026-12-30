namespace HPD.ML.NeuralNetworks;

using System.Globalization;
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

    /// <summary>The same in the computer's memory. It is copied to the device for each run.</summary>
    public required long HostBytes { get; init; }

    /// <summary>The device's part of what a run is given.</summary>
    public required long InputBytes { get; init; }

    /// <summary>
    /// What a run makes on the way, at the most at one time, if the operations ran one after another and each result were
    /// its own. It is an estimate: an engine may fuse operations and need less, or need room of its own and need more.
    /// </summary>
    public required long WorkingBytes { get; init; }

    /// <summary>The sum of the above.</summary>
    public long PeakBytes => WeightBytes + HostBytes + InputBytes + WorkingBytes;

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

    /// <summary>What is worth knowing, such as a device that has no part of a split weight.</summary>
    public required IReadOnlyList<string> Notes { get; init; }

    public override string ToString()
    {
        static string Size(long bytes)
            => bytes < 10_000 ? $"{bytes} B"
                : bytes < 10_000_000 ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e3:F1} kB")
                : bytes < 10_000_000_000 ? string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e6:F1} MB")
                : string.Create(CultureInfo.InvariantCulture, $"{bytes / 1e9:F1} GB");

        var text = new StringBuilder()
            .Append($"Mesh {Mesh}, devices {string.Join(", ", Devices)}. On each device, about {Size(PeakBytes)}")
            .AppendLine(DeviceLimit is { } limit ? $" of {Size(limit)}:" : ":")
            .AppendLine($"  weights {Size(WeightBytes)}, from the computer's memory {Size(HostBytes)}, inputs {Size(InputBytes)}, " +
                        $"working {Size(WorkingBytes)}")
            .AppendLine($"  receives {Size(MovedBytes)} from others in each run");
        foreach (var numbers in Numbers)
            text.AppendLine(
                $"  {numbers.Name} {Tensor.Describe(numbers.Shape)}: keeps {Tensor.Describe(numbers.Kept)}, computes with " +
                $"{Tensor.Describe(numbers.Computes)}{(numbers.Memory == Memory.Host ? ", in the computer's memory" : "")}");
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
        string[] names, long? limit)
    {
        var whole = Layout.Whole(mesh);
        var (each, spread, stored) = mesh.Devices > 1
            ? Planner.Plan(graph, mesh, roles, placed, rows)
            : (graph, [.. graph.Inputs.Select(_ => whole)], [.. graph.Weights.Select(_ => whole)]);

        var notes = new List<string>();
        for (int i = 0; i < graph.Weights.Length; i++)
            Check(graph.Weights[i], each, i, mesh, placed[i], homes[i], blocks[i], names[i], notes);

        var numbers = new List<PlacedNumbers>();
        long held = 0, host = 0;
        for (int i = 0; i < graph.Weights.Length; i++)
        {
            var sizes = graph.Weights[i].Sizes;
            long bytes = Bytes(stored[i], sizes);
            if (placed[i].Memory == Memory.Host)
                host += bytes;
            else
                held += bytes;
            numbers.Add(new(names[i], sizes, stored[i].Sizes(sizes), placed[i].Used.Sizes(sizes), placed[i].Memory));
        }
        long inputs = graph.Inputs.Select((x, i) => Bytes(spread[i], x.Sizes)).Sum();
        var (working, largest) = Working(each);
        long moved = each.Steps.Where(s => s.Op == Op.Move).Sum(s => Received(s.Moving!, mesh));

        // What must be there at once, whatever an engine does with the rest.
        long least = held + host + inputs + largest;
        string? problem = limit is { } has && least > has
            ? $"Each device needs at least {least} bytes, for its weights ({held + host}), its inputs ({inputs}) and the largest " +
              $"single operation ({largest}), and has {has}. Split or store more weights, use more devices, or make the batch smaller."
            : null;
        if (host > 0)
            notes.Add("Weights in the computer's memory are copied to the device for the whole run: they free none of its memory yet.");
        return new()
        {
            Devices = devices, Mesh = mesh.ToString(), WeightBytes = held, HostBytes = host, InputBytes = inputs, WorkingBytes = working,
            MovedBytes = moved, DeviceLimit = limit, Problem = problem, Numbers = numbers, Notes = notes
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

    // Everything counts as floats, which is what the engines for several devices make of small forms too.
    private static (long Peak, long Largest) Working(Graph graph)
    {
        static long Size(Tensor t) => (long)t.Length * sizeof(float);

        var outside = graph.Inputs.Concat(graph.Weights).ToHashSet();
        // A reshape is its input in another shape, and a number that is everywhere the same takes no room.
        var root = new Dictionary<Tensor, Tensor>();
        Tensor Root(Tensor t) => root.GetValueOrDefault(t, t);
        var last = new Dictionary<Tensor, int>();
        for (int i = 0; i < graph.Steps.Length; i++)
        {
            var step = graph.Steps[i];
            if (step.Op == Op.Reshape)
                root[step] = Root(step.Inputs[0]);
            foreach (var input in step.Inputs)
                last[Root(input)] = i;
        }
        foreach (var kept in graph.Outputs.Concat(graph.Updates.Select(u => u.Value)))
            last[Root(kept)] = graph.Steps.Length;

        long live = 0, peak = 0, largest = 0;
        for (int i = 0; i < graph.Steps.Length; i++)
        {
            var step = graph.Steps[i];
            if (step.Op is Op.Reshape or Op.Fill || outside.Contains(step))
                continue;
            live += Size(step);
            peak = Math.Max(peak, live);
            largest = Math.Max(largest, Size(step) + step.Inputs.Select(Root).Distinct()
                .Where(x => !outside.Contains(x) && x.Op != Op.Fill).Sum(Size));
            foreach (var done in step.Inputs.Select(Root).Distinct())
                if (!outside.Contains(done) && done.Op != Op.Fill && last[done] == i)
                    live -= Size(done);
        }
        return (peak, largest);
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
