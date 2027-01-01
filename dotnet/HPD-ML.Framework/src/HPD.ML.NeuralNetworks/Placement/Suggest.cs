namespace HPD.ML.NeuralNetworks;

using System.Globalization;
using System.Text;

/// <summary>One placement that <c>Placement.Suggest</c> looked at.</summary>
/// <param name="What">What it does.</param>
/// <param name="PeakBytes">What each device would hold at the most, or null if it cannot be carried out.</param>
/// <param name="Seconds">What a step would take, by the same rough measure as the chosen one's, or null.</param>
/// <param name="Why">Why it cannot be used, or null if it fits and only takes longer.</param>
public sealed record PlacementTry(string What, long? PeakBytes, double? Seconds, string? Why);

/// <summary>Why <c>Placement.Suggest</c> chose the placement it gave: see <see cref="PlacementMap.Suggestion"/>.</summary>
public sealed record PlacementSuggestion
{
    internal PlacementSuggestion() { }

    /// <summary>What was chosen.</summary>
    public required string Chosen { get; init; }

    /// <summary>What a step takes on each device with it.</summary>
    public required PlacementReport Report { get; init; }

    /// <summary>
    /// Roughly what one step takes, in seconds. It counts the arithmetic of matrix products, what is written in a device's
    /// memory, what moves between devices and what is copied to and from the computer's memory, each at a fixed speed of
    /// the order of a middle-sized GPU. Use it to compare placements, not to know how long a run takes: it knows nothing
    /// of your devices, of waiting, or of the time it takes to compile.
    /// </summary>
    public required double Seconds { get; init; }

    /// <summary>What a device may hold, or null if neither you nor the engine said.</summary>
    public required long? Memory { get; init; }

    /// <summary>The others that were looked at, in the order in which they were.</summary>
    public required IReadOnlyList<PlacementTry> Tried { get; init; }

    public override string ToString()
    {
        static string Time(double seconds)
            => seconds < 0.01
                ? string.Create(CultureInfo.InvariantCulture, $"about {seconds * 1000:F1} ms a step")
                : string.Create(CultureInfo.InvariantCulture, $"about {seconds * 1000:F0} ms a step");

        var text = new StringBuilder()
            .Append($"Chosen: {Chosen}. About {PlacementReport.Size(Report.PeakBytes)} on each device")
            .Append(Memory is { } memory ? $" of {PlacementReport.Size(memory)}" : "")
            .AppendLine($", {Time(Seconds)} (both estimates).");
        foreach (var one in Tried)
            text.Append($"  {one.What}: ")
                .AppendLine(one.Why ?? $"fits in {PlacementReport.Size(one.PeakBytes ?? 0)}, {Time(one.Seconds ?? 0)}, slower");
        return text.ToString();
    }
}

public abstract partial class Placement
{
    /// <summary>
    /// A placement under which a step of the network fits its devices, the one that takes the least time of those it looks
    /// at:
    /// <code>
    /// var placement = Placement.Suggest(network, [batch], memory: 16L &lt;&lt; 30);
    /// Console.WriteLine(placement.Suggestion);    // what it chose and why, and what did not fit
    /// </code>
    /// It looks at sharing the rows among devices, at the splits that the layers name in <see cref="Module.Splits"/> (your
    /// own layers' too), at keeping weights in pieces, at computing blocks again and at keeping weights in the computer's
    /// memory, the last two only as far as needed. The same network, inputs, devices and memory give the same placement.
    /// Nothing is run and no weight changes, but the shapes of the network are decided as by a first run.
    /// </summary>
    /// <param name="network">The network. Its layers that hold other layers are the blocks that may be computed again.</param>
    /// <param name="examples">
    /// What one run is given, of the shapes of a batch. Only the shapes matter. With no <paramref name="step"/> there is one,
    /// and it is what the network takes.
    /// </param>
    /// <param name="devices">Which of the engine's devices may be used; all if not given. Fewer may be chosen.</param>
    /// <param name="memory">
    /// How many bytes each device may hold. If not given, 95% of what the engine says a device has, and no limit where the
    /// engine does not say.
    /// </param>
    /// <param name="training">False to suggest for predicting.</param>
    /// <param name="step">
    /// What your step does with its inputs, as given to <see cref="Step"/>. If not given: the network, and to train, the
    /// mean square of what it gives, and an update of every weight by <see cref="Adam"/>, which takes the memory that a
    /// fit with Adam takes.
    /// </param>
    /// <param name="precision">The precision of the step.</param>
    /// <exception cref="InvalidOperationException">Nothing that it looks at fits; the message says what did not and by how much.</exception>
    public static PlacementMap Suggest(
        Module network, Values[] examples, Devices? devices = null, long? memory = null, bool training = true,
        Func<Tensor[], Tensor[]>? step = null, Precision precision = Precision.Float32)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(examples);
        if (memory is <= 0)
            throw new ArgumentOutOfRangeException(nameof(memory), memory, "A device holds at least a byte.");
        if (step is null)
        {
            if (examples.Length != 1)
                throw new ArgumentException(
                    $"With {examples.Length} inputs, say what the step does with them: give step, as you would to new Step(...).",
                    nameof(examples));
            step = training
                ? x =>
                {
                    var given = network.Forward(x[0]);
                    var loss = Tensor.Mean(given * given);
                    new Adam().Update(Gradients.Of(loss));
                    return [loss];
                }
                : x => [network.Forward(x[0])];
        }
        return new Suggesting(network, [examples], devices ?? NeuralNetworks.Devices.All, memory, training, step, precision).Choose();
    }

    /// <summary>
    /// A placement under which a <see cref="Generator"/> with these options can write with the network: the weights and
    /// the memory of the text, the caches, fit the devices, and among what fits, the one that writes a word fastest.
    /// <code>
    /// var placement = Placement.Suggest(network, options, memory: 16L &lt;&lt; 30);
    /// var generator = new Generator(network, options, placement: placement);
    /// </code>
    /// It looks at what the other Suggest looks at, but for computing again, which writing has nothing to do with.
    /// </summary>
    /// <param name="network">The network, as a <see cref="Generator"/> takes it.</param>
    /// <param name="writing">
    /// How it will write: what counts is <see cref="GenerationOptions.Answers"/>, the rows, and
    /// <see cref="GenerationOptions.PromptChunk"/>, the longest it is given at once.
    /// </param>
    /// <param name="devices">Which of the engine's devices may be used; all if not given. Fewer may be chosen.</param>
    /// <param name="memory">How many bytes each device may hold, as for the other Suggest.</param>
    /// <param name="precision">The precision of the generator.</param>
    public static PlacementMap Suggest(
        Module network, GenerationOptions writing, Devices? devices = null, long? memory = null,
        Precision precision = Precision.Float32)
    {
        ArgumentNullException.ThrowIfNull(network);
        ArgumentNullException.ThrowIfNull(writing);
        if (memory is <= 0)
            throw new ArgumentOutOfRangeException(nameof(memory), memory, "A device holds at least a byte.");
        int rows = writing.Answers, chunk = writing.PromptChunk;
        Values[] Words(int length) => [new(new float[rows * length], rows, length)];
        // A word at a time is what takes the time; a chunk of a prompt is what takes the most memory at once.
        Values[][] runs = chunk > 1 ? [Words(1), Words(chunk)] : [Words(1)];
        return new Suggesting(
            network, runs, devices ?? NeuralNetworks.Devices.All, memory, false, x => [network.Forward(x[0])], precision).Choose();
    }
}

/// <summary>
/// The search behind <c>Placement.Suggest</c>. A candidate is an arrangement of devices, a <see cref="Way"/> of
/// spreading weights along the second direction, and how far each <see cref="Saving"/> is taken. A new kind of choice is a
/// further way or saving.
/// </summary>
internal sealed class Suggesting(
    Module network, Values[][] runs, Devices devices, long? memory, bool training, Func<Tensor[], Tensor[]> step, Precision precision)
{
    /// <summary>
    /// A way of spreading weights over several devices: splits of layers, or, with none, all weights kept in pieces.
    /// </summary>
    private sealed record Way(string What, IReadOnlyList<(Module Layer, Shard Way)>? Splits);

    /// <summary>
    /// What takes less memory and more time: something done to so many of a list of things, the more the less memory.
    /// </summary>
    private sealed record Saving(int Of, Func<int, string> What, Action<Said, int> Take);

    /// <summary>What the savings of a candidate have said, which is put into a placement at once.</summary>
    private sealed record Said(List<Module> Again, HashSet<Weight> Away);

    private sealed record Candidate(int Rows, int Pieces, Way? Way, IReadOnlyList<Saving> Savings, int[] Taken);

    private sealed record Tried(Candidate Candidate, PlacementMap Map, PlacementReport Report, string What);

    private readonly List<PlacementTry> _tries = [];
    private readonly List<Tried> _fitting = [];
    private long? _budget;
    private int[] _devices = [];
    private List<Weight> _weights = [];
    private int _there;
    private long _smallest = long.MaxValue; // of those that did not fit
    private string _smallestWhat = "";

    public PlacementMap Choose()
    {
        var engine = Engine.Current;
        _there = engine.Devices;
        _devices = devices.Of(_there);
        _budget = memory ?? (engine.MemoryLimit(_devices[0]) is { } limit ? limit / 100 * 95 : null);

        // The plain step on one device: what it refuses is wrong with the step, not with a placement.
        var plain = new Candidate(1, 1, null, [], []);
        var (map, first) = Look(plain);
        var baseline = Consider(plain, map, first);

        var parts = new ModuleParts();
        network.Describe(parts);
        _weights = [.. parts.Found.Select(f => f.Stored).OfType<Weight>().Distinct()];
        var savings = Savings(parts, _weights, engine.HostWindow is not null ? Sizes(parts) : [], training);
        var ways = Ways(parts);
        // No more devices share the rows than there are.
        int rows = runs[0].Where(e => e.PerRow && e.Shape.Length > 0).Select(e => e.Shape[0]).DefaultIfEmpty(1).Min();

        if (baseline is null)
            Save(plain with { Savings = savings }, null);
        int count = _devices.Length;
        for (int used = 2; used <= count; used++)
        {
            // Powers of two, and all of them.
            if ((used & (used - 1)) != 0 && used != count)
                continue;
            for (int sharing = used; sharing >= 1; sharing--)
            {
                if (used % sharing != 0 || sharing > rows)
                    continue;
                int pieces = used / sharing;
                foreach (var way in pieces == 1 ? [null] : ways)
                {
                    var candidate = new Candidate(sharing, pieces, way, [], []);
                    if (!TryLook(candidate, out var tried, out var report, out string? refused))
                    {
                        _tries.Add(new(Describe(candidate), null, null, refused));
                        continue;
                    }
                    var fits = Consider(candidate, tried!, report!);
                    if (fits is null)
                        Save(candidate with { Savings = savings }, report!.Seconds);
                }
            }
        }
        if (baseline is null && savings.Count == 0 && _fitting.Count == 0)
            _tries.Add(new("computing blocks again, or keeping weights in the computer's memory", null, null,
                "the network has no layers that hold layers, and the engine has one memory"));

        // The fastest first; of two as fast, the one that was looked at first, which uses fewer devices.
        foreach (var best in _fitting.Select((t, i) => (t, i)).OrderBy(p => p.t.Report.Seconds).ThenBy(p => p.i).Select(p => p.t).ToList())
        {
            // What fits by the report, the engine is asked to make ready, so that nothing is given that it would refuse.
            try
            {
                var step = Built(best.Map);
                foreach (var run in runs)
                    if (step.Ready(run).Problem is { } problem)
                        throw new InvalidOperationException(problem);
            }
            catch (Exception refused) when (Refusal(refused))
            {
                _tries.Add(new(best.What, null, null, $"the engine refuses it: {refused.Message}"));
                continue;
            }
            _tries.RemoveAll(t => t.What == best.What && t.Why is null);
            best.Map.Suggestion = new()
            {
                Chosen = best.What, Report = best.Report, Seconds = best.Report.Seconds, Memory = _budget, Tried = [.. _tries]
            };
            return best.Map;
        }

        var text = new StringBuilder("Nothing that was looked at fits");
        if (_budget is { } has)
            text.Append($" {PlacementReport.Size(has)} on {(_devices.Length == 1 ? "1 device" : $"each of {_devices.Length} devices")}");
        if (_smallest != long.MaxValue)
            text.Append($": the least was about {PlacementReport.Size(_smallest)}, with {_smallestWhat}");
        text.AppendLine(". Make the batch smaller, give more devices or memory, or put layers that hold layers in the network, " +
                        "whose values can be computed again. Looked at:");
        foreach (var one in _tries)
            text.AppendLine($"  {one.What}: {one.Why}");
        throw new InvalidOperationException(text.ToString());
    }

    // How many numbers each weight has, which a report says by the names that a placement knows them by.
    private Dictionary<Weight, long> Sizes(ModuleParts parts)
    {
        var named = Built(Placement.For<Module>((p, net) => p.Weights(net).Store(Memory.Device)).Of(network)).Report(runs[0])
            .Numbers.DistinctBy(n => n.Name).ToDictionary(n => n.Name, n => n.Shape.Aggregate(1L, (a, b) => a * b));
        var sizes = new Dictionary<Weight, long>();
        foreach (var (name, stored) in parts.Found)
            if (stored is Weight weight && named.TryGetValue(name, out long size))
                sizes.TryAdd(weight, size);
        return sizes;
    }

    private static bool Refusal(Exception error)
        => error is ArgumentException or NotSupportedException or InvalidOperationException;

    private Step Built(PlacementMap map) => new(step, training, precision: precision, placement: map);

    private (PlacementMap, PlacementReport) Look(Candidate candidate)
    {
        var map = Map(candidate);
        var step = Built(map);
        // The time of the first run, and the memory of the one that takes the most.
        var report = step.Report(runs[0]);
        double seconds = report.Seconds;
        foreach (var run in runs.Skip(1))
            if (step.Report(run) is var other && (other.PeakBytes > report.PeakBytes || !other.Fits && report.Fits))
                report = other with { Seconds = seconds };
        return (map, report);
    }

    private bool TryLook(Candidate candidate, out PlacementMap? map, out PlacementReport? report, out string? refused)
    {
        try
        {
            ((map, report), refused) = (Look(candidate), null);
            return true;
        }
        catch (Exception error) when (Refusal(error))
        {
            (map, report, refused) = (null, null, error.Message);
            return false;
        }
    }

    private bool Fits(PlacementReport report) => report.Fits && (_budget is not { } has || report.PeakBytes <= has);

    private Tried? Consider(Candidate candidate, PlacementMap map, PlacementReport report)
    {
        var tried = new Tried(candidate, map, report, Describe(candidate));
        if (Fits(report))
        {
            _fitting.Add(tried);
            _tries.Add(new(tried.What, report.PeakBytes, report.Seconds, null));
            return tried;
        }
        if (report.PeakBytes < _smallest)
            (_smallest, _smallestWhat) = (report.PeakBytes, tried.What);
        _tries.Add(new(tried.What, report.PeakBytes, report.Seconds,
            report.Problem ?? $"needs about {PlacementReport.Size(report.PeakBytes)} on each device, more than {PlacementReport.Size(_budget!.Value)}"));
        return null;
    }

    /// <summary>
    /// Takes savings, as far as needed for a candidate that does not fit without them: each alone and then together, and of
    /// what fits, gives back as much of each as still fits.
    /// </summary>
    /// <param name="atLeast">What the candidate takes without any saving, which it cannot be faster than.</param>
    private void Save(Candidate candidate, double? atLeast)
    {
        if (atLeast >= _fitting.Select(t => t.Report.Seconds).DefaultIfEmpty(double.PositiveInfinity).Min())
            return;
        var savings = candidate.Savings;
        for (int which = 1; which < 1 << savings.Count; which++)
        {
            var all = candidate with { Taken = [.. savings.Select((s, i) => (which & 1 << i) != 0 ? s.Of : 0)] };
            if (!TryLook(all, out var map, out var report, out string? refused))
            {
                _tries.Add(new(Describe(all), null, null, refused));
                continue;
            }
            if (!Fits(report!))
            {
                Consider(all, map!, report!);
                continue;
            }
            var (least, leastMap, leastReport) = (all, map!, report!);
            // The later savings are the dearer ones, so they are given back first.
            for (int i = savings.Count - 1; i >= 0; i--)
            {
                int low = 0, high = least.Taken[i];
                while (low < high)
                {
                    int middle = (low + high) / 2;
                    var fewer = least with { Taken = [.. least.Taken.Select((taken, j) => j == i ? middle : taken)] };
                    if (TryLook(fewer, out var one, out var its, out _) && Fits(its!))
                        (least, leastMap, leastReport, high) = (fewer, one!, its!, middle);
                    else
                        low = middle + 1;
                }
            }
            string what = Describe(least);
            if (!_fitting.Any(t => t.What == what))
                Consider(least, leastMap, leastReport);
        }
    }

    private PlacementMap Map(Candidate candidate)
    {
        int used = candidate.Rows * candidate.Pieces;
        // As the first so many where that says the same, so that a saved placement reads on another machine.
        var chosen = _devices.Take(used).SequenceEqual(Enumerable.Range(0, used))
            ? NeuralNetworks.Devices.First(used)
            : NeuralNetworks.Devices.Numbered([.. _devices.Take(used)]);
        Direction? data = null, model = null;
        Mesh mesh;
        if (candidate is { Rows: > 1, Pieces: > 1 })
            mesh = Mesh.Over(chosen).Axes(candidate.Rows, candidate.Pieces, out data, out model);
        else if (candidate.Pieces > 1)
            mesh = Mesh.Over(chosen).Axis(out model);
        else
            mesh = Mesh.Over(chosen).Axis(out data);
        var said = new Said([], []);
        for (int i = 0; i < candidate.Savings.Count; i++)
            if (candidate.Taken[i] > 0)
                candidate.Savings[i].Take(said, candidate.Taken[i]);
        return Placement.For<Module>(mesh, (p, _) =>
        {
            if (candidate.Rows > 1)
                p.Rows(data!);
            foreach (var (layer, way) in candidate.Way?.Splits ?? [])
                p.Split(layer, way, model!);
            foreach (var block in said.Again)
                p.Recompute(block);
            // A weight's pieces and its memory are one thing to say.
            if (candidate.Way is { Splits: null } && said.Away.Count == 0)
                p.Weights(network).Store(model!);
            else if (candidate.Way is { Splits: null })
                foreach (var weight in _weights)
                    p.Weights(weight).Store(model!, said.Away.Contains(weight) ? Memory.Host : Memory.Device);
            else
                foreach (var weight in _weights.Where(said.Away.Contains))
                    p.Weights(weight).Store(Memory.Host);
        }).Of(network);
    }

    private string Describe(Candidate candidate)
    {
        var said = new List<string>
        {
            candidate.Rows * candidate.Pieces == 1 ? "1 device" : $"{candidate.Rows * candidate.Pieces} devices"
        };
        if (candidate.Rows > 1)
            said.Add($"rows shared among {candidate.Rows}");
        if (candidate.Way is { } way)
            said.Add($"{way.What} among {candidate.Pieces}");
        for (int i = 0; i < candidate.Savings.Count; i++)
            if (candidate.Taken[i] > 0)
                said.Add(candidate.Savings[i].What(candidate.Taken[i]));
        return string.Join(", ", said);
    }

    /// <summary>Those that cost less time first.</summary>
    private static List<Saving> Savings(ModuleParts parts, List<Weight> weights, Dictionary<Weight, long> movable, bool training)
    {
        var savings = new List<Saving>();
        var blocks = training ? Blocks(parts) : [];
        if (blocks.Count > 0)
            savings.Add(new(
                blocks.Count, n => $"computing {n} of {blocks.Count} blocks again",
                (said, n) => said.Again.AddRange(blocks.Take(n).Select(b => b.Layer))));
        // The largest first, which save the most for each that is moved.
        var largest = weights.Where(movable.ContainsKey).OrderByDescending(w => movable[w]).ToList();
        if (largest.Count > 0)
            savings.Add(new(
                largest.Count, n => $"{n} of {largest.Count} weights in the computer's memory",
                (said, n) => said.Away.UnionWith(largest.Take(n))));
        return savings;
    }

    private static bool Inside(string name, string of)
        => name.Length > of.Length && name.StartsWith(of, StringComparison.Ordinal) && name[of.Length] is '.' or '[';

    // The outermost layers that hold layers; where only one does, such as a body that holds all, those inside it.
    private static List<(string Name, Module Layer)> Blocks(ModuleParts parts)
    {
        var layers = parts.Layers.DistinctBy(p => p.Layer).ToList();
        var holding = layers.Where(p => layers.Any(other => Inside(other.Name, p.Name))).ToList();
        List<(string Name, Module Layer)> Outermost(List<(string Name, Module Layer)> of)
            => [.. of.Where(p => !of.Any(other => Inside(p.Name, other.Name)))];

        var blocks = Outermost(holding);
        while (blocks.Count == 1 && Outermost([.. holding.Where(p => Inside(p.Name, blocks[0].Name))]) is { Count: > 0 } inside)
            blocks = inside;
        return blocks;
    }

    /// <summary>The splits that the layers name, put together in a few ways, and last, all weights in pieces.</summary>
    private static List<Way> Ways(ModuleParts parts)
    {
        var blocks = Blocks(parts);
        // Of each layer that names splits, outside of one that does: the ways it can be split, and the block it is in.
        var named = new List<(string Name, Module Layer, List<Shard> Ways, string Block)>();
        foreach (var (name, layer) in parts.Layers.DistinctBy(p => p.Layer))
        {
            if (named.Any(n => Inside(name, n.Name)))
                continue;
            var rules = layer.SplitRules();
            var can = rules.Ways.Select(w => w.Way).Distinct().Where(w => rules.Refused.All(r => r.Way != w)).ToList();
            if (can.Count > 0)
                named.Add((name, layer, can, blocks.FirstOrDefault(b => Inside(name, b.Name)).Name ?? ""));
        }

        // One after another in a block, the outputs of one layer and then the inputs of the next, which takes what the
        // first left on each device, so that nothing moves between them.
        List<(Module, Shard)> Paired(IEnumerable<(string Name, Module Layer, List<Shard> Ways, string Block)> of)
        {
            var chosen = new List<(Module, Shard)>();
            var seen = new Dictionary<string, int>();
            foreach (var (_, layer, can, block) in of)
                if (can.Contains(Shard.Heads))
                    chosen.Add((layer, Shard.Heads));
                else if (can.Contains(Shard.Outputs) && can.Contains(Shard.Inputs))
                {
                    int at = seen.GetValueOrDefault(block);
                    seen[block] = at + 1;
                    chosen.Add((layer, at % 2 == 0 ? Shard.Outputs : Shard.Inputs));
                }
                else
                    chosen.Add((layer, can[0]));
            return chosen;
        }

        var ways = new List<Way>();
        var said = new HashSet<string>();
        void Add(string what, List<(Module Layer, Shard Way)> splits)
        {
            var names = parts.Layers.DistinctBy(p => p.Layer).ToDictionary(p => p.Layer, p => p.Name);
            if (splits.Count > 0 && said.Add(string.Join(';', splits.Select(s => $"{names[s.Layer]} {s.Way}"))))
                ways.Add(new($"{what} ({string.Join(", ", splits.GroupBy(s => s.Way).Select(g => $"{g.Count()} by {g.Key}"))}) split", splits));
        }

        Add("layers of the blocks", Paired(named.Where(n => n.Block.Length > 0)));
        Add("layers", Paired(named));
        Add("layers, each by the first it names,", [.. named.Select(n => (n.Layer, n.Ways[0]))]);
        ways.Add(new("weights in pieces", null));
        return ways;
    }
}
