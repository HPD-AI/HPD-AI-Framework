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

public class UndeclaredEnvironmentAnalyzerTests
{
    private const string Uses = "[UsesEnvironment(EnvironmentFeatureIds.Files)] ";

    [Fact]
    public async Task AHarnessThatSaysSo_IsNotWarned() => Assert.Empty(await AnalyzeAsync(Harness(Uses, "return context.Environment.Sandbox;")));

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
    public async Task AClassInsideAHarness_IsPartOfIt_AndOneThatIsHandedTheContextIsNot()
    {
        var found = await AnalyzeAsync("""
            public class Tools
            {
                [AIFunction] public string Run(FunctionExecutionContext context) => Inside.Where(context) + Beside.Where(context);
                private static class Inside { internal static string Where(FunctionExecutionContext inside) => inside.Environment.Sandbox; }
            }
            public static class Beside { public static string Where(FunctionExecutionContext beside) => beside.Environment.Sandbox; }
            """);
        Assert.Contains("inside.", Assert.Single(found).Location.SourceTree!.GetText().ToString(found[0].Location.SourceSpan));
    }

    [Fact]
    public async Task TheAttributeOfAClassInsideIt_SaysNothingOfTheHarness() => Assert.Single(await AnalyzeAsync("""
        public class Tools
        {
            [AIFunction] public string Run(FunctionExecutionContext context) => Inside.Where(context);
            [UsesEnvironment(EnvironmentFeatureIds.Files)]
            private class Inside { internal static string Where(FunctionExecutionContext inside) => inside.Environment.Sandbox; }
        }
        """));

    [Fact]
    public async Task AHarnessThatUsesItOnlyInAnAbstractBase_IsWarned()
    {
        var warning = Assert.Single(await AnalyzeAsync("""
            public abstract class Shared
            {
                [AIFunction] public string Where(FunctionExecutionContext context) => context.Environment.Sandbox;
            }
            public abstract class Between : Shared;
            public class Tools : Between;
            [UsesEnvironment(EnvironmentFeatureIds.Files)] public class Files : Between;
            """));
        Assert.Contains("'Tools'", warning.GetMessage());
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
        _ = (typeof(FunctionExecutionContext), typeof(IAgentEnvironmentAccess));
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
        return await compilation.WithAnalyzers([new global::UndeclaredEnvironmentAnalyzer()]).GetAnalyzerDiagnosticsAsync();
    }
}
