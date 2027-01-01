using HPD.ML.NeuralNetworks;
using static HPD.ML.NeuralNetworks.Tensor;

namespace CustomerNet;

/// <summary>A loop whose length depends on the data: the second column of a row says how often to repeat one small layer.</summary>
public partial class Repeater : Module
{
    readonly Dense round = new(1);

    protected override Tensor Compute(Tensor x)
    {
        Tensor start = Slice(x, 1, 0, 1), times = Slice(x, 1, 1, 1);
        var end = While([start, times * 0f],
            now => Max(times - now[1]), // while any row still needs it
            now => [Where(times - now[1], Round(now[0]), now[0]), now[1] + 1f], max: 50);
        return end[0];
    }
}
