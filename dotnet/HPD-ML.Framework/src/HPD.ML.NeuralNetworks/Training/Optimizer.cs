namespace HPD.ML.NeuralNetworks;

/// <summary>How a gradient changes a weight. Write your own by overriding <see cref="Next"/>.</summary>
/// <remarks>
/// Keep what changes from update to update in <see cref="Memory"/>, not in fields: only that is saved in a checkpoint.
/// </remarks>
public abstract class Optimizer
{
    private readonly Dictionary<Weight, Memory> _memory = [];

    /// <summary>What a checkpoint says about it: its class, and for <see cref="Adam"/> also its settings.</summary>
    internal virtual string Description => GetType().FullName!;

    /// <summary>The ordinary loop says how many updates the run has.</summary>
    internal virtual void Plan(long steps) { }

    /// <summary>The rate at an update, or null if that cannot be said.</summary>
    internal virtual Tensor? RateAt(Tensor count) => null;

    /// <summary>Changes every weight that has a gradient. The rest of the step sees the new weights.</summary>
    /// <remarks>
    /// If a gradient holds a number that is not finite, the step is not applied: when it is done, the weights, states and
    /// memory are what they were before it. After 10 such steps in a row, <see cref="Step.Run(Values[])"/> throws.
    /// </remarks>
    /// <param name="gradients">What <see cref="Gradients.Of(Tensor)"/> gave.</param>
    /// <param name="clipTotal">
    /// If the size of all gradients together, the square root of the sum of all their squares, is above this, they are
    /// all made smaller by one factor, so that it is this.
    /// </param>
    /// <param name="apply">
    /// Leave it out to change the weights now. To make one update out of several batches, give a single number that is
    /// not 0 at the last of them: until then the gradients are added up in the memory, and the weights stay.
    /// </param>
    /// <param name="rows">
    /// With <paramref name="apply"/>, how many rows the loss is the average of. So a smaller last batch counts for less,
    /// and the update is that of one batch with all the rows.
    /// </param>
    public void Update(Gradients gradients, float? clipTotal = null, Tensor? apply = null, int rows = 1)
    {
        if (clipTotal is { } limit && !(limit > 0 && float.IsFinite(limit)))
            throw new ArgumentOutOfRangeException(nameof(clipTotal), limit, "The limit for all gradients together must be above 0.");
        ArgumentOutOfRangeException.ThrowIfLessThan(rows, 1);
        if (apply is not null && apply.Length != 1)
            throw new ArgumentException($"apply says with one number whether to change the weights now, not with {apply}.");
        var recording = Recording.NeedOutsideLoop("Update");
        if (!recording.Training)
            throw new InvalidOperationException(
                "Update cannot be used in a step that was made with training: false. Leave that out of the step that trains.");

        var changes = new List<(Weight Weight, Tensor Gradient, Memory Memory)>();
        foreach (var (weight, gradient) in gradients.ByWeight)
        {
            if (!_memory.TryGetValue(weight, out var memory))
            {
                _memory[weight] = memory = new(weight);
                weight.Run?.Adopt(weight, memory, Description);
            }
            changes.Add((weight, gradient, memory));
        }

        // Also the check for numbers that are not finite: with one anywhere, this is not finite.
        var given = Gradients.SquareSum(changes.Select(c => c.Gradient));
        var used = given;
        if (apply is not null)
        {
            Tensor now = Tensor.Where(apply * apply, 1f, 0f);
            apply = now;
            for (int i = 0; i < changes.Count; i++)
            {
                var (weight, gradient, memory) = changes[i];
                var sum = memory.Sum + gradient * rows;
                var count = memory.Rows + (float)rows;
                var mean = sum / count;
                changes[i] = (weight, mean, memory);
                memory.Sum = Tensor.Where(now, 0f, sum);
                memory.Rows = Tensor.Where(now, 0f, count);
            }
            used = Gradients.SquareSum(changes.Select(c => c.Gradient));
        }

        if (clipTotal is { } most)
        {
            var factor = Gradients.FactorFor(used, most);
            for (int i = 0; i < changes.Count; i++)
                changes[i] = changes[i] with { Gradient = changes[i].Gradient * factor };
        }

        var written = new List<Stored>();
        Tensor? rate = null;
        foreach (var (weight, gradient, memory) in changes)
        {
            memory.CountUp();
            rate ??= RateAt(memory.Count);
            var before = recording.Read(weight);
            var next = Next(before, gradient, memory);
            recording.Write(weight, apply is null ? next : Tensor.Where(apply, next, before));
            written.Add(weight);
            written.AddRange(memory.Lasting);
        }
        recording.Updates.Add(new(written, given, used, apply, gradients.Loss, rate));
    }

    /// <summary>The new numbers of a weight.</summary>
    protected abstract Tensor Next(Tensor weight, Tensor gradient, Memory memory);

    /// <summary>What the optimizer remembers about one weight, by name. It starts at 0 and has the shape of the weight.</summary>
    public sealed class Memory
    {
        private readonly Weight _weight;
        private readonly Dictionary<string, State> _states = [];
        private readonly State _count = new() { IsMemory = true };

        // Names of its own, which the gradients of several batches are added up under.
        private const string Own = "hpd:";

        internal Memory(Weight weight) => _weight = weight;

        /// <summary>Whether weight decay works on this weight: a table of numbers that started random.</summary>
        internal bool Decays => _weight.Start == Start.Random && _weight.Leaf!.Sizes.Length >= 2;

        /// <summary>Whether <see cref="Muon"/> works on this weight: a matrix or the filters of a layer that multiplies.</summary>
        internal bool Multiplies => Decays && _weight.Leaf!.Sizes.Length is 2 or 4 && _weight is not Weight { LookedUp: true };

        /// <summary>What an update changes, so that a step that is not applied leaves it. Not the added up gradients.</summary>
        internal IEnumerable<Stored> Lasting
            => _states.Where(s => !s.Key.StartsWith(Own, StringComparison.Ordinal)).Select(s => s.Value).Append(_count);

        internal Tensor Sum
        {
            get => Get(Own + "sum").Of(_weight.Leaf!.Sizes);
            set => Get(Own + "sum").Set(value);
        }

        internal Tensor Rows
        {
            get => Get(Own + "rows").Of();
            set => Get(Own + "rows").Set(value);
        }

        /// <summary>What was last set under this name, or 0. The name must not be empty.</summary>
        public Tensor this[string name]
        {
            get => Get(Named(name)).Of(_weight.Leaf!.Sizes);
            set
            {
                var state = Get(Named(name));
                state.Of(_weight.Leaf!.Sizes); // settles the shape, so that setting another is an error
                state.Set(value);
            }
        }

        /// <summary>1 at the first update, then 2, and so on.</summary>
        public Tensor Count => _count.Of();

        private static string Named(string name)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            if (name.StartsWith(Own, StringComparison.Ordinal))
                throw new ArgumentException($"Names that start with '{Own}' are taken by the library. Choose another than '{name}'.");
            return name;
        }

        internal void CountUp() => _count.Set(_count.Of() + 1f);

        /// <summary>What a checkpoint keeps: every name with its numbers, and the count without a name.</summary>
        internal List<Saved> Save()
            => [.. _states.OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => (s.Key, State: s.Value))
                .Append((Key: null!, State: _count))
                .Where(s => s.State.Data is not null)
                .Select(s => new Saved(s.Key ?? "", s.State.Leaf!.Sizes, s.State.Data!))];

        internal void Restore(string name, int[] shape, float[] data)
            => (name.Length == 0 ? _count : Get(name)).Load(name, shape, data);

        private State Get(string name)
        {
            if (!_states.TryGetValue(name, out var state))
                _states[name] = state = new() { IsMemory = true };
            return state;
        }
    }
}
