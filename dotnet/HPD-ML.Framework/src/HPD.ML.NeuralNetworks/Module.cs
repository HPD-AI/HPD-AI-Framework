namespace HPD.ML.NeuralNetworks;

using System.ComponentModel;

/// <summary>A network, or a layer of one. Write it as a partial class; the build finds its layers and saves it.</summary>
public abstract class Module
{
    /// <summary>What it computes from one input. Rows come first in every shape.</summary>
    public virtual Tensor Forward(Tensor x) => throw new NotSupportedException($"{GetType().Name} takes several columns, not one.");
    /// <summary>Override this one instead for a network that uses several columns.</summary>
    public virtual Tensor Forward(Columns columns) => Forward(columns.Only);

    /// <summary>Whether this is recorded for training. The library decides it.</summary>
    protected static bool Training => Recording.Current?.Training ?? false;

    /// <summary>Override to train on something else. The target always has the shape of the prediction. The default suits the label: yes/no, classes or amounts.</summary>
    protected virtual Tensor? Loss(Tensor predicted, Tensor target) => null;

    /// <summary>One training step. Override to change what happens to the gradients.</summary>
    protected virtual Tensor TrainStep(Columns x, Tensor target, Trainer trainer)
    {
        var loss = trainer.LossOf(this, Forward(x), target);
        trainer.Update(Gradients.Of(loss));
        return loss;
    }

    internal Tensor? CallLoss(Tensor p, Tensor t) => Loss(p, t);
    internal Tensor CallTrainStep(Columns x, Tensor t, Trainer trainer) => TrainStep(x, t, trainer);

    [EditorBrowsable(EditorBrowsableState.Never)] public virtual void Describe(ModuleParts parts) => throw new NotSupportedException($"{GetType().Name} was not prepared by the build. Mark it partial.");
    [EditorBrowsable(EditorBrowsableState.Never)] public virtual void WriteOptions(BinaryWriter writer) { }

    internal List<(string Name, Stored Stored)> Stored() { var parts = new ModuleParts(); Describe(parts); return parts.Found; }
}

/// <summary>The columns a network reads, by name.</summary>
public sealed class Columns
{
    private readonly IReadOnlyDictionary<string, Tensor> _columns;
    internal Columns(IReadOnlyDictionary<string, Tensor> columns) => _columns = columns;
    public Tensor this[string name] => _columns.TryGetValue(name, out var t) ? t
        : throw new ArgumentException($"The network reads column '{name}', but was given: {string.Join(", ", _columns.Keys)}. Add it to 'features'.");
    public static implicit operator Columns(Dictionary<string, Tensor> columns) => new(columns);
    internal Tensor Only => _columns.Count == 1 ? _columns.Values.First() : throw new InvalidOperationException($"The network was given {_columns.Count} columns. Override Forward(Columns columns) to use them.");
}

[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class ModuleParts
{
    private string _prefix = "";
    internal List<(string, Stored)> Found { get; } = [];
    public void Add(string name, Stored stored) => Found.Add((_prefix + name, stored));
    public void Add(string name, Module module) { var old = _prefix; _prefix += name + "."; module.Describe(this); _prefix = old; }
    public void Add(string name, IEnumerable<Module> modules) { int i = 0; foreach (var m in modules) Add($"{name}[{i++}]", m); }
}

/// <summary>Filled by generated code, so that loading needs no reflection.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ModuleTypes
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Func<BinaryReader, Module>> Types = new();
    public static void Add(string name, Func<BinaryReader, Module> create) => Types.TryAdd(name, create);
    internal static Module Create(string name, BinaryReader options) => Types.TryGetValue(name, out var create) ? create(options)
        : throw new InvalidOperationException($"This model uses the network '{name}', which this program does not know. Reference the project that defines it.");
}
[EditorBrowsable(EditorBrowsableState.Never), AttributeUsage(AttributeTargets.Assembly)]
public sealed class HasModulesAttribute(Type registration) : Attribute { public Type Registration => registration; }

internal enum Answer { Amount, YesNo, Class }

/// <summary>What a TrainStep works with.</summary>
public sealed class Trainer
{
    private readonly Answer _answer; private readonly Optimizer _optimizer;
    internal Trainer(Answer answer, Optimizer optimizer) => (_answer, _optimizer) = (answer, optimizer);
    public Tensor LossOf(Module network, Tensor predicted, Tensor target) => network.CallLoss(predicted, target) ?? _answer switch
    {
        Answer.YesNo => Losses.YesNo(predicted, target), Answer.Class => Losses.Classes(predicted, target), _ => Losses.Amount(predicted, target)
    };
    public void Update(Gradients gradients) => _optimizer.Update(gradients);
}
public static class Losses
{
    public static Tensor YesNo(Tensor predicted, Tensor target) => Tensor.Mean(Tensor.Softplus(predicted) - predicted * target);
    public static Tensor Classes(Tensor predicted, Tensor target) => -Tensor.Sum(target * Tensor.LogSoftmax(predicted)) * (1f / predicted.Shape[0]);
    public static Tensor Amount(Tensor predicted, Tensor target) => Tensor.Mean((predicted - target) * (predicted - target));
}
