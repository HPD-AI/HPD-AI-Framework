namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Pjrt;
using Xunit.Abstractions;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>The class loss on several devices, and the memory that XLA takes for it.</summary>
public sealed class ClassLossOnDevicesTests(ITestOutputHelper output)
{
    private readonly PjrtEngine _engine = new(cache: new ProgramCache(null));

    public enum Shared { Rows, Classes, RowsAndClasses }

    private static List<float> Train(Shared? how, int devices, int rows)
    {
        var dense = new Dense(10);
        var placement = Placement.OneDevice;
        if (how is { } shared)
        {
            int sharing = shared switch { Shared.Rows => devices, Shared.Classes => 1, _ => 2 };
            var mesh = Mesh.Over(Devices.First(devices)).Axes(sharing, devices / sharing, out var data, out var model);
            placement = Placement.For<Dense>(mesh, (p, net) =>
            {
                p.Rows(data);
                if (shared != Shared.Rows)
                    p.Split(net, Shard.Outputs, model);
            }).Of(dense);
        }
        var adam = new Adam(0.1f);
        var step = new Step(
            x =>
            {
                // Scores of [rows, 3, 10], and the next word number of each place, or -1 for none.
                var loss = Losses.Classes(dense.Forward(x[0]), x[1]);
                adam.Update(Gradients.Of(loss));
                return [loss];
            },
            seed: 3, placement: placement);
        var x = new Values([.. Enumerable.Range(0, rows * 3 * 4).Select(i => i * 7 % 13 * 0.2f - 1)], rows, 3, 4);
        var classes = new Values([.. Enumerable.Range(0, rows * 3).Select(i => i % 5 == 4 ? -1f : i * 3 % 10)], rows, 3);
        var all = new List<float>();
        for (int i = 0; i < 4; i++)
            all.Add((float)step.Run(x, classes)[0]);
        all.AddRange(new Step(v => [dense.Forward(v[0])], training: false).Run(x)[0].Data);
        return all;
    }

    // 6 rows are shared unevenly by 4 devices: the places that fill up a device count for nothing.
    [Theory]
    [InlineData(Shared.Rows, 2, 6)]
    [InlineData(Shared.Rows, 4, 6)]
    [InlineData(Shared.Classes, 2, 4)]
    [InlineData(Shared.Classes, 4, 5)]
    [InlineData(Shared.RowsAndClasses, 4, 5)]
    public void SplitOverDevices_ItIsTheLossOfOneDevice(Shared how, int devices, int rows)
    {
        if (PjrtTests.Missing() is not null || devices > _engine.Devices)
            return;
        using var used = Engine.Use(_engine);
        Near.Check([.. Train(null, 1, rows)], [.. Train(how, devices, rows)], 1e-4f, $"{how} on {devices} devices");
    }

    [Fact]
    public void ANumberThatIsNoClass_FailsTheRun()
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        var step = new Step(x => [Losses.Classes(x[0], x[1])]);
        Assert.Contains("is not a whole number from 0 to 2",
            Assert.Throws<ArgumentOutOfRangeException>(() => step.Run(new Values(new float[6], 2, 3), new Values([0, 3], 2))).Message);
    }

    /// <summary>
    /// The temporary memory of the compiled step, as XLA says it. With 1s and 0s for the classes, arrays of the size of the
    /// scores are held from the forward to the backward pass. XLA's plugin for the CPU takes half the scores less with class
    /// numbers, with any of 4,096 to 50,257 classes. That is checked on the CPU only: XLA's compiler for NVIDIA GPUs folds
    /// the 1s and 0s into the loss by itself, and on two T4s both steps took the same (8,538,656 and 8,537,888 bytes).
    /// </summary>
    [Fact]
    public void ItsStep_TakesLessMemoryThanOneWith1sAnd0s()
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        const int rows = 512, classes = 4096;
        long scores = (long)rows * classes * sizeof(float);
        var taken = new List<long>();
        _engine.MadeReady = program => taken.Add(_engine.TemporaryBytes(program));
        long Most(Func<Tensor, Tensor, Tensor> loss)
        {
            var dense = new Dense(classes);
            var adam = new Adam(0.01f);
            var step = new Step(x =>
            {
                var lost = loss(dense.Forward(x[0]), x[1]);
                adam.Update(Gradients.Of(lost));
                return [lost];
            });
            taken.Clear();
            step.Run(new Values(new float[rows * 8], rows, 8), new Values([.. Enumerable.Range(0, rows).Select(i => (float)i)], rows));
            return taken.Max();
        }

        long numbers = Most((predicted, right) => Losses.Classes(predicted, right));
        long ones = Most((predicted, right) => Losses.Probabilities(predicted, OneHot(right, classes)));
        output.WriteLine(
            $"Temporary bytes: {numbers:N0} from class numbers, {ones:N0} from 1s and 0s; the scores are {scores:N0}.");
        if (_engine.Platform == "cpu")
            Assert.True(ones - numbers >= scores * 0.45, $"{numbers} and {ones}, for scores of {scores} bytes");
    }
}
