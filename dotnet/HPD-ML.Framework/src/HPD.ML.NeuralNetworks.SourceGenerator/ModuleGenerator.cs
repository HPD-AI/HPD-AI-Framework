using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>Completes every partial class that inherits from Module, so that it can be saved, loaded and called by layer name.</summary>
[Generator]
public sealed class ModuleGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var found = context.SyntaxProvider
            .CreateSyntaxProvider((node, _) => node is ClassDeclarationSyntax { BaseList: not null }, NetworkReader.Read)
            .Where(f => f is not null).Select((f, _) => f!).WithTrackingName("Found");
        context.RegisterSourceOutput(found.SelectMany((f, _) => f.Problems.ToImmutableArray()), (output, problem) => output.ReportDiagnostic(problem.ToDiagnostic()));

        var networks = found.Where(f => f.Network is not null).Select((f, _) => f.Network!).WithTrackingName("Networks");
        context.RegisterSourceOutput(networks, (output, network) => output.AddSource(FileName(network.SavedName), NetworkWriter.Write(network)));

        var references = context.CompilationProvider.Select(ReadReferences).WithTrackingName("References");
        context.RegisterSourceOutput(networks.Where(n => n.CanBeCreated).Collect().Combine(references), (output, both) =>
        {
            var (own, others) = both;
            if (own.Length + others.Registrations.Count > 0)
                output.AddSource($"HPD.Generated.Networks_{others.AssemblyId}.g.cs", NetworkWriter.WriteRegistration(own, others));
        });
    }

    /// <summary>File names of generated code must differ in more than case, so 'RNN' and 'Rnn' also get a different number.</summary>
    internal static string FileName(string network) => $"{network}.{network.Aggregate(2166136261u, (hash, c) => unchecked((hash ^ c) * 16777619)):x8}.g.cs";

    private static References ReadReferences(Compilation compilation, CancellationToken cancel)
    {
        var registrations = new List<string>();
        var aliases = new List<string>();
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
        {
            cancel.ThrowIfCancellationRequested();
            var mark = assembly.GetAttributes().FirstOrDefault(a => a.AttributeClass?.ToDisplayString() == $"{KnownTypes.Library}.HasModulesAttribute");
            if (mark?.ConstructorArguments.FirstOrDefault().Value is not INamedTypeSymbol registration) continue;
            string name = SymbolText.Of(registration);
            if (compilation.GetMetadataReference(assembly)?.Properties.Aliases is { Length: > 0 } given && !given.Contains("global"))
            {
                aliases.Add(given[0]);
                name = given[0] + name.Substring("global".Length);
            }
            registrations.Add(name);
        }
        return new(Id(compilation.AssemblyName ?? "Program"), [.. registrations], [.. aliases]);
    }

    /// <summary>Different for every assembly name: 'My.App' and 'My_App' must not become the same class.</summary>
    private static string Id(string assembly)
    {
        var id = new StringBuilder();
        foreach (char c in assembly) id.Append(char.IsLetterOrDigit(c) ? c.ToString() : c == '.' ? "_" : $"_{(int)c:X}_");
        return id.ToString();
    }
}
