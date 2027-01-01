namespace HPD.ML.NeuralNetworks;

using System.Diagnostics.CodeAnalysis;
using System.Text;

/// <summary>
/// One of several things with a name, such as one of two optimizers of a <see cref="TrainingState"/>. Write the thing
/// alone where there is one, and <c>("generator", optimizer)</c> where there are several.
/// </summary>
public readonly struct Named<T> where T : class
{
    private Named(string name, T value) => (Name, Value) = (name, value);

    /// <summary>The name, or "" if none was given.</summary>
    public string Name { get; }

    public T Value { get; }

    public static implicit operator Named<T>(T value) => new("", value);

    public static implicit operator Named<T>((string Name, T Value) named)
    {
        ArgumentException.ThrowIfNullOrEmpty(named.Name, "name");
        return new(named.Name, named.Value);
    }
}

/// <summary>
/// Everything that a training loop of your own needs to stop and go on later:
/// <code>
/// var state = new TrainingState(network) { Optimizers = [optimizer], Steps = [train] };
/// if (state.TryLoad(path, out var progress))
///     batch = progress["batch"];
/// // ... train, and now and then:
/// state.Save(path, new Dictionary&lt;string, long&gt; { ["batch"] = batch });
/// </code>
/// A loop that goes on from such a file gives the same weights, to the last bit, as one that never stopped, on the same
/// machine. A fit saves its own loop with <see cref="NetworkOptions.Checkpoints"/> and needs none of this.
/// </summary>
/// <remarks>
/// <para>
/// The file holds every weight and state of the networks; what each optimizer remembers, with the gradients that are
/// being added up and the rows that wait; for each step how often it has run, its seed and how many updates it skipped;
/// and your own numbers. Weights are kept under their names, never by their place. Beside each weight that an optimizer
/// has changed is which optimizer it was, with which settings.
/// </para>
/// <para>
/// <b>What is not saved:</b> caches, which are emptied by loading; the code of your steps and networks; and what an
/// optimizer of your own keeps in fields rather than in its <see cref="Optimizer.Memory"/>, of which only the class name
/// is checked. Where your loop is, such as which batch comes next, is yours to say, as progress.
/// </para>
/// </remarks>
public sealed class TrainingState
{
    private const string Format = "hpd-ml-state-1";

    private readonly Named<Module>[] _networks;
    private readonly Named<Optimizer>[] _optimizers = [];
    private readonly Named<Step>[] _steps = [];

    /// <summary>The state of one network.</summary>
    public TrainingState(Module network)
    {
        ArgumentNullException.ThrowIfNull(network);
        _networks = [network];
    }

    /// <summary>The state of several networks, each under a name of its own, such as two that learn against each other.</summary>
    public TrainingState(params (string Name, Module Network)[] networks)
    {
        ArgumentNullException.ThrowIfNull(networks);
        if (networks.Length == 0)
            throw new ArgumentException("A state is of at least one network.", nameof(networks));
        _networks = Checked("networks", [.. networks.Select(n => (Named<Module>)n)]);
    }

    /// <summary>
    /// The optimizers whose memory is saved: every one that a listed step uses. One made with
    /// <see cref="Optimizer.For"/> is listed as <c>optimizer.Of(network)</c>. Several have names:
    /// <c>[("generator", a), ("critic", b)]</c>.
    /// </summary>
    public IReadOnlyList<Named<Optimizer>> Optimizers
    {
        get => _optimizers;
        init
        {
            _optimizers = Checked("optimizers", [.. value]);
            foreach (var optimizer in _optimizers)
                optimizer.Value.NeedBound();
        }
    }

    /// <summary>The steps of the loop. Several have names, as optimizers do.</summary>
    public IReadOnlyList<Named<Step>> Steps
    {
        get => _steps;
        init => _steps = Checked("steps", [.. value]);
    }

    private static Named<T>[] Checked<T>(string what, Named<T>[] all) where T : class
    {
        if (all.Any(one => one.Value is null))
            throw new ArgumentException($"One of the {what} is null.");
        if (all.Select(one => one.Value).Distinct().Count() < all.Length)
            throw new ArgumentException($"The {what} list the same one twice. List it once.");
        if (all.Length > 1 && all.Any(one => one.Name.Length == 0))
            throw new ArgumentException(
                $"Several {what} each need a name, so that a file is never read by their order: [(\"first\", a), (\"second\", b)].");
        if (all.Select(one => one.Name).Distinct(StringComparer.Ordinal).Count() < all.Length)
            throw new ArgumentException($"Two of the {what} have the same name.");
        if (all.FirstOrDefault(one => one.Name.Contains('/')).Name is { } slashed)
            throw new ArgumentException($"'{slashed}' holds a '/', which stands between a name and a weight. Leave it out.");
        return all;
    }

    /// <summary>
    /// Saves it all in one file. A file that is there is replaced only when the new one is complete.
    /// </summary>
    /// <param name="path">The file.</param>
    /// <param name="progress">Where your loop is, by names of your own: <see cref="Load"/> gives them back.</param>
    /// <exception cref="InvalidOperationException">
    /// Something would be lost: a listed step uses an optimizer that is not listed, or changes weights or states that are
    /// in none of the networks, or a listed optimizer remembers such weights. Or a step is running, or a network only
    /// predicts. The file is then not touched.
    /// </exception>
    public void Save(string path, IReadOnlyDictionary<string, long>? progress = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var held = Hold();
        try
        {
            var numbers = Numbers();
            var names = numbers.ToDictionary(n => n.Stored, n => n.Name);
            var lost = Lost(names);
            if (lost.Count > 0)
                throw new InvalidOperationException($"This would not save everything: {string.Join("; ", lost)}.");
            if (numbers.FirstOrDefault(n => n.Stored.Small is not null) is { Stored: not null } small)
                throw new InvalidOperationException(
                    $"'{small.Name}' is in {small.Stored.Leaf!.Type}, which only predicts: there is no training to save. " +
                    "Use network.Save.");

            // Everything is taken before the file is touched.
            var networks = _networks.Select(n => (n.Name, Type: n.Value.GetType().FullName!, Options: n.Value.Options())).ToArray();
            var optimizers = _optimizers.Select(o => (
                o.Name,
                o.Value.Description,
                Assigned: Assigned(o.Value, names),
                Memory: o.Value.Remembered
                    .Select(m => new Remembered(names[m.Weight], o.Value.DescriptionOf(m.Weight), m.Memory.Save()))
                    .Where(m => m.Saved.Count > 0)
                    .ToArray())).ToArray();

            string full = Path.GetFullPath(path);
            CheckedFile.Write(full, $"{full}.{Guid.NewGuid():N}.tmp", Format, writer =>
            {
                writer.Write(progress?.Count ?? 0);
                foreach (var (name, value) in (progress ?? new Dictionary<string, long>()).OrderBy(p => p.Key, StringComparer.Ordinal))
                {
                    writer.Write(name);
                    writer.Write(value);
                }

                writer.Write(networks.Length);
                foreach (var (name, type, options) in networks)
                {
                    writer.Write(name);
                    writer.Write(type);
                    writer.Write(options.Length);
                    writer.Write(options);
                }

                writer.Write(numbers.Count);
                foreach (var (name, stored) in numbers)
                {
                    writer.Write(stored is Weight);
                    new Saved(name, stored.Data is null ? [] : stored.Leaf!.Sizes, stored.Data ?? []).Write(writer);
                }

                writer.Write(optimizers.Length);
                foreach (var (name, description, assigned, memory) in optimizers)
                {
                    writer.Write(name);
                    writer.Write(description);
                    writer.Write(assigned.Length);
                    foreach (var (weight, by) in assigned)
                    {
                        writer.Write(weight);
                        writer.Write(by);
                    }
                    writer.Write(memory.Length);
                    foreach (var one in memory)
                        one.Write(writer);
                }

                writer.Write(_steps.Length);
                foreach (var (name, step) in _steps.Select(s => (s.Name, s.Value)))
                {
                    writer.Write(name);
                    writer.Write(step.Seed);
                    writer.Write(step.Runs);
                    writer.Write(step.Skipped);
                    writer.Write(step.SkippedInARow);
                }
            });
        }
        finally
        {
            Release(held);
        }
    }

    /// <summary>
    /// Loads the file if it is there, as <see cref="Load"/> does, and gives false if there is none.
    /// </summary>
    /// <exception cref="InvalidDataException">The file is there, and is damaged or does not fit: nothing has changed.</exception>
    public bool TryLoad(string path, [NotNullWhen(true)] out IReadOnlyDictionary<string, long>? progress)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        progress = File.Exists(path) ? Load(path) : null;
        return progress is not null;
    }

    /// <summary>
    /// Gives the networks, optimizers and steps what the file holds, and gives back the progress that was saved. It works
    /// on new objects before any step has run, and on ones whose steps have run, which then go on from the file: what an
    /// optimizer remembers and the file does not becomes 0, and the caches of the listed steps are emptied.
    /// </summary>
    /// <remarks>
    /// All of the file is read and checked before anything changes, and everything in it must fit: the classes and settings
    /// of the networks, each weight and state with its shape, each optimizer with its settings and which weights it
    /// changes, and the seed of each step.
    /// </remarks>
    /// <exception cref="FileNotFoundException">There is no file.</exception>
    /// <exception cref="InvalidDataException">
    /// The file is damaged, or does not fit: the message lists everything that is missing, unexpected or different. Nothing
    /// has changed.
    /// </exception>
    public IReadOnlyDictionary<string, long> Load(string path)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var held = Hold();
        try
        {
            var file = Read(path);
            var problems = new List<string>();
            var numbers = Numbers();
            var stored = numbers.ToDictionary(n => n.Name, n => n.Stored, StringComparer.Ordinal);
            var names = numbers.ToDictionary(n => n.Stored, n => n.Name);
            problems.AddRange(Lost(names));

            CheckNetworks(file, problems);
            CheckNumbers(file, numbers, problems);
            var memories = CheckOptimizers(file, stored, names, problems);
            CheckSteps(file, problems);
            if (problems.Count > 0)
                throw new InvalidDataException(
                    $"'{path}' does not fit, and nothing was loaded:{string.Concat(problems.Select(p => Environment.NewLine + "- " + p))}");

            // From here on nothing is refused.
            foreach (var (_, one) in file.Numbers)
                if (one.Data.Length > 0)
                    stored[one.Name].Load(one.Name, one.Shape, one.Data);
            foreach (var (optimizer, memory) in memories)
                optimizer.Load(memory);
            foreach (var (name, _, runs, skipped, skippedInARow) in file.Steps)
                _steps.First(s => s.Name == name).Value.GoOn(runs, skipped, skippedInARow);
            return file.Progress;
        }
        finally
        {
            Release(held);
        }
    }

    // ── What there is now ─────────────────────────────

    private List<Step> Hold()
    {
        var held = new List<Step>();
        try
        {
            foreach (var step in _steps)
            {
                step.Value.Hold();
                held.Add(step.Value);
            }
            return held;
        }
        catch
        {
            Release(held);
            throw;
        }
    }

    private static void Release(List<Step> held) => held.ForEach(s => s.Release());

    /// <summary>Each weight and state once, under the first of its names.</summary>
    private List<(string Name, Stored Stored)> Numbers()
    {
        var all = new List<(string, Stored)>();
        var seen = new HashSet<Stored>();
        foreach (var network in _networks)
            foreach (var (name, one) in network.Value.Numbers())
                if (seen.Add(one))
                    all.Add((network.Name.Length == 0 ? name : network.Name + "/" + name, one));
        return all;
    }

    /// <summary>What the listed steps and optimizers change that is not part of what is saved.</summary>
    private List<string> Lost(Dictionary<Stored, string> names)
    {
        var lost = new List<string>();
        var listed = _optimizers.Select(o => o.Value).ToHashSet();
        static string Of(string name) => name.Length == 0 ? "" : $" '{name}'";

        foreach (var (name, step) in _steps.Select(s => (s.Name, s.Value)))
        {
            foreach (var optimizer in step.Optimizers.Where(o => !listed.Contains(o)))
                lost.Add($"the step{Of(name)} uses an optimizer that is not listed in Optimizers ({optimizer.Description})");
            foreach (var changed in step.Changes.Where(s => !names.ContainsKey(s)))
                lost.Add($"the step{Of(name)} changes a {(changed is Weight ? "weight" : "state")} of {changed.Leaf} that is in none of the networks");
        }
        foreach (var (name, optimizer) in _optimizers.Select(o => (o.Name, o.Value)))
            foreach (var (weight, _) in optimizer.Remembered.Where(m => !names.ContainsKey(m.Weight)))
                lost.Add($"the optimizer{Of(name)} remembers a weight of {weight.Leaf} that is in none of the networks");
        return lost;
    }

    /// <summary>For an optimizer with rules: what has each weight of its network, frozen ones too.</summary>
    private static (string Weight, string By)[] Assigned(Optimizer optimizer, Dictionary<Stored, string> names)
        => optimizer is BoundOptimizer rules
            ? [.. rules.Assignments.Select(a => (names.GetValueOrDefault(a.Weight, a.Name), a.By))]
            : [];

    // ── Reading and checking ─────────────────────────────

    private sealed record Contents(
        Dictionary<string, long> Progress,
        List<(string Name, string Type, byte[] Options)> Networks,
        List<(bool Weight, Saved Numbers)> Numbers,
        List<(string Name, string Description, Dictionary<string, string> Assigned, List<Remembered> Memory)> Optimizers,
        List<(string Name, int Seed, long Runs, int Skipped, int SkippedInARow)> Steps);

    private static Contents Read(string path)
    {
        using var stream = File.OpenRead(path);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        if (!CheckedFile.IsOfFormat(reader, Format))
            throw new InvalidDataException($"'{path}' is not a file that TrainingState.Save of this version wrote.");
        if (!CheckedFile.IsWhole(reader))
            throw new InvalidDataException($"'{path}' is damaged: it does not hold what was saved. Copy it again.");

        var file = new Contents([], [], [], [], []);
        for (int i = reader.ReadInt32(); i > 0; i--)
            file.Progress[reader.ReadString()] = reader.ReadInt64();
        for (int i = reader.ReadInt32(); i > 0; i--)
            file.Networks.Add((reader.ReadString(), reader.ReadString(), reader.ReadBytes(reader.ReadInt32())));
        for (int i = reader.ReadInt32(); i > 0; i--)
            file.Numbers.Add((reader.ReadBoolean(), Saved.Read(reader)));
        for (int i = reader.ReadInt32(); i > 0; i--)
        {
            var one = (Name: reader.ReadString(), Description: reader.ReadString(),
                Assigned: new Dictionary<string, string>(StringComparer.Ordinal), Memory: new List<Remembered>());
            for (int k = reader.ReadInt32(); k > 0; k--)
                one.Assigned[reader.ReadString()] = reader.ReadString();
            for (int k = reader.ReadInt32(); k > 0; k--)
                one.Memory.Add(Remembered.Read(reader));
            file.Optimizers.Add(one);
        }
        for (int i = reader.ReadInt32(); i > 0; i--)
            file.Steps.Add((reader.ReadString(), reader.ReadInt32(), reader.ReadInt64(), reader.ReadInt32(), reader.ReadInt32()));
        return file;
    }

    /// <summary>Notes what the file has and this state does not, and the other way round.</summary>
    private static void Compare(string what, IEnumerable<string> inFile, IEnumerable<string> here, List<string> problems)
    {
        static string Show(string name) => name.Length == 0 ? "without a name" : $"'{name}'";
        var (saved, now) = (inFile.ToHashSet(StringComparer.Ordinal), here.ToHashSet(StringComparer.Ordinal));
        problems.AddRange(now.Where(n => !saved.Contains(n)).Select(n => $"missing in the file: the {what} {Show(n)}"));
        problems.AddRange(saved.Where(n => !now.Contains(n)).Select(n => $"unexpected in the file: the {what} {Show(n)}"));
    }

    private void CheckNetworks(Contents file, List<string> problems)
    {
        Compare("network", file.Networks.Select(n => n.Name), _networks.Select(n => n.Name), problems);
        foreach (var network in _networks)
        {
            var saved = file.Networks.FirstOrDefault(n => n.Name == network.Name);
            if (saved.Type is null)
                continue;
            string type = network.Value.GetType().FullName!;
            if (saved.Type != type)
                problems.Add($"different: the network was a {saved.Type}, and is a {type}");
            else if (!saved.Options.SequenceEqual(network.Value.Options()))
                problems.Add($"different: the settings of the {type} have other values");
        }
    }

    private static void CheckNumbers(Contents file, List<(string Name, Stored Stored)> numbers, List<string> problems)
    {
        Compare("weight or state", file.Numbers.Select(n => n.Numbers.Name), numbers.Select(n => n.Name), problems);
        var saved = file.Numbers.ToDictionary(n => n.Numbers.Name, StringComparer.Ordinal);
        foreach (var (name, stored) in numbers)
        {
            if (!saved.TryGetValue(name, out var one))
                continue;
            var (weight, data) = one;
            if (weight != stored is Weight)
                problems.Add($"different: '{name}' was a {(weight ? "weight" : "state")}, and is a {(stored is Weight ? "weight" : "state")}");
            else if (stored.Small is not null)
                problems.Add($"different: '{name}' is in {stored.Leaf!.Type} here, which only predicts");
            else if (data.Data.Length == 0)
            {
                if (stored.HasNumbers)
                    problems.Add($"different: '{name}' had no numbers yet when it was saved, and has some here");
            }
            else if (data.Data.Length != Tensor.Count(data.Shape))
                problems.Add($"different: '{name}' is saved as {Tensor.Describe(data.Shape)} with {data.Data.Length} numbers");
            else if (stored.Leaf is { } leaf && !leaf.Sizes.SequenceEqual(data.Shape))
                problems.Add($"different: '{name}' was {Tensor.Describe(data.Shape)}, and is {leaf}");
        }
    }

    private List<(Optimizer, List<(Weight, List<Saved>)>)> CheckOptimizers(
        Contents file, Dictionary<string, Stored> stored, Dictionary<Stored, string> names, List<string> problems)
    {
        Compare("optimizer", file.Optimizers.Select(o => o.Name), _optimizers.Select(o => o.Name), problems);
        var shapes = file.Numbers.Where(n => n.Numbers.Data.Length > 0)
            .ToDictionary(n => n.Numbers.Name, n => n.Numbers.Shape, StringComparer.Ordinal);
        var all = new List<(Optimizer, List<(Weight, List<Saved>)>)>();
        foreach (var (name, optimizer) in _optimizers.Select(o => (o.Name, o.Value)))
        {
            var saved = file.Optimizers.FirstOrDefault(o => o.Name == name);
            if (saved.Memory is null)
                continue;
            string of = name.Length == 0 ? "the optimizer" : $"the optimizer '{name}'";
            int before = problems.Count;

            var assigned = Assigned(optimizer, names).ToDictionary(a => a.Weight, a => a.By, StringComparer.Ordinal);
            foreach (var (weight, by) in saved.Assigned)
                if (assigned.TryGetValue(weight, out var now) && now != by)
                    problems.Add($"different: '{weight}' had {by} in {of}, and has {now}");
            if (saved.Assigned.Count > 0 || assigned.Count > 0)
                Compare($"weight in the rules of {of}", saved.Assigned.Keys, assigned.Keys, problems);

            var memory = new List<(Weight, List<Saved>)>();
            foreach (var (path, by, numbers) in saved.Memory)
            {
                if (!stored.TryGetValue(path, out var one) || one is not Weight weight || !shapes.TryGetValue(path, out var shape))
                {
                    problems.Add($"unexpected in the file: what {of} remembers of '{path}', which is no weight with numbers here");
                    continue;
                }
                if (optimizer.DescriptionOf(weight) is var now && now != by)
                {
                    // Already said by the rules, if it is one of theirs.
                    if (!saved.Assigned.ContainsKey(path))
                        problems.Add($"different: '{path}' was changed by {by}, and now by {now}");
                    continue;
                }
                try
                {
                    Optimizer.Memory.Check(numbers, shape);
                    memory.Add((weight, numbers));
                }
                catch (InvalidDataException error)
                {
                    problems.Add($"different: in what {of} remembers of '{path}', {error.Message}");
                }
            }
            // What the rules do not say, such as the settings of a plain optimizer that has not changed anything.
            if (problems.Count == before && saved.Description != optimizer.Description)
                problems.Add($"different: {of} was {saved.Description}, and is {optimizer.Description}");
            all.Add((optimizer, memory));
        }
        return all;
    }

    private void CheckSteps(Contents file, List<string> problems)
    {
        Compare("step", file.Steps.Select(s => s.Name), _steps.Select(s => s.Name), problems);
        foreach (var (name, step) in _steps.Select(s => (s.Name, s.Value)))
        {
            var saved = file.Steps.FirstOrDefault(s => s.Name == name);
            if (saved.Name is not null && saved.Seed != step.Seed)
                problems.Add($"different: the step{(name.Length == 0 ? "" : $" '{name}'")} had the seed {saved.Seed}, and has {step.Seed}");
        }
    }
}
