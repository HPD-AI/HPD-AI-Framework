namespace HPD.ML.NeuralNetworks.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Networks with a <see cref="Cache"/> in a fit: training sees what the model sees when it predicts.</summary>
public sealed class CacheFitTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-cache-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private static readonly IDataHandle Train = Made.Amounts(20, 1), Check = Made.Amounts(10, 2);

    // 20 rows in batches of 8, so the last batch is smaller, and so is the last one of the 10 validation rows.
    private static ILearner Learner<T>(
        int epochs = 3, Checkpoints? checkpoints = null, Action<Module, TrainingData>? train = null) where T : Module, new()
        => ILearner.NeuralNetwork(
            "Amount", () => new T(), options: new() { Seed = 1, BatchSize = 8, Epochs = epochs, Checkpoints = checkpoints }, train: train);

    private static uint[] Bits(IModel model)
        => [.. ((NetworkParameters)model.Parameters).Weights.OrderBy(w => w.Key, StringComparer.Ordinal)
            .SelectMany(w => w.Value).Concat(Made.Scores(model.Apply(Train))).Select(BitConverter.SingleToUInt32Bits)];

    [Fact]
    public void TheOrdinaryLoop_WithValidation_AndAShortLastBatch()
    {
        using var builtIn = Engine.Use(new CpuEngine()); // XLA rounds two different networks otherwise: EveryEngineTests
        // A cache that kept anything from batch to batch would make these differ from the same network without one.
        var model = Learner<CountingNet>().Fit(Train, Check);
        Assert.Equal(Bits(Learner<UncountedNet>().Fit(Train, Check)), Bits(model));
        Assert.Equal(Bits(model), Bits(Fits.SaveAndLoad(model)));
    }

    [Fact]
    public void TheOrdinaryLoop_KeepsNothingInACache_OnAnyEngine()
    {
        var expected = Bits(Learner<UncountedNet>().Fit(Train, Check)).Select(BitConverter.UInt32BitsToSingle);
        var actual = Bits(Learner<CountingNet>().Fit(Train, Check)).Select(BitConverter.UInt32BitsToSingle);
        // A cache that kept anything would be off by whole numbers.
        Assert.All(expected.Zip(actual), pair => Assert.Equal(pair.First, pair.Second, 1e-4f));
    }

    [Fact]
    public void YourOwnLoop_AndWhatTrainingSawIsWhatTheModelPredicts()
    {
        var seen = new List<float>();
        void Loop(Module network, TrainingData data)
        {
            var learn = new Step(x =>
            {
                var loss = Losses.Amount(network.Forward(x[0]), x[1]);
                new Adam().Update(Gradients.Of(loss));
                return [];
            });
            var predict = new Step(x => [network.Forward(x[0])], training: false);
            foreach (var epoch in data.Epochs(2))
                foreach (var batch in epoch.Batches(8))
                    learn.Run(batch["Features"], batch.Target);
            foreach (var batch in data.Validation(8))
                for (int again = 0; again < 2; again++)
                    seen.AddRange(predict.Run(batch["Features"])[0].Data);
        }

        var model = Learner<CountingNet>(train: Loop).Fit(Train, Check);
        float[] predicted = Made.Scores(model.Apply(Check));
        // Every batch twice: nothing was carried from the first time to the second.
        float[] twice = [.. predicted.Chunk(8).SelectMany(batch => batch.Concat(batch))];
        Assert.Equal(twice.Length, seen.Count);
        Assert.All(twice.Zip(seen), pair => Assert.Equal(pair.First, pair.Second, 1e-5f));
    }

    [Fact]
    public void AfterACheckpoint_ToTheLastBit()
    {
        var expected = Bits(Learner<CountingNet>(epochs: 4).Fit(Train, Check));
        Checkpoints saving = new(_folder) { EveryMinutes = 0 };
        Learner<CountingNet>(epochs: 2, saving).Fit(Train, Check);
        Assert.Equal(expected, Bits(Learner<CountingNet>(epochs: 4, saving).Fit(Train, Check)));
    }
}

/// <summary>Adds to what it predicts how often its cache has been written to before, which in a fit must be never.</summary>
internal sealed partial class CountingNet : Module
{
    private readonly Dense hidden = new(8), output = new(1);
    private readonly Cache count = new();

    protected override Tensor Compute(Tensor x)
    {
        // As large as the batch.
        var before = count.Of(x.Shape[0], 1);
        count.Set(before + 1f);
        return (x | hidden | Tanh | output) + before;
    }
}

/// <summary>The same without the cache.</summary>
internal sealed partial class UncountedNet : Module
{
    private readonly Dense hidden = new(8), output = new(1);

    protected override Tensor Compute(Tensor x) => x | hidden | Tanh | output;
}
