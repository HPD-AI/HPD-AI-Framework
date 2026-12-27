namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Temporary: is it the loop, or rounding that grows over its three steps?</summary>
public class LoopProbe
{
    [PjrtFact]
    public void Report()
    {
        var loop = Cases.Of(Op.While).Single(v => v.Name == "While on rows of 33");
        var hand = loop with
        {
            At = r => loop.At(r) with
            {
                Build = x =>
                {
                    var s = x[0];
                    for (int i = 0; i < 3; i++)
                        s = Tanh(MatMul(s, x[1])) + s * 0.5f;
                    return s;
                }
            }
        };
        var lines = new List<string>();
        foreach (var (name, variant) in new[] { ("loop", loop), ("by hand", hand) })
        {
            Built many = new(variant, 13), one = new(variant, 1);
            var numbers = many.Numbers();
            var gpu = new PjrtEngine(cache: new ProgramCache(null));
            var cpu = new CpuEngine().Prepared(many.WithGradients).Run(numbers);
            var together = gpu.Prepared(many.WithGradients).Run(numbers);
            var alone = gpu.Prepared(one.WithGradients).Run([numbers[0][..33], numbers[1]]);
            for (int o = 0; o < together.Length; o++)
            {
                float largest = cpu[o].Max(MathF.Abs);
                float apart = cpu[o].Zip(together[o], (a, b) => MathF.Abs(a - b)).Max();
                string row = "";
                if (o < 2)
                {
                    var first = together[o][..(together[o].Length / 13)];
                    float own = first.Zip(alone[o], (a, b) => MathF.Abs(a - b)).Max();
                    row = $", row 0 alone against among others {own / MathF.Max(1, first.Max(MathF.Abs)):E2}";
                }
                lines.Add($"PROBE {name}, output {o}: against the CPU {apart / MathF.Max(1, largest):E2} (largest {largest:G4}){row}");
            }
        }
        Assert.Fail(string.Join("\n", lines));
    }
}
