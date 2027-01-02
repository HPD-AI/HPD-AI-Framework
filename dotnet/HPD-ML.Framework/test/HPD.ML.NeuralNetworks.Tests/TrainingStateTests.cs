namespace HPD.ML.NeuralNetworks.Tests;

using HPD.ML.Core;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>A word table, a state, dropout and two matrices.</summary>
internal sealed partial class WordReader : Module
{
    private readonly Embedding words = new(30, 4);
    private readonly BatchNorm even = new();
    private readonly Dense hidden = new(8), output = new(1);
    private readonly Dropout drop = new(0.3f);

    public Embedding Words => words;
    public BatchNorm Even => even;
    public Dense Hidden_ => hidden;
    public Dense Output_ => output;

    protected override Tensor Compute(Tensor x) => Mean(x | words, 1) | Flatten | even | hidden | Relu | drop | output;
}

/// <summary>A training loop of one's own that stops, and goes on from a file.</summary>
public sealed class TrainingStateTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hpd-state-").FullName;

    public void Dispose()
    {
        CheckedFile.Writing = null;
        Directory.Delete(_root, recursive: true);
    }

    private string At(string name = "state") => Path.Combine(_root, name);

    /// <summary>The objects of a run, made anew each time a run starts.</summary>
    private sealed class Run
    {
        public readonly WordReader Net = new();
        public readonly Optimizer Optimizer;
        public readonly Step Train;
        public readonly TrainingState State;

        public Run(bool accumulate = true, float rate = 0.02f, int seed = 5, Func<Optimizer>? optimizer = null)
        {
            Optimizer = optimizer?.Invoke()
                ?? new Muon(Rate.Cosine(rate, warmupSteps: 3, steps: 40), decay: 0.1f, others: new Adam(0.05f, decay: 0.1f))
                {
                    OnlyUsedRows = true
                };
            Train = new Step(
                x =>
                {
                    var error = Net.Forward(x[0]) - x[1];
                    var loss = Mean(error * error);
                    Optimizer.Update(Gradients.Of(loss), clipTotal: 0.5f, apply: accumulate ? x[2] : null, rows: x[0].Shape[0]);
                    return [loss];
                },
                seed: seed);
            State = new(Net) { Optimizers = [Optimizer], Steps = [Train] };
        }

        /// <summary>Trains on the batches from one number to before another, and gives the losses.</summary>
        public List<float> Go(int from, int to)
        {
            var losses = new List<float>();
            for (int batch = from; batch < to; batch++)
            {
                // Different words in every batch, so that other rows of the table are used.
                var words = new Values([.. Enumerable.Range(0, 12).Select(i => (float)((batch * 7 + i * i) % (batch % 2 == 0 ? 30 : 11)))], [4, 3]);
                var target = new Values([batch % 3, 1, -1, 0.5f], [4, 1]);
                losses.Add(Train.Run(words, target, batch % 3 == 2 ? 1f : 0f)[0]);
            }
            return losses;
        }
    }

    private static uint[] Bits(params Module[] networks)
        => [.. networks.SelectMany(n => n.Numbers()).SelectMany(n => n.Stored.Data ?? []).Select(BitConverter.SingleToUInt32Bits)];

    // Also the table that only some rows of wait in, and the sums of the others.
    [Theory]
    [InlineData(7, true)]  // one batch of an update is waiting
    [InlineData(8, true)]  // two are
    [InlineData(9, true)]  // none is
    [InlineData(7, false)]
    [InlineData(1, true)]
    public void GoingOnFromAFile_IsAsIfTheRunHadNeverStopped(int before, bool accumulate)
    {
        const int after = 10;
        var whole = new Run(accumulate);
        var losses = whole.Go(0, before + after);

        var first = new Run(accumulate);
        first.Go(0, before);
        first.State.Save(At(), new Dictionary<string, long> { ["batch"] = before, ["other"] = long.MinValue });

        var again = new Run(accumulate);
        Assert.True(again.State.TryLoad(At(), out var progress));
        Assert.Equal(before, progress["batch"]);
        Assert.Equal(long.MinValue, progress["other"]);
        var rest = again.Go(before, before + after);

        Assert.Equal(losses.Skip(before), rest);
        Assert.Equal(Bits(whole.Net), Bits(again.Net));

        // What the optimizer remembers is the same too.
        whole.State.Save(At("whole"));
        again.State.Save(At("again"));
        Assert.Equal(File.ReadAllBytes(At("whole")), File.ReadAllBytes(At("again")));
    }

    [Theory]
    [InlineData(2)]  // fewer than were saved: nothing added up yet
    [InlineData(7)]
    [InlineData(23)] // more: memory and counts that the file does not have
    public void ObjectsWhoseStepsHaveRun_GoOnFromTheFileToo(int ran)
    {
        const int before = 7, after = 9;
        var whole = new Run();
        var losses = whole.Go(0, before + after);

        var first = new Run();
        first.Go(0, before);
        first.State.Save(At());

        var used = new Run();
        used.Go(100, 100 + ran);
        used.State.Load(At());
        var rest = used.Go(before, before + after);

        Assert.Equal(losses.Skip(before), rest);
        Assert.Equal(Bits(whole.Net), Bits(used.Net));
    }

    [Fact]
    public void WhatTheFileDoesNotHave_BecomesZeroInMemory()
    {
        // Saved before the table of the output was ever changed: by a step that only trains the hidden layer.
        static (WordReader, Adam, Step, Step) Make()
        {
            var net = new WordReader();
            var adam = new Adam(0.05f);
            Step Of(Module part) => new(x =>
            {
                var error = net.Forward(x[0]) - x[1];
                adam.Update(Gradients.Of(Mean(error * error), part));
                return [];
            });
            return (net, adam, Of(net.Hidden_), Of(net));
        }
        Values[] batch = [new([1, 2, 3, 4, 5, 6], [2, 3]), new([1, -1], [2, 1])];

        var (net, adam, some, all) = Make();
        some.Run(batch);
        var state = new TrainingState(net) { Optimizers = [adam], Steps = [("some", some), ("all", all)] };
        state.Save(At());
        all.Run(batch);
        var expected = Bits(net);

        var (other, otherAdam, otherSome, otherAll) = Make();
        otherAll.Run(batch);
        otherAll.Run(batch);
        new TrainingState(other) { Optimizers = [otherAdam], Steps = [("some", otherSome), ("all", otherAll)] }.Load(At());
        otherAll.Run(batch);
        Assert.Equal(expected, Bits(other));
    }

    [Fact]
    public void TwoNetworksAndTwoOptimizersOfOneKind_AreToldApartByName()
    {
        static (WordReader A, WordReader B, Adam First, Adam Second, Step Step, TrainingState State) Make()
        {
            var (a, b) = (new WordReader(), new WordReader());
            var (first, second) = (new Adam(0.05f), new Adam(0.05f));
            var step = new Step(x =>
            {
                var one = a.Forward(x[0]) - x[1];
                var two = b.Forward(x[0]) + x[1];
                first.Update(Gradients.Of(Mean(one * one), a));
                second.Update(Gradients.Of(Mean(two * two), b));
                return [];
            });
            return (a, b, first, second, step, new TrainingState(("a", a), ("b", b))
            {
                Optimizers = [("a", first), ("b", second)],
                Steps = [step]
            });
        }
        Values[] batch = [new([1, 2, 3, 4, 5, 6], [2, 3]), new([1, -1], [2, 1])];

        var whole = Make();
        for (int i = 0; i < 6; i++)
            whole.Step.Run(batch);
        // Of one class in one step, and still not with the same numbers.
        Assert.NotEqual(Bits(whole.A), Bits(whole.B));

        var first = Make();
        for (int i = 0; i < 3; i++)
            first.Step.Run(batch);
        first.State.Save(At());

        var again = Make();
        again.State.Load(At());
        for (int i = 0; i < 3; i++)
            again.Step.Run(batch);
        Assert.Equal(Bits(whole.A, whole.B), Bits(again.A, again.B));
    }

    [Fact]
    public void AnOptimizerWithRules_IsSavedAsItIsBound()
    {
        static Optimizer Rules() => Optimizer.For<WordReader>(new Muon(0.02f), (use, net) =>
        {
            use.With(new Adam(0.1f), net.Words, net.Output_);
            use.Frozen(net.Even);
        });
        var shared = Rules();
        (WordReader, Step, TrainingState) Bound()
        {
            var net = new WordReader();
            var optimizer = shared.Of(net);
            var step = new Step(x =>
            {
                var error = net.Forward(x[0]) - x[1];
                optimizer.Update(Gradients.Of(Mean(error * error)), apply: x[2], rows: 2);
                return [];
            });
            return (net, step, new(net) { Optimizers = [optimizer], Steps = [step] });
        }
        Values[] Batch(int i) => [new([1, 2, 3, i, 5, 6], [2, 3]), new([1, -1], [2, 1]), i % 2];

        var (whole, wholeStep, _) = Bound();
        for (int i = 0; i < 8; i++)
            wholeStep.Run(Batch(i));
        var (first, firstStep, firstState) = Bound();
        for (int i = 0; i < 3; i++)
            firstStep.Run(Batch(i));
        firstState.Save(At());
        var (again, againStep, againState) = Bound();
        againState.Load(At());
        for (int i = 3; i < 8; i++)
            againStep.Run(Batch(i));
        Assert.Equal(Bits(whole), Bits(again));

        // Other rules are another optimizer, and the file says which weight differs.
        var other = new WordReader();
        var changed = Optimizer.For<WordReader>(new Muon(0.02f), (use, net) => use.With(new Adam(0.1f), net.Words)).Of(other);
        var error = Assert.Throws<InvalidDataException>(() =>
            new TrainingState(other) { Optimizers = [changed], Steps = [new Step(x => [])] }.Load(At()));
        Assert.Contains("'output.weights' had Adam with rate 0.1", error.Message);
        Assert.Contains("'even.scale' had frozen", error.Message);
        Assert.All(other.Numbers(), n => Assert.Null(n.Stored.Data));
    }

    [Fact]
    public void AFileThatDoesNotFit_ChangesNothing_AndEverythingWrongIsListed()
    {
        var saved = new Run();
        saved.Go(0, 5);
        saved.State.Save(At());

        // Another rate, another seed, and one optimizer more.
        var other = new Run(rate: 0.03f, seed: 6);
        other.Go(0, 2);
        var before = Bits(other.Net);
        var error = Assert.Throws<ArgumentException>(
            () => new TrainingState(other.Net) { Optimizers = [other.Optimizer, ("more", new Adam())] });
        Assert.Contains("name", error.Message);

        var problems = Assert.Throws<InvalidDataException>(() => other.State.Load(At())).Message;
        Assert.Contains("had the seed 5, and has 6", problems);
        Assert.Contains("was changed by Muon with rate 0.02 cosine", problems);
        Assert.Equal(before, Bits(other.Net));

        var more = new TrainingState(other.Net)
        {
            Optimizers = [("first", other.Optimizer), ("more", new Adam())],
            Steps = [("train", other.Train)]
        };
        problems = Assert.Throws<InvalidDataException>(() => more.Load(At())).Message;
        Assert.Contains("missing in the file: the optimizer 'more'", problems);
        Assert.Contains("missing in the file: the step 'train'", problems);
        Assert.Contains("unexpected in the file: the optimizer without a name", problems);
        Assert.Contains("unexpected in the file: the step without a name", problems);

        var named = new TrainingState(("model", other.Net)) { Optimizers = [other.Optimizer], Steps = [other.Train] };
        problems = Assert.Throws<InvalidDataException>(() => named.Load(At())).Message;
        Assert.Contains("missing in the file: the weight or state 'model/hidden.weights'", problems);
        Assert.Contains("unexpected in the file: the weight or state 'hidden.weights'", problems);
        Assert.Contains("unexpected in the file: the weight or state 'even.mean'", problems);
        Assert.Equal(before, Bits(other.Net));
    }

    [Fact]
    public void WrongShapes_AndOtherSettings_AreRefused()
    {
        var net = new Amounts(1);
        var step = new Step(x => [net.Forward(x[0])]);
        step.Run(new Values([1, 2, 3], [1, 3]));
        new TrainingState(net).Save(At());

        var wider = new Amounts(1);
        new Step(x => [wider.Forward(x[0])]).Run(new Values([1, 2], [1, 2]));
        var before = Bits(wider);
        var error = Assert.Throws<InvalidDataException>(() => new TrainingState(wider).Load(At()));
        Assert.Contains("'hidden.weights' was [3, 8], and is [2, 8]", error.Message);
        Assert.Equal(before, Bits(wider));

        error = Assert.Throws<InvalidDataException>(() => new TrainingState(new Amounts(2)).Load(At()));
        Assert.Contains("settings", error.Message);
        error = Assert.Throws<InvalidDataException>(() => new TrainingState(new WordReader()).Load(At()));
        Assert.Contains("was a HPD.ML.NeuralNetworks.Tests.Amounts", error.Message);
    }

    [Fact]
    public void Loading_DoesNotFirstGiveTheWeightsStartingNumbers()
    {
        var net = new Amounts(1);
        new Step(x => [net.Forward(x[0])]).Run(new Values([1, 2, 3], [1, 3]));
        new TrainingState(net).Save(At());

        var again = new Amounts(1);
        foreach (var (_, stored) in again.Numbers())
            stored.Start = Start.From(_ => throw new InvalidOperationException("asked for starting numbers"));
        new TrainingState(again).Load(At());
        new Step(x => [again.Forward(x[0])]).Run(new Values([1, 2, 3], [1, 3]));
        Assert.Equal(Bits(net), Bits(again));
    }

    [Fact]
    public void AMissingFile_IsFalseForTryLoad_AndAnErrorForLoad()
    {
        var run = new Run();
        Assert.False(run.State.TryLoad(At(), out var progress));
        Assert.Null(progress);
        Assert.Throws<FileNotFoundException>(() => run.State.Load(At()));
    }

    [Fact]
    public void ADamagedFile_OrOneOfAnotherKind_IsRefused()
    {
        var run = new Run();
        run.Go(0, 3);
        run.State.Save(At());
        var bytes = File.ReadAllBytes(At());
        bytes[^3] ^= 1;
        File.WriteAllBytes(At(), bytes);
        Assert.Contains("damaged", Assert.Throws<InvalidDataException>(() => run.State.TryLoad(At(), out _)).Message);

        run.Net.Save(At("network"));
        Assert.Contains("TrainingState.Save", Assert.Throws<InvalidDataException>(() => run.State.Load(At("network"))).Message);
    }

    [Fact]
    public void ASaveThatIsStopped_LeavesTheOldFile()
    {
        var run = new Run();
        run.Go(0, 3);
        run.State.Save(At());
        var old = File.ReadAllBytes(At());
        run.Go(3, 4);
        CheckedFile.Writing = (_, _) => throw new IOException("stopped");
        Assert.Throws<IOException>(() => run.State.Save(At()));
        Assert.Equal(old, File.ReadAllBytes(At()));
        Assert.Single(Directory.GetFiles(_root));
    }

    [Fact]
    public void WhatWouldBeLost_StopsTheSave()
    {
        var run = new Run();
        run.Go(0, 3);
        var error = Assert.Throws<InvalidOperationException>(() => new TrainingState(run.Net) { Steps = [run.Train] }.Save(At()));
        Assert.Contains("uses an optimizer that is not listed", error.Message);

        // A weight outside every network, and a state of a network that is not listed.
        var loose = new Weight();
        var running = new State();
        var adam = new Adam();
        var net = new Amounts(1);
        var step = new Step(x =>
        {
            var y = net.Forward(x[0]) + Sum(loose.Of(3));
            running.Set(Sum(x[0]));
            adam.Update(Gradients.Of(Mean(y * y)));
            return [];
        });
        step.Run(new Values([1, 2, 3], [1, 3]));
        error = Assert.Throws<InvalidOperationException>(() =>
            new TrainingState(net) { Optimizers = [adam], Steps = [step] }.Save(At()));
        Assert.Contains("changes a weight", error.Message);
        Assert.Contains("changes a state", error.Message);
        Assert.Contains("remembers a weight", error.Message);

        var second = new Amounts(1);
        error = Assert.Throws<InvalidOperationException>(() =>
            new TrainingState(second) { Optimizers = [run.Optimizer] }.Save(At()));
        Assert.Contains("remembers a weight", error.Message);
        Assert.False(File.Exists(At()));
    }

    [Fact]
    public void ARunningStep_CannotBeSaved_AndAShrunkNetworkHasNothingToSave()
    {
        var net = new Amounts(1);
        TrainingState? state = null;
        var step = new Step(x =>
        {
            state!.Save(At());
            return [net.Forward(x[0])];
        });
        state = new(net) { Steps = [step] };
        Assert.Throws<InvalidOperationException>(() => step.Run(new Values([1, 2, 3], [1, 3])));

        new Step(x => [net.Forward(x[0])]).Run(new Values([1, 2, 3], [1, 3]));
        net.Shrink(WeightFormat.Int8);
        Assert.Contains("only predicts", Assert.Throws<InvalidOperationException>(() => new TrainingState(net).Save(At())).Message);
    }

    [Fact]
    public void CachesAreNotSaved_AndLoadingEmptiesThem()
    {
        var net = new Amounts(1);
        var read = new Cache { PerRow = false };
        var step = new Step(x =>
        {
            var count = read.Of(1) + 1f;
            read.Set(count);
            return [count, net.Forward(x[0])];
        });
        var state = new TrainingState(net) { Steps = [step] };
        var row = new Values([1, 2, 3], [1, 3]);
        step.Run(row);
        state.Save(At());
        Assert.Equal(2, step.Run(row)[0].Data[0]);
        state.Load(At());
        Assert.Equal(1, step.Run(row)[0].Data[0]);
    }

    [Fact]
    public void WhatCannotBeListed()
    {
        var net = new Amounts(1);
        var adam = new Adam();
        Assert.Throws<ArgumentException>(() => new TrainingState(net) { Optimizers = [("a", adam), ("b", adam)] });
        Assert.Throws<ArgumentException>(() => new TrainingState(net) { Optimizers = [("a", adam), ("a", new Adam())] });
        Assert.Throws<ArgumentException>(() => new TrainingState(("a", net), ("b", net)));
        Assert.Throws<ArgumentException>(() => new TrainingState(("a/b", net)));
        Assert.Throws<ArgumentException>(() => new TrainingState());
        var unbound = Optimizer.For<Amounts>(new Adam(), (_, _) => { });
        Assert.Contains("Of(network)", Assert.Throws<InvalidOperationException>(() => new TrainingState(net) { Optimizers = [unbound] }).Message);
    }

    [Fact]
    public void WhatAStepSkipped_AndCounted_IsSaved()
    {
        static (Amounts, Adam, Step) Make()
        {
            var net = new Amounts(1);
            var adam = new Adam();
            return (net, adam, new(x =>
            {
                var y = net.Forward(x[0]);
                adam.Update(Gradients.Of(Mean(y * y)));
                return [];
            }));
        }
        var (net, adam, step) = Make();
        var bad = new Values([float.NaN, 2, 3], [1, 3]);
        step.Run(bad);
        for (int i = 0; i < 8; i++)
            step.Run(bad);
        new TrainingState(net) { Optimizers = [adam], Steps = [step] }.Save(At());

        var (other, otherAdam, otherStep) = Make();
        new TrainingState(other) { Optimizers = [otherAdam], Steps = [otherStep] }.Load(At());
        Assert.Equal(9, otherStep.Skipped);
        // The tenth in a row stops training, as it would have without the file.
        Assert.Throws<InvalidOperationException>(() => otherStep.Run(bad));
    }
}
