namespace HPD.ML.NeuralNetworks;

/// <summary>How a gradient changes a weight. Write your own by overriding <see cref="Next"/>.</summary>
public abstract class Optimizer
{
    private readonly Dictionary<Weight, Memory> _memory = [];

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
                _memory[weight] = memory = new(weight);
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
        private readonly State _count = new();

        internal Memory(Weight weight) => _weight = weight;

        /// <summary>What was last set under this name, or 0.</summary>
        public Tensor this[string name]
        {
            get => Get(name).Of(_weight.Leaf!.Sizes);
            set
            {
                var state = Get(name);
                state.Of(_weight.Leaf!.Sizes); // settles the shape, so that setting another is an error
                state.Set(value);
            }
        }

        /// <summary>1 at the first update, then 2, and so on.</summary>
        public Tensor Count => _count.Of();

        internal void CountUp() => _count.Set(_count.Of() + 1f);

        private State Get(string name)
        {
            if (!_states.TryGetValue(name, out var state))
                _states[name] = state = new();
            return state;
        }
    }
}
