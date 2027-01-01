namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// The placement that the library suggests: it fits what a device may hold, the engine carries it out, the numbers stay
/// those of one device that keeps everything, and it says what it looked at. All of this on a layer of one's own.
/// </summary>
public sealed class SuggestTests
{
    private sealed class Pair(Dense wide, Dense back) : Module
    {
        protected override Tensor Compute(Tensor x) => back.Forward(Tanh(wide.Forward(x)));

        public override void Describe(ModuleParts parts)
        {
            parts.Add("wide", wide);
            parts.Add("back", back);
        }
    }

    private sealed record Model(Together Network, Func<Tensor[], Tensor[]> Step);

    private static Model Tower(int blocks, int inside, int width)
    {
        Pair[] pairs = [.. Enumerable.Range(0, blocks).Select(_ => new Pair(new Dense(inside), new Dense(width)))];
        var adam = new Adam(0.01f);
        return new(new Together(pairs), x =>
        {
            var h = pairs.Aggregate(x[0], (h, pair) => Tanh(pair.Forward(h)));
            var loss = Mean(h * h);
            adam.Update(Gradients.Of(loss));
            return [loss];
        });
    }

    private static Values Batch(int rows, int width) => new(Made.Numbers(new Random(1), rows * width), rows, width);

    private static float[] Train(Model model, PlacementMap on, Values x)
    {
        var step = new Step(model.Step, seed: 3, placement: on);
        return [.. Enumerable.Range(0, 3).Select(_ => step.Run(x)[0].Data[0])];
    }

    /// <summary>What one device that keeps everything would hold, and what a step on it gives.</summary>
    private static (long Peak, float[] Losses) Plain(Func<Model> model, Values x)
    {
        var network = model();
        var placement = Placement.Suggest(network.Network, [x], Devices.First(1), 1L << 40, step: network.Step);
        Assert.Empty(placement.Rules);
        return (placement.Suggestion!.Report.PeakBytes, Train(model(), Placement.OneDevice, x));
    }

    private static PlacementMap Check(
        Func<Model> model, Values x, long memory, float[] losses, Devices devices)
    {
        var network = model();
        var placement = Placement.Suggest(network.Network, [x], devices, memory, step: network.Step);
        var suggestion = placement.Suggestion!;
        Assert.True(suggestion.Report.PeakBytes <= memory, suggestion.ToString());
        Assert.Contains("needs about", suggestion.ToString());

        // The same again, and as a line of text.
        var second = model();
        Assert.Equal(placement, Placement.Suggest(second.Network, [x], devices, memory, step: second.Step));
        Assert.Equal(placement, PlacementMap.Parse(placement.ToString()));

        var ran = model();
        var again = Placement.Suggest(ran.Network, [x], devices, memory, step: ran.Step);
        Near.Check(losses, Train(ran, again, x), 1e-3f, suggestion.ToString());
        return placement;
    }

    [PjrtFact]
    public void WhereValuesDoNotFit_BlocksAreComputedAgain()
    {
        using var used = Engine.Use(new PjrtEngine());
        Func<Model> model = () => Tower(6, 256, 64);
        var x = Batch(2048, 64);
        var (peak, losses) = Plain(model, x);

        var placement = Check(model, x, peak * 4 / 5, losses, Devices.First(1));

        Assert.Contains("recompute", placement.ToString());
        Assert.DoesNotContain("Host", placement.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [PjrtFact]
    public void WhereWeightsDoNotFit_TheyAreKeptInTheComputersMemory()
    {
        // A window of one matrix, since the whole of this network is smaller than the window that is usual.
        using var used = Engine.Use(new PjrtEngine { HostWindow = 1 << 20 });
        Func<Model> model = () => Tower(4, 512, 512);
        var x = Batch(4, 512);
        var (peak, losses) = Plain(model, x);

        var placement = Check(model, x, peak * 2 / 3, losses, Devices.First(1));

        Assert.Contains("host", placement.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [PjrtFact]
    public void OfSeveralDevices_TheSplitsThatTheLayersNameAreLookedAt()
    {
        var engine = new PjrtEngine();
        if (engine.Devices < 2)
            return;
        using var used = Engine.Use(engine);
        Func<Model> model = () => Tower(2, 64, 32);
        var x = Batch(16, 32);
        var (_, losses) = Plain(model, x);
        var network = model();

        var placement = Placement.Suggest(network.Network, [x], Devices.First(2), 1L << 40, step: network.Step);

        var tried = placement.Suggestion!.Tried.Select(t => t.What).Append(placement.Suggestion.Chosen).ToList();
        Assert.Contains(tried, t => t.Contains("rows shared among 2"));
        Assert.Contains(tried, t => t.Contains("split among 2"));
        Assert.Contains(tried, t => t.Contains("weights in pieces among 2"));
        Near.Check(losses, Train(network, placement, x), 1e-3f, placement.Suggestion.ToString());
    }

    [PjrtFact]
    public void WhereNothingFits_ItSaysWhatItLookedAt()
    {
        using var used = Engine.Use(new PjrtEngine());
        var network = Tower(2, 64, 32);

        var refused = Assert.Throws<InvalidOperationException>(
            () => Placement.Suggest(network.Network, [Batch(16, 32)], memory: 1000, step: network.Step));

        Assert.Contains("Nothing that was looked at fits", refused.Message);
        Assert.Contains("computing 2 of 2 blocks again", refused.Message);
        Assert.Contains("needs about", refused.Message);
    }

    [PjrtFact]
    public void ForANetworkAlone_TheStepIsAFitWithAdam_AndPredictingIsSuggestedToo()
    {
        using var used = Engine.Use(new PjrtEngine());
        var layer = new Dense(8);
        var x = Batch(16, 4);

        var training = Placement.Suggest(layer, [x], Devices.First(1), 1L << 40).Suggestion!;
        var predicting = Placement.Suggest(layer, [x], Devices.First(1), 1L << 40, training: false).Suggestion!;

        // Adam's two memories of the weights are there to train only.
        Assert.True(training.Report.WeightBytes > predicting.Report.WeightBytes, training.ToString());
        // Nothing was made or changed.
        Assert.False(layer.Weights.HasNumbers);
        Assert.Throws<ArgumentException>(() => Placement.Suggest(layer, [x, x]));
    }

    [Fact]
    public void APlacementOnOneDevice_NeedsNoMesh()
    {
        var network = new Together(new Dense(4));
        var mesh = Mesh.Over(Devices.First(1)).Axis(out _);

        var said = Placement.For<Together>((p, net) => p.Recompute(net)).Of(network);

        Assert.Equal(Placement.For<Together>(mesh, (p, net) => p.Recompute(net)).Of(network), said);
    }

    /// <summary>
    /// What a compiler computes where it is read, or in one pass with what reads it, is not in a buffer of its own, and the
    /// report does not count one.
    /// </summary>
    [PjrtFact]
    public void TheReport_CountsNoMemoryForWhatTheCompilerFuses()
    {
        using var used = Engine.Use(new PjrtEngine());
        var x = Batch(64, 64);

        // Six values made one after another and then added: one pass.
        var report = new Step(
            t => [Enumerable.Range(1, 6).Select(i => Tanh(t[0] + i)).ToArray().Aggregate((a, b) => a + b)],
            training: false).Report(x);

        Assert.InRange(report.WorkingBytes, 64 * 64 * sizeof(float), 2 * 64 * 64 * sizeof(float));
    }
}
