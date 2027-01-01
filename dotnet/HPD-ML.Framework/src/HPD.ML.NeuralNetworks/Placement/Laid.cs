namespace HPD.ML.NeuralNetworks;

/// <summary>
/// A recorded computation laid on the devices that run it: the mesh, what each input is, and where each weight, state and
/// cache goes. Everything that runs a network does this and no other thing: a <see cref="Step"/>, a fit, a
/// <see cref="Generator"/> and a model that predicts.
/// </summary>
/// <param name="Graph">The computation, with what is recomputed or put together for each use said in it.</param>
/// <param name="Mesh">The devices, as they are arranged.</param>
/// <param name="Devices">The engine's number of each.</param>
/// <param name="Roles">What each input is.</param>
/// <param name="Placed">Where each weight of the graph goes: those of the network, and then the caches.</param>
/// <param name="Rows">The direction the rows are shared along, or -1.</param>
internal sealed record Laid(
    Graph Graph, Mesh Mesh, int[] Devices, Role[] Roles, Placed[] Placed, int Rows, Home?[] Homes, Blocks[] Blocks,
    Stored[] Used, IReadOnlyList<string> Caches, Placements? Placements)
{
    /// <param name="graph">
    /// The computation as one device runs it. Its weights are those of <paramref name="used"/> in their order, and then one
    /// for each cache; an update of a cache says what is written into it, which decides how it is spread.
    /// </param>
    /// <param name="placement">What the user said, bound to the network, or null.</param>
    /// <param name="used">The weights and states that it reads.</param>
    /// <param name="roles">What each input is.</param>
    /// <param name="caches">What each cache is called.</param>
    /// <param name="shareRows">
    /// Whether, with nothing said, all devices share the rows: they do to learn, which changes no number. Predicting runs on
    /// one, because a batch of one, as of a text written word by word, has nothing to share, and splitting weights moves
    /// numbers between devices at every layer, which only pays where one device cannot hold them.
    /// </param>
    public static Laid Out(
        Graph graph, PlacementMap? placement, IEngine engine, Stored[] used, Role[] roles, IReadOnlyList<string> caches,
        bool shareRows)
    {
        Mesh mesh;
        int[] devices;
        int along; // the direction the rows are shared along, or -1
        if (placement is null)
        {
            devices = shareRows ? [.. Enumerable.Range(0, engine.Devices)] : [0];
            (mesh, along) = (new(devices.Length), 0);
        }
        else
        {
            (mesh, devices) = placement.Mesh.On(engine.Devices);
            along = placement.RowsAlong ?? -1;
        }

        // What an optimizer remembers of a weight goes where the weight goes.
        var placements = placement?.Bound;
        Home?[] homes = [.. used.Select(s => placements?.Homes.GetValueOrDefault(s.Follows ?? s)), .. caches.Select(_ => (Home?)null)];
        if (placements is not null && placements.Homes.Count + placements.Recomputed.Count > 0 && used.Length > 0
            && homes.All(h => h is null) && !graph.Steps.Any(s => Within(s, placements.Recomputed)))
            throw new ArgumentException(
                "Nothing that this placement places is used by the step. Make it for the network that the step runs: placement.Of(network).");
        Blocks[] blocks = [.. used.Select(s => (s.Follows ?? s).Blocks), .. caches.Select(_ => default(Blocks))];
        Placed[] placed =
        [
            .. used.Select((s, i) => (homes[i] ?? Home.Whole).On(
                graph.Weights[i], mesh, used: s is Weight, blocks[i], s.Summed, along,
                graph.Updates.Any(u => u.Weight == i && u.Rows is not null))),
            .. caches.Select(_ => (Placed)Layout.Whole(mesh))
        ];
        // What is recomputed, and what is put together for each use, is said in the graph itself, for every engine.
        graph = Recomputing.Apply(
            graph, placements?.Recomputed ?? [], [.. placed.Select(p => !p.Used.Equals(p.Stored))]);
        if (mesh.Devices > 1 && caches.Count > 0)
            placed = Planner.Carried(graph, mesh, roles, placed, along, used.Length);
        return new(graph, mesh, devices, roles, placed, along, homes, blocks, used, caches, placements);
    }

    public PlacementReport Report(IEngine engine)
        => PlacementReport.Of(
            Graph, Mesh, Devices, Roles, Placed, Rows, Homes, Blocks, Names(), Caches.Count,
            engine.MemoryLimit(Devices[0]), engine.HostWindow,
            Placements?.Recomputed ?? [],
            [.. (Placements?.Recomputed.Select(m => Placements.Parts[m]) ?? []).Order(StringComparer.Ordinal)]);

    private string[] Names()
    {
        var names = new string[Used.Length + Caches.Count];
        var seen = new Dictionary<Stored, int>();
        for (int i = 0; i < Used.Length; i++)
        {
            var owner = Used[i].Follows ?? Used[i];
            string name = Placements?.Names.GetValueOrDefault(owner) ?? $"weight {seen.GetValueOrDefault(owner, seen.Count)}";
            seen.TryAdd(owner, seen.Count);
            names[i] = owner == Used[i] ? name : $"{name}, remembered by the optimizer";
        }
        for (int i = 0; i < Caches.Count; i++)
            names[Used.Length + i] = Caches[i];
        return names;
    }

    /// <summary>A name for each cache, by the layer that keeps it, in the order in which they are given.</summary>
    public static string[] NameCaches(Recording recording)
    {
        var count = new Dictionary<string, int>();
        return
        [
            .. recording.Caches.Keys.Select(cache =>
            {
                string layer = recording.CacheScopes.GetValueOrDefault(cache)?.Name ?? "";
                int number = count[layer] = count.GetValueOrDefault(layer) + 1;
                return layer.Length == 0 ? $"cache {number}" : $"{layer}, cache {number}";
            })
        ];
    }

    private static bool Within(Tensor tensor, HashSet<Module> modules)
    {
        for (var scope = tensor.Scope; scope is not null; scope = scope.Parent)
            if (modules.Contains(scope.Module))
                return true;
        return false;
    }
}
