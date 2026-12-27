namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using System.Diagnostics;
using HPD.ML.NeuralNetworks.Mlx;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Temporary: how fast the matrix products and attention are on a Mac, in 32 and in 16 bits.</summary>
public class SpeedProbe
{
    [MlxFact]
    public void Report()
    {
        if (Environment.GetEnvironmentVariable("HPD_ML_MLX_GPU") != "1")
            return;
        var lines = new List<string>();
        var random = new Random(1);
        float[] Numbers(int count) => [.. Enumerable.Range(0, count).Select(_ => random.NextSingle() * 2 - 1)];

        void Time(string name, Tensor[] inputs, Func<Tensor> build)
        {
            var numbers = inputs.Select(x => Numbers(x.Length)).ToArray();
            foreach (bool half in new[] { false, true })
            {
                Tensor result;
                using (var recording = new Recording(training: false) { Half = half })
                {
                    result = build();
                    recording.Complete();
                }
                var program = new MlxEngine().Prepared(new(inputs, [result]));
                for (int i = 0; i < 3; i++)
                    program.Run(numbers);
                var times = new List<double>();
                for (int i = 0; i < 15; i++)
                {
                    var watch = Stopwatch.StartNew();
                    program.Run(numbers);
                    times.Add(watch.Elapsed.TotalMilliseconds);
                }
                times.Sort();
                lines.Add($"SPEED {name}, {(half ? 16 : 32)} bits: {times[7]:F2} ms");
            }
        }

        foreach (int n in new[] { 256, 1024, 2048 })
        {
            Tensor x = new(Op.Input, [n, n]);
            Time($"8 products of {n} by {n}", [x], () =>
            {
                var y = x;
                for (int i = 0; i < 8; i++)
                    y = MatMul(y, x) * (1f / n);
                return Sum(y);
            });
        }
        Tensor q = new(Op.Input, [16, 8, 512, 64]), k = new(Op.Input, [16, 8, 512, 64]), v = new(Op.Input, [16, 8, 512, 64]);
        Time("attention of 16 rows, 8 heads, 512 places", [q, k, v], () => Sum(Attend(q, k, v, causal: true)));
        Assert.Fail(string.Join("\n", lines));
    }
}
