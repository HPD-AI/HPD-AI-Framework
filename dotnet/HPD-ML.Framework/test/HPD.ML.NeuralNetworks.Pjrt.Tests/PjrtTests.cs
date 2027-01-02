namespace HPD.ML.NeuralNetworks.Tests.Conformance;

using HPD.ML.NeuralNetworks.Pjrt;
using static HPD.ML.NeuralNetworks.Tensor;

/// <summary>What only the PJRT package has to do. Its engine is also in the suites beside this.</summary>
public class PjrtTests
{
    private static readonly Lazy<string?> Loaded = new(() =>
    {
        // Only where a plugin is named: the suite must not find a GPU's by chance, and say that it was proven here.
        if (Environment.GetEnvironmentVariable(PjrtLibrary.Where) is not { Length: > 0 })
            return $"No PJRT plugin: set {PjrtLibrary.Where} to one.";
        // A plugin that is named and cannot be used is a failure, not a skip.
        PjrtLibrary.Load();
        return null;
    });

    /// <summary>Why it cannot run here, or null.</summary>
    public static string? Missing() => Loaded.Value;

    /// <summary>Whether the plugin that is named runs on the CPU.</summary>
    public static bool OnCpu() => Missing() is null && PjrtLibrary.Load().Platform == "cpu";

    /// <summary>
    /// A difference that the suite is told of: XLA's plugin for the CPU takes a number below the smallest normal one for 0,
    /// and its plugin for NVIDIA GPUs does not. If this fails, that has changed, and so must what the suite tries.
    /// </summary>
    [PjrtFact]
    public void SubnormalNumbers_AreFlushedByTheCpuPluginOnly()
    {
        Tensor x = new(Op.Input, [2]);
        var result = new PjrtEngine().Prepared(new([x], [x * float.PositiveInfinity, x * 1e38f])).Run([[float.Epsilon, 1e-39f]]);
        if (OnCpu())
        {
            Assert.All(result[0], number => Assert.True(float.IsNaN(number)));
            Assert.Equal([0f, 0f], result[1]);
        }
        else
        {
            Assert.All(result[0], number => Assert.True(float.IsPositiveInfinity(number)));
            Assert.All(result[1], number => Assert.True(number > 0));
        }
    }
}

/// <summary>The coverage test of the saved formats leaves this package out, so this stands in for it.</summary>
public class PjrtPackageTests
{
    [Fact]
    public void ThePackage_HasNothingThatIsSaved()
        => Assert.DoesNotContain(typeof(PjrtEngine).Assembly.GetTypes(),
            t => t.IsAssignableTo(typeof(Abstractions.ITransform)) || t.IsAssignableTo(typeof(Abstractions.ILearnedParameters)));
}

internal sealed class PjrtTheoryAttribute : TheoryAttribute
{
    public PjrtTheoryAttribute() => Skip = PjrtTests.Missing() is { } why ? "Not run. " + why : null;
}

internal sealed class PjrtFactAttribute : FactAttribute
{
    public PjrtFactAttribute() => Skip = PjrtTests.Missing() is { } why ? "Not run. " + why : null;
}

/// <summary>A ternary weight, repeated runs without new arrays, and weights that are held over many writes of rows.</summary>
public class PjrtEngineTests
{
    /// <summary>
    /// Classes that are constants in the program are folded by XLA as it compiles, which once took -1, no answer, for a
    /// class: such a row then had a loss and was learned from.
    /// </summary>
    [PjrtFact]
    public void AConstantClassOfMinus1_HasNoLossAndNoGradient()
    {
        var x = new Tensor(Op.Input, [3, 4]);
        var classes = Constant([2, 0, -1], 3);
        var graph = new Graph(
            [x],
            [
                new(Op.ClassLoss, [3], [x, classes]),
                new(Op.ClassLossBack, [3, 4], [x, classes, Constant([0.5f, 1.5f, 1], 3)])
            ]);
        float[] scores = Made.Numbers(new Random(4), x.Length);
        var expected = new CpuEngine().Prepared(graph).Run([scores]);
        var actual = new PjrtEngine().Prepared(graph).Run([scores]);
        Assert.Equal(0, actual[0][2]);
        Assert.All(actual[1][8..], number => Assert.Equal(0, number));
        for (int output = 0; output < expected.Length; output++)
            Near.Check(expected[output], actual[output], 1e-5f, $"output {output}");
    }

    /// <summary>The sums of bytes and -1, 0 or 1 are whole numbers, so these have the bits of the built-in engine.</summary>
    [PjrtFact]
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
            var actual = new PjrtEngine().Compile(graph).Prepare(frozen).Run([numbers]);
            Near.Check(expected[0], actual[0], 0, $"{rows} x {inner} x {columns}");
        }
    }

    [PjrtFact]
    public void ARepeatedRun_CompilesNothing_AndMakesNoNewArrays()
    {
        var engine = new PjrtEngine(cache: new ProgramCache(null));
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
        // The step, and the program that writes its rows.
        Assert.Equal(2, engine.Programs);

        Assert.InRange(Enumerable.Range(0, 5).Min(_ =>
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 20; i++)
                program.Run(inputs, held, outputs);
            return (GC.GetAllocatedBytesForCurrentThread() - before) / 20;
        }), 0, 200);
        Assert.Equal(2, engine.Programs);
    }

    /// <summary>The plugin's own serialize and load calls: a program that was saved runs as the one that was compiled.</summary>
    [PjrtFact]
    public void ASavedStep_IsLoadedByALaterEngine_AndADamagedOneCompiledAgain()
    {
        using var folder = new Folder();
        Tensor x = new(Op.Input, [3, 3]);
        var graph = new Graph([x], [MatMul(x, x) + 1f]);
        float[][] numbers = [Made.Numbers(new Random(1), 9)];
        float[] Run() => new PjrtEngine(cache: new ProgramCache(folder.Path)).Prepared(graph).Run(numbers)[0];

        var first = Run();
        string file = Assert.Single(Directory.GetFiles(folder.Path));
        var saved = File.ReadAllBytes(file);
        var written = File.GetLastWriteTimeUtc(file);
        // What is in the file is a program that the plugin loads.
        var library = PjrtLibrary.Load();
        using (library.Deserialize(saved.AsSpan(8 + 32))) { }
        Assert.Equal(first, Run());
        Assert.Equal(written, File.GetLastWriteTimeUtc(file));

        foreach (var damaged in new[] { saved[..(saved.Length / 2)], [.. saved[..^1], (byte)~saved[^1]], [] })
        {
            File.WriteAllBytes(file, damaged);
            Assert.Equal(first, Run());
            Assert.NotEqual(damaged, File.ReadAllBytes(file));
        }
    }

    [PjrtFact]
    public void NothingIsThere_WhereAPluginIsNamedThatIsNot()
    {
        var engine = new PjrtEngine(plugin: "/nowhere/plugin.so");
        Assert.Contains("/nowhere/plugin.so", Assert.Throws<DllNotFoundException>(() => engine.Hold(ElementType.Float32, 1)).Message);
    }
}

/// <summary>The files of compiled steps, without a plugin: what is compiled is a text here.</summary>
public class ProgramCacheTests
{
    private int _compiled;

    private string Get(ProgramCache cache, string key = "key", Func<string, byte[]>? save = null)
        => cache.Get(key, bytes => System.Text.Encoding.UTF8.GetString(bytes), () =>
        {
            Interlocked.Increment(ref _compiled);
            return "program";
        }, save ?? System.Text.Encoding.UTF8.GetBytes);

    [Fact]
    public void ASavedOne_IsNotCompiledAgain()
    {
        using var folder = new Folder();
        Assert.Equal("program", Get(new(folder.Path)));
        Assert.Equal("program", Get(new(folder.Path)));
        Assert.Equal(1, _compiled);
    }

    [Fact]
    public void ADamagedOrHalfWrittenFile_IsNotUsed()
    {
        using var folder = new Folder();
        Get(new(folder.Path));
        string file = Path.Combine(folder.Path, "key.bin");
        var whole = File.ReadAllBytes(file);
        foreach (var damaged in new[] { whole[..10], whole[..^1], [.. whole[..^1], (byte)0], [] })
        {
            File.WriteAllBytes(file, damaged);
            Assert.Equal("program", Get(new(folder.Path)));
            Assert.Equal(whole, File.ReadAllBytes(file));
        }
        // What a program that was stopped halfway through leaves: a file beside it, which nothing reads.
        File.Delete(file);
        File.WriteAllBytes(file + ".stopped.tmp", whole[..10]);
        int before = _compiled;
        Get(new(folder.Path));
        Assert.Equal(before + 1, _compiled);
        Assert.Equal(whole, File.ReadAllBytes(file));
    }

    [Fact]
    public void AFullDisk_OrAFolderThatCannotBeMade_DoesNotStopTheStep()
    {
        using var folder = new Folder();
        Assert.Equal("program", Get(new(folder.Path), save: _ => throw new IOException("No space left on device.")));
        Assert.Empty(Directory.GetFiles(folder.Path));
        string file = Path.Combine(folder.Path, "a file");
        File.WriteAllText(file, "");
        Assert.Equal("program", Get(new(Path.Combine(file, "under"))));
        Assert.Equal("program", Get(new(null)));
        Assert.Equal(3, _compiled);
    }

    [Fact]
    public void AFolderThatOthersCanWriteTo_IsNotUsed()
    {
        if (OperatingSystem.IsWindows())
            return;
        using var folder = new Folder();
        Get(new(folder.Path));
        File.SetUnixFileMode(folder.Path, File.GetUnixFileMode(folder.Path) | UnixFileMode.OtherWrite);
        Get(new(folder.Path));
        Assert.Equal(2, _compiled);
    }

    [Fact]
    public void ManyAtOnce_EachGetTheProgram()
    {
        using var folder = new Folder();
        var results = new string[16];
        Parallel.For(0, results.Length, i => results[i] = Get(new(folder.Path)));
        Assert.All(results, r => Assert.Equal("program", r));
        Assert.Single(Directory.GetFiles(folder.Path));
    }

    [Fact]
    public void EachPartOfTheKey_ChangesIt()
    {
        string[] keys =
        [
            ProgramCache.Key("a", [1], "m"), ProgramCache.Key("b", [1], "m"), ProgramCache.Key("a", [2], "m"),
            ProgramCache.Key("a", [1], "n"), ProgramCache.Key("am", [1], "")
        ];
        Assert.Equal(keys.Length, keys.Distinct().Count());
        Assert.Equal(keys[0], ProgramCache.Key("a", [1], "m"));
    }
}

/// <summary>A folder of its own, that only its user can write to, and that goes when the test is done.</summary>
internal sealed class Folder : IDisposable
{
    public string Path { get; } = Directory.CreateTempSubdirectory("hpd-pjrt-").FullName;

    public void Dispose() => Directory.Delete(Path, recursive: true);
}
