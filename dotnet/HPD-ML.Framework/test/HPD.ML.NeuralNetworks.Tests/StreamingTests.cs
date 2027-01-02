namespace HPD.ML.NeuralNetworks.Tests;

using HPD.ML.Abstractions;
using HPD.ML.Core;

/// <summary>Training on data that is not all shuffled together, or not kept.</summary>
public sealed class StreamingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hpd-streaming-").FullName;

    public void Dispose()
    {
        PassLimits.Current = new();
        Directory.Delete(_root, recursive: true);
    }

    private static Table Rows(int count, int add = 0) => Table.From(
        ("A", ColumnData.From<float>([.. Enumerable.Range(0, count).Select(i => (i + add) % 13 / 13f)])),
        ("Amount", ColumnData.From<float>([.. Enumerable.Range(0, count).Select(i => (float)((i + add) % 13))])));

    private static IDataHandle Lazy(Table table, float below = 1000f)
        => table.Compute("A", new ColumnName<float>("A") * 2f).Where(new ColumnName<float>("Amount") < below);

    private static ILearner Learner(Checkpoints? checkpoints = null, int epochs = 3)
        => ILearner.NeuralNetwork("Amount", () => new Linear(), features: ["A"],
            options: new() { Epochs = epochs, BatchSize = 64, Seed = 1, Checkpoints = checkpoints });

    private static byte[] Answers(IModel model)
        => System.Runtime.InteropServices.MemoryMarshal.AsBytes<float>(
            model.Apply(Rows(20).Compute("A", new ColumnName<float>("A") * 2f)).ToTable().Batches[0]["Score"].Column<float>().Values).ToArray();

    [Theory]
    [InlineData(1_000_000)]
    [InlineData(500)]
    public void KeptOrComputedAgain_StoppedAfterAnyBatchOrNot_GiveTheSameModel(int window)
    {
        var table = Rows(1200);
        PassLimits.Current = new() { ShuffleRows = window };
        var whole = Answers(Learner().Fit(Lazy(table)));

        PassLimits.Current = new() { ShuffleRows = window, CacheBytes = 0 };
        Assert.Equal(whole, Answers(Learner().Fit(Lazy(table))));

        // 19 batches in each of 3 epochs.
        foreach (int stop in new[] { 1, 7, 8, 18, 19, 20, 40, 56 })
        {
            var checkpoints = new Checkpoints(Path.Combine(_root, $"{window}-{stop}")) { EveryMinutes = 0 };
            int saved = 0;
            CheckedFile.Writing = (_, _) =>
            {
                if (saved++ == stop)
                    throw new IOException("stopped");
            };
            try
            {
                Assert.Throws<IOException>(() => Learner(checkpoints).Fit(Lazy(table)));
            }
            finally
            {
                CheckedFile.Writing = null;
            }
            // Stopped while computing again, and going on with the rows kept.
            PassLimits.Current = new() { ShuffleRows = window };
            Assert.Equal(whole, Answers(Learner(checkpoints).Fit(Lazy(table))));
            PassLimits.Current = new() { ShuffleRows = window, CacheBytes = 0 };
        }
    }

    [Fact]
    public void OtherDataOrAnotherPipeline_DoesNotGoOnFromACheckpoint()
    {
        var checkpoints = new Checkpoints(Path.Combine(_root, "run")) { EveryMinutes = 0 };
        Learner(checkpoints, epochs: 1).Fit(Lazy(Rows(100)));

        string Refused(IDataHandle data)
            => Assert.Throws<InvalidOperationException>(() => Learner(checkpoints, epochs: 1).Fit(data)).Message;

        Assert.Contains("the training rows changed", Refused(Lazy(Rows(100, add: 1))));
        // The same rows remain, by another step.
        string other = Refused(Lazy(Rows(100), below: 999f));
        Assert.Contains("the data or its pipeline changed", other);
        Assert.DoesNotContain("the training rows", other);
    }
}
