namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// A step writes the new weights over the old ones, so that a device does not need room for both. What that must not
/// change, and what a run that fails leaves behind. Cases on 4 devices need them, and are passed over with fewer.
/// </summary>
public sealed class DonationTests : IDisposable
{
    private readonly PjrtEngine _engine = new() { HostWindow = 0 };
    private readonly string _folder = Directory.CreateTempSubdirectory("hpd-donate-").FullName;

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    private IEnumerable<int> Counts => new[] { 1, 2, 4 }.Where(n => n <= _engine.Devices);

    public enum Kept { Devices, Split, PiecesInTheComputer, AddedUp, UsedRows }

    private sealed class Training
    {
        public readonly Embedding Words = new(12, 8);
        public readonly Dense First = new(8), Last = new(5);
        public readonly Module Network;
        public readonly Adam Adam;
        public readonly Step Step;
        public readonly TrainingState State;

        public Training(int devices, Kept kept, bool keepOnFailure)
        {
            Network = new Together(Words, First, Last);
            // The devices share the rows of the batch, or each has some columns of a layer.
            int sharing = kept == Kept.Split ? 1 : devices;
            var mesh = Mesh.Over(HPD.ML.NeuralNetworks.Devices.First(devices)).Axes(sharing, devices / sharing, out var all, out var model);
            var placement = devices == 1 && kept != Kept.PiecesInTheComputer ? Placement.OneDevice : Placement.For<Together>(mesh, (p, net) =>
            {
                p.Rows(all);
                if (kept == Kept.PiecesInTheComputer)
                    p.Weights(net).Store(all, Memory.Host);
                if (kept == Kept.Split)
                    p.Split(First, Shard.Outputs, model);
            }).Of(Network);
            Adam = new Adam(0.05f) { OnlyUsedRows = kept == Kept.UsedRows };
            Step = new Step(
                x =>
                {
                    var taken = Reshape(Words.Forward(x[0]), 8, 16);
                    var scores = Last.Forward(Tanh(First.Forward(taken))) * x[2];
                    var loss = Losses.Classes(scores, x[1]);
                    Adam.Update(Gradients.Of(loss), apply: kept == Kept.AddedUp ? x[3] : null, rows: 8);
                    return [loss];
                },
                seed: 3, placement: placement, keepOnFailure: keepOnFailure);
            State = new TrainingState(Network) { Optimizers = [Adam], Steps = [Step] };
        }

        /// <param name="wrong">The class of the last row, which only one device sees.</param>
        /// <param name="factor">Not finite, for a run whose gradients are not applied.</param>
        public float Run(int run, float? wrong = null, float factor = 1)
        {
            float[] ids = [.. Enumerable.Range(run, 16).Select(i => (float)(i * 7 % 12))];
            float[] classes = [.. Enumerable.Range(run, 8).Select(i => (float)(i % 5))];
            classes[^1] = wrong ?? classes[^1];
            return Step.Run(new Values(ids, 8, 2), new Values(classes, 8), factor, run % 2)[0].Data[0];
        }

        public float[] Numbers => [.. Network.Numbers().SelectMany(n => n.Stored.Data!)];
    }

    /// <summary>
    /// A class that is no class is found while the program runs, after the new weights have their place. Gradients that
    /// are not finite are found there too. Both leave every number as it was, also what the optimizer remembers, which the
    /// runs that follow would show.
    /// </summary>
    [Theory]
    [InlineData(Kept.Devices)]
    [InlineData(Kept.Split)]
    [InlineData(Kept.PiecesInTheComputer)]
    [InlineData(Kept.AddedUp)]
    [InlineData(Kept.UsedRows)]
    public void WhatIsRefused_OrNotApplied_LeavesEveryNumber(Kept kept)
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        foreach (int devices in Counts)
        {
            float[] Train(bool keep, bool disturbed)
            {
                var training = new Training(devices, kept, keep);
                // An odd run ends an update where gradients are added up, so none is waiting after it.
                for (int i = 0; i < 4; i++)
                    training.Run(i);
                if (disturbed)
                {
                    var before = training.Numbers;
                    Assert.Throws<ArgumentOutOfRangeException>(() => training.Run(5, wrong: 7));
                    Assert.Equal(before, training.Numbers);
                    training.Run(5, factor: float.NaN);
                    Assert.Equal(1, training.Step.Skipped);
                    Assert.Equal(before, training.Numbers);
                }
                for (int i = 4; i < 10; i++)
                    training.Run(i);
                return training.Numbers;
            }

            var undisturbed = Train(keep: false, disturbed: false);
            Assert.Equal(undisturbed, Train(keep: false, disturbed: true));
            Near.Check(Train(keep: true, disturbed: false), undisturbed, 1e-5f, $"{kept}, {devices} devices");
        }
    }

    [Theory]
    [InlineData(Kept.Devices)]
    [InlineData(Kept.Split)]
    [InlineData(Kept.UsedRows)]
    public void ARunThatFailsOnADevice_LosesWhatItWroteOver_SaysSo_AndLoadingBringsItBack(Kept kept)
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        foreach (int devices in Counts)
        {
            string state = Path.Combine(_folder, $"{kept}-{devices}.state"), network = state + ".network";
            var training = new Training(devices, kept, keepOnFailure: false);
            for (int i = 0; i < 3; i++)
                training.Run(i);
            training.State.Save(state);
            training.Network.Save(network);
            byte[] saved = File.ReadAllBytes(state), savedNetwork = File.ReadAllBytes(network);
            var after = new float[3];
            for (int i = 0; i < 3; i++)
                after[i] = training.Run(3 + i);
            float[] numbers = training.Numbers;
            training.State.Load(state);

            _engine.Before = now =>
            {
                if (now == "run")
                    throw new PjrtException("Says the test.");
            };
            // Also right after loading, when the computer still has the numbers: what a program took counts as lost.
            var failed = Assert.Throws<PjrtException>(() => training.Run(3));
            _engine.Before = null;
            Assert.StartsWith("Says the test.", failed.Message);
            Assert.Contains("are lost", failed.Message);
            Assert.Contains("are lost", Assert.Throws<InvalidOperationException>(() => training.Run(3)).Message);
            Assert.Contains("are lost", Assert.Throws<InvalidOperationException>(() => training.Numbers).Message);
            Assert.Throws<InvalidOperationException>(() => training.State.Save(state));
            Assert.Throws<InvalidOperationException>(() => training.Network.Save(network));
            Assert.Equal(saved, File.ReadAllBytes(state));
            Assert.Equal(savedNetwork, File.ReadAllBytes(network));
            Assert.Equal(2, Directory.GetFiles(_folder, $"{kept}-{devices}.*").Length);

            training.State.Load(state);
            for (int i = 0; i < 3; i++)
                Assert.Equal(after[i], training.Run(3 + i));
            Assert.Equal(numbers, training.Numbers);
        }
    }

    /// <summary>With keepOnFailure, or with weights kept in the computer's memory, there is nothing to lose.</summary>
    [Theory]
    [InlineData(Kept.Devices, true)]
    [InlineData(Kept.PiecesInTheComputer, false)]
    public void WhatIsNotWrittenOver_IsKeptWhenARunFails(Kept kept, bool keep)
    {
        if (PjrtTests.Missing() is not null)
            return;
        using var used = Engine.Use(_engine);
        foreach (int devices in Counts)
        {
            var training = new Training(devices, kept, keep);
            for (int i = 0; i < 3; i++)
                training.Run(i);
            var before = training.Numbers;
            _engine.Before = now =>
            {
                if (now == "run")
                    throw new PjrtException("Says the test.");
            };
            Assert.Equal("Says the test.", Assert.Throws<PjrtException>(() => training.Run(3)).Message);
            _engine.Before = null;
            Assert.Equal(before, training.Numbers);
            training.Run(3);
        }
    }

    /// <summary>A weight that another run is reading is not written over under it: the program gets a copy.</summary>
    [Fact]
    public void AWeightThatAnotherRunReads_IsNotWrittenOver()
    {
        if (PjrtTests.Missing() is not null)
            return;
        Tensor w = new(Op.Weight, [4]);
        var graph = new Graph([], [], [w], [new(0, w + 1f, Donate: true)]);
        var program = _engine.Compile(graph).Prepare(Weights.None);
        var value = (PjrtHeld)_engine.Hold(ElementType.Float32, 4);
        value.Write(StoredWeight.Of([1, 2, 3, 4]));
        var held = program.Hold();
        held[0] = value;

        value.Enter();
        nint read = value.On(0, Memory.Device);
        program.Run([], held, []);
        // What the other run holds is still there to be read.
        var numbers = new float[4];
        PjrtLibrary.Load().Read<float>(read, numbers);
        Assert.Equal([1, 2, 3, 4], numbers);
        value.Leave();
        Assert.Equal([2, 3, 4, 5], value.Read(keep: true).Floats());

        program.Run([], held, []);
        Assert.Equal([3, 4, 5, 6], value.Read(keep: true).Floats());
    }

    /// <summary>While a program writes over a value, whoever else wants to run with it waits.</summary>
    [Fact]
    public async Task ARunThatWantsWhatIsBeingWrittenOver_Waits()
    {
        if (PjrtTests.Missing() is not null)
            return;
        var value = (PjrtHeld)_engine.Hold(ElementType.Float32, 4);
        value.Enter();
        Assert.True(value.Give());
        var other = Task.Run(() =>
        {
            value.Enter();
            value.Leave();
        });
        Assert.False(other.Wait(100));
        value.Leave();
        await other.WaitAsync(TimeSpan.FromSeconds(10));
    }

    /// <summary>The program that a training step runs needs room for one of each weight less.</summary>
    [Fact]
    public void TheNewNumbers_TakeTheMemoryOfTheOld()
    {
        if (PjrtTests.Missing() is not null || !PjrtTests.OnCpu())
            return;
        using var used = Engine.Use(_engine);
        long Aliased(bool keep)
        {
            var dense = new Dense(256);
            var adam = new Adam();
            var step = new Step(x =>
            {
                var loss = Mean(dense.Forward(x[0]));
                adam.Update(Gradients.Of(loss));
                return [loss];
            }, keepOnFailure: keep);
            long aliased = 0;
            _engine.MadeReady = program => aliased += PjrtLibrary.Load().AliasBytes(program);
            step.Run(new Values(new float[256], 1, 256));
            _engine.MadeReady = null;
            return aliased;
        }

        Assert.Equal(0, Aliased(keep: true));
        // The weights, and what Adam remembers of them: two arrays each.
        Assert.InRange(Aliased(keep: false), 3 * (256 * 256 + 256) * sizeof(float), long.MaxValue);
    }
}
