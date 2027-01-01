namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Mlx;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>What only the MLX package has to do. Its engine is also in the suites beside this.</summary>
public class MlxTests
{
    private static readonly Lazy<string?> Loaded = new(() =>
    {
        // On a Mac with Apple silicon a library may come with the build; elsewhere only one that is named is used.
        bool named = Environment.GetEnvironmentVariable(MlxLibrary.Where) is { Length: > 0 };
        if (!named)
            return $"No MLX: set {MlxLibrary.Where} to libmlxc or its folder.";
        // A library that is named and cannot be used is a failure, not a skip.
        MlxLibrary.Load();
        return null;
    });

    /// <summary>Why it cannot run here, or null.</summary>
    public static string? Missing() => Loaded.Value;

    /// <summary>
    /// Where the suite is to run on the graphics processor, this says that it does: CI sets HPD_ML_MLX_GPU there, so that
    /// a run that fell back to the CPU does not pass.
    /// </summary>
    [MlxFact]
    public void WhereAGraphicsProcessorIsExpected_ItIsUsed()
    {
        if (Environment.GetEnvironmentVariable("HPD_ML_MLX_GPU") == "1")
            Assert.True(MlxLibrary.Load().Gpu);
    }
}

/// <summary>The coverage test of the saved formats leaves this package out, so this stands in for it.</summary>
public class MlxPackageTests
{
    [Fact]
    public void ThePackage_HasNothingThatIsSaved()
        => Assert.DoesNotContain(typeof(MlxEngine).Assembly.GetTypes(),
            t => t.IsAssignableTo(typeof(Abstractions.ITransform)) || t.IsAssignableTo(typeof(Abstractions.ILearnedParameters)));
}

internal sealed class MlxFactAttribute : FactAttribute
{
    public MlxFactAttribute() => Skip = MlxTests.Missing() is { } why ? "Not run. " + why : null;
}

/// <summary>A ternary weight, repeated runs without building again, loops and checks.</summary>
public class MlxEngineTests
{
    [MlxFact]
    public void ANumberThatIsNoClass_FailsTheRun()
    {
        using var used = Engine.Use(new MlxEngine());
        var step = new Step(x => [HPD.ML.NeuralNetworks.Losses.Classes(x[0], x[1])]);
        var scores = new Values(new float[6], 2, 3);
        foreach (float wrong in new[] { 3, -2, 0.5f, float.NaN })
            Assert.Contains("is not a whole number from 0 to 2",
                Assert.Throws<ArgumentOutOfRangeException>(() => step.Run(scores, new Values([0, wrong], 2))).Message);
        Assert.Equal(MathF.Log(3), (float)step.Run(scores, new Values([2, -1], 2))[0], 1e-6f);
    }

    /// <summary>The sums of bytes and -1, 0 or 1 are whole numbers, so these have the bits of the built-in engine.</summary>
    [MlxFact]
    public void AFrozenTernaryWeight_GivesTheBitsOfTheBuiltInEngine()
    {
        var random = new Random(3);
        foreach (var (rows, inner, columns) in new[] { (1, 1, 1), (3, 5, 7), (9, 129, 17), (13, 301, 33) })
        {
            Tensor x = new(Op.Input, [rows, inner]), w = new(Op.Weight, [inner, columns]) { Type = ElementType.Ternary };
            var graph = new Graph([x], [new(Op.ByteMatMul, [rows, columns], [x, w])], [w]);
            float[] numbers = Made.Numbers(random, x.Length);
            // A row that is not finite gives NaN, and leaves the others alone.
            if (rows > 1)
                numbers[inner] = float.NaN;
            var frozen = new Weights();
            frozen.Add(w, Ternary.Pack(Made.Numbers(random, w.Length), inner));
            var expected = new CpuEngine().Compile(graph).Prepare(frozen).Run([numbers]);
            var actual = new MlxEngine().Compile(graph).Prepare(frozen).Run([numbers]);
            Near.Check(expected[0], actual[0], 0, $"{rows} x {inner} x {columns}");
        }
    }

    [MlxFact]
    public void ARepeatedRun_BuildsNothing_AndMakesNoNewArrays()
    {
        var engine = new MlxEngine();
        Tensor x = new(Op.Input, [64, 64]), table = new(Op.Weight, [100, 64]), lines = new(Op.Input, [64]), w = new(Op.Weight, [64, 64]);
        var product = MatMul(x, w);
        var graph = new Graph(
            [x, lines], [Sum(product)], [w, table],
            [new(0, w * 0.5f), new(1, Take(table, lines) + product, Rows: lines)]);
        var program = engine.Prepared(graph);
        var held = program.Hold();
        foreach (var (weight, i) in graph.Weights.Select((weight, i) => (weight, i)))
        {
            held[i] = engine.Hold(ElementType.Float32, weight.Length);
            held[i]!.Write(StoredWeight.Of(Made.Numbers(new Random(i), weight.Length)));
        }
        float[][] inputs = [Made.Numbers(new Random(7), x.Length), [.. Enumerable.Range(0, 64).Select(i => (float)i)]];
        float[][] outputs = [new float[1]];
        for (int i = 0; i < 5; i++)
            program.Run(inputs, held, outputs);
        // The step, and the function that writes its rows.
        Assert.Equal(2, engine.Builds);

        Assert.InRange(Enumerable.Range(0, 5).Min(_ =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 20; i++)
                program.Run(inputs, held, outputs);
            return (GC.GetAllocatedBytesForCurrentThread() - before) / 20;
        }), 0, 200);
        Assert.Equal(2, engine.Builds);
    }

    /// <summary>The condition and the body of a loop are each built once, however many rounds and runs there are.</summary>
    [MlxFact]
    public void ALoop_IsBuiltOnce_AndRunsAsOftenAsTheNumbersSay()
    {
        var engine = new MlxEngine();
        Tensor x = new(Op.Input, [1, 1]);
        var loop = While([x * 1f], s => 100f - s[0], s => [s[0] * 2f], max: 50)[0];
        var program = engine.Prepared(new([x], [loop + 1f]));
        Assert.Equal(129, program.Run([[1]])[0][0]);
        int built = engine.Builds;
        Assert.Equal(193, program.Run([[3]])[0][0]);
        Assert.Equal(201, program.Run([[200]])[0][0]);
        Assert.Equal(built, engine.Builds);
    }

    /// <summary>A number outside a table must not reach MLX, which would read what lies there.</summary>
    [MlxFact]
    public void ANumberThatIsNotALine_FailsTheRun()
    {
        var engine = new MlxEngine();
        Tensor table = new(Op.Input, [3, 2]), ids = new(Op.Input, [2]);
        var program = engine.Prepared(new([table, ids], [Take(table, ids)]));
        foreach (float bad in new[] { -1f, 3, 1.5f, float.NaN, float.PositiveInfinity, 1e30f })
            Assert.Contains("table of 3 lines", Assert.Throws<ArgumentOutOfRangeException>(() => program.Run([new float[6], [0, bad]])).Message);
        Assert.Equal([5, 6, 1, 2], program.Run([[1, 2, 3, 4, 5, 6], [2, 0]])[0]);
    }

    [MlxFact]
    public void NothingIsThere_WhereALibraryIsNamedThatIsNot()
    {
        var engine = new MlxEngine("/nowhere/libmlxc.so");
        Assert.Contains("/nowhere/libmlxc.so", Assert.Throws<DllNotFoundException>(() => engine.Hold(ElementType.Float32, 1)).Message);
    }
}

/// <summary>What a failure on the device leaves behind.</summary>
public class MlxFailureTests
{
    /// <summary>Two tables of which rows are written: the step is as if it had not run, whichever write fails.</summary>
    [MlxFact]
    public void AWriteOfRowsThatFails_ChangesNothing()
    {
        foreach (int nth in new[] { 1, 2 })
        {
            var engine = new MlxEngine();
            Tensor first = new(Op.Weight, [5, 3]), second = new(Op.Weight, [5, 3]), lines = new(Op.Input, [2]), w = new(Op.Weight, [2]);
            var graph = new Graph(
                [lines], [], [first, second, w],
                [
                    new(0, Take(first, lines) + 1f, Rows: lines), new(1, Take(second, lines) + 2f, Rows: lines),
                    new(2, w + 1f)
                ]);
            var program = engine.Prepared(graph);
            var held = program.Hold();
            foreach (var (weight, i) in graph.Weights.Select((weight, i) => (weight, i)))
            {
                held[i] = engine.Hold(ElementType.Float32, weight.Length);
                held[i]!.Write(StoredWeight.Of(new float[weight.Length]));
            }
            float[] All() => [.. Enumerable.Range(0, 3).SelectMany(i => held[i]!.Read(keep: false).Floats())];

            program.Run([[0, 2]], held);
            var before = All();
            int seen = 0;
            engine.Before = _ =>
            {
                if (++seen == nth)
                    throw new InvalidOperationException("Out of memory, says the test.");
            };
            Assert.Throws<InvalidOperationException>(() => program.Run([[2, 4]], held));
            Assert.Equal(before, All());

            engine.Before = null;
            program.Run([[2, 4]], held);
            Assert.Equal(1f, held[0]!.Read(keep: false).Floats()[0]);
            Assert.Equal(2f, held[0]!.Read(keep: false).Floats()[2 * 3]);
            Assert.Equal(4f, held[1]!.Read(keep: false).Floats()[2 * 3]);
            Assert.Equal(2f, held[2]!.Read(keep: false).Floats()[0]);
        }
    }
}

/// <summary>Text read in several chunks, each after what is already remembered.</summary>
public class MlxGenerationTests
{
    [MlxFact]
    public void APromptReadInSeveralChunks_GivesTheScoresOfTheWholeText()
    {
        float[] text = [3, 1, 4, 1, 5, 9, 2, 6, 5, 3, 5];
        // Two networks with the same numbers: one is read whole by the built-in engine, one in chunks by MLX.
        var reference = new Gpt2(20, 16, 8, 2, 2);
        var whole = new Step(x => [reference.Forward(x[0])], training: false).Run(new Values(text, 1, 11))[0].Data.ToArray();
        using var used = Engine.Use(new MlxEngine());
        var network = new Gpt2(20, 16, 8, 2, 2);
        var reads = new Step(x => [network.Forward(x[0])], training: false);
        var given = new List<float>();
        foreach (var (at, length) in new[] { (0, 4), (4, 4), (8, 1), (9, 2) })
            given.AddRange(reads.Run(new Values(text[at..(at + length)], 1, length))[0].Data);
        for (int i = 0; i < whole.Length; i++)
            Assert.Equal(whole[i], given[i], 1e-4f);
    }
}
