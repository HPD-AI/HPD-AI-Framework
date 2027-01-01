using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HPD.ML.DataSources.SourceGenerator;

/// <summary>
/// Gives a class with [Columns("houses.csv")] the name of every column of the file, and implements the partial
/// properties by which the class says what a column holds.
/// </summary>
[Generator]
public sealed class ColumnsGenerator : IIncrementalGenerator
{
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var targets = context.SyntaxProvider.ForAttributeWithMetadataName(
            "HPD.ML.DataSources.ColumnsAttribute", (node, _) => node is TypeDeclarationSyntax, (found, _) => Read(found));
        var folder = context.AnalyzerConfigOptionsProvider.Select((options, _) =>
            options.GlobalOptions.TryGetValue("build_property.ProjectDir", out string? value) ? value : null);

        // The compilation is here so that the file is looked at again in every build. To give the file to the compiler as an
        // AdditionalFile would do that too, but then an editor reads all of it, and it can have gigabytes.
        context.RegisterSourceOutput(targets.Combine(folder).Combine(context.CompilationProvider),
            (output, found) => Write(output, found.Left.Left, found.Left.Right));
    }

    /// <param name="Types">How the class is declared, after those that it is in.</param>
    /// <param name="Members">What the class has already.</param>
    private sealed record Target(
        string? Namespace, string Name, string FullName, IReadOnlyList<string> Types, HashSet<string> Members, bool IsPartial,
        string? File, char Separator, char Quote, Location Location, IReadOnlyList<Declared> Declared);

    /// <summary>A partial property that the class declares and leaves to be written.</summary>
    private sealed record Declared(string Name, string Modifiers, string Type);

    private static Target Read(GeneratorAttributeSyntaxContext found)
    {
        var type = (INamedTypeSymbol)found.TargetSymbol;
        var attribute = found.Attributes[0];
        char Setting(string name, char usual)
            => attribute.NamedArguments.FirstOrDefault(a => a.Key == name).Value.Value is char value ? value : usual;

        var types = new List<string>();
        bool isPartial = true;
        for (var t = type; t is not null; t = t.ContainingType)
        {
            string kind = t.TypeKind switch { TypeKind.Struct => "struct", TypeKind.Interface => "interface", _ => "class" };
            types.Insert(0, $"partial {(t.IsRecord ? "record " : "")}{kind} {t.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat).Split('.').Last()}");
            isPartial &= !t.IsFileLocal && t.DeclaringSyntaxReferences.All(r =>
                r.GetSyntax() is TypeDeclarationSyntax d && d.Modifiers.Any(SyntaxKind.PartialKeyword));
        }
        var declared = new List<Declared>();
        foreach (var property in type.GetMembers().OfType<IPropertySymbol>())
            if (property.IsPartialDefinition && property.PartialImplementationPart is null
                && property.Type is { Name: "ColumnName" } kind && kind.ContainingNamespace.ToDisplayString() == "HPD.ML.Abstractions"
                && property.DeclaringSyntaxReferences[0].GetSyntax() is PropertyDeclarationSyntax syntax)
                declared.Add(new(property.Name, syntax.Modifiers.ToString(),
                    property.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)));
        var place = attribute.ApplicationSyntaxReference!;
        return new(
            type.ContainingNamespace.IsGlobalNamespace ? null
                : type.ContainingNamespace.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat.WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted)),
            type.Name, type.ToDisplayString(), types,
            [.. type.GetMembers().Select(m => m.Name).Where(name => declared.All(d => d.Name != name))], isPartial,
            attribute.ConstructorArguments.FirstOrDefault().Value as string, Setting("Separator", ','), Setting("Quote", '"'),
            Location.Create(place.SyntaxTree, place.Span), declared);
    }

    private static void Write(SourceProductionContext output, Target target, string? folder)
    {
        void Say(DiagnosticDescriptor what, params object[] about) => output.ReportDiagnostic(Diagnostic.Create(what, target.Location, about));

        if (!target.IsPartial)
        {
            Say(Errors.NotPartial, target.Name);
            return;
        }
        if (target.File is not { } file)
            return; // the compiler says that an argument is missing

        List<string> names;
        try
        {
            string path = Path.Combine(folder ?? Path.GetDirectoryName(target.Location.SourceTree?.FilePath) ?? "", file);
#pragma warning disable RS1035 // Reads a file: see Initialize.
            if (!File.Exists(path))
#pragma warning restore RS1035
            {
                Say(Errors.NoFile, file);
                return;
            }
            names = CsvHeader.Read(path, target.Separator, target.Quote);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidDataException)
        {
            Say(Errors.CannotRead, file, error.Message);
            return;
        }
        if (names.Count == 1 && names[0].FirstOrDefault(c => c is ',' or ';' or '\t' or '|') is not '\0' and var other)
            Say(Errors.OtherSeparator, file, names[0], other == '\t' ? "\\t" : other.ToString());

        var code = new StringBuilder("// <auto-generated/>\n#pragma warning disable\n");
        if (target.Namespace is { } place)
            code.Append($"namespace {place};\n");
        foreach (string type in target.Types)
            code.Append($"{type}\n{{\n");
        var columns = names.Distinct().Where(n => !string.IsNullOrWhiteSpace(n)).GroupBy(Identifier).ToList();
        foreach (var same in columns)
        {
            // Who writes a column in the class decides what it is.
            if (target.Members.Contains(same.Key))
                continue;
            if (same.Key == target.Name)
                Say(Errors.LikeTheClass, same.First());
            else if (same.Skip(1).Any())
                Say(Errors.SameName, string.Join(" and ", same.Select(n => $"'{n}'")), same.Key);
            else if (target.Declared.All(d => d.Name != same.Key))
                code.Append($"    /// <summary>The column {Comment(same.First())} of {Comment(file)}.</summary>\n")
                    .Append($"    public static global::HPD.ML.Abstractions.ColumnName {Escape(same.Key)} {{ get; }} = new({Text(same.First())});\n");
        }
        foreach (var property in target.Declared)
        {
            var found = columns.Where(c => c.Key == property.Name && !c.Skip(1).Any()).Select(c => c.First()).FirstOrDefault();
            if (found is null)
                Say(Errors.NoColumn, property.Name, file, string.Join(", ", columns.Select(c => c.Key)));
            code.Append($"    {property.Modifiers} {property.Type} {Escape(property.Name)} => field ??= new({Text(found ?? property.Name)});\n");
        }
        foreach (string _ in target.Types)
            code.Append("}\n");
        // File names must differ in more than case, so 'House' and 'HOUSE' also get a different number.
        uint number = target.FullName.Aggregate(2166136261u, (hash, c) => unchecked((hash ^ c) * 16777619));
        output.AddSource($"{target.Name}.{number:x8}.g.cs", code.ToString());
    }

    /// <summary>'House size (m²)' is House_size__m__, and '2nd floor' is _2nd_floor.</summary>
    private static string Identifier(string column)
    {
        var name = new StringBuilder();
        foreach (char c in column.Trim().Normalize(NormalizationForm.FormC))
        {
            // Invisible characters count for nothing in a C# name.
            if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.Format)
                name.Append(SyntaxFacts.IsIdentifierPartCharacter(c) ? c : '_');
        }
        if (name.Length == 0 || !SyntaxFacts.IsIdentifierStartCharacter(name[0]))
            name.Insert(0, '_');
        return name.ToString();
    }

    private static string Text(string value) => SymbolDisplay.FormatLiteral(value, quote: true);

    private static string Escape(string name) => SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None ? name : "@" + name;

    /// <summary>For a comment of one line.</summary>
    private static string Comment(string text)
        => string.Concat(text.Select(c => c switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", _ => char.IsControl(c) || c is '\u2028' or '\u2029' ? " " : c.ToString() }));
}
