using HPD.ML.NeuralNetworks.SourceGenerator;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace HPD.ML.NeuralNetworks.SourceGenerator.Tests;

/// <summary>Several projects, and typing in an editor.</summary>
public class ProjectTests
{
    private const string Pass = "public override Tensor Forward(Tensor x) => x;";
    private static void Start(Build build) => System.Runtime.CompilerServices.RuntimeHelpers.RunModuleConstructor(build.Load().ManifestModule.ModuleHandle);

    [Fact]
    public void AProgramRegistersTheNetworksOfItsReferences()
    {
        var first = Build.Named("My.First", [$"namespace First; public partial class Far(int size) : Module {{ {Pass} }}"]);
        var middle = Build.Named("My.Middle", ["public class Empty;"], first);
        var app = Build.Named("My.App", ["class Program;"], first, middle);
        Assert.Empty(app.Messages);
        Assert.DoesNotContain("First.Far", Inside.Registered.Keys);
        Start(app); // Nothing here ever names the network.
        Assert.Equal("First.Far", Inside.Registered["First.Far"](new(new MemoryStream([8, .. "int size"u8, 7, 0, 0, 0]))).GetType().FullName);
    }

    [Fact]
    public void AssembliesWithAlmostTheSameNameDoNotClash()
    {
        var dots = Build.Named("Same.Name", [$"namespace X; public partial class Net : Module {{ {Pass} }}"]);
        var line = Build.Named("Same_Name", [$"namespace X; public partial class Net : Module {{ {Pass} }}"]);
        Assert.Empty(Build.Named("Same-Name", ["class Program;"], dots, line).Messages);
    }

    [Fact]
    public void AReferenceWithAnAliasIsRegisteredToo()
    {
        var library = Build.Named("AliasLibrary", [$"public partial class Net : Module {{ {Pass} }}"]);
        var compilation = Build.Compile("AliasApp", ["class Program;"], references: MetadataReference.CreateFromImage(library.Emit()).WithAliases(["far"]));
        Build.Driver().RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
        Assert.Empty(output.GetDiagnostics().Where(d => d.Severity >= DiagnosticSeverity.Warning));
        Assert.Contains("far::HPD.Generated.Networks_AliasLibrary.Register()", string.Join("", output.SyntaxTrees));
    }

    [Fact]
    public void NamesThatDifferOnlyInCaseAreTwoNetworks()
    {
        var build = Build.Good($"public partial class RNN : Module {{ readonly Weight a = new(); {Pass} }} public partial class Rnn : Module {{ readonly Weight b = new(); {Pass} }}");
        Assert.Equal("a b", $"{build.Create("RNN").Parts()[0]} {build.Create("Rnn").Again().Parts()[0]}");
    }

    [Fact]
    public void TypingInAnotherFileWritesNothingAgain()
    {
        var before = Build.Compile("Typing", [$"public partial class Net(int size) : Module {{ readonly Dense a = new(size); {Pass} }}", "class Other { }"]);
        var driver = Build.Driver(track: true).RunGenerators(before);
        var other = before.SyntaxTrees.Last();
        driver = driver.RunGenerators(before.ReplaceSyntaxTree(other, other.WithChangedText(Microsoft.CodeAnalysis.Text.SourceText.From("class Other { int typed; }"))));
        var result = driver.GetRunResult().Results.Single();

        // The code is read again, but what was read is equal, so nothing after it runs.
        foreach (string step in new[] { "Found", "Networks", "References" })
            Assert.All(result.TrackedSteps[step].SelectMany(s => s.Outputs), o => Assert.True(o.Reason is IncrementalStepRunReason.Unchanged or IncrementalStepRunReason.Cached, $"{step}: {o.Reason}"));
        Assert.All(result.TrackedOutputSteps.SelectMany(s => s.Value).SelectMany(s => s.Outputs), o => Assert.Equal(IncrementalStepRunReason.Cached, o.Reason));
    }

    [Fact]
    public void ANewLayerWritesOnlyItsNetworkAgain()
    {
        var before = Build.Compile("Typing2", [$"public partial class Net : Module {{ {Pass} }}", $"public partial class Still : Module {{ {Pass} }}"]);
        var driver = Build.Driver(track: true).RunGenerators(before);
        var tree = before.SyntaxTrees[1];
        driver = driver.RunGenerators(before.ReplaceSyntaxTree(tree, tree.WithChangedText(Microsoft.CodeAnalysis.Text.SourceText.From($"public partial class Net : Module {{ readonly Weight added = new(); {Pass} }}"))));
        Assert.Equal([IncrementalStepRunReason.Modified, IncrementalStepRunReason.Cached],
            driver.GetRunResult().Results.Single().TrackedSteps["Networks"].SelectMany(s => s.Outputs).Select(o => o.Reason));
        Assert.Contains("added", string.Join("", driver.GetRunResult().GeneratedTrees));
    }

    [Fact]
    public void NothingBetweenTheStagesKeepsACompilationAlive()
    {
        var seen = new HashSet<Type>();
        void Visit(Type type)
        {
            if (!seen.Add(type)) return;
            Assert.False(typeof(ISymbol).IsAssignableFrom(type) || typeof(SyntaxNode).IsAssignableFrom(type) || typeof(Compilation).IsAssignableFrom(type) || type == typeof(Location) || type == typeof(Diagnostic), type.Name);
            if (type.IsArray) Visit(type.GetElementType()!);
            else if (type.Assembly == typeof(ModuleGenerator).Assembly)
                foreach (var field in type.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public)) Visit(field.FieldType);
        }
        foreach (string name in new[] { "Found", "References" }) Visit(typeof(ModuleGenerator).Assembly.GetType($"HPD.ML.NeuralNetworks.SourceGenerator.{name}", throwOnError: true)!);
        Assert.Contains(seen, t => t.Name == "Holder");
    }
}

/// <summary>What is written for the engine packages that a project references.</summary>
public class EnginePackageTests
{
    private static (string Written, string[] Errors) With(params string[] packages)
    {
        var references = packages.Select(name => Build.Named("HPD.ML.NeuralNetworks." + name, ["public class Here;"])).ToArray();
        var compilation = Build.Compile("App", ["public class App;"], references: [.. references.Select(r => Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(r.Emit()))]);
        var driver = Microsoft.CodeAnalysis.CSharp.CSharpGeneratorDriver.Create(new EnginePackageGenerator())
            .RunGenerators(compilation).GetRunResult();
        return (string.Join("\n", driver.GeneratedTrees), [.. driver.Diagnostics.Select(d => d.Id)]);
    }

    [Fact]
    public void EachReferencedPackage_IsInstalled()
    {
        var (written, errors) = With("Mkl", "Pjrt");
        Assert.Empty(errors);
        Assert.Contains("Mkl.MklPackage.Install();", written);
        Assert.Contains("Pjrt.PjrtPackage.Install();", written);
        Assert.Empty(With().Written);
    }

    [Fact]
    public void TwoEngines_AreABuildError()
    {
        var (written, errors) = With("Pjrt", "Mlx");
        Assert.Equal(["HPDNN012"], errors);
        Assert.Empty(written);
    }
}
