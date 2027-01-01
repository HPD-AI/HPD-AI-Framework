using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using HPD.ML.NeuralNetworks.SourceGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace HPD.ML.NeuralNetworks.SourceGenerator.Tests;

/// <summary>The C# in the README, from top to bottom, is one program. dotnet/eng/nuget/prove-ml-packages.sh also runs it.</summary>
public class ReadmeTests
{
    private static string Readme([CallerFilePath] string here = "")
        => File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "../../src/HPD.ML.NeuralNetworks/README.md"));

    [Fact]
    public async Task EveryExampleBuilds()
    {
        string[] blocks = [.. Regex.Matches(Readme(), "^```csharp\r?\n(.*?)^```", RegexOptions.Singleline | RegexOptions.Multiline).Select(m => m.Groups[1].Value)];
        Assert.True(blocks.Length > 10);
        string[] usings = [.. blocks.SelectMany(b => b.Split('\n')).Where(l => l.StartsWith("using ")).Distinct()];
        string Without(string block) => string.Join('\n', block.Split('\n').Where(l => !usings.Contains(l)));
        bool IsClass(string block) => block.Contains("\npublic ") || block.StartsWith("public ");
        string program = string.Join('\n', [.. usings, .. blocks.Where(b => !IsClass(b)).Select(Without), .. blocks.Where(IsClass).Select(Without)]);

        const string implicitUsings = "global using System; global using System.Collections.Generic; global using System.IO; global using System.Linq;";
        var compilation = Build.Compile("Readme", [program], implicitUsings).WithOptions(new(OutputKind.ConsoleApplication, nullableContextOptions: NullableContextOptions.Enable));
        Build.Driver().RunGeneratorsAndUpdateCompilation(compilation, out var output, out var problems);
        Assert.Empty(problems);
        var messages = await output.WithAnalyzers([new LostLayerAnalyzer(), new ChangedVariableAnalyzer(), new ScopeAnalyzer()]).GetAllDiagnosticsAsync();
        Assert.Empty(messages.Where(m => m.Severity >= DiagnosticSeverity.Warning));
    }

    [Fact]
    public void TheTableNamesEveryMessage()
    {
        string[] ids = [.. typeof(ModuleGenerator).Assembly.GetType("HPD.ML.NeuralNetworks.SourceGenerator.Errors", throwOnError: true)!.GetFields()
            .Select(f => f.GetValue(null)).OfType<DiagnosticDescriptor>().Select(d => d.Id).Distinct().Order()];
        Assert.Equal(ids, Regex.Matches(Readme(), @"^\| `(HPDNN\d+)`", RegexOptions.Multiline).Select(m => m.Groups[1].Value));
    }
}
