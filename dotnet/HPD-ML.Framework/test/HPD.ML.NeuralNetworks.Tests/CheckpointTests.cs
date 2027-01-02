namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>Runs that are stopped and go on from their checkpoints.</summary>
public sealed class CheckpointTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hpd-checkpoints-").FullName;

    public void Dispose()
    {
        CheckedFile.Writing = null;
        Directory.Delete(_root, recursive: true);
    }

    private Checkpoints Saving(string name, double every = 0) => new(Path.Combine(_root, name)) { EveryMinutes = every };

    private static IReadOnlyDictionary<string, IReadOnlyList<float>> Weights(IModel model) => ((NetworkParameters)model.Parameters).Weights;

    private static void AssertSame(IModel expected, IModel actual)
    {
        Assert.Equal(Weights(expected).Keys, Weights(actual).Keys);
        foreach (var (name, numbers) in Weights(expected))
            Assert.Equal(numbers.Select(BitConverter.SingleToUInt32Bits), Weights(actual)[name].Select(BitConverter.SingleToUInt32Bits));
    }

    private sealed class Killed : Exception;

    /// <summary>Runs it until it writes its checkpoint number 'at', and stops it in the middle of that. False if it ended first.</summary>
    private static bool KillWhileWriting(Action run, int at)
    {
        int written = 0;
        CheckedFile.Writing = (_, file) =>
        {
            if (++written == at)
            {
                file.SetLength(file.Length / 2);
                throw new Killed();
            }
        };
        try
        {
            run();
            return false;
        }
        catch (Killed)
        {
            return true;
        }
        finally
        {
            CheckedFile.Writing = null;
        }
    }

    /// <summary>Runs it until it has written that many checkpoints, and stops it there.</summary>
    private static bool StopAfter(ILearner learner, Action run, int saves)
    {
        int saved = 0;
        using var stop = learner.Progress.Subscribe(new Watcher(e =>
        {
            if (e.Checkpoint is not null && ++saved == saves)
                throw new Killed();
        }));
        try
        {
            run();
            return false;
        }
        catch (Killed)
        {
            return true;
        }
    }

    private sealed class Watcher(Action<ProgressEvent> watch) : IObserver<ProgressEvent>
    {
        public void OnNext(ProgressEvent value) => watch(value);
        public void OnCompleted() { }
        public void OnError(Exception error) { }
    }

    /// <summary>
    /// Every way to stop and go on must end like a run that was never stopped and saved nothing: stopped while writing
    /// each checkpoint, right after each one, and again and again.
    /// </summary>
    private void EveryStop(Func<Checkpoints?, (ILearner Learner, Func<IModel> Fit)> make)
    {
        var expected = make(null).Fit();

        int saves = Saves(make(Saving("all")), expected);
        Assert.InRange(saves, 3, 1000);

        for (int at = 1; at <= saves; at++)
        {
            var killed = make(Saving($"while {at}"));
            Assert.True(KillWhileWriting(() => killed.Fit(), at));
            // Only what was left is done again.
            Assert.Equal(saves - at + 1, Saves(make(Saving($"while {at}")), expected));

            var stopped = make(Saving($"after {at}"));
            Assert.True(StopAfter(stopped.Learner, () => stopped.Fit(), at));
            Assert.Equal(saves - at, Saves(make(Saving($"after {at}")), expected));
        }

        // Each time it gets one checkpoint further, and is stopped while writing the next.
        int times = 0;
        while (KillWhileWriting(() => make(Saving("again")).Fit(), 2))
            Assert.InRange(++times, 1, saves);
        Assert.InRange(times, 2, saves);
        AssertSame(expected, make(Saving("again")).Fit());
    }

    /// <summary>Runs it to the end, and says how many checkpoints it wrote.</summary>
    private static int Saves((ILearner Learner, Func<IModel> Fit) run, IModel expected)
    {
        var saves = 0;
        using var count = run.Learner.Progress.Subscribe(new Watcher(e => saves += e.Checkpoint is null ? 0 : 1));
        AssertSame(expected, run.Fit());
        return saves;
    }

    private static (ILearner, Func<IModel>) With(ILearner learner, IDataHandle train, IDataHandle? validation = null, IModel? from = null)
        => (learner, () => learner.Fit(train, validation, from));

    // ── The ordinary loop ─────────────────────────────

    private static ILearner Flipped(Checkpoints? checkpoints, int epochs = 4, int? rounds = null, int seed = 3)
        => ILearner.NeuralNetwork("Kind", () => new FlippedNet(), 3,
            new() { Epochs = epochs, Seed = seed, BatchSize = 8, EarlyStoppingRounds = rounds, Checkpoints = checkpoints }, features: "Photo");

    private static readonly IDataHandle Photos = Made.Photos(30, 1), MorePhotos = Made.Photos(12, 2);

    [Fact]
    public void WithDropoutFlipsAndRunningAverages()
        => EveryStop(c => With(Flipped(c), Photos));

    [Fact]
    public void WithEarlyStopping_AndTheBestWeights()
    {
        // The training labels say the opposite of the validation labels, so the loss there soon stops improving.
        var (train, check) = (Made.Amounts(24, 1), Opposite(Made.Amounts(8, 1)));
        ILearner Learner(Checkpoints? c, int epochs = 30) => ILearner.NeuralNetwork("Amount", () => new ChurnNet(4),
            options: new() { Epochs = epochs, Seed = 1, BatchSize = 8, EarlyStoppingRounds = 2, Checkpoints = c });
        var learner = Learner(null);
        var events = Fits.Follow(learner);
        var expected = learner.Fit(train, check);
        int epochs = events.Metric("ValidationLoss").Length;
        Assert.InRange(epochs, 3, 10);

        EveryStop(c => With(Learner(c), train, check));

        // It had stopped early, so more epochs change nothing.
        var again = Learner(Saving("all"), epochs: 100);
        var after = Fits.Follow(again);
        AssertSame(expected, again.Fit(train, check));
        Assert.Empty(after);
    }

    private static IDataHandle Opposite(IDataHandle data) => Made.Table(
        ("Features", DataType.Vector(DataType.Float32, 3), Made.Read<float[]>(data, "Features")),
        ("Amount", DataType.Float32, Made.Read<float>(data, "Amount").Select(a => -a).ToArray()));

    [Fact]
    public void WithWords_WhoseBatchesHaveOtherSizes()
        => EveryStop(c => With(
            Fits.Reviews(new() { Epochs = 2, Seed = 1, BatchSize = 8, Checkpoints = c }), Made.Reviews(30, 1), Made.Reviews(10, 2)));

    [Fact]
    public void ACrossFittedNetwork_KeepsItsCheckpointsForTheModelOfAllRows()
    {
        var expected = Flipped(null).Fit(Photos);
        var seen = new ReadsScore();
        var pipeline = Flipped(Saving("folds")) | (ILearner)seen;

        var model = pipeline.Fit(Photos);

        // The folds neither read nor wrote the folder, and so the same run is found there again.
        AssertSame(expected, Flipped(Saving("folds")).Fit(Photos));
        Assert.NotEqual(Scores(model.Apply(Photos)), Scores(seen.Data!));
        pipeline.Fit(Photos);

        static float[] Scores(IDataHandle data) => [.. Made.Read<float[]>(data, "Score").SelectMany(s => s)];
    }

    private sealed class ReadsScore : ILearner
    {
        public bool LearnsFromLabels => false;
        public IDataHandle? Data { get; private set; }
        public IObservable<ProgressEvent> Progress => new ProgressSubject();
        public DataSchema GetOutputSchema(DataSchema inputSchema) => inputSchema;

        public IModel Fit(LearnerInput input, CancellationToken ct = default)
        {
            Data = input.TrainData.ToTable(ct: ct);
            return new Model(new ColumnCopyTransform("Score", "Seen"), new Nothing(), input.TrainData.Schema);
        }
    }

    private sealed record Nothing : ILearnedParameters;

    [Fact]
    public void FromAnEarlierModel()
    {
        var old = Flipped(null, epochs: 1, seed: 9).Fit(Photos);
        EveryStop(c => With(Flipped(c, epochs: 3), Photos, MorePhotos, old));
    }

    [Fact]
    public void AnOptimizerOfItsOwn_AndAStepOfTheNetwork()
    {
        ILearner Learner(Checkpoints? c) => ILearner.NeuralNetwork("Amount", () => new Clipped(),
            options: new() { Epochs = 3, Seed = 1, BatchSize = 8, Optimizer = () => new Momentum(0.05f), Checkpoints = c });
        EveryStop(c => With(Learner(c), Made.Amounts(30, 1)));
    }

    [Fact]
    public void WithMuon_ItsScheduleAndTheAdamForTheOtherWeights()
    {
        ILearner Learner(Checkpoints? c, float momentum = 0.95f) => ILearner.NeuralNetwork("Happy", () => new Unmasked(),
            options: new()
            {
                Epochs = 3, Seed = 1, BatchSize = 8, Checkpoints = c,
                Optimizer = () => new Muon(Rate.Cosine(0.05f, warmupSteps: 3), momentum, decay: 0.1f,
                    others: new Adam(Rate.Linear(0.05f), decay: 0.1f))
            }, features: "Words");
        var train = Made.Reviews(30, 1);
        EveryStop(c => With(Learner(c), train));

        var refused = Assert.ThrowsAny<Exception>(() => Learner(Saving("all"), momentum: 0.9f).Fit(train));
        Assert.Contains("the Optimizer changed", refused.Message);
    }

    [Fact]
    public void StoppedByCancelling_BetweenCheckpoints()
    {
        var expected = Flipped(null).Fit(Photos);
        using var source = new CancellationTokenSource();
        var learner = Flipped(Saving("run", every: 1000));
        using (learner.Progress.Subscribe(new Watcher(e =>
        {
            if (e.Epoch == 2)
                source.Cancel();
        })))
            Assert.ThrowsAny<OperationCanceledException>(() => learner.Fit(Photos, ct: source.Token));
        // Nothing was due yet, so it trains from the start.
        AssertSame(expected, Flipped(Saving("run", every: 1000)).Fit(Photos));
    }

    [Fact]
    public void AFinishedRun_GivesItsModelAgain_AndCanGetMoreEpochs()
    {
        var expected = Flipped(null).Fit(Photos, MorePhotos);
        AssertSame(expected, Flipped(Saving("run", every: 1000)).Fit(Photos, MorePhotos));
        var written = File.GetLastWriteTimeUtc(Path.Combine(_root, "run", "checkpoint"));

        var again = Flipped(Saving("run", every: 1000));
        var events = Fits.Follow(again);
        AssertSame(expected, again.Fit(Photos, MorePhotos));
        Assert.Empty(events);
        Assert.Equal(written, File.GetLastWriteTimeUtc(Path.Combine(_root, "run", "checkpoint")));

        AssertSame(Flipped(null, epochs: 6).Fit(Photos, MorePhotos), Flipped(Saving("run"), epochs: 6).Fit(Photos, MorePhotos));
        Assert.Contains("has trained 6 epochs", Assert.Throws<InvalidOperationException>(
            () => Flipped(Saving("run"), epochs: 5).Fit(Photos, MorePhotos)).Message);
    }

    [Fact]
    public void ACheckpoint_HasTheModelAsItWouldEndThere()
    {
        var learner = Flipped(Saving("run"));
        var events = Fits.Follow(learner);
        var model = learner.Fit(Photos, MorePhotos);
        var checkpoints = events.Where(e => e.Checkpoint is not null).ToList();
        Assert.Equal(4 * 5, checkpoints.Count); // 4 batches and the end of each epoch
        AssertSame(model, checkpoints[^1].Checkpoint!);
        Assert.NotEqual(Weights(model)["output.weights"], Weights(checkpoints[0].Checkpoint!)["output.weights"]);
        checkpoints[0].Checkpoint!.Apply(Photos);
    }

    [Fact]
    public void WithoutASeed_ItGoesOnWithTheOneItStartedWith()
    {
        ILearner Learner() => ILearner.NeuralNetwork("Kind", () => new FlippedNet(), 3,
            new() { Epochs = 3, BatchSize = 8, Checkpoints = Saving("run") }, features: "Photo");
        var first = Learner();
        IModel? at = null;
        Assert.True(StopAfter(first, () =>
        {
            using var keep = first.Progress.Subscribe(new Watcher(e => at = e.Checkpoint ?? at));
            first.Fit(Photos);
        }, 5));
        var model = Learner().Fit(Photos);
        AssertSame(model, Learner().Fit(Photos));
        // And that one was not the same as another run would get.
        Assert.NotEqual(Weights(model)["output.weights"], Weights(Flipped(null, epochs: 3).Fit(Photos))["output.weights"]);
    }

    // ── The recipe, and steps that are not applied ─────────────────────────────

    /// <summary>A falling rate, decay, clipping, updates of 3 batches and two bad rows, stopped at every place.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public void WithAScheduleClippingPartsAndBadSteps(int parts)
    {
        var data = WatchingTests.Spoiled(30, i => i is 2 or 17);
        ILearner Learner(Checkpoints? c) => ILearner.NeuralNetwork("Amount", () => new Burns(),
            options: new()
            {
                Epochs = 3, Seed = 1, BatchSize = 4, BatchParts = parts, ClipTotal = 0.5f, ReportEverySteps = 2,
                Optimizer = () => new Adam(Rate.Cosine(0.05f, warmupSteps: 3), decay: 0.2f), Checkpoints = c
            });
        var uninterrupted = Learner(null);
        var events = Fits.Follow(uninterrupted);
        uninterrupted.Fit(data);
        Assert.NotEmpty(events.Metric("SkippedStep"));
        EveryStop(c => With(Learner(c), data));

        // What is told after going on is what would have been told, the counts and the steps too.
        var first = Learner(Saving("told"));
        Assert.True(StopAfter(first, () => first.Fit(data), 11));
        var second = Learner(Saving("told"));
        var told = Fits.Follow(second);
        second.Fit(data);
        static (long?, string?, double?)[] Told(IEnumerable<ProgressEvent> all)
            => [.. all.Where(e => e.Step is not null && e.MetricName is not (null or "RowsPerSecond")).Select(e => (e.Step, e.MetricName, e.MetricValue))];
        Assert.NotEmpty(Told(told));
        Assert.Equal(Told(events).TakeLast(Told(told).Length), Told(told));
    }

    [Fact]
    public void TheCountOfBadStepsInARow_IsSaved()
    {
        var data = WatchingTests.Spoiled(32, _ => true);
        ILearner Learner() => ILearner.NeuralNetwork("Amount", () => new Burns(),
            options: new() { Epochs = 5, Seed = 1, BatchSize = 8, Checkpoints = Saving("run") });
        var first = Learner();
        // 4 batches and the end of each epoch are saved, so 6 steps have been left out.
        Assert.True(StopAfter(first, () => first.Fit(data), 7));

        var second = Learner();
        var events = Fits.Follow(second);
        Assert.Contains("at step 10, in epoch 3", Assert.Throws<InvalidOperationException>(() => second.Fit(data)).Message);
        Assert.Equal([7, 8, 9, 10], events.Metric("SkippedStep"));
    }

    /// <summary>Updates of 3 batches in your own loop, so gradients added up are carried from one epoch to the next.</summary>
    [Fact]
    public void YourOwnLoop_WithGradientsAddedUpAcrossEpochs()
    {
        ILearner Learner(Checkpoints? c) => ILearner.NeuralNetwork("Amount", () => new TwoParts(),
            options: new() { Seed = 4, Checkpoints = c }, train: (network, data) =>
            {
                var adam = new Adam(Rate.Linear(0.05f, warmupSteps: 2, steps: 9));
                var learn = new Step(x =>
                {
                    adam.Update(Gradients.Of(Losses.Amount(network.Forward(x[0]), x[1])), 1f, apply: x[2], rows: x[1].Shape[0]);
                    return [];
                }, seed: 4);
                foreach (var epoch in data.Epochs(5))
                    foreach (var (batch, i) in epoch.Batches(6).Select((b, i) => (b, epoch.Number * 4 + i)))
                        learn.Run(batch["Features"], batch.Target, i % 3 == 2 ? 1f : 0f);
            });
        EveryStop(c => With(Learner(c), Rows));
    }

    /// <summary>
    /// The head is used by the first batch of each update only, and some checkpoints fall in the middle of one: a run that
    /// goes on from there never meets the head before the update, and changes it all the same.
    /// </summary>
    [Fact]
    public void YourOwnLoop_WithAWeightThatOnlyEarlierBatchesOfAnUpdateUsed()
    {
        ILearner Learner(Checkpoints? c) => ILearner.NeuralNetwork("Amount", () => new TwoParts(),
            options: new() { Seed = 4, Checkpoints = c }, train: (network, data) =>
            {
                var parts = (TwoParts)network;
                var adam = new Adam(0.05f);
                var both = new Step(x =>
                {
                    adam.Update(Gradients.Of(Losses.Amount(network.Forward(x[0]), x[1])), 1f, apply: x[2], rows: x[1].Shape[0]);
                    return [];
                }, seed: 4);
                var body = new Step(x =>
                {
                    adam.Update(Gradients.Of(Tensor.Mean(parts.Body.Forward(x[0]))), 1f, apply: x[1], rows: x[0].Shape[0]);
                    return [];
                }, seed: 4);
                foreach (var epoch in data.Epochs(5))
                    foreach (var (batch, i) in epoch.Batches(6).Select((b, i) => (b, epoch.Number * 4 + i)))
                        if (i % 3 == 0)
                            both.Run(batch["Features"], batch.Target, 0f);
                        else
                            body.Run(batch["Features"], i % 3 == 2 ? 1f : 0f);
            });
        EveryStop(c => With(Learner(c), Rows));
    }

    // ── What does not match ─────────────────────────────

    public static TheoryData<string, string> Changes => new()
    {
        { "a number", "the training rows changed" },
        { "the order", "the training rows changed" },
        { "fewer rows", "the training rows changed" },
        { "the label of a row", "the training rows changed" },
        { "other validation", "the validation rows changed" },
        { "no validation", "the validation rows changed" },
        { "another network", "the network changed from" },
        { "settings", "the settings of the network changed" },
        { "another column", "the features changed from" },
        { "another label", "the label changed from" },
        { "seed", "the seed changed from 1 to 2" },
        { "batch size", "BatchSize changed from 8 to 4" },
        { "rate", "Rate changed from" },
        { "schedule", "Rate changed from 0.01 to 0.01 cosine" },
        { "more epochs, falling rate", "the Optimizer changed from Adam with rate 0.01 cosine, warmup 0, steps 4" },
        { "parts", "BatchParts changed from 1 to 2" },
        { "clip", "ClipTotal changed from none to 1" },
        { "rounds", "EarlyStoppingRounds changed from 10 to 3" },
        { "optimizer", "the Optimizer changed from" },
        { "own loop", "the training loop changed from the ordinary one to your own" },
        { "from", "the model given as 'from:' changed" }
    };

    [Theory]
    [MemberData(nameof(Changes))]
    public void AnotherRun_IsRefused(string change, string message)
    {
        float[][] features = [.. Enumerable.Range(0, 12).Select(i => new[] { i / 12f, -i / 24f, 0.5f })];
        float[] amounts = [.. features.Select(f => f[0] - f[1])];
        IDataHandle Table(float[][] x, float[] y, string name = "Features", string label = "Amount")
            => Made.Table((name, DataType.Vector(DataType.Float32, 3), x), (label, DataType.Float32, y));
        var (train, check) = (Table(features, amounts), Table(features[..4], amounts[..4]));
        var options = new NetworkOptions { Epochs = 2, Seed = 1, BatchSize = 8, Checkpoints = Saving("run") };
        if (change == "more epochs, falling rate")
            options = options with { Rate = Rate.Cosine(0.01f) };
        ILearner.NeuralNetwork("Amount", () => new ChurnNet(4), options: options).Fit(train, check);

        Func<Module> network = () => new ChurnNet(4);
        (string label, string column) = ("Amount", "Features");
        Action<Module, TrainingData>? loop = null;
        IModel? from = null;
        float[][] otherFeatures = [.. features.Select(f => f.ToArray())];
        float[] otherAmounts = [.. amounts];
        switch (change)
        {
            case "a number": otherFeatures[7][2] += 1e-6f; train = Table(otherFeatures, amounts); break;
            case "the order": (otherFeatures[0], otherFeatures[1], otherAmounts[0], otherAmounts[1]) = (features[1], features[0], amounts[1], amounts[0]); train = Table(otherFeatures, otherAmounts); break;
            case "fewer rows": train = Table(features[..11], amounts[..11]); break;
            case "the label of a row": otherAmounts[3] += 1; train = Table(features, otherAmounts); break;
            case "other validation": check = Table(features[..5], amounts[..5]); break;
            case "no validation": check = null; break;
            case "another network": network = () => new PlainNet(); break;
            case "settings": network = () => new ChurnNet(5); break;
            case "another column": (column, train, check) = ("Other", Table(features, amounts, "Other"), Table(features[..4], amounts[..4], "Other")); break;
            case "another label": (label, train, check) = ("Price", Table(features, amounts, label: "Price"), Table(features[..4], amounts[..4], label: "Price")); break;
            case "seed": options = options with { Seed = 2 }; break;
            case "batch size": options = options with { BatchSize = 4 }; break;
            case "rate": options = options with { Rate = 0.02f }; break;
            case "schedule": options = options with { Rate = Rate.Cosine(0.01f) }; break;
            case "more epochs, falling rate": options = options with { Epochs = 3 }; break;
            case "parts": options = options with { BatchParts = 2 }; break;
            case "clip": options = options with { ClipTotal = 1 }; break;
            case "rounds": options = options with { EarlyStoppingRounds = 3 }; break;
            case "optimizer": options = options with { Optimizer = () => new Momentum(0.1f) }; break;
            case "own loop": loop = (_, _) => { }; break;
            case "from": from = ILearner.NeuralNetwork("Amount", () => new ChurnNet(4), options: new() { Epochs = 1 }).Fit(train); break;
        }

        var before = File.ReadAllBytes(Path.Combine(_root, "run", "checkpoint"));
        var error = Assert.Throws<InvalidOperationException>(
            () => ILearner.NeuralNetwork(label, network, options: options, train: loop, features: column).Fit(train, check, from));
        Assert.Contains("from another run", error.Message);
        Assert.Contains(message, error.Message);
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(_root, "run", "checkpoint")));
    }

    [Fact]
    public void TwoFitsAtOnce_CannotShareAFolder()
    {
        var learner = Flipped(Saving("run"));
        InvalidOperationException? refused = null;
        using (learner.Progress.Subscribe(new Watcher(_ => refused ??= Assert.Throws<InvalidOperationException>(() => Flipped(Saving("run")).Fit(Photos)))))
            learner.Fit(Photos);
        Assert.Contains("Another fit is using", refused!.Message);
    }

    // ── Damaged files ─────────────────────────────

    [Theory]
    [InlineData("truncated")]
    [InlineData("changed")]
    [InlineData("empty")]
    [InlineData("gone")]
    public void ADamagedCheckpoint_GivesWayToTheOneBefore(string damage)
    {
        var expected = Flipped(null).Fit(Photos);
        var first = Flipped(Saving("run"));
        Assert.True(StopAfter(first, () => first.Fit(Photos), 7));
        string last = Path.Combine(_root, "run", "checkpoint");
        Damage(last, damage);

        // Stopped again at once: the whole one before must not have been pushed out by the damaged one.
        Assert.True(KillWhileWriting(() => Flipped(Saving("run")).Fit(Photos), 2));
        AssertSame(expected, Flipped(Saving("run")).Fit(Photos));
    }

    [Fact]
    public void WhenBothAreDamaged_ItDoesNotStartOver()
    {
        Flipped(Saving("run")).Fit(Photos);
        Damage(Path.Combine(_root, "run", "checkpoint"), "changed");
        Damage(Path.Combine(_root, "run", "checkpoint.before"), "truncated");
        Assert.Contains("damaged", Assert.Throws<InvalidDataException>(() => Flipped(Saving("run")).Fit(Photos)).Message);
    }

    private static void Damage(string path, string how)
    {
        byte[] bytes = File.ReadAllBytes(path);
        if (how == "changed")
            bytes[^20] ^= 1;
        if (how == "gone")
            File.Delete(path);
        else
            File.WriteAllBytes(path, how == "truncated" ? bytes[..(bytes.Length / 2)] : how == "empty" ? [] : bytes);
    }

    [Fact]
    public void SavingANetwork_LeavesTheOldFileWhenItIsStopped()
    {
        var network = new ChurnNet(4);
        new Step(x => [network.Forward(x[0])]).Run(new Values([1, 2], 1, 2));
        string path = Path.Combine(_root, "network");
        network.Save(path);
        byte[] saved = File.ReadAllBytes(path);
        var other = new ChurnNet(4);
        new Step(x => [other.Forward(x[0])], seed: 5).Run(new Values([1, 2], 1, 2));

        Assert.True(KillWhileWriting(() => other.Save(path), 1));
        Assert.Equal(saved, File.ReadAllBytes(path));
        Assert.Equal([path], Directory.GetFiles(_root));

        other.Save(path);
        Assert.NotEqual(saved, File.ReadAllBytes(path));
        Module.Load<ChurnNet>(path);
    }

    // ── A loop of your own ─────────────────────────────

    /// <summary>Two optimizers for two parts of the network, random numbers from a step without weights, and dropout.</summary>
    private static ILearner OwnLoop(Checkpoints? checkpoints, int epochs = 4, int rounds = 10, Action<int>? each = null)
        => ILearner.NeuralNetwork("Amount", () => new TwoParts(),
            options: new() { Seed = 4, EarlyStoppingRounds = rounds, Checkpoints = checkpoints }, train: (network, data) =>
            {
                var (first, second) = (new Adam(0.02f), new Momentum(0.01f));
                var noise = new Step(_ => [RandomNormal([8, 3])], seed: 11);
                var learn = new Step(x =>
                {
                    var loss = Losses.Amount(network.Forward(x[0] + x[2] * 0.1f), x[1]);
                    first.Update(Gradients.Of(loss, network.Body));
                    return [loss];
                }, seed: 4);
                var head = new Step(x =>
                {
                    var loss = Losses.Amount(network.Forward(x[0]), x[1]);
                    second.Update(Gradients.Of(loss, network.Head));
                    return [loss];
                }, seed: 5);
                var check = new Step(x => [Losses.Amount(network.Forward(x[0]), x[1])], training: false);

                foreach (var epoch in data.Epochs(epochs))
                {
                    double loss = 0;
                    foreach (var batch in epoch.Batches(8))
                        loss = learn.Run(batch["Features"], batch.Target, noise.Run()[0])[0];
                    // The second optimizer is first used late.
                    if (epoch.Number >= 2)
                        foreach (var batch in epoch.Batches(8))
                            head.Run(batch["Features"], batch.Target);
                    double validation = data.Validation(16).Average(b => (double)check.Run(b["Features"], b.Target)[0]);
                    epoch.Report(loss, validation);
                    each?.Invoke(epoch.Number);
                    if (epoch.KeepBest(validation))
                        break;
                }
            });

    private static readonly IDataHandle Rows = Made.Amounts(24, 1), Check = Made.Amounts(8, 2);

    [Fact]
    public void YourOwnLoop_GoesOnAtTheEpoch()
    {
        EveryStop(c => With(OwnLoop(c), Rows, Check));

        var ran = new List<int>();
        Assert.Throws<Killed>(() => OwnLoop(Saving("mid"), each: e => { if (e == 2) throw new Killed(); }).Fit(Rows, Check));
        OwnLoop(Saving("mid"), each: ran.Add).Fit(Rows, Check);
        Assert.Equal([2, 3], ran);

        ran.Clear();
        AssertSame(OwnLoop(null).Fit(Rows, Check), OwnLoop(Saving("mid"), each: ran.Add).Fit(Rows, Check));
        Assert.Empty(ran);
        AssertSame(OwnLoop(null, epochs: 6).Fit(Rows, Check), OwnLoop(Saving("mid"), epochs: 6, each: ran.Add).Fit(Rows, Check));
        Assert.Equal([4, 5], ran);
        Assert.Contains("has trained 6 epochs", Assert.Throws<InvalidOperationException>(
            () => OwnLoop(Saving("mid"), epochs: 3).Fit(Rows, Check)).Message);
    }

    [Fact]
    public void YourOwnLoop_ThatStoppedEarly_StaysStopped()
    {
        var check = Opposite(Rows);
        var ran = new List<int>();
        var expected = OwnLoop(null, epochs: 30, rounds: 2, each: ran.Add).Fit(Rows, check);
        int stopped = ran.Count;
        Assert.InRange(stopped, 3, 10);
        EveryStop(c => With(OwnLoop(c, epochs: 30, rounds: 2), Rows, check));

        ran.Clear();
        AssertSame(expected, OwnLoop(Saving("all"), epochs: 40, rounds: 2, each: ran.Add).Fit(Rows, check));
        Assert.Empty(ran);
    }

    [Fact]
    public void YourOwnLoop_FromAnEarlierModel_KeepsItAsTheBest()
    {
        var old = OwnLoopFrom(null, 1, null).Fit(Check);
        ILearner Learner(Checkpoints? c) => OwnLoopFrom(c, 3, old);
        EveryStop(c => With(Learner(c), Rows, Check, old));
    }

    private static ILearner OwnLoopFrom(Checkpoints? checkpoints, int epochs, IModel? old)
        => ILearner.NeuralNetwork("Amount", () => new Linear(), options: new() { Seed = 1, Checkpoints = checkpoints }, train: (network, data) =>
        {
            var rule = new Adam(0.05f);
            var learn = new Step(x =>
            {
                var loss = Losses.Amount(network.Forward(x[0]), x[1]);
                rule.Update(Gradients.Of(loss));
                return [loss];
            });
            var check = new Step(x => [Losses.Amount(network.Forward(x[0]), x[1])], training: false);
            double Measure() => check.Run(data.Validation(8).Single()["Features"], data.Validation(8).Single().Target)[0];
            foreach (var epoch in data.Epochs(epochs))
            {
                if (old is not null && epoch.Number == 0)
                    epoch.KeepBest(Measure());
                foreach (var batch in epoch.Batches(8))
                    learn.Run(batch["Features"], batch.Target);
                if (data.HasValidation)
                    epoch.KeepBest(Measure());
            }
        });

    [Fact]
    public void YourOwnLoop_WithAnotherRateOfAdam_IsToldSo()
    {
        ILearner Learner(float rate, Checkpoints checkpoints, int epochs) => ILearner.NeuralNetwork(
            "Amount", () => new Linear(), options: new() { Seed = 1, Checkpoints = checkpoints }, train: (network, data) =>
            {
                var rule = new Adam(rate);
                var learn = new Step(x => { rule.Update(Gradients.Of(Losses.Amount(network.Forward(x[0]), x[1]))); return []; });
                foreach (var epoch in data.Epochs(epochs))
                    foreach (var batch in epoch.Batches(8))
                        learn.Run(batch["Features"], batch.Target);
            });

        Learner(0.1f, Saving("run"), 1).Fit(Rows);
        Assert.Contains("and now by Adam with rate 0.2", Assert.Throws<InvalidOperationException>(
            () => Learner(0.2f, Saving("run"), 2).Fit(Rows)).Message);
    }

    public static TheoryData<string, string> Unsavable => new()
    {
        { "without epochs", "only inside" },
        { "after the epochs", "only inside" },
        { "two calls", "only once" },
        { "another network", "only the network it was given" },
        { "a state of its own", "only the network it was given" },
        { "two optimizers", "Two optimizers change 'weights'" },
        { "another thread", "only inside" }
    };

    [Theory]
    [MemberData(nameof(Unsavable))]
    public void WhatACheckpointCannotHold_IsRefused(string what, string message)
    {
        ILearner Learner(Checkpoints? checkpoints) => ILearner.NeuralNetwork(
            "Amount", () => new Linear(), options: new() { Seed = 1, Checkpoints = checkpoints }, train: (network, data) =>
            {
                var (rule, second, other, count) = (new Plain(0.01f), new Plain(0.01f), new Linear(), new State());
                Step Of(Func<Tensor[], Tensor[]> body) => new(body);
                var learn = Of(x => { rule.Update(Gradients.Of(Losses.Amount(network.Forward(x[0]), x[1]))); return []; });
                var twice = Of(x => { second.Update(Gradients.Of(Losses.Amount(network.Forward(x[0]), x[1]))); return []; });
                var foreign = Of(x => { rule.Update(Gradients.Of(Losses.Amount(other.Forward(x[0]), x[1]))); return []; });
                var counting = Of(_ => { count.Set(count.Of() + 1f); return []; });
                Values features = new(new float[6], 2, 3), target = new([1, 2], 2, 1);
                switch (what)
                {
                    case "without epochs": learn.Run(features, target); break;
                    case "after the epochs": foreach (var _ in data.Epochs(1)) { } learn.Run(features, target); break;
                    case "two calls": foreach (var _ in data.Epochs(1)) { } data.Epochs(1); break;
                    case "another network": foreach (var _ in data.Epochs(1)) foreign.Run(features, target); break;
                    case "a state of its own": foreach (var _ in data.Epochs(1)) counting.Run(); break;
                    case "two optimizers": foreach (var _ in data.Epochs(1)) { learn.Run(features, target); twice.Run(features, target); } break;
                    case "another thread":
                        Exception? failed = null;
                        Thread thread;
                        using (ExecutionContext.SuppressFlow())
                            thread = new(() => { try { learn.Run(features, target); } catch (Exception error) { failed = error; } });
                        thread.Start();
                        thread.Join();
                        if (failed is not null)
                            throw failed;
                        break;
                }
            });

        Learner(null).Fit(Rows);
        Assert.Contains(message, Assert.Throws<InvalidOperationException>(() => Learner(Saving("run")).Fit(Rows)).Message);
    }
}

/// <summary>Everything that draws random numbers, and a layer that keeps numbers of its own.</summary>
internal sealed partial class FlippedNet : Module
{
    private readonly RandomFlip flip = new();
    private readonly Conv2D edges = new(4);
    private readonly BatchNorm even = new();
    private readonly Dropout forget = new(0.3f);
    private readonly Dense output = new(3);

    protected override Tensor Compute(Tensor x) => MaxPool(x | flip | edges | even | Relu, 4) | Flatten | forget | output;
}

internal sealed partial class TwoParts : Module
{
    public readonly Dense Body = new(6);
    public readonly Dense Head = new(1);
    private readonly Dropout forget = new(0.2f);

    protected override Tensor Compute(Tensor x) => x | Body | Tanh | forget | Head;
}
