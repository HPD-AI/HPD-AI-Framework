using System; using System.Collections.Generic; using System.Linq;
using System.Collections.Immutable; using System.Text;
using Microsoft.CodeAnalysis; using Microsoft.CodeAnalysis.CSharp; using Microsoft.CodeAnalysis.CSharp.Syntax;

[Generator]
public sealed class ModuleGenerator : IIncrementalGenerator
{
    static DiagnosticDescriptor Error(string id, string text) => new(id, "Neural network", text, "HPD.ML", DiagnosticSeverity.Error, true);
    static readonly DiagnosticDescriptor NotPartial = Error("HPDNN001", "Write 'partial class {0}', so that the build can find its layers and save it");
    static readonly DiagnosticDescriptor BadOption = Error("HPDNN002", "'{0}' cannot be saved, because its parameter '{1}' is a {2}. Use a number, text or true/false.");
    static readonly DiagnosticDescriptor OtherConstructor = Error("HPDNN003", "Write the parameters of '{0}' after its name, as in 'partial class {0}(int size) : Module', so that they can be saved");
    static readonly DiagnosticDescriptor NoForward = Error("HPDNN005", "'{0}' needs 'public override Tensor Forward(Tensor x)', or 'Forward(Columns columns)' to read several columns");
    static readonly DiagnosticDescriptor Unsupported = Error("HPDNN004", "'{0}' must be an ordinary class: not generic and not inside another class");

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var classes = context.SyntaxProvider.CreateSyntaxProvider((n, _) => n is ClassDeclarationSyntax { BaseList: not null },
            (c, ct) => (INamedTypeSymbol?)c.SemanticModel.GetDeclaredSymbol(c.Node, ct)).Where(t => t is not null && !t.IsAbstract && Is(t, "HPD.ML.NeuralNetworks.Module"));
        context.RegisterSourceOutput(classes.Collect().Combine(context.CompilationProvider), (c, x) => Write(c, x.Left, x.Right));
    }

    static IEnumerable<string[]> Forwards(INamedTypeSymbol t)
    {
        for (INamedTypeSymbol? b = t; b is not null && b.ToDisplayString() != "HPD.ML.NeuralNetworks.Module"; b = b.BaseType)
            foreach (var m in b.GetMembers("Forward").OfType<IMethodSymbol>()) if (m.Parameters.All(p => p.Type.Name == "Tensor")) yield return [.. m.Parameters.Select(p => p.Name)];
    }
    static bool Is(ITypeSymbol? t, string name) { for (; t is not null; t = t.BaseType) if (t.ToDisplayString() == name) return true; return false; }

    static void Write(SourceProductionContext context, ImmutableArray<INamedTypeSymbol?> found, Compilation compilation)
    {
        var register = new StringBuilder();
        foreach (var type in found.Distinct(SymbolEqualityComparer.Default).Cast<INamedTypeSymbol>())
        {
            var syntax = type.DeclaringSyntaxReferences.Select(r => r.GetSyntax()).OfType<ClassDeclarationSyntax>().ToArray();
            void Report(DiagnosticDescriptor d, params object[] args) => context.ReportDiagnostic(Diagnostic.Create(d, syntax[0].Identifier.GetLocation(), args));
            if (type.IsGenericType || type.ContainingType is not null) { Report(Unsupported, type.Name); continue; }
            if (!syntax.All(s => s.Modifiers.Any(SyntaxKind.PartialKeyword))) { Report(NotPartial, type.Name); continue; }
            bool forward = false;
            for (ITypeSymbol? b = type; b is not null && b.ToDisplayString() != "HPD.ML.NeuralNetworks.Module"; b = b.BaseType) forward |= b.GetMembers("Forward").Length > 0;
            if (!forward) { Report(NoForward, type.Name); continue; }
            var primary = syntax.FirstOrDefault(s => s.ParameterList is not null);
            if (primary is null && type.InstanceConstructors.All(k => k.Parameters.Length > 0)) { Report(OtherConstructor, type.Name); continue; }
            var options = primary is null ? [] : type.InstanceConstructors.First(k => k.DeclaringSyntaxReferences.Any(r => r.GetSyntax() == primary)).Parameters;
            string? Read(ITypeSymbol t) => t.SpecialType switch { SpecialType.System_Int32 => "ReadInt32", SpecialType.System_Single => "ReadSingle", SpecialType.System_Double => "ReadDouble", SpecialType.System_Boolean => "ReadBoolean", SpecialType.System_String => "ReadString", _ => null };
            if (options.FirstOrDefault(p => Read(p.Type) is null) is { } bad) { Report(BadOption, type.Name, bad.Name, bad.Type.ToDisplayString()); continue; }

            var parts = new StringBuilder(); var calls = new StringBuilder();
            var several = type.GetMembers("Forward").OfType<IMethodSymbol>().FirstOrDefault(m => !m.IsOverride && m.Parameters.Length > 1 && m.Parameters.All(p => p.Type.Name == "Tensor"));
            if (several is not null) calls.AppendLine($"    public override global::HPD.ML.NeuralNetworks.Tensor Forward(global::HPD.ML.NeuralNetworks.Columns columns) => Forward({string.Join(", ", several.Parameters.Select(p => $"columns[\"{char.ToUpperInvariant(p.Name[0]) + p.Name.Substring(1)}\"]"))});");
            if (!type.BaseType!.IsAbstract) parts.AppendLine("        base.Describe(parts);");
            foreach (var f in type.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && (f.CanBeReferencedByName || f.AssociatedSymbol is not null)))
            {
                string name = f.AssociatedSymbol?.Name ?? f.Name;
                bool list = f.Type is IArrayTypeSymbol a && Is(a.ElementType, "HPD.ML.NeuralNetworks.Module") || f.Type is INamedTypeSymbol { TypeArguments.Length: 1 } g && Is(g.TypeArguments[0], "HPD.ML.NeuralNetworks.Module");
                if (!list && Is(f.Type, "HPD.ML.NeuralNetworks.Module") && char.IsLower(name[0]) && type.GetMembers(char.ToUpperInvariant(name[0]) + name.Substring(1)).IsEmpty)
                    foreach (var m in Forwards((INamedTypeSymbol)f.Type))
                        calls.AppendLine($"    private global::HPD.ML.NeuralNetworks.Tensor {char.ToUpperInvariant(name[0]) + name.Substring(1)}({string.Join(", ", m.Select(n => "global::HPD.ML.NeuralNetworks.Tensor " + n))}) => this.{name}.Forward({string.Join(", ", m)});");
                if (list || Is(f.Type, "HPD.ML.NeuralNetworks.Module") || Is(f.Type, "HPD.ML.NeuralNetworks.Stored")) parts.AppendLine($"        parts.Add(\"{name}\", this.{name});");
            }
            var ns = type.ContainingNamespace.IsGlobalNamespace ? "" : $"namespace {type.ContainingNamespace.ToDisplayString()};";
            context.AddSource(type.ToDisplayString() + ".g.cs", $$"""
                // <auto-generated/>
                #pragma warning disable
                {{ns}}
                partial class {{type.Name}}
                {
                {{calls}}
                    public override void Describe(global::HPD.ML.NeuralNetworks.ModuleParts parts)
                    {
                {{parts}}    }
                    public override void WriteOptions(global::System.IO.BinaryWriter writer) { {{string.Concat(options.Select(p => $"writer.Write({p.Name}); "))}} }
                }
                """);
            string full = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            register.AppendLine($"        global::HPD.ML.NeuralNetworks.ModuleTypes.Add(\"{type.ToDisplayString()}\", r => new {full}({string.Join(", ", options.Select(p => $"r.{Read(p.Type)}()"))}));");
        }
        // Code of a library that nothing has used yet does not run by itself, so a program also registers the networks of its references.
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
            foreach (var a in assembly.GetAttributes())
                if (a.AttributeClass?.ToDisplayString() == "HPD.ML.NeuralNetworks.HasModulesAttribute" && a.ConstructorArguments[0].Value is INamedTypeSymbol t)
                    register.AppendLine($"        {t.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)}.Register();");
        if (register.Length == 0) return;
        string id = "Networks_" + new string((compilation.AssemblyName ?? "x").Select(ch => char.IsLetterOrDigit(ch) ? ch : '_').ToArray());
        context.AddSource("Networks.g.cs", $$"""
            // <auto-generated/>
            [assembly: global::HPD.ML.NeuralNetworks.HasModules(typeof(global::HPD.Generated.{{id}}))]
            namespace HPD.Generated;
            [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]
            public static class {{id}}
            {
                [global::System.Runtime.CompilerServices.ModuleInitializer]
                public static void Register()
                {
            {{register}}    }
            }
            """);
    }
}
