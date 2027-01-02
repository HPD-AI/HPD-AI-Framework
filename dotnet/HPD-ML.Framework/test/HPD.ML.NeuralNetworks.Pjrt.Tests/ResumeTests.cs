namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.Abstractions;
using HPD.ML.Core;
using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// Training that stops and goes on from a file has the bits of training that never stopped, on several devices too, and
/// between the batches of an update, where the gradients that wait are part of what is saved.
/// </summary>
public sealed class ResumeTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-resume-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private string At(string name) => Path.Combine(_folder, name);

    private static int Devices_(int asked) => Math.Min(asked, Engine.Current.Devices);

    /// <summary>The objects of a run, made anew each time a run starts.</summary>
    private sealed class Run
    {
        private readonly Step _train;

        public TrainingState State { get; }

        public Run(int devices, string kept, bool usedRows)
        {
            var words = new Embedding(20, 6);
            var dense = new Dense(10);
            var even = new BatchNorm();
            var drop = new Dropout(0.3f);
            var last = new Dense(3);
            Module[] layers = [words, dense, even, last];
            var network = new Together(layers);
            var optimizer = new Muon(Rate.Cosine(0.02f, warmupSteps: 2, steps: 20), decay: 0.1f, others: new Adam(0.05f))
            {
                OnlyUsedRows = usedRows
            };

            PlacementMap on = Together.Rows(devices);
            if (devices > 1 && kept != "whole")
            {
                int sharing = kept == "split" ? (devices == 4 ? 2 : 1) : devices;
                var mesh = Mesh.Over(Devices.First(devices)).Axes(sharing, devices / sharing, out var data, out var model);
                on = Placement.For<Together>(mesh, (p, _) =>
                {
                    p.Rows(data);
                    if (kept == "split")
                    {
                        p.Split(words, Shard.Outputs, model);
                        p.Split(dense, Shard.Outputs, model);
                        p.Split(last, Shard.Inputs, model);
                    }
                    else
                        foreach (var layer in layers.Where(l => l.Numbers().Any(n => n.Stored is Weight)))
                            p.Weights(layer).Store(data, kept == "host" ? Memory.Host : Memory.Device);
                }).Of(network);
            }

            _train = new Step(
                x =>
                {
                    var hidden = Relu(dense.Forward(Reshape(words.Forward(x[0]), x[0].Shape[0], 18)) + even.Forward(x[2]));
                    var difference = last.Forward(drop.Forward(hidden)) - x[1];
                    var loss = Mean(difference * difference);
                    optimizer.Update(Gradients.Of(loss), clipTotal: 0.5f, apply: x[3], rows: x[0].Shape[0]);
                    return [loss];
                },
                seed: 3, placement: on);
            State = new(network) { Optimizers = [optimizer], Steps = [_train] };
        }

        /// <summary>Trains on the batches from one number to before another, 3 to an update, and gives the losses.</summary>
        public List<uint> Go(int from, int to)
        {
            var losses = new List<uint>();
            for (int batch = from; batch < to; batch++)
            {
                var random = new Random(batch);
                int rows = batch % 4 == 3 ? 6 : 8;
                var ids = new Values([.. Enumerable.Range(0, rows * 3).Select(_ => (float)random.Next(20))], rows, 3);
                var target = new Values(Made.Numbers(random, rows * 3), rows, 3);
                var numbers = new Values(Made.Numbers(random, rows * 10), rows, 10);
                losses.Add(BitConverter.SingleToUInt32Bits(_train.Run(ids, target, numbers, batch % 3 == 2 ? 1f : 0f)[0]));
            }
            return losses;
        }
    }

    [PjrtTheory]
    [InlineData(1, "whole", false)]
    [InlineData(2, "whole", false)]
    [InlineData(4, "whole", false)]
    [InlineData(4, "whole", true)]
    [InlineData(4, "split", false)]
    [InlineData(4, "pieces", true)]
    [InlineData(4, "host", false)]
    public void ALoopOfOnesOwn_GoesOnToTheSameBits(int devices, string kept, bool usedRows)
    {
        using var used = Engine.Use(new PjrtEngine());
        devices = Devices_(devices);
        const int runs = 12;

        var whole = new Run(devices, kept, usedRows);
        var losses = whole.Go(0, runs);
        whole.State.Save(At("whole"));
        var expected = File.ReadAllBytes(At("whole"));

        // One batch of an update waits, two do, and none does.
        foreach (int before in new[] { 4, 5, 6 })
        {
            var first = new Run(devices, kept, usedRows);
            first.Go(0, before);
            first.State.Save(At("stopped"));

            // Into new objects, and into ones whose steps have run.
            foreach (int ran in new[] { 0, 2 })
            {
                var again = new Run(devices, kept, usedRows);
                again.Go(20, 20 + ran);
                again.State.Load(At("stopped"));
                Assert.Equal(losses.Skip(before), again.Go(before, runs));
                again.State.Save(At("again"));
                Assert.Equal(expected, File.ReadAllBytes(At("again")));
            }
        }
    }

    private sealed class Stopped : Exception;

    private sealed class Stopper(Action<ProgressEvent> watch) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value) => watch(value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    [PjrtFact]
    public void AFitWithBatchesInParts_GoesOnToTheSameBits()
    {
        using var used = Engine.Use(new PjrtEngine());
        var rows = Made.Table(
            ("Features", DataType.Vector(DataType.Float32, 4),
                Enumerable.Range(0, 48).Select(i => new float[] { i % 3, i % 5, i % 7, 1 }).ToArray()),
            ("Kind", DataType.Int32, Enumerable.Range(0, 48).Select(i => i % 3).ToArray()));
        var options = new NetworkOptions
        {
            Epochs = 3, Seed = 1, BatchSize = 8, BatchParts = 3, ClipTotal = 1,
            Optimizer = () => new Adam(0.05f, decay: 0.1f)
        };
        ILearner Learner(NetworkOptions with) => ILearner.NeuralNetwork("Kind", () => new Dense(3), classes: 3, options: with);
        static IEnumerable<uint> Bits(IModel model) => ((NetworkParameters)model.Parameters).Weights
            .OrderBy(w => w.Key, StringComparer.Ordinal).SelectMany(w => w.Value).Select(BitConverter.SingleToUInt32Bits);
        var expected = Bits(Learner(options).Fit(rows)).ToArray();

        // Saved after every batch, and stopped at each of those.
        var saving = options with { Checkpoints = new(At("run")) { EveryMinutes = 0 } };
        IModel? resumed = null;
        for (int stops = 0; resumed is null; stops++)
        {
            Assert.True(stops < 40, "It does not get on.");
            var learner = Learner(saving);
            using var watching = learner.Progress.Subscribe(new Stopper(e =>
            {
                if (e.Checkpoint is not null)
                    throw new Stopped();
            }));
            try
            {
                resumed = learner.Fit(rows);
            }
            catch (Stopped)
            {
            }
        }
        Assert.Equal(expected, Bits(resumed));
    }
}
