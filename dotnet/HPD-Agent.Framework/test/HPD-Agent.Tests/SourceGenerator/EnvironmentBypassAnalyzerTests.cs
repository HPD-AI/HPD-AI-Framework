using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace HPD.Agent.Tests.SourceGenerator;

/// <summary>A harness that says it uses the environment is warned where it goes past it, and nobody else is.</summary>
public sealed class EnvironmentBypassAnalyzerTests
{
    private static readonly MetadataReference[] References = [.. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
        .Split(Path.PathSeparator).Select(path => SharedReference.To(path))];

    [Theory]
    [InlineData("File.ReadAllText(\"a\")", "File.ReadAllText", "ReadTextAsync")]
    [InlineData("File.WriteAllTextAsync(\"a\", \"b\")", "File.WriteAllTextAsync", "WriteTextAsync")]
    [InlineData("File.AppendAllText(\"a\", \"b\")", "File.AppendAllText", "EditTextAsync, or WriteTextAsync when the file is not there")]
    [InlineData("File.Delete(\"a\")", "File.Delete", "context.Environment.Files")]
    [InlineData("Directory.GetFiles(\"a\")", "Directory.GetFiles", "ListAsync")]
    [InlineData("Directory.GetCurrentDirectory()", "Directory.GetCurrentDirectory", "context.Environment.Files")]
    [InlineData("Process.Start(\"git\")", "Process.Start", "RunAsync")]
    [InlineData("new Process().Start()", "Process.Start", "RunAsync")]
    [InlineData("new FileInfo(\"a\")", "new FileInfo", "context.Environment.Files")]
    [InlineData("new FileStream(\"a\", FileMode.Open)", "new FileStream", "context.Environment.Files")]
    [InlineData("new StreamReader(\"a\")", "new StreamReader", "ReadTextAsync")]
    [InlineData("new StreamWriter(\"a\")", "new StreamWriter", "WriteTextAsync")]
    [InlineData("new StreamWriter(\"a\", append: true)", "new StreamWriter", "context.Environment.Files")]
    [InlineData("new[] { \"a\" }.Where(File.Exists).ToArray()", "File.Exists", "context.Environment.Files")]
    [InlineData("ReadAllText(\"a\")", "File.ReadAllText", "ReadTextAsync")]
    public async Task AHarness_IsToldWhatToUseInstead(string code, string named, string instead)
    {
        var warning = Assert.Single(await AnalyzeAsync(Harness(code)));
        Assert.Equal("HPDENV001", warning.Id);
        Assert.Equal(DiagnosticSeverity.Warning, warning.Severity);
        Assert.Contains($"'{named}'", warning.GetMessage(), StringComparison.Ordinal);
        Assert.Contains(instead, warning.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Path.Combine(\"a\", \"b\")")]
    [InlineData("new StreamReader(new MemoryStream())")]
    [InlineData("new ProcessStartInfo(\"git\")")]
    [InlineData("Process.GetCurrentProcess()")]
    [InlineData("nameof(File.ReadAllText)")]
    [InlineData("new Own.File().ReadAllText(\"a\")")]
    [InlineData("context.Environment.ReadTextAsync(\"a\")")]
    public async Task WhatDoesNotReachTheComputer_IsNoConcern(string code) => Assert.Empty(await AnalyzeAsync(Harness(code)));

    [Fact]
    public async Task AClassThatDoesNotUseTheEnvironment_IsNotWarned() =>
        Assert.Empty(await AnalyzeAsync(Harness("File.ReadAllText(\"a\")").Replace("[UsesEnvironment(EnvironmentFeatureIds.Files)]", "", StringComparison.Ordinal)));

    [Fact]
    public async Task ADerivedHarness_AnInnerClass_AndAnotherPart_AreTheHarnessToo()
    {
        var warnings = await AnalyzeAsync("""
            using System;
            using System.IO;
            using HPD.Agent;
            using HPD.Environment.Contracts;
            [UsesEnvironment(EnvironmentFeatureIds.Files)]
            public partial class Base
            {
                private sealed class Inner { public string Field = File.ReadAllText("inner"); }
            }
            public partial class Base { public string Property => File.ReadAllText("part"); }
            public class Derived : Base { public Func<string> Later() => () => File.ReadAllText("derived"); }
            public class Other { public string Read() => File.ReadAllText("other"); }
            """);
        Assert.Equal(["derived", "inner", "part"], warnings
            .Select(warning => warning.Location.SourceTree!.GetText().ToString(warning.Location.SourceSpan).Split('"')[1]).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task OnPurpose_IsSaidInTheCode()
    {
        Assert.Empty(await AnalyzeAsync(Harness("""
            File.ReadAllText("license")
            """).Replace("_ = ", "\n#pragma warning disable HPDENV001 // a file of the application\n_ = ", StringComparison.Ordinal)));
    }

    private static string Harness(string code) => $$"""
        using System.Diagnostics;
        using System.IO;
        using System.Linq;
        using HPD.Agent;
        using HPD.Agent.Middleware;
        using HPD.Environment.Contracts;
        using static System.IO.File;
        namespace Own { public class File { public string ReadAllText(string path) => path; } }
        [UsesEnvironment(EnvironmentFeatureIds.Files)]
        public class Harness
        {
            [AIFunction]
            public void Tool(FunctionExecutionContext context)
            {
                _ = {{code}};
            }
        }
        """;

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
    {
        // A method without a result cannot be assigned to a discard.
        source = source.Replace("_ = File.Delete", "File.Delete", StringComparison.Ordinal).Replace("_ = File.AppendAllText", "File.AppendAllText", StringComparison.Ordinal);
        var compilation = CSharpCompilation.Create("Harness", [CSharpSyntaxTree.ParseText(source)], References, new(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        return await compilation.WithAnalyzers([new EnvironmentBypassAnalyzer()]).GetAnalyzerDiagnosticsAsync();
    }
}
