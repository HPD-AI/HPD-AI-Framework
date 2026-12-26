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

    /// <summary>Changes every weight that has a gradient. The rest of the step sees the new weights.</summary>
    public void Update(Gradients gradients)
    {
        var recording = Recording.NeedOutsideLoop("Update");
        if (!recording.Training)
            throw new InvalidOperationException(
                "Update cannot be used in a step that was made with training: false. Leave that out of the step that trains.");

        foreach (var (weight, gradient) in gradients.ByWeight)
        {
            if (!_memory.TryGetValue(weight, out var memory))
            {
                _memory[weight] = memory = new(weight);
                weight.Run?.Adopt(weight, memory, Description);
            }
            memory.CountUp();
            recording.Write(weight, Next(recording.Read(weight), gradient, memory));
        }
    }

    /// <summary>The new numbers of a weight.</summary>
    protected abstract Tensor Next(Tensor weight, Tensor gradient, Memory memory);

    /// <summary>What the optimizer remembers about one weight, by name. It starts at 0 and has the shape of the weight.</summary>
    public sealed class Memory
    {
        private readonly Weight _weight;
        private readonly Dictionary<string, State> _states = [];
        private readonly State _count = new() { IsMemory = true };

        internal Memory(Weight weight) => _weight = weight;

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
