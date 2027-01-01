namespace HPD.ML.NeuralNetworks.Tests;

using System.Runtime.CompilerServices;
using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;

public class LearnerTests
{
    // ── What the label decides ─────────────────────────────

    private static string Outputs(IModel model, IDataHandle data) => string.Join(", ", model.Transform.GetOutputSchema(data.Schema).Fields
        .Skip(data.Schema.Count).Select(c => c.Type.Kind == DataKind.Vector
            ? $"{c.Name} {c.Type.Element}[{c.Type.Size}]" : $"{c.Name} {c.Type}"));

    [Fact]
    public void YesNo_FromTextAndNumbers()
    {
        var learner = Fits.Customers(ILearner.NeuralNetwork("Left", () => new ChurnNet(16), options: new() { Epochs = 40, Seed = 1, Rate = 0.02f }));
        var (train, test) = (Made.Customers(300, 1), Made.Customers(200, 2));
        var model = learner.Fit(train);
        Assert.InRange(Fits.PartRight(model, test, "Left"), 0.85, 1);

        var output = model.Apply(test);
        Assert.Equal(["Score", "Probability", "PredictedLabel"], output.Schema.Fields.TakeLast(3).Select(c => c.Name));
        Assert.Equal(output.Schema.Fields.Select(c => c.Name), learner.GetOutputSchema(train.Schema).Fields.Select(c => c.Name));
        Assert.All(Made.Scores(output).Zip(Made.Read<float>(output, "Probability"), Made.Read<bool>(output, "PredictedLabel")), r =>
        {
            Assert.Equal(1 / (1 + Math.Exp(-r.First)), r.Second, 1e-5);
            Assert.Equal(r.Second > 0.5, r.Third);
        });
    }

    [Fact]
    public void Classes_FromPhotos()
    {
        var test = Made.Photos(150, 2);
        // Training on these few photos swings from step to step until about the 10th epoch: a change in the last bit of the
        // loss moves the part that is right after 8 of them anywhere from a half to all. After 12 it is all.
        var model = Fits.Photos(new() { Epochs = 12, Seed = 1 }).Fit(Made.Photos(300, 1));
        Assert.Equal("Score Float32[3], PredictedLabel UInt32", Outputs(model, test));
        Assert.InRange(Fits.PartRight(model, test, "Kind"), 0.8, 1);
        Assert.All(Made.Scores(model.Apply(test)).Chunk(3), p => Assert.Equal(1, p.Sum(), 1e-4));
    }

    [Fact]
    public void AnAmount_FromAPhotoAndNumbers()
    {
        var test = Made.Houses(100, 2);
        var model = ILearner.NeuralNetwork("Price", () => new NamedNet(), options: new() { Epochs = 12, Seed = 1 }, features: ["Photo", "Facts"])
            .Fit(Made.Houses(300, 1));
        Assert.Equal("Score Float32", Outputs(model, test));

        float[] prices = Made.Read<float>(test, "Price");
        double Error(IEnumerable<float> guesses) => Math.Sqrt(prices.Zip(guesses).Average(p => Math.Pow(p.First - p.Second, 2)));
        Assert.InRange(Error(Made.Scores(model.Apply(test))), 0, 0.5 * Error(prices.Select(_ => prices.Average())));
    }

    [Fact]
    public void YesNo_FromTextsWhoseOrderMatters()
    {
        var model = Fits.Reviews(new() { Epochs = 15, Seed = 1, Rate = 0.01f }).Fit(Made.Reviews(500, 1));
        Assert.InRange(Fits.PartRight(model, Made.Reviews(200, 2), "Happy"), 0.8, 1);
    }

    [Fact]
    public void SeveralAmounts()
    {
        var one = Made.Amounts(100, 1);
        float[][] features = Made.Read<float[]>(one, "Features");
        var data = Made.Table(("Features", DataType.Vector(DataType.Float32, 3), features), ("Both", DataType.Vector(DataType.Float32, 2), features.Select(f => new[] { f[0], -f[1] }).ToArray()));
        var model = ILearner.NeuralNetwork("Both", () => new Amounts(2), options: new() { Epochs = 40, Seed = 1 }).Fit(data);
        Assert.Equal("Score Float32[2]", Outputs(model, data));
        float[] scores = Made.Scores(model.Apply(data));
        Assert.InRange(scores.Zip(features.SelectMany(f => new[] { f[0], -f[1] })).Average(p => Math.Abs(p.First - p.Second)), 0, 0.15);
    }

    [Fact]
    public void ALoopInsideANetwork_LearnsTheRule_NotTheLength()
    {
        // Five rounds are enough to learn 0.8 and 0.5, and then any number of rounds works. The loop starts with a
        // feature and ends with the label, so both must be in the same units: that takes a training loop of your own.
        var model = ILearner.NeuralNetwork("End", () => new Repeater(), options: new() { Seed = 1 }, train: (network, data) =>
        {
            var rule = new Adam(0.02f);
            var learn = new Step(x =>
            {
                var loss = Losses.Amount(network.Forward(x[0]), x[1]);
                rule.Update(Gradients.Of(loss));
                return [loss];
            });
            foreach (var epoch in data.Epochs(40))
                foreach (var batch in epoch.Batches(32))
                    learn.Run(batch["Features"], batch.Target);
        }).Fit(Made.Rounds(200, 1, 5, 1));
        var longer = Made.Rounds(50, 9, 30, 2);
        Assert.All(Made.Scores(model.Apply(longer)).Zip(Made.Read<float>(longer, "End")), p => Assert.Equal(p.Second, p.First, 0.1f));
    }

    [Fact]
    public void AnOwnLossAndStep_AndAnOwnOptimizer()
    {
        var (train, test) = (Made.Customers(300, 1), Made.Customers(200, 2));
        var careful = Fits.Customers(ILearner.NeuralNetwork("Left", () => new CarefulNet(), options: new() { Epochs = 60, Seed = 1, Rate = 0.02f }));
        Assert.InRange(Fits.PartRight(careful.Fit(train), test, "Left"), 0.85, 1);

        var momentum = Fits.Customers(ILearner.NeuralNetwork("Left", () => new ChurnNet(16), options: new() { Epochs = 60, Seed = 1, Optimizer = () => new Momentum(0.05f) }));
        Assert.InRange(Fits.PartRight(momentum.Fit(train), test, "Left"), 0.85, 1);
    }

    // ── The same loop, written by hand ─────────────────────────────

    [Fact]
    public void YourOwnLoop_GivesExactlyWhatTheOrdinaryOneGives()
    {
        var data = Made.Photos(50, 1); // the last batch is smaller, and there is dropout
        var options = new NetworkOptions { Epochs = 2, Seed = 5 };
        var own = ILearner.NeuralNetwork("Kind", () => new PhotoNet(3), 3, options, (network, rows) =>
        {
            var rule = new Adam(0.01f);
            var step = new Step(x =>
            {
                var loss = Losses.Classes(network.Forward(x[0]), x[1]);
                rule.Update(Gradients.Of(loss));
                return [loss];
            }, seed: 5);
            foreach (var epoch in rows.Epochs(2))
                foreach (var batch in epoch.Batches(32))
                    step.Run(batch["Photo"], batch.Target);
        }, features: "Photo").Fit(data);

        Assert.Equal(((NetworkParameters)Fits.Photos(options).Fit(data).Parameters).Weights, ((NetworkParameters)own.Parameters).Weights);
    }

    [Fact]
    public void EveryWayToWriteANetwork_GivesTheSame()
    {
        var data = Made.Amounts(40, 1);
        string Bits<T>(Func<T> network) where T : Module
            => Made.Bits(ILearner.NeuralNetwork("Amount", network, options: new() { Epochs = 2, Seed = 1 }).Fit(data).Apply(data));
        Assert.Equal(Bits(() => new PlainNet()), Bits(() => new CallNet()));
        Assert.Equal(Bits(() => new PlainNet()), Bits(() => new PipeNet()));
        Bits(() => new DeepNet());
    }

    // ── Seeds, and fits that do not learn from each other ─────────────────────────────

    private static string Trained(int? seed, IExecutionEnvironment? environment = null)
    {
        var data = Made.Photos(40, 1);
        return Made.Bits(Fits.Photos(new() { Epochs = 1, Seed = seed }).Fit(new LearnerInput(data, Environment: environment)).Apply(data));
    }

    [Fact]
    public void TheSeed_ComesFromTheOptions_ThenTheEnvironment_AndIsOtherwiseNew()
    {
        var environment = new DefaultExecutionEnvironment(seed: 4);
        Assert.Equal(Trained(4), Trained(4));
        Assert.Equal(Trained(4), Trained(null, environment));
        Assert.Equal(Trained(3), Trained(3, environment));
        Assert.NotEqual(Trained(3), Trained(4));
        Assert.NotEqual(Trained(null), Trained(null));
    }

    [Fact]
    public void Folds_DoNotLearnFromEachOther()
    {
        // As cross-validation does: one learner, fitted again and again.
        var created = new List<ChurnNet>();
        var learner = ILearner.NeuralNetwork("Amount", () =>
        {
            created.Add(new ChurnNet(8));
            return created[^1];
        }, options: new() { Epochs = 3, Seed = 1 });
        IDataHandle first = Made.Amounts(50, 1), second = Made.Amounts(50, 2);

        string before = Made.Bits(learner.Fit(first).Apply(first));
        learner.Fit(second);
        Assert.Equal(before, Made.Bits(learner.Fit(first).Apply(first)));
        Assert.Equal(3, created.Distinct().Count());
    }

    [Fact]
    public void ANetworkThatIsUsedAgain_IsAnError()
    {
        var shared = new ChurnNet(4);
        var learner = ILearner.NeuralNetwork("Amount", () => shared, options: new() { Epochs = 1 });
        learner.Fit(Made.Amounts(5, 1));
        string message = Assert.Throws<InvalidOperationException>(() => learner.Fit(Made.Amounts(5, 1))).Message;
        Assert.Contains("already trained", message);
        Assert.Contains("() => new ChurnNet(", message);
    }

    [Fact]
    public void AModel_DoesNotChange_WhenItsNetworkIsTrainedFurther()
    {
        ChurnNet? network = null;
        var data = Made.Amounts(20, 1);
        var model = ILearner.NeuralNetwork("Amount", () => network = new ChurnNet(4), options: new() { Epochs = 1 }).Fit(data);
        string before = Made.Bits(model.Apply(data));
        new Step(x =>
        {
            new Plain().Update(Gradients.Of(Tensor.Sum(network!.Forward(x[0]))));
            return [];
        }).Run(new Values(new float[] { 1, 2, 3 }, 1, 3));
        Assert.Equal(before, Made.Bits(model.Apply(data)));
    }

    // ── Progress and cancelling ─────────────────────────────

    private sealed class Observer(Action<ProgressEvent> onNext) : IObserver<ProgressEvent>
    {
        public List<string> Ends { get; } = [];
        public void OnNext(ProgressEvent value) => onNext(value);
        public void OnCompleted() => Ends.Add("completed");
        public void OnError(Exception error) => Ends.Add(error.GetType().Name);
    }

    [Fact]
    public void Progress_EndsOnce_WithSuccessOrTheError()
    {
        var learner = Fits.Amounts(new() { Epochs = 2 });
        var observer = new Observer(_ => { });
        learner.Progress.Subscribe(observer);
        learner.Fit(Made.Amounts(5, 1));
        Assert.Throws<InvalidOperationException>(() => learner.Fit(Made.Photos(5, 1)));
        Assert.Equal(["completed", "InvalidOperationException"], observer.Ends);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Cancelling_StopsBeforeTheNextStep(bool background, bool ownLoop)
    {
        using var source = new CancellationTokenSource();
        int batches = 0;
        var data = Made.Amounts(40, 1);
        var learner = ILearner.NeuralNetwork("Amount", () => new ChurnNet(4), options: new() { Epochs = 1000 }, train: !ownLoop ? null : (network, rows) =>
        {
            foreach (var epoch in rows.Epochs(1))
                foreach (var _ in epoch.Batches(1))
                    if (++batches == 3)
                        source.Cancel();
        });
        var observer = new Observer(e =>
        {
            batches++;
            if (e.Epoch == 2)
                source.Cancel();
        });
        learner.Progress.Subscribe(observer);

        if (background)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => learner.FitAsync(data, ct: source.Token));
        else
            Assert.ThrowsAny<OperationCanceledException>(() => learner.Fit(data, ct: source.Token));
        Assert.Equal(3, batches);
        Assert.Equal(["OperationCanceledException"], observer.Ends);
    }

    [Fact]
    public void Cancelling_WorksBeforeTheFirstRow_WhileReading_AndAfterYourOwnLoop()
    {
        var rows = Made.Amounts(100, 1);
        int read = 0, created = 0;
        using var source = new CancellationTokenSource();
        var data = new Counting(rows, () =>
        {
            if (++read == 10)
                source.Cancel();
        });
        ILearner Learner(Action<ChurnNet, TrainingData>? train = null) => ILearner.NeuralNetwork("Amount", () =>
        {
            created++;
            return new ChurnNet(4);
        }, train: train);

        // The tenth is read, and no more.
        Assert.Throws<OperationCanceledException>(() => Learner().Fit(data, ct: source.Token));
        Assert.Equal((10, 1), (read, created));

        Assert.Throws<OperationCanceledException>(() => Learner().Fit(data, ct: source.Token));
        Assert.Equal((10, 1), (read, created));

        using var late = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() => Learner((_, _) => late.Cancel()).Fit(rows, ct: late.Token));
    }

    /// <summary>Gives a table's rows one at a time, and tells of each.</summary>
    private sealed class Counting(Table rows, Action onRow) : StreamNode
    {
        public override DataSchema Schema => rows.Schema;

        public override async IAsyncEnumerable<ColumnBatch> ReadBatchesAsync(
            IReadOnlyList<int> columns, BatchPool pool, [EnumeratorCancellation] CancellationToken ct)
        {
            await Task.CompletedTask;
            for (int row = 0; row < rows.RowCount; row++)
            {
                onRow();
                using var one = rows.Gather([row], pool);
                yield return one.Select([.. columns.Select(c => Schema[c].Name)]);
            }
        }
    }

    [Fact]
    public void AnObserver_MayLeaveInTheMiddleOfAFit()
    {
        var learner = Fits.Amounts(new() { Epochs = 5 });
        int seen = 0;
        IDisposable? subscription = null;
        subscription = learner.Progress.Subscribe(new Observer(_ =>
        {
            if (++seen == 2)
                subscription!.Dispose();
        }));
        learner.Fit(Made.Amounts(10, 1));
        Assert.Equal(2, seen);
    }

    [Fact]
    public async Task FitAsync_GivesTheSameAsFit()
    {
        var data = Made.Amounts(20, 1);
        var learner = Fits.Amounts(new() { Epochs = 2, Seed = 1 });
        Assert.Equal(Made.Bits(learner.Fit(data).Apply(data)), Made.Bits((await learner.FitAsync(new LearnerInput(data))).Apply(data)));
    }

    // ── Small data ─────────────────────────────

    [Theory]
    [InlineData(1)]
    [InlineData(33)] // the last batch has one row
    public void OneRowAlone_CanBeTrainedOn_WithBatchNorm(int rows)
    {
        var data = Made.Photos(rows, 1);
        var model = Fits.Photos(new() { Epochs = 2, Seed = 1 }).Fit(data, validation: data);
        Assert.All(Made.Scores(model.Apply(data)), s => Assert.True(float.IsFinite(s)));
    }
}
