using HPD.ML.Native.CodeGen;

namespace HPD.ML.Native.CodeGen.Tests;

public sealed class ToolTests : IDisposable
{
    private static readonly string Root = Tool.FindRoot(AppContext.BaseDirectory);
    private readonly string _copy = Directory.CreateTempSubdirectory("hpd-codegen-").FullName;

    public void Dispose() => Directory.Delete(_copy, recursive: true);

    [Fact]
    public void CheckedInFiles_AreWhatTheToolWrites() => new Tool(Root).Verify();

    [Fact]
    public void ChangedHeader_IsRefused()
    {
        Copy();
        File.AppendAllText(In("eng/HPD.ML.Native.CodeGen/Headers/pjrt/xla/pjrt/c/pjrt_c_api.h"), "\n");
        Assert.Contains("is not the pinned file", Refusal(tool => tool.Write()));
    }

    [Fact]
    public void HeaderNotInLock_IsRefused()
    {
        Copy();
        File.WriteAllText(In("eng/HPD.ML.Native.CodeGen/Headers/mlx/mlx/c/extra.h"), "int extra(void);\n");
        Assert.Contains("is in Headers but not in SOURCES.lock", Refusal(tool => tool.Write()));
    }

    [Fact]
    public void MissingHeader_IsRefused()
    {
        Copy();
        File.Delete(In("eng/HPD.ML.Native.CodeGen/Headers/mlx/mlx/c/version.h"));
        Assert.Contains("is in SOURCES.lock but not in Headers", Refusal(tool => tool.Write()));
    }

    [Theory]
    [InlineData("edited", "differs")]
    [InlineData("deleted", "is missing")]
    [InlineData("added", "would not be written")]
    public void Verify_FailsWhenAGeneratedFileIs(string change, string expected)
    {
        Copy();
        var generated = In("src/HPD.ML.NeuralNetworks.Mkl/Native/Generated/Mkl.g.cs");
        if (change == "edited") File.WriteAllText(generated, File.ReadAllText(generated).Replace("int nth", "long nth"));
        else if (change == "deleted") File.Delete(generated);
        else File.Copy(generated, generated.Replace("Mkl.g.cs", "Old.g.cs"));
        Assert.Contains(expected, Refusal(tool => tool.Verify()));
    }

    [Fact]
    public void Write_RestoresTheCheckedInFiles_WhereverItRuns()
    {
        Copy();
        Directory.Delete(In("src"), recursive: true);
        new Tool(_copy).Write();
        new Tool(_copy).Verify();
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, "src"), "*.g.cs", SearchOption.AllDirectories)
                                      .Where(f => f.Contains("Generated") && f.Contains("NeuralNetworks.")))
            Assert.Equal(File.ReadAllText(file).ReplaceLineEndings("\n"),
                         File.ReadAllText(In(Path.GetRelativePath(Root, file))));
    }

    private string Refusal(Action<Tool> action) => Assert.ThrowsAny<Exception>(() => action(new Tool(_copy))).Message;

    private string In(string path) => Path.Combine(_copy, path);

    private void Copy()
    {
        var folders = new List<string> { "eng/HPD.ML.Native.CodeGen/Headers", "eng/HPD.ML.Native.CodeGen/Stubs" };
        folders.AddRange(new[] { "Pjrt", "Mlx", "Mkl" }.Select(n => $"src/HPD.ML.NeuralNetworks.{n}/Native/Generated"));
        foreach (var folder in folders)
            foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, folder), "*", SearchOption.AllDirectories))
            {
                var target = In(Path.GetRelativePath(Root, file));
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Copy(file, target);
            }
    }
}
