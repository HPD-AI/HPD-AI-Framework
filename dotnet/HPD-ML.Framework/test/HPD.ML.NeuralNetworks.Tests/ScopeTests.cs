namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Which call of which module each tensor was made in.</summary>
public class ScopeTests
{
    private static Tensor Input(params int[] sizes) => new(Op.Input, sizes);

    /// <summary>Everything that these are computed from, without the inputs and the weights.</summary>
    private static Tensor[] Steps(params Tensor[] outputs)
        => [.. Graph.Order([], t => t.Links, outputs).Where(t => t.Op is not (Op.Input or Op.Weight))];

    private static Scope[] Calls(Tensor[] steps, Module module)
        => [.. steps.SelectMany(t => Around(t.Scope)).Where(s => s.Module == module).Distinct().OrderBy(s => s.Call)];

    /// <summary>A call and those it is made in: a module that only calls its layers computes nothing itself.</summary>
    private static IEnumerable<Scope> Around(Scope? scope)
    {
        for (; scope is not null; scope = scope.Parent)
            yield return scope;
    }

    [Fact]
    public void Gpt2_EveryTensorIsOfTheBlockThatMadeIt_ForwardAndBackward()
    {
        var network = new Gpt2(words: 90, positions: 40, width: 32, layers: 2, heads: 4);
        using var recording = new Recording(training: true);
        var loss = Sum(network.Forward(Input(2, 5)));
        var gradients = Gradients.Of(loss).ByWeight.Values.ToArray();
        var steps = Steps([loss, .. gradients]);

        string[] blocks = ["blocks[0]", "blocks[1]"];
        string[] inBlock = ["", ".first", ".attention", ".second", ".wide", ".back"];
        string[] names = ["", "places", "last", .. blocks.SelectMany(b => inBlock.Select(part => b + part))];
        foreach (bool backward in new[] { false, true })
            Assert.Equal(
                names.Order(),
                steps.Where(t => t.IsBackward == backward && t.Scope is not null).Select(t => t.Scope!.Name).Distinct().Order());

        // A gradient belongs to a call that computed something forwards, and each layer was called once.
        var forwards = steps.Where(t => !t.IsBackward).Select(t => t.Scope).ToHashSet();
        Assert.All(steps.Where(t => t.IsBackward), t => Assert.Contains(t.Scope, forwards));
        Assert.All(steps.Select(t => t.Scope).OfType<Scope>(), s => Assert.Equal(0, s.Call));

        // The names are those that the weights are saved under.
        var weights = network.Numbers().ToDictionary(n => n.Stored.Leaf!, n => n.Name);
        var reads = steps.Where(t => !t.IsBackward)
            .SelectMany(t => t.Inputs.Where(weights.ContainsKey).Select(w => (Step: t, Weight: weights[w]))).ToArray();
        Assert.Contains(reads, r => r.Weight == "blocks[1].attention.inputs");
        Assert.All(reads, r => Assert.Equal(
            r.Weight[..Math.Max(r.Weight.LastIndexOf('.'), 0)], r.Step.Scope!.Name));

        // A block is inside the network, and its layers are inside it.
        var attention = steps.Select(t => t.Scope).First(s => s?.Name == "blocks[1].attention")!;
        Assert.Equal("blocks[1]", attention.Parent!.Name);
        Assert.Same(network, attention.Parent.Parent!.Module);
        Assert.Null(attention.Parent.Parent.Parent);
    }

    [Fact]
    public void InputsAndWeights_BelongToNoCall_AndTheLossToNone()
    {
        var layer = new Dense(2);
        using var recording = new Recording(training: true);
        var x = Input(3, 4);
        var y = layer.Forward(x);
        var loss = Sum(y);
        var gradient = Gradients.Of(loss).ByWeight.Values.First();

        Assert.Null(x.Scope);
        Assert.All(layer.Numbers(), n => Assert.Null(n.Stored.Leaf!.Scope));
        Assert.Null(loss.Scope);
        Assert.False(y.IsBackward);
        Assert.True(gradient.IsBackward);
        Assert.Same(y.Scope, gradient.Scope);
        Assert.Null(Scope.Current);
    }

    [Fact]
    public void ASharedLayer_HasOneName_AndACallEachTime()
    {
        var network = new SharedLayers();
        using var recording = new Recording(training: false);
        var steps = Steps(network.Forward(Input(2, 4)));

        var calls = Calls(steps, network.Both[0]);
        Assert.Equal(["layers[0]#0", "layers[0]#1"], calls.Select(s => s.ToString()));
    }

    [Fact]
    public void ALoop_CountsTheCalls()
    {
        var network = new LoopedLayer();
        using var recording = new Recording(training: false);
        var steps = Steps(network.Forward(Input(2, 4)), network.Forward(Input(2, 4)));

        // The network twice, and in each of these the layer from 0 again.
        Assert.Equal([0, 1], Calls(steps, network).Select(s => s.Call));
        Assert.Equal([0, 0, 1, 1, 2, 2], Calls(steps, network.Layer).Select(s => s.Call).Order());
        Assert.All(Calls(steps, network.Layer), s => Assert.Equal("layer", s.Name));
    }

    [Fact]
    public void AStaticHelper_StaysInTheCallThatUsesIt()
    {
        var network = new HelpedLayer();
        using var recording = new Recording(training: false);
        var y = network.Forward(Input(2, 4));
        var steps = Steps(y);

        var outer = Assert.Single(Calls(steps, network));
        var calls = Calls(steps, network.Layer);
        Assert.Equal([0, 1], calls.Select(s => s.Call));
        Assert.All(calls, s => Assert.Same(outer, s.Parent));
        // What the helper computes itself is the network's.
        Assert.Same(outer, y.Scope);
    }

    [Fact]
    public void ALayerWithTwoInputs_HasACallOfItsOwn()
    {
        var network = new UsesPairOfInputs();
        using var recording = new Recording(training: true);
        var loss = Sum(network.Forward(Input(2, 4)));
        var steps = Steps([loss, .. Gradients.Of(loss).ByWeight.Values]);

        var pair = Assert.Single(Calls(steps, network.Pair));
        Assert.Equal("pair", pair.Name);
        Assert.Same(network, pair.Parent!.Module);
        Assert.Contains(steps, t => t.Scope == pair && t.IsBackward);
        Assert.Contains(steps, t => t.Scope?.Name == "pair.layer");
    }

    [Fact]
    public void Columns_AreOneCall()
    {
        var network = new PairOfInputs();
        using var recording = new Recording(training: false);
        var columns = new Columns(new Dictionary<string, Tensor> { ["A"] = Input(2, 4), ["B"] = Input(2, 4) });
        var y = network.Forward(columns);

        Assert.Same(network, y.Scope!.Module);
        Assert.Null(y.Scope.Parent);
    }

    [Fact]
    public void ALayerThatATrainingStepCallsByItself_IsNamedAsItsWeights()
    {
        var network = new HelpedLayer();
        using var recording = new Recording(training: true) { Network = network };
        var y = network.Layer.Forward(Input(2, 4));

        Assert.Equal("layer", y.Scope!.Name);
    }

    [Fact]
    public void AFailingLayer_LeavesItsCall()
    {
        using var recording = new Recording(training: false);
        Assert.Throws<ArgumentException>(() => new Dense(2).Forward(Input(3)));
        Assert.Null(Scope.Current);
    }

    [Fact]
    public void TheGradientOfAWhile_IsOfTheCallOfTheLoop()
    {
        var network = new RepeatsLayer();
        using var recording = new Recording(training: true);
        var loss = Sum(network.Forward(Input(2, 4)));
        var gradients = Gradients.Of(loss).ByWeight.Values.ToArray();

        var backwards = Steps(gradients).Where(t => t.IsBackward && t.Loop is not null).ToArray();
        Assert.NotEmpty(backwards);
        Assert.All(backwards, t => Assert.Same(network, t.Scope!.Module));
    }

    [Fact]
    public void ThePlanForTwoDevices_KeepsTheCalls()
    {
        foreach (int[]? splits in new int[]?[] { null, [1, -1, -1, -1] })
        {
            var network = new TwoScopedLayers();
            using var recording = new Recording(training: true);
            var x = Input(4, 4);
            var loss = Sum(network.Forward(x));
            var gradients = Gradients.Of(loss).ByWeight;
            Tensor[] weights = [.. network.Numbers().Select(n => n.Stored.Leaf!)];
            var graph = new Graph(
                [x], [loss], weights, [.. weights.Select((w, i) => new Update(i, w - gradients.Single(g => g.Key.Leaf == w).Value))]);

            // The rows shared by two devices, or else the first weight by two.
            var mesh = splits is null ? new Mesh(2, 1) : new Mesh(1, 2);
            var (plan, _, _) = Planner.Plan(
                graph, mesh, [Role.Rows], splits is null ? null : [.. weights.Select((w, i) => Layout.Declared(w, splits[i], mesh))]);

            var before = graph.Steps.Where(t => t.Op is not (Op.Input or Op.Weight)).ToArray();
            var after = plan.Steps.Where(t => t.Op is not (Op.Input or Op.Weight)).ToArray();
            static (Scope?, bool)[] Of(Tensor[] steps) => [.. steps.Select(t => (t.Scope, t.IsBackward)).Distinct()];
            Assert.Equal(Of(before).ToHashSet(), Of(after).ToHashSet());
            var moved = after.Where(t => t.Op is Op.Move or Op.Clear).ToArray();
            Assert.NotEmpty(moved);
            // Numbers are moved in the call that made them.
            Assert.All(moved.Where(t => t.Inputs[0].Op is not (Op.Input or Op.Weight)), t => Assert.Same(t.Inputs[0].Scope, t.Scope));
            Assert.Null(Scope.Current);
        }
    }
}

public partial class SharedLayers : Module
{
    private readonly Dense[] layers;

    public SharedLayers()
    {
        var one = new Dense(4);
        layers = [one, one];
    }

    internal Dense[] Both => layers;

    protected override Tensor Compute(Tensor x) => layers[1].Forward(layers[0].Forward(x));
}

public partial class LoopedLayer : Module
{
    private readonly Dense layer = new(4);
    internal Dense Layer => layer;

    protected override Tensor Compute(Tensor x)
    {
        for (int i = 0; i < 3; i++)
            x = layer.Forward(x);
        return x;
    }
}

public partial class HelpedLayer : Module
{
    private readonly Dense layer = new(4);
    internal Dense Layer => layer;

    protected override Tensor Compute(Tensor x) => Twice(layer, x) * 2f;

    private static Tensor Twice(Module module, Tensor x) => module.Forward(module.Forward(x));
}

public partial class PairOfInputs : Module
{
    private readonly Dense layer = new(4);

    private Tensor Compute(Tensor a, Tensor b) => layer.Forward(a) * b;
}

public partial class UsesPairOfInputs : Module
{
    private readonly PairOfInputs pair = new();
    internal PairOfInputs Pair => pair;

    protected override Tensor Compute(Tensor x) => pair.Forward(x, x * 2f);
}

public partial class RepeatsLayer : Module
{
    private readonly Dense layer = new(4);

    protected override Tensor Compute(Tensor x)
        => While([x, Fill(0, 1)], now => 3f - now[1], now => [layer.Forward(now[0]), now[1] + 1f], max: 5)[0];
}

public partial class TwoScopedLayers : Module
{
    private readonly Dense first = new(4), second = new(2);

    protected override Tensor Compute(Tensor x) => x | first | Relu | second;
}
