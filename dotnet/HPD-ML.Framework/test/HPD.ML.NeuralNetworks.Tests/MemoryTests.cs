namespace HPD.ML.NeuralNetworks.Tests;

using CustomerNet;
using HPD.ML.Abstractions;
using HPD.ML.Core;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>A step uses the same memory every time, and nobody notices.</summary>
public class MemoryTests
{
    /// <summary>What a run leaves behind may depend on what it gives, but not on the size of the network or the batch.</summary>
    [Fact]
    public void ARepeatedStep_MakesNoNewArrays()
    {
        Assert.InRange(PerRun(rows: 32, hidden: 16), 0, 1000);
        Assert.InRange(PerRun(rows: 256, hidden: 256), 0, 1000);

        static long PerRun(int rows, int hidden)
        {
            Dense first = new(hidden), last = new(1);
            var norm = new BatchNorm();
            var dropout = new Dropout(0.1f);
            var adam = new Adam();
            var step = new Step(x =>
            {
                var rounds = While([norm.Forward(first.Forward(x[0]))], s => 100f - Sum(s[0] * s[0]), s => [Tanh(s[0]) + 0.1f], max: 3);
                var loss = Losses.Amount(last.Forward(dropout.Forward(Relu(rounds[0]))), x[1]);
                adam.Update(Gradients.Of(loss).Clip(1));
                return [loss];
            });
            Values x = new(Numbers(rows * 10), rows, 10), y = new(Numbers(rows), rows, 1);
            for (int i = 0; i < 50; i++)
                step.Run(x, y);

            // The least of a few, because the shared pool may let go of an array now and then.
            return Enumerable.Range(0, 5).Min(_ =>
            {
                long before = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 20; i++)
                    step.Run(x, y);
                return (GC.GetAllocatedBytesForCurrentThread() - before) / 20;
            });
        }
    }

    /// <summary>Shows whether a place is written over while something still needs what is in it.</summary>
    [Fact]
    public void AWholeComputation_GivesTheSameAsOneOperationAtATime()
    {
        using var builtIn = Engine.Use(new CpuEngine()); // XLA fuses operations, which rounds otherwise: EveryEngineTests
        for (int seed = 0; seed < 300; seed++)
        {
            var random = new Random(seed);
            Tensor[] inputs = [new(Op.Input, [4, 4]), new(Op.Input, [4, 4]), new(Op.Weight, [4, 4])];
            var all = new List<Tensor>(inputs);
            for (int i = 0; i < 25; i++)
                all.Add(Next(random, Any));
            Tensor Any() => all[Math.Max(0, all.Count - 1 - random.Next(random.Next(1, all.Count + 1)))];

            // The outputs may be anything: inputs, the same twice, or something that others need too.
            Tensor[] outputs = [all[^1], .. Enumerable.Range(0, 4).Select(_ => all[random.Next(all.Count)]), Reshape(all[^2], 16), all[^1]];
            float[][] numbers = [.. inputs.Select((_, i) => Numbers(16, seed * 3 + i))];
            float[][] before = [.. numbers.Select(n => n.ToArray())];

            var known = inputs.Zip(numbers).ToDictionary(p => p.First, p => p.Second);
            foreach (var tensor in new Graph(inputs, outputs).Steps.Where(t => !known.ContainsKey(t)))
                known[tensor] = Engine.Current.Prepared(new([.. tensor.Inputs.Distinct()], [tensor])).Run([.. tensor.Inputs.Distinct().Select(x => known[x])])[0];

            var program = Engine.Current.Prepared(new(inputs, outputs));
            for (int run = 0; run < 2; run++)
                Assert.Equal(outputs.Select(o => known[o]), program.Run(numbers));
            Assert.Equal(before, numbers);
        }

        static Tensor Next(Random random, Func<Tensor> any) => random.Next(12) switch
        {
            0 => any() + any(),
            1 => any() * any(),
            2 => any() - any() * 0.5f,
            3 => Tanh(any()),
            4 => Where(any(), any(), any()),
            5 => Reshape(Reshape(any(), 2, 8) * 0.9f, 4, 4),
            6 => Transpose(any()),
            7 => Tanh(MatMul(any(), any())),
            8 => Expand(Mean(any(), 0), [4, 4]),
            9 => Concat(0, any()[..2], any()[2..]),
            10 => Reshape(any(), 4, 4),
            _ => Rounds(any(), any())
        };

        // Swaps two lists, so that every round needs both.
        static Tensor Rounds(Tensor a, Tensor b)
        {
            Tensor[] end;
            using (var recording = new Recording(training: true))
                end = While([a, b], s => 3f - Max(s[0]), s => [s[1] + 1f, Tanh(s[0]) + a], max: 5);
            return end[0] * 0.1f + end[1];
        }
    }

    [Fact]
    public void Places_NeverOverlap()
    {
        for (int seed = 0; seed < 200; seed++)
        {
            var random = new Random(seed);
            var plan = new MemoryPlan();
            var used = new List<(long Start, long Length)>();
            long most = 0;
            for (int i = 0; i < 200; i++)
            {
                if (used.Count > 0 && random.Next(2) == 0)
                {
                    int which = random.Next(used.Count);
                    plan.Free(used[which].Start, used[which].Length);
                    used.RemoveAt(which);
                    continue;
                }
                long length = random.Next(1, 50), start = plan.Take(length);
                Assert.All(used, u => Assert.True(start + length <= u.Start || u.Start + u.Length <= start));
                used.Add((start, length));
                most = Math.Max(most, used.Sum(u => u.Length));
                Assert.InRange(start + length, 0, plan.Size);
            }
            Assert.InRange(plan.Size, most, most * 2);

            // When everything is free, it is one place again.
            foreach (var (start, length) in used)
                plan.Free(start, length);
            Assert.Equal(0, plan.Take(plan.Size));
        }
    }

    [Fact]
    public void TooMuchForOneBlock_IsAClearError()
    {
        var plan = new MemoryPlan();
        plan.Take(int.MaxValue);
        plan.Take(int.MaxValue);
        Assert.Contains("Make a layer or the batch smaller", Assert.Throws<ArgumentException>(() => plan.Size).Message);
    }

    /// <summary>Training writes over old weights, but not over those that a model or a best epoch still has.</summary>
    [Fact]
    public void KeptNumbers_AreNotWrittenOver()
    {
        var weight = new Weight(Start.Ones);
        var step = new Step(x =>
        {
            new Plain(1).Update(Gradients.Of(Sum(weight.Of(2) * x[0])));
            return [];
        });
        step.Run(1f);
        float[] first = weight.Keep()!;
        step.Run(1f);
        step.Run(1f);
        float[] second = weight.Keep()!;
        step.Run(1f);
        step.Run(1f);
        Assert.Equal([0, 0], first);
        Assert.Equal([-2, -2], second);
        Assert.Equal([-4, -4], weight.Data!);

        weight.Restore(first);
        for (int i = 0; i < 3; i++)
            step.Run(1f);
        Assert.Equal([0, 0], first);
        Assert.Equal([-3, -3], weight.Data!);
    }

    [Fact]
    public void AModel_StaysTheSame_WhenItsNetworkIsTrainedOn()
    {
        ChurnNet? network = null;
        Step? step = null;
        Batch? batch = null;
        var learner = ILearner.NeuralNetwork("Amount", () => network = new ChurnNet(8), train: (net, table) =>
        {
            var adam = new Adam();
            step = new Step(x =>
            {
                adam.Update(Gradients.Of(Losses.Amount(net.Forward(x[0]), x[1])));
                return [];
            });
            foreach (var epoch in table.Epochs(1))
                foreach (var part in epoch.Batches(10))
                    step.Run((batch = part)["Features"], part.Target);
        });
        var data = Made.Amounts(30, 1);
        var model = learner.Fit(data);
        string before = Made.Bits(model.Apply(data));
        for (int i = 0; i < 5; i++)
            step!.Run(batch!["Features"], batch.Target);
        Assert.Equal(before, Made.Bits(model.Apply(data)));
    }

    /// <summary>The ordinary loop fills one batch again and again. Someone else's loop may collect them.</summary>
    [Fact]
    public void BatchesOfYourOwnLoop_CanBeCollected()
        => ILearner.NeuralNetwork("Amount", () => new ChurnNet(8), train: (net, table) =>
        {
            var batches = table.Epochs(1).SelectMany(epoch => epoch.Batches(10).ToArray()).ToArray();
            Assert.Equal(3, batches.Select(b => b.Target.Data).Distinct().Count());
            Assert.Equal(3, batches.Select(b => b["Features"].Data).Distinct().Count());
            Assert.Equal(30, batches.SelectMany(b => b.Target.Data).Distinct().Count());
            new Step(x => [net.Forward(x[0])]).Run(batches[0]["Features"]);
        }).Fit(Made.Amounts(30, 1));

    /// <summary>Texts of other lengths need other shapes, but each shape only once.</summary>
    [Fact]
    public void TheOrdinaryLoop_FillsOneBatchOfEachShape()
        => ILearner.NeuralNetwork("Happy", () => new ReviewNet(12, 16), features: "Words", train: (net, table) =>
        {
            var arrays = new HashSet<float[]>();
            var shapes = new HashSet<(int, int)>();
            foreach (var epoch in table.Epochs(3))
                foreach (var batch in epoch.Batches(3, reuse: true))
                {
                    arrays.Add(batch["Words"].Data);
                    shapes.Add((batch.Rows, batch["Words"].Shape[1]));
                }
            Assert.InRange(shapes.Count, 2, 10);
            Assert.Equal(shapes.Count, arrays.Count);
            foreach (var epoch in table.Epochs(1))
                foreach (var batch in epoch.Batches(3))
                    new Step(x => [net.Forward(x[0])]).Run(batch["Words"]);
        }).Fit(Made.Reviews(40, 1));

    /// <summary>A step that was recorded for many shapes would otherwise hold the weights of long ago for each of them.</summary>
    [Fact]
    public void AStep_DoesNotHoldOnToOldNumbers()
    {
        var weight = new Weight(Start.Ones);
        var step = new Step(x =>
        {
            new Plain(1).Update(Gradients.Of(Sum(weight.Of(3, 2)) * Mean(x[0])));
            return [Take(weight.Of(3, 2), x[0] * 1f)];
        });
        var old = Run(1, keep: true);
        Run(2, keep: true); // the last one to read those weights, and this shape does not come back
        Run(1, keep: false);

        // This one fails, because the table has no line 9.
        var (failed, _) = Fail();
        GC.Collect();
        Assert.False(old.Input.IsAlive);
        Assert.False(old.Weight.IsAlive);
        Assert.False(failed.IsAlive);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        (WeakReference Input, WeakReference Weight) Run(int count, bool keep)
        {
            var x = new Values(new float[count], count);
            step.Run(x);
            return (new(x.Data), new(keep ? weight.Keep() : null));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        (WeakReference, Exception) Fail()
        {
            var x = new Values([9f], 1);
            return (new(x.Data), Assert.Throws<ArgumentOutOfRangeException>(() => step.Run(x)));
        }
    }

    [Fact]
    public void TheResultsOfARun_AreNotChangedByTheNext()
    {
        var weight = new Weight(Start.Ones);
        var step = new Step(x =>
        {
            var now = weight.Of(2);
            new Plain(1).Update(Gradients.Of(Sum(now * x[0])));
            return [now, x[0] * 2f, weight.Of(2)];
        });
        var first = step.Run(1f);
        step.Run(5f);
        Assert.Equal([[1, 1], [2], [0, 0]], first.Select(v => v.Data));
    }

    [Fact]
    public void ARunInsideTheSameStep_IsAClearError()
    {
        Step? step = null;
        step = new Step(x => { step!.Run(1f); return []; });
        Assert.Contains("already running", Assert.Throws<InvalidOperationException>(() => step.Run(1f)).Message);

        // After an error it works again.
        bool fail = true;
        var other = new Step(x => fail ? throw new NotSupportedException() : [x[0]]);
        Assert.Throws<NotSupportedException>(() => other.Run(1f));
        fail = false;
        Assert.Equal(1f, (float)other.Run(1f)[0]);
    }

    private static float[] Numbers(int count, int seed = 1)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, count).Select(_ => random.NextSingle() * 2 - 1)];
    }
}
