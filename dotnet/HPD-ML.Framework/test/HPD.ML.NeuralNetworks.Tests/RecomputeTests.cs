namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>A layer of a user's own, with a random number, a written average and layers inside it.</summary>
internal sealed partial class TriedBlock : Module
{
    public readonly Dense Wide = new(128), Back = new(32);
    public readonly BatchNorm Even = new();
    public readonly Dropout Drop = new(0.3f);

    protected override Tensor Compute(Tensor x) => x + Drop.Forward(Back.Forward(Relu(Wide.Forward(Even.Forward(x)))));
}

internal sealed partial class TriedNetwork : Module
{
    public readonly TriedBlock[] Blocks = [new(), new(), new()];
    public readonly Dense In = new(32), Out = new(1);

    protected override Tensor Compute(Tensor x)
    {
        x = In.Forward(x);
        foreach (var block in Blocks)
            x = block.Forward(x);
        return Out.Forward(x);
    }
}

/// <summary>
/// <see cref="Placing.Recompute"/>: the numbers are those of keeping the values, and the values are not kept.
/// </summary>
public class RecomputeTests
{
    /// <summary>The built-in engine, which says how much memory its programs take.</summary>
    private sealed class Measured : IEngine
    {
        private readonly CpuEngine _engine = new();
        public readonly List<long> Blocks = [];

        public int Devices => 1;
        public IHeldValue Hold(ElementType type, int length) => _engine.Hold(type, length);
        public ICompiled Compile(Plan plan) => new Compiled(_engine.Compile(plan), Blocks);

        private sealed class Compiled(ICompiled compiled, List<long> blocks) : ICompiled
        {
            public Graph Graph => compiled.Graph;

            public IPrepared Prepare(Weights frozen)
            {
                var program = (CpuEngine.Program)compiled.Prepare(frozen);
                blocks.Add(program.BlockSize);
                return program;
            }
        }
    }

    private static PlacementMap Recomputing(TriedNetwork network, Func<TriedNetwork, Module[]> parts)
    {
        var mesh = Mesh.Over(Devices.First(1)).Axis(out _);
        return Placement.For<TriedNetwork>(mesh, (p, net) =>
        {
            foreach (var part in parts(net))
                p.Recompute(part);
        }).Of(network);
    }

    private static (float[] Numbers, long Block) Train(Func<TriedNetwork, Module[]> parts, bool clip = false)
    {
        var engine = new Measured();
        using var used = Engine.Use(engine);
        var network = new TriedNetwork();
        var adam = new Adam(0.01f);
        var learn = new Step(
            x =>
            {
                var difference = network.Forward(x[0]) - x[1];
                var loss = Mean(difference * difference);
                var gradients = Gradients.Of(loss);
                adam.Update(clip ? gradients.Clip(0.1f) : gradients);
                return [loss];
            },
            seed: 3, placement: Recomputing(network, parts));
        Values x = new(Made.Numbers(new Random(1), 64 * 10), 64, 10), y = new(Made.Numbers(new Random(2), 64), 64, 1);
        var given = new List<float>();
        for (int i = 0; i < 4; i++)
            given.Add(learn.Run(x, y)[0].Data[0]);
        given.AddRange(network.Numbers().SelectMany(n => n.Stored.Data!));
        return ([.. given], Assert.Single(engine.Blocks));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheNumbersAreTheSame_AndLessIsKept(bool clip)
    {
        var kept = Train(_ => [], clip);
        var blocks = Train(net => net.Blocks, clip);
        // A part inside a part, and a part alone.
        var nested = Train(net => [.. net.Blocks, net.Blocks[0].Wide, net.Blocks[1].Even, net.In], clip);
        var whole = Train(net => [net], clip);

        // The same operations in the same order, on the same numbers: the random ones and the averages too.
        Assert.Equal(kept.Numbers, blocks.Numbers);
        Assert.Equal(kept.Numbers, nested.Numbers);
        Assert.Equal(kept.Numbers, whole.Numbers);
        // Of three blocks, the wide values (the 128 numbers of a row and their Relu) of one at a time are there.
        Assert.True(kept.Block - blocks.Block >= 2 * 64 * 256, $"recomputing the blocks takes {blocks.Block} numbers, keeping them {kept.Block}");
    }

    /// <summary>No step of the backward pass reads what a recomputed part made on the way forward, unless it leaves it.</summary>
    [Fact]
    public void TheBackwardPass_ReadsNothingThatARecomputedPartMadeForward()
    {
        var network = new TriedNetwork();
        using var recording = new Recording(training: true);
        var x = new Tensor(Op.Input, [8, 10]);
        var loss = Sum(network.Forward(x));
        var first_ = network.In.Numbers().Select(n => n.Stored).OfType<Weight>().First().Leaf!;
        var gradients = Gradients.Core(loss, [first_]);
        var graph = new Graph([x, .. recording.Randoms.Select(r => r.Numbers)], [loss, .. gradients.Values],
            [.. network.Numbers().Select(n => n.Stored.Leaf).OfType<Tensor>()], []);
        var after = NeuralNetworks.Recomputing.Apply(graph, new HashSet<Module>(network.Blocks, ReferenceEqualityComparer.Instance));

        static Scope? Part(Tensor t)
        {
            for (var scope = t.Scope; scope is not null; scope = scope.Parent)
                if (scope.Module is TriedBlock)
                    return scope;
            return null;
        }

        var forward = after.Steps.Where(s => !s.IsBackward).ToArray();
        // What a part gives to what follows it is read outside it on the way forward.
        var leaves = forward.SelectMany(s => s.Inputs.Where(i => Part(i) is { } part && Part(s) != part)).ToHashSet();
        var again = after.Steps.Where(s => !s.IsBackward && Part(s) is not null).ToHashSet();
        foreach (var block in network.Blocks)
            // Each is computed twice now.
            Assert.Equal(2, after.Steps.Count(s => s.Op == Op.MatMul && !s.IsBackward && s.Scope!.Module == block.Wide));

        // The first copy of each step is the forward one: what reads it backward must be nothing.
        var first = graph.Steps.Where(s => !s.IsBackward && Part(s) is not null && s.Op is not (Op.Fill or Op.Constant)).ToHashSet();
        foreach (var step in after.Steps.Where(s => s.IsBackward))
            foreach (var input in step.Inputs)
                Assert.False(first.Contains(input) && !leaves.Contains(input), $"{step.Op} reads the {input.Op} of a part");
        Assert.NotEmpty(again);
    }
}
