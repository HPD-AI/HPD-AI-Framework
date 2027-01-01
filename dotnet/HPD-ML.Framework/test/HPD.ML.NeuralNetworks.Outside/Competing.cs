using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

namespace CustomerNet;

/// <summary>Turns random numbers into points.</summary>
public partial class Maker : Module
{
    readonly Dense first = new(32), second = new(32), output = new(2);

    protected override Tensor Compute(Tensor noise) => noise | first | Relu | second | Relu | output;
}

/// <summary>Says whether a point is real.</summary>
public partial class Judge : Module
{
    readonly Dense first = new(32), second = new(32), output = new(1);

    protected override Tensor Compute(Tensor x) => x | first | Tanh | second | Tanh | output;
}

/// <summary>Two networks in one step: the judge learns to tell real points from made ones, and the maker learns to fool it.</summary>
public static class Competing
{
    /// <param name="real">Gives this many real points.</param>
    public static Maker Train(Func<int, Values> real, int steps)
    {
        var maker = new Maker();
        var judge = new Judge();
        var makerRule = new Adam(0.002f, slow: 0f);
        var judgeRule = new Adam(0.004f, slow: 0f);

        var step = new Step(x =>
        {
            var points = x[0];
            var made = RandomNormal([points.Shape[0], 2]) | maker;

            // The judge may not be too sure of itself, so the slope of its answer counts too: a gradient inside another gradient.
            var answer = points | judge;
            var slope = Gradients.Of(Sum(answer), points);
            var judgeLoss = Mean(Softplus(-answer)) + Mean(Softplus(made | judge)) + Mean(Sum(slope * slope, 1)) * 0.1f;
            judgeRule.Update(Gradients.Of(judgeLoss, judge));

            // From here on, this is the judge after its update.
            var makerLoss = Mean(Softplus(-(made | judge)));
            makerRule.Update(Gradients.Of(makerLoss, maker));
            return [judgeLoss, makerLoss];
        });

        for (int i = 0; i < steps; i++) step.Run(real(128));
        return maker;
    }
}
