namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Mlx;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// <see cref="Placing.Recompute"/> with mx.compile, which takes two computings of one value for one unless the second is
/// told to wait.
/// </summary>
[Collection(nameof(AloneForMemory))]
public class MlxRecomputeTests
{
    private const int Width = 64, Inside = 2048, Rows = 2048;

    private static (float[] Numbers, long Peak) Train(bool recompute)
    {
        // What runs before must not hold memory while this is counted.
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        using var used = Engine.Use(new MlxEngine());
        Module[] layers = [.. Enumerable.Range(0, 6).SelectMany(_ => new Module[] { new Dense(Inside), new Dense(Width) })];
        Module[] blocks = [.. layers.Chunk(2).Select(pair => (Module)new TriedPair((Dense)pair[0], (Dense)pair[1]))];
        var network = new Together(blocks);
        var mesh = Mesh.Over(Devices.First(1)).Axis(out _);
        var placement = Placement.For<Together>(mesh, (p, _) =>
        {
            if (recompute)
                foreach (var block in blocks)
                    p.Recompute(block);
        }).Of(network);
        var sgd = new Adam(0.001f);
        var learn = new Step(
            x =>
            {
                var h = blocks.Aggregate(x[0], (value, block) => ((TriedPair)block).Forward(value));
                var loss = Mean(h * h);
                sgd.Update(Gradients.Of(loss));
                return [loss];
            },
            seed: 3, placement: placement);
        var x = new Values(Made.Numbers(new Random(1), Rows * Width), Rows, Width);
        learn.Run(x);
        MlxLibrary.PeakMemory(restart: true);
        var given = new List<float>();
        for (int i = 0; i < 3; i++)
            given.Add(learn.Run(x)[0].Data[0]);
        return ([.. given], MlxLibrary.PeakMemory());
    }

    [MlxFact]
    public void Diagnose()
    {
        void Say(string line) => File.AppendAllText(Environment.GetEnvironmentVariable("HPD_DIAG")!, line + "\n");
        for (int round = 0; round < 3; round++)
            foreach (bool limited in new[] { false, true })
            {
                long before = limited ? MlxLibrary.MemoryLimit(0) : 0;
                try
                {
                    var kept = Train(recompute: false);
                    var again = Train(recompute: true);
                    Say($"round {round} limit0={limited} kept={kept.Peak} recomputed={again.Peak} saved={kept.Peak - again.Peak} " +
                        $"losses {string.Join(' ', kept.Numbers)} | {string.Join(' ', again.Numbers)}");
                }
                finally
                {
                    if (limited)
                        MlxLibrary.MemoryLimit(before);
                }
            }
    }

    [MlxFact]
    public void WhatIsRecomputed_IsNotKept_AndTheNumbersAreTheSame()
    {
        var kept = Train(recompute: false);
        var again = Train(recompute: true);

        Near.Check(kept.Numbers, again.Numbers, 1e-4f, "losses");
        // Six blocks each keep 2048 rows of 2048 numbers, 16 MB. What MLX holds at once also has the weights, the
        // optimizer's values and what it computes in any order, so less than all of that shows.
        Assert.True(kept.Peak - again.Peak > 8 << 20, $"kept {kept.Peak} bytes, recomputed {again.Peak}");
    }
}

/// <summary>The peak that MLX counts is of the whole process, so what runs beside would show in it.</summary>
[CollectionDefinition(nameof(AloneForMemory), DisableParallelization = true)]
public sealed class AloneForMemory;

internal sealed class TriedPair(Dense wide, Dense back) : Module
{
    protected override Tensor Compute(Tensor x) => back.Forward(Tanh(wide.Forward(x)));

    public override void Describe(ModuleParts parts)
    {
        parts.Add("wide", wide);
        parts.Add("back", back);
    }
}

/// <summary>Layers that are tried together, so that a placement can name them.</summary>
internal sealed class Together(params Module[] layers) : Module
{
    public override void Describe(ModuleParts parts)
    {
        for (int i = 0; i < layers.Length; i++)
            parts.Add($"layer{i}", layers[i]);
    }
}
