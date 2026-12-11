using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace HPD.Agent.Tests.SourceGenerator;

/// <summary>
/// Compiles a snippet with HPD's source generators and loads the result, so tests can run the
/// generated binders and schemas instead of only reading the generated text.
/// </summary>
internal static class GeneratedContractAssembly
{
    public static (string Generated, ImmutableArray<Diagnostic> Diagnostics) Generate(string source, params ISourceGenerator[] generators)
    {
        var (compilation, diagnostics) = RunGenerators(source, generators);
        var generated = string.Join(
            "\n",
            compilation.SyntaxTrees
                .Where(static tree => tree.FilePath.EndsWith(".g.cs", StringComparison.Ordinal))
                .Select(static tree => tree.GetText().ToString()));
        return (generated, diagnostics.AddRange(compilation.GetDiagnostics()));
    }

    public static Assembly Load(string source, params ISourceGenerator[] generators)
    {
        var (compilation, diagnostics) = RunGenerators(source, generators);
        var errors = diagnostics.Concat(compilation.GetDiagnostics())
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();
        if (errors.Length != 0)
            throw new InvalidOperationException("Generated code does not compile:\n" + string.Join("\n", errors.Select(static error => error.ToString())));

        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        if (!emit.Success)
            throw new InvalidOperationException("Emit failed:\n" + string.Join("\n", emit.Diagnostics));
        stream.Position = 0;
        return new AssemblyLoadContext("generated-contracts-" + Guid.NewGuid().ToString("N"), isCollectible: true)
            .LoadFromStream(stream);
    }

    private static (Compilation Compilation, ImmutableArray<Diagnostic> Diagnostics) RunGenerators(string source, ISourceGenerator[] generators)
    {
        var parseOptions = CSharpParseOptions.Default.WithLanguageVersion(LanguageVersion.Latest);
        var references = AppDomain.CurrentDomain.GetAssemblies()
            .Where(static assembly => !assembly.IsDynamic && !string.IsNullOrEmpty(assembly.Location))
            .Select(static assembly => MetadataReference.CreateFromFile(assembly.Location));
        var compilation = CSharpCompilation.Create(
            "GeneratedContracts" + Guid.NewGuid().ToString("N"),
            [CSharpSyntaxTree.ParseText(source, parseOptions)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));
        CSharpGeneratorDriver.Create(generators, parseOptions: parseOptions)
            .RunGeneratorsAndUpdateCompilation(compilation, out var output, out var diagnostics);
        return (output, diagnostics);
    }
}
