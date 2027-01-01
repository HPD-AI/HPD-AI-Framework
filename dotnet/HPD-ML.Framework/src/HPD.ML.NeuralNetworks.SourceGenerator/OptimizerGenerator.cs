using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>Completes every partial class that inherits from Optimizer, so that a checkpoint records its settings.</summary>
[Generator]
public sealed class OptimizerGenerator : IIncrementalGenerator
{
    private const string Library = "global::" + KnownTypes.Library + ".";

    private static readonly SymbolDisplayFormat Declared = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    /// <summary>Code is null where nothing is to be written.</summary>
    private sealed record FoundOptimizer(string Name, string? Code, Many<Problem> Problems);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var found = context.SyntaxProvider
            .CreateSyntaxProvider((node, _) => node is ClassDeclarationSyntax { BaseList: not null }, Read)
            .Where(f => f is not null).Select((f, _) => f!);
        context.RegisterSourceOutput(found, (output, optimizer) =>
        {
            foreach (var problem in optimizer.Problems) output.ReportDiagnostic(problem.ToDiagnostic());
            if (optimizer.Code is { } code) output.AddSource(ModuleGenerator.FileName(optimizer.Name), code);
        });
    }

    private static FoundOptimizer? Read(GeneratorSyntaxContext context, CancellationToken cancel)
    {
        var compilation = context.SemanticModel.Compilation;
        if (compilation.GetTypeByMetadataName($"{KnownTypes.Library}.Optimizer") is not { } optimizer
            || compilation.GetTypeByMetadataName($"{KnownTypes.Library}.Rate") is not { } rate
            || context.SemanticModel.GetDeclaredSymbol(context.Node, cancel) is not INamedTypeSymbol type || !type.BaseType.Inherits(optimizer)) return null;
        ClassDeclarationSyntax[] declarations = [.. type.DeclaringSyntaxReferences.Select(r => r.GetSyntax(cancel)).OfType<ClassDeclarationSyntax>()];
        // A class in several files is read once. One that records its settings itself is left as it is.
        if (declarations.First(d => d.BaseList is not null) != context.Node || type.GetMembers("RecordedSettings").Length > 0) return null;

        var around = new List<INamedTypeSymbol>();
        for (var t = type; t is not null; t = t.ContainingType) around.Insert(0, t);
        string name = string.Join(".", around.Select(t => t.MetadataName));
        if (!type.ContainingNamespace.IsGlobalNamespace) name = SymbolText.Of(type.ContainingNamespace) + "." + name;

        var problems = new List<Problem>();
        void Report(Location place, DiagnosticDescriptor rule, params string[] arguments) => problems.Add(Problem.At(place, rule, arguments));

        var wraps = new List<string>(); // 'partial class Outer', from the outermost class in
        foreach (var t in around)
        {
            TypeDeclarationSyntax[] parts = [.. t.DeclaringSyntaxReferences.Select(r => r.GetSyntax(cancel)).OfType<TypeDeclarationSyntax>()];
            if (t.IsFileLocal || parts.FirstOrDefault(d => !d.Modifiers.Any(SyntaxKind.PartialKeyword)) is not null)
            {
                var closed = parts.FirstOrDefault(d => !d.Modifiers.Any(SyntaxKind.PartialKeyword)) ?? parts[0];
                Report(closed.Identifier.GetLocation(), Errors.OptimizerNotPartial, t.Name);
                return new(name, null, [.. problems]);
            }
            string kind = parts[0] is RecordDeclarationSyntax record ? $"record {record.ClassOrStructKeyword.Text}" : parts[0].Keyword.Text;
            string generic = t.TypeParameters.Length == 0 ? "" : $"<{string.Join(", ", t.TypeParameters.Select(p => SymbolText.Escape(p.Name)))}>";
            wraps.Add($"partial {kind} {SymbolText.Escape(t.Name)}{generic}");
        }

        var primary = declarations.FirstOrDefault(d => d.ParameterList is not null);
        var parameters = primary is null ? [] : type.InstanceConstructors
            .First(c => c.DeclaringSyntaxReferences.Any(r => r.GetSyntax(cancel) == primary)).Parameters;
        bool first = type.BaseType.Is(optimizer);
        // The parameter that is the rate, as in ': Optimizer(rate ?? 0.1f)', is recorded by Optimizer itself.
        var given = primary?.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().FirstOrDefault()?.ArgumentList.Arguments.FirstOrDefault()?.Expression;
        if (given is BinaryExpressionSyntax { RawKind: (int)SyntaxKind.CoalesceExpression } otherwise) given = otherwise.Left;
        string? isRate = first ? (given as IdentifierNameSyntax)?.Identifier.ValueText : null;

        var fields = new StringBuilder();
        var records = new StringBuilder();
        foreach (var p in parameters)
        {
            if (p.Type.Inherits(optimizer)) continue; // given to the base, which records it
            if (p.RefKind is not (RefKind.None or RefKind.In) || !CanBeRecorded(p.Type, rate))
            {
                Report(p.Locations[0], Errors.OptimizerBadSetting, type.Name, p.Name, SymbolText.Short(p.Type));
                continue;
            }
            if (p.Name == isRate) continue;
            // Read by an initializer, because there a parameter has the value it was given, whatever else the class calls by that name.
            string saved = "__" + p.Name;
            while (type.GetMembers(saved).Length > 0) saved = "_" + saved;
            fields.Append($"    private readonly {p.Type.ToDisplayString(Declared)} {saved} = {SymbolText.Escape(p.Name)};\n");
            records.Append($" + Recorded(\"{p.Name}\", {saved})");
        }

        // A setting that is not after the class name would not be recorded.
        if (primary is null && type.InstanceConstructors.FirstOrDefault(c => c.Parameters.Length > 0) is { } other)
            Report(other.Locations[0], Errors.OptimizerSettingElsewhere, type.Name, string.Join(", ", other.Parameters.Select(p => $"{SymbolText.Short(p.Type)} {p.Name}")));
        foreach (var member in type.GetMembers().Where(m => !m.IsStatic && NetworkReader.IsSetFromOutside(m) && CanBeRecorded(NetworkReader.TypeOf(m), rate)))
            Report(member.Locations[0], Errors.OptimizerSettingElsewhere, type.Name,
                $"{SymbolText.Short(NetworkReader.TypeOf(member))} {char.ToLowerInvariant(member.Name[0]) + member.Name.Substring(1)}");

        if (problems.Count > 0 || records.Length == 0 && !first) return new(name, null, [.. problems]);

        var code = new StringBuilder("// <auto-generated/>\n#pragma warning disable\n#nullable enable\n");
        if (!type.ContainingNamespace.IsGlobalNamespace) code.Append($"namespace {SymbolText.Of(type.ContainingNamespace)};\n");
        foreach (string wrap in wraps) code.Append($"\n{wrap}\n{{\n");
        code.Append(fields);
        // A library's own optimizer is in its assembly, where the access is the same.
        code.Append($"    protected override string RecordedSettings => {(first ? "\"\"" : "base.RecordedSettings")}{records};\n");
        foreach (string _ in wraps) code.Append("}\n");
        return new(name, code.ToString(), []);
    }

    private static bool CanBeRecorded(ITypeSymbol type, INamedTypeSymbol rate)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } maybe) type = maybe.TypeArguments[0];
        return type.Is(rate) || type.TypeKind == TypeKind.Enum
            || type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_String;
    }
}
