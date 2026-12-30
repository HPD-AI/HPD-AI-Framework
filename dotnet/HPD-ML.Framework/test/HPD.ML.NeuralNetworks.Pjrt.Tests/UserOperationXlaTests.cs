namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>An operation of one's own in a program that XLA compiled, which calls its C#.</summary>
public class UserOperationXlaTests
{
    private static void RowDot(in OperationCall call)
    {
        ReadOnlySpan<float> a = call.Input(0), b = call.Input(1);
        int width = call.Size('k');
        for (int r = 0; r < call.Size('r'); r++)
        {
            float sum = 0;
            for (int i = r * width; i < (r + 1) * width; i++)
                sum += a[i] * b[i];
            call.Output[r] = sum;
        }
    }

    private static readonly TensorOperation Dot = new("row_dot", "rk, rk -> r", RowDot, (x, _, g) =>
    {
        var spread = Reshape(g, -1, 1);
        return [spread * x[1], spread * x[0]];
    }, adds: "k");

    private static Values Random(int seed, params int[] shape)
    {
        var random = new Random(seed);
        return new([.. Enumerable.Range(0, shape.Aggregate(1, (n, s) => n * s)).Select(_ => random.NextSingle() - 0.5f)], shape);
    }

    /// <summary>The losses of some updates, and the last gradient, with the operation inside the step.</summary>
    private static float[] Train(IEngine engine, Devices? devices)
    {
        using var used = Engine.Use(engine);
        var weight = new Values[1];
        var step = new Step(x =>
        {
            var products = Dot.Apply(x[0], x[1]);
            var difference = products - x[2];
            var loss = Mean(difference * difference);
            var targets = new HashSet<Tensor> { x[0], x[1] };
            var found = Gradients.Core(loss, targets);
            return [loss, products, found[x[0]], found[x[1]]];
        }, devices: devices);
        var given = step.Run(Random(1, 8, 4), Random(2, 8, 4), Random(3, 8));
        return [.. given.SelectMany(v => v.Data)];
    }

    [PjrtFact]
    public void ItGivesWhatTheBuiltInEngineGives_OnOneDeviceAndOnSeveral()
    {
        if (!PjrtTests.OnCpu())
            return;
        var expected = Train(new CpuEngine(), null);
        var engine = new PjrtEngine();

        foreach (var devices in new[] { Devices.One, Devices.All })
            Assert.All(Train(engine, devices).Zip(expected), p => Assert.Equal(p.Second, p.First, 1e-5f));
    }

    [PjrtFact]
    public void WhatItRefuses_ComesBackAsAnErrorWithItsWords()
    {
        if (!PjrtTests.OnCpu())
            return;
        var picky = new TensorOperation("picky", "r -> r", (in OperationCall _) => throw new ArgumentException("Not today."),
            TensorOperation.NoGradient);
        using var used = Engine.Use(new PjrtEngine());
        var step = new Step(x => [picky.Apply(x[0])], devices: Devices.One);

        var refused = Assert.ThrowsAny<Exception>(() => step.Run(Random(1, 4)));
        Assert.Contains("Not today.", refused.Message);
    }
}
