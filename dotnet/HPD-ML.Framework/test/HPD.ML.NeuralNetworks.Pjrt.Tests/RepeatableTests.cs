namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using System.Text;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// Whether XLA is asked to add up in a fixed order. That setting is for GPUs: on the CPU plugin only what is asked for, and
/// how the programs are filed, can be seen, not other bits or another speed.
/// </summary>
public sealed class RepeatableTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-repeatable-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private int Filed => Directory.GetFiles(_folder, "*.bin").Length;

    [PjrtFact]
    public void OnlyARepeatableProgram_AsksForDeterministicOperations()
    {
        var library = PjrtLibrary.Load();
        string Asked(bool repeatable) => Encoding.Latin1.GetString(library.CompileOptions([0], repeatable));
        Assert.Contains("xla_gpu_deterministic_ops", Asked(true));
        Assert.DoesNotContain("xla_gpu_deterministic_ops", Asked(false));
        Assert.StartsWith(Asked(false), Asked(true));
    }

    // A word table of which only the used rows change, so that there is also a program that writes rows.
    private static Step Learning(bool repeatable)
    {
        var (words, dense) = (new Embedding(12, 8), new Dense(1));
        var adam = new Adam(0.1f) { OnlyUsedRows = true };
        return new Step(
            x =>
            {
                var difference = dense.Forward(Reshape(words.Forward(x[0]), 4, 16)) - 1f;
                var loss = Mean(difference * difference);
                adam.Update(Gradients.Of(loss));
                return [loss];
            },
            seed: 3, repeatable: repeatable);
    }

    private static float Run(Step step) => (float)step.Run(new Values([1, 2, 3, 4, 5, 6, 7, 8], 4, 2))[0];

    [PjrtTheory]
    [InlineData(true)]
    [InlineData(false)]
    public void AStep_FilesItsProgramsApartFromThoseOfTheOtherSetting(bool first)
    {
        using var used = Engine.Use(new PjrtEngine(cache: new ProgramCache(_folder)));
        float loss = Run(Learning(first));
        int programs = Filed;
        Assert.True(programs > 1, $"{programs} programs: the step, and what writes rows");
        Assert.Equal(loss, Run(Learning(first)), 1e-5f);
        Assert.Equal(programs, Filed);
        Assert.Equal(loss, Run(Learning(!first)), 1e-5f);
        Assert.Equal(2 * programs, Filed);
    }

    [PjrtFact]
    public void AGenerator_TakesTheSetting()
    {
        using var used = Engine.Use(new PjrtEngine(cache: new ProgramCache(_folder)));
        var network = new Gpt2(20, 16, 8, 1, 2);
        var options = new GenerationOptions { MaxNewTokens = 3 };
        var words = new Generator(network, options).Run([1, 2, 3]).ToArray();
        int programs = Filed;
        Assert.Equal(words, new Generator(network, options, repeatable: false).Run([1, 2, 3]));
        Assert.Equal(2 * programs, Filed);
    }

    [PjrtFact]
    public void AFit_TakesTheSettingOfItsOptions_AndItsModelPredictsRepeatably()
    {
        using var used = Engine.Use(new PjrtEngine(cache: new ProgramCache(_folder)));
        var rows = Made.Table(
            ("Features", DataType.Vector(DataType.Float32, 4), Enumerable.Range(0, 32).Select(i => new float[] { i % 3, i % 5, i % 7, 1 }).ToArray()),
            ("Kind", DataType.Int32, Enumerable.Range(0, 32).Select(i => i % 3).ToArray()));
        IModel Fit(bool repeatable) => ILearner.NeuralNetwork(
                "Kind", () => new Dense(3), classes: 3, options: new() { Epochs = 1, Seed = 1, Repeatable = repeatable })
            .Fit(rows);
        Fit(true);
        // Two programs: the training step, and what the model predicts with, over the rows of the fit.
        Assert.Equal(2, Filed);
        Fit(true);
        Assert.Equal(2, Filed);
        // Only the training step is made again: a model predicts repeatably.
        Fit(false);
        Assert.Equal(3, Filed);
    }
}
