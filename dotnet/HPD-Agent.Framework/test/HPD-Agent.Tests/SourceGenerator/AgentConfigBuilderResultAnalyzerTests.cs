using System.Collections.Immutable;
using HPD.Agent.SourceGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Xunit;

namespace HPD.Agent.Tests.SourceGenerator;

/// <summary>HPDCFG008 and HPDCFG009: a discarded AgentConfig builder result or immutable collection result.</summary>
public class AgentConfigBuilderResultAnalyzerTests
{
    private static async Task<ImmutableArray<Diagnostic>> Analyze(string body)
    {
        var source = $$"""
            using System.Collections.Immutable;
            using System.Threading.Tasks;
            using HPD.Agent;
            using HPD.Agent.Middleware.Image;
            using HPD.Agent.Planning;
            public static class Probe
            {
                public static void Take(AgentConfig value) { }
                public static Task<AgentConfig> Load() => Task.FromResult(new AgentConfig());
                public static AgentConfig Run(AgentConfig config, ImmutableArray<int> items, ImmutableList<int> list)
                {
            {{body}}
                    return config;
                }
            }
            """;
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => (MetadataReference)MetadataReference.CreateFromFile(a.Location)).ToArray();
        var compilation = CSharpCompilation.Create("AnalyzerAssembly" + Guid.NewGuid().ToString("N"),
            new[] { CSharpSyntaxTree.ParseText(source) }, references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        Assert.DoesNotContain(compilation.GetDiagnostics(), d => d.Severity == DiagnosticSeverity.Error);
        var diagnostics = await compilation
            .WithAnalyzers(ImmutableArray.Create<DiagnosticAnalyzer>(new AgentConfigBuilderResultAnalyzer()))
            .GetAnalyzerDiagnosticsAsync();
        return diagnostics;
    }

    [Fact]
    public async Task DiscardedBuilderResult_ReportsHPDCFG008NamingTheMethod()
    {
        var diagnostic = Assert.Single(await Analyze("        config.WithImageHandling();"));
        Assert.Equal("HPDCFG008", diagnostic.Id);
        Assert.Contains("WithImageHandling", diagnostic.GetMessage());
    }

    [Fact]
    public async Task DiscardedBuilderResultOfAChain_ReportsOnlyTheOutermostCall()
    {
        var diagnostic = Assert.Single(await Analyze("        config.WithImageHandling().WithPlanMode();"));
        Assert.Equal("HPDCFG008", diagnostic.Id);
        Assert.Contains("WithPlanMode", diagnostic.GetMessage());
    }

    [Theory]
    [InlineData("        config = config.WithImageHandling();")]
    [InlineData("        var next = config.WithImageHandling(); _ = next;")]
    [InlineData("        _ = config.WithImageHandling();")]
    [InlineData("        return config.WithImageHandling();")]
    [InlineData("        config = config.WithImageHandling().WithPlanMode();")]
    [InlineData("        Take(config.WithImageHandling());")]
    public async Task UsedBuilderResult_ReportsNothing(string body)
    {
        Assert.Empty(await Analyze(body));
    }

    [Fact]
    public async Task AwaitedConfig_ReportsNothing()
    {
        Assert.Empty(await Analyze("        _ = Load().GetAwaiter().GetResult();"));
    }

    [Fact]
    public async Task DiscardedImmutableCollectionResult_ReportsHPDCFG009()
    {
        var diagnostics = await Analyze("        items.Add(1);\n        list.Add(2);\n        items.Remove(1);");
        Assert.Equal(3, diagnostics.Length);
        Assert.All(diagnostics, d => Assert.Equal("HPDCFG009", d.Id));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("'Add'"));
        Assert.Contains(diagnostics, d => d.GetMessage().Contains("'Remove'"));
    }

    [Theory]
    [InlineData("        items = items.Add(1);")]
    [InlineData("        _ = items.Add(1);")]
    [InlineData("        var next = list.Add(2); _ = next;")]
    [InlineData("        _ = items.ToBuilder();")]
    [InlineData("        var builder = ImmutableArray.CreateBuilder<int>(); builder.Add(1);")]
    [InlineData("        var mutable = new System.Collections.Generic.List<int>(); mutable.Add(1);")]
    public async Task UsedOrMutableCollectionResult_ReportsNothing(string body)
    {
        Assert.Empty(await Analyze(body));
    }
}
