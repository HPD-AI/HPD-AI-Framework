namespace HPD.ML.NeuralNetworks.Tests;

using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>What a network keeps while predicting: a <see cref="Cache"/>, which belongs to the step that runs it.</summary>
public class CacheTests
{
    /// <summary>Adds the numbers it reads one by one, and gives all it has read and their sum.</summary>
    private static Step Reader(Cache cache, int room, out Func<float, int, float[]> read)
    {
        var step = new Step(x =>
        {
            cache.Of(1, room);
            var all = cache.Write(Reshape(x[0], 1, 1), 1, x[1]);
            return [all, Sum(all)];
        }, training: false);
        read = (number, at) => [.. step.Run(number, at)[0].Data];
        return step;
    }

    [Fact]
    public void ItKeepsWhatIsWritten_FromRunToRun_ForEachStepItsOwn()
    {
        var cache = new Cache();
        var first = Reader(cache, 4, out var one);
        Reader(cache, 4, out var other);
        Assert.Equal([7, 0, 0, 0], one(7, 0));
        Assert.Equal([7, 8, 0, 0], one(8, 1));
        Assert.Equal([0, 0, 5, 0], other(5, 2));
        Assert.Equal([7, 8, 9, 0], one(9, 2));
        first.ClearCaches();
        Assert.Equal([0, 3, 0, 0], one(3, 1));
    }

    [Fact]
    public void ARunThatFails_LosesWhatItWroteInto()
    {
        Reader(new Cache(), 4, out var read);
        read(7, 0);
        Assert.Contains("do not fit", Assert.Throws<ArgumentOutOfRangeException>(() => read(8, 4)).Message);
        Assert.Equal([0, 2, 0, 0], read(2, 1));
    }

    /// <summary>One step, run for a whole text and then word by word: both shapes work on one cache.</summary>
    [Fact]
    public void RunsOfOtherShapes_UseTheSameCache()
    {
        var cache = new Cache();
        var step = new Step(x =>
        {
            cache.Of(1, 8, 2);
            return [cache.Write(x[0], 1, x[1])];
        }, training: false);
        step.Run(new Values([1, 2, 3, 4, 5, 6], 1, 3, 2), 0f);
        var all = step.Run(new Values([7, 8], 1, 1, 2), 3f)[0];
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8, 0, 0, 0, 0, 0, 0, 0, 0], all.Data);
    }

    [Fact]
    public void SetReplacesAll_AlsoWhilePredicting_UnlikeAState()
    {
        var (cache, state) = (new Cache(), new State());
        var step = new Step(x =>
        {
            var (before, never) = (cache.Of(2), state.Of(2));
            cache.Set(before + x[0]);
            state.Set(never + x[0]);
            return [before, never];
        }, training: false);
        step.Run(new Values([1, 2], 2));
        var second = step.Run(new Values([1, 2], 2));
        Assert.Equal([1, 2], second[0].Data);
        Assert.Equal([0, 0], second[1].Data);
    }

    [Fact]
    public void ARunThatWrites_MakesNoNewArrays()
    {
        var cache = new Cache();
        var step = new Step(x =>
        {
            cache.Of(16, 1000);
            cache.Write(x[0], 1, x[1]);
            return [];
        }, training: false);
        Values word = new(new float[16], 16, 1), at = 3f;
        for (int i = 0; i < 50; i++)
            step.Run(word, at);
        Assert.InRange(Enumerable.Range(0, 5).Min(_ =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 20; i++)
                step.Run(word, at);
            return (GC.GetAllocatedBytesForCurrentThread() - before) / 20;
        }), 0, 500);
    }

    [Fact]
    public void AShapeThatChanges_IsAClearError()
    {
        var cache = new Cache();
        var step = new Step(x =>
        {
            cache.Set(cache.Of(x[0].Shape[0]) + x[0]);
            return [];
        });
        step.Run(new Values(new float[2], 2));
        Assert.Contains("same shape in every run", Assert.Throws<InvalidOperationException>(() => step.Run(new Values(new float[3], 3))).Message);
    }

    /// <summary>The kernels that a compiled step took can be listed.</summary>
    [Fact]
    public void AProgram_ListsItsKernels()
    {
        using var builtIn = Engine.Use(new CpuEngine()); // the names are those of the built-in kernels
        Tensor x = new(Op.Input, [64, 64]), w = new(Op.Weight, [64, 64]);
        var frozen = new Weights();
        frozen.Add(w, new float[w.Length]);
        var program = Engine.Current.Compile(new Graph([x], [Relu(MatMul(x, w))], [w])).Prepare(frozen);
        Assert.Equal(["float panels", "plain"], program.Kernels.Select(k => k.Kernel));
    }
}
