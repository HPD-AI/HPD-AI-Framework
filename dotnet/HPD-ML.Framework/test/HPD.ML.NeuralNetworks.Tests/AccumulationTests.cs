namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>
/// One update out of several batches is that of one batch with all their rows: also for a weight that not every batch
/// uses, which then counts with a gradient of 0 for the rows of the others.
/// </summary>
public sealed class AccumulationTests
{
    private const int Lines = 10, Width = 4;

    /// <summary>A shared layer, a head for each of two tasks, and a word table that only the first task looks up.</summary>
    private sealed class Tasks
    {
        public readonly Dense Trunk = new(Width), First = new(1), Second = new(1);
        public readonly Embedding Words = new(Lines, Width);

        public Tensor FirstLoss(Tensor x, Tensor ids)
            => Square(First.Forward(Trunk.Forward(x) + Words.Forward(ids)) - 1f);

        public Tensor SecondLoss(Tensor x) => Square(Second.Forward(Trunk.Forward(x)) + 1f);

        private static Tensor Square(Tensor x) => Mean(x * x);

        public float[][] Numbers
            => [.. new Module[] { Trunk, First, Second, Words }.SelectMany(l => l.Numbers()).Select(n => n.Stored.Data?.ToArray() ?? [])];
    }

    private static Values Rows(int rows, int seed)
    {
        var random = new Random(seed);
        return new([.. Enumerable.Range(0, rows * Width).Select(_ => random.NextSingle() - 0.5f)], rows, Width);
    }

    private static Values Ids(int rows, int seed) => new([.. Enumerable.Range(0, rows).Select(i => (float)((i * 3 + seed) % Lines))], rows);

    private enum Batch { First, Second }

    // Each cycle names the tasks of its batches.
    private static readonly Batch[][] Cycles =
    [
        [Batch.First, Batch.Second], [Batch.Second, Batch.First], [Batch.Second, Batch.Second],
        [Batch.First, Batch.First], [Batch.First, Batch.Second, Batch.Second], [Batch.Second]
    ];

    private static int Size(int cycle, int batch) => 2 + (cycle + 2 * batch) % 3;

    private static List<float[][]> InParts(Optimizer adam, Tasks tasks, Func<Func<Tensor[], Tensor[]>, Step> step)
    {
        var first = step(x =>
        {
            adam.Update(Gradients.Of(tasks.FirstLoss(x[0], x[1])), clipTotal: 0.5f, apply: x[2], rows: x[0].Shape[0]);
            return [];
        });
        var second = step(x =>
        {
            adam.Update(Gradients.Of(tasks.SecondLoss(x[0])), clipTotal: 0.5f, apply: x[1], rows: x[0].Shape[0]);
            return [];
        });
        var after = new List<float[][]>();
        foreach (var (cycle, c) in Cycles.Select((cycle, c) => (cycle, c)))
        {
            foreach (var (task, b) in cycle.Select((task, b) => (task, b)))
            {
                int rows = Size(c, b), seed = c * 7 + b;
                Values apply = b == cycle.Length - 1 ? 1f : 0f;
                if (task == Batch.First)
                    first.Run(Rows(rows, seed), Ids(rows, seed), apply);
                else
                    second.Run(Rows(rows, seed), apply);
            }
            after.Add(tasks.Numbers);
        }
        return after;
    }

    /// <summary>The same with each cycle as one batch, whose loss is the average over all its rows.</summary>
    private static List<float[][]> AtOnce(Optimizer adam, Tasks tasks)
    {
        var after = new List<float[][]>();
        foreach (var (cycle, c) in Cycles.Select((cycle, c) => (cycle, c)))
        {
            var given = new List<Values>();
            foreach (var (task, b) in cycle.Select((task, b) => (task, b)))
            {
                given.Add(Rows(Size(c, b), c * 7 + b));
                if (task == Batch.First)
                    given.Add(Ids(Size(c, b), c * 7 + b));
            }
            float all = cycle.Select((_, b) => Size(c, b)).Sum();
            var whole = new Step(x =>
            {
                int next = 0;
                Tensor? loss = null;
                foreach (var (task, b) in cycle.Select((task, b) => (task, b)))
                {
                    var one = task == Batch.First ? tasks.FirstLoss(x[next++], x[next++]) : tasks.SecondLoss(x[next++]);
                    var weighed = one * (Size(c, b) / all);
                    loss = loss is null ? weighed : loss + weighed;
                }
                adam.Update(Gradients.Of(loss!), clipTotal: 0.5f);
                return [];
            }, seed: 5);
            whole.Run([.. given]);
            after.Add(tasks.Numbers);
        }
        return after;
    }

    private static Optimizer NewAdam(bool usedRows) => new Adam(0.05f, decay: 0.1f) { OnlyUsedRows = usedRows };

    /// <summary>Weights with the numbers they start with, which both ways start from.</summary>
    private static Tasks NewTasks()
    {
        var tasks = new Tasks();
        new Step(x => [tasks.FirstLoss(x[0], x[1]) + tasks.SecondLoss(x[0])], seed: 5).Run(Rows(2, 0), Ids(2, 0));
        return tasks;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AWeightThatOnlySomeBatchesUse_IsUpdatedAsByOneBatch(bool usedRows)
    {
        var parts = InParts(NewAdam(usedRows), NewTasks(), body => new Step(body, seed: 5));
        var whole = AtOnce(NewAdam(usedRows), NewTasks());
        for (int cycle = 0; cycle < Cycles.Length; cycle++)
            for (int i = 0; i < whole[cycle].Length; i++)
                for (int n = 0; n < whole[cycle][i].Length; n++)
                    Assert.True(
                        MathF.Abs(whole[cycle][i][n] - parts[cycle][i][n]) < 1e-5f,
                        $"after cycle {cycle}, number {n} of weight {i}: {parts[cycle][i][n]} in parts, {whole[cycle][i][n]} at once");
    }

    /// <summary>The first run of a step also makes the weights, and is already a part of the update.</summary>
    [Fact]
    public void FromTheFirstRunOn_EachBatchCountsByItsRows()
    {
        var network = new Linear();
        var rule = new Plain();
        var step = new Step(x =>
        {
            rule.Update(Gradients.Of(Mean(network.Forward(x[0]))), apply: x[1], rows: x[0].Shape[0]);
            return [];
        });
        step.Run(new Values([1, 2], 2, 1), 0f);
        step.Run(new Values([4, 5], 2, 1), 1f);
        // The average of 1, 2, 4 and 5 is 3.
        Assert.Equal([-3f], network.Numbers()[0].Stored.Data!);
    }

    [Fact]
    public void AnOptimizerAddsUpInOneCallOfAStep()
    {
        var tasks = NewTasks();
        var adam = new Adam();
        var step = new Step(x =>
        {
            adam.Update(Gradients.Of(tasks.FirstLoss(x[0], x[1])), apply: x[2], rows: 2);
            adam.Update(Gradients.Of(tasks.SecondLoss(x[0])), apply: x[2], rows: 2);
            return [];
        });
        Assert.Contains("once", Assert.Throws<InvalidOperationException>(() => step.Run(Rows(2, 1), Ids(2, 1), 0f)).Message);
    }
}
