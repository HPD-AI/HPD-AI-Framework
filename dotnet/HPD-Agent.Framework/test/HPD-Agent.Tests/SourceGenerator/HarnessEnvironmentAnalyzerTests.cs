using System.Collections.Immutable;
using HPD.Agent.Middleware;
using HPD.Environment.Contracts;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;
using Diagnostic = Microsoft.CodeAnalysis.Diagnostic;
using DiagnosticSeverity = Microsoft.CodeAnalysis.DiagnosticSeverity;

namespace HPD.Agent.Tests.SourceGenerator;

public class HarnessEnvironmentAnalyzerTests
{
    private const string Uses = "[UsesEnvironment(EnvironmentFeatureIds.Files)] ";

    [Theory]
    [InlineData("""return File.ReadAllText("a");""", "File.ReadAllText")]
    [InlineData("""return string.Join(",", Directory.GetFiles("a"));""", "Directory.GetFiles")]
    [InlineData("""return string.Join(",", new[] { "a" }.Select(File.ReadAllText));""", "File.ReadAllText")]
    [InlineData("""return new StreamReader("a").ReadToEnd();""", "new StreamReader")]
    [InlineData("""return new FileInfo("a").Name;""", "new FileInfo")]
    [InlineData("""System.Diagnostics.Process.Start("git"); return "";""", "Process.Start")]
    [InlineData("""new System.Diagnostics.Process().Start(); return "";""", "Process.Start")]
    public async Task AHarnessThatWorksPastTheEnvironment_IsWarned(string body, string named)
    {
        var warning = Assert.Single(await AnalyzeAsync(Harness(Uses, body)));
        Assert.Equal(("HPDENV001", DiagnosticSeverity.Warning), (warning.Id, warning.Severity));
        Assert.Contains($"'{named}'", warning.GetMessage());

        // Without the attribute it can be what the harness is for, so the build says nothing.
        var hint = Assert.Single(await AnalyzeAsync(Harness("", body)));
        Assert.Equal(("HPDENV001", DiagnosticSeverity.Info), (hint.Id, hint.Severity));
    }

    [Theory]
    [InlineData("""return new StreamReader(new MemoryStream()).ReadToEnd();""")]
    [InlineData("""return Path.Combine("a", "b");""")]
    [InlineData("""return context.Environment.Sandbox;""")]
    public async Task AHarnessThatKeepsToItsEnvironment_IsNot(string body) => Assert.Empty(await AnalyzeAsync(Harness(Uses, body)));

    [Theory]
    [InlineData("""return context.Environment.Sandbox;""")]
    [InlineData("""return context.TryGetEnvironment(out var environment) ? environment.Sandbox : "";""")]
    public async Task AHarnessThatDoesNotSayThatItUsesTheEnvironment_IsWarned(string body)
    {
        var warning = Assert.Single(await AnalyzeAsync(Harness("", body)));
        Assert.Equal(("HPDENV002", DiagnosticSeverity.Warning), (warning.Id, warning.Severity));
        Assert.Contains("'Tools'", warning.GetMessage());
    }

    [Fact]
    public async Task TheAttributeOfABase_Counts_AndAnAbstractOneNeedsNone() => Assert.Empty(await AnalyzeAsync("""
        public abstract class Shared
        {
            [AIFunction] public string Where(FunctionExecutionContext context) => context.Environment.Sandbox;
        }
        [UsesEnvironment(EnvironmentFeatureIds.Files)] public class Files : Shared;
        public class More : Files
        {
            [AIFunction] public string Again(FunctionExecutionContext context) => context.Environment.Sandbox;
        }
        """));

    [Fact]
    public async Task AClassInsideAHarness_IsPartOfIt_AndOneBesideItIsNot()
    {
        var found = await AnalyzeAsync("""
            [UsesEnvironment(EnvironmentFeatureIds.Files)]
            public class Tools
            {
                [AIFunction] public string Run() => Inside.Read();
                private static class Inside { internal static string Read() => File.ReadAllText("a"); }
            }
            public static class Beside { public static string Read() => File.ReadAllText("b"); }
            """);
        Assert.Contains("\"a\"", Assert.Single(found).Location.SourceTree!.GetText().ToString(found[0].Location.SourceSpan));
    }

    private static string Harness(string attribute, string body) =>
        $$"""
        {{attribute}}public class Tools
        {
            [AIFunction] public string Run(FunctionExecutionContext context) { {{body}} }
        }
        """;

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeAsync(string source)
    {
        // So that they are among the loaded ones.
        _ = (typeof(FunctionExecutionContext), typeof(IAgentEnvironmentAccess), typeof(System.Diagnostics.Process), typeof(FileInfo));
        var compilation = CSharpCompilation.Create(
            "TestAssembly",
            [CSharpSyntaxTree.ParseText("""
                using System.IO;
                using System.Linq;
                using HPD.Agent;
                using HPD.Agent.Middleware;
                using HPD.Environment.Contracts;

                """ + source, CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest))],
            AppDomain.CurrentDomain.GetAssemblies()
                .Where(static assembly => !assembly.IsDynamic && assembly.Location.Length > 0)
                .Select(static assembly => MetadataReference.CreateFromFile(assembly.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.DoesNotContain(compilation.GetDiagnostics(), static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        return await compilation.WithAnalyzers([new global::HarnessEnvironmentAnalyzer()]).GetAnalyzerDiagnosticsAsync();
    }
}
