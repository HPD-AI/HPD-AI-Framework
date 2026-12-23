using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>Reads one class that inherits from Module.</summary>
internal sealed class NetworkReader
{
    private readonly Compilation _compilation;
    private readonly KnownTypes _known;
    private readonly HolderReader _holders;
    private readonly INamedTypeSymbol _type;
    private readonly ClassDeclarationSyntax[] _declarations;
    private readonly List<Problem> _problems = [];

    private NetworkReader(Compilation compilation, KnownTypes known, INamedTypeSymbol type, ClassDeclarationSyntax[] declarations)
        => (_compilation, _known, _holders, _type, _declarations) = (compilation, known, new(known), type, declarations);

    public static Found? Read(GeneratorSyntaxContext context, CancellationToken cancel)
    {
        if (KnownTypes.From(context.SemanticModel.Compilation) is not { } known
            || context.SemanticModel.GetDeclaredSymbol(context.Node, cancel) is not INamedTypeSymbol type || !type.BaseType.Inherits(known.Module)) return null;
        ClassDeclarationSyntax[] declarations = [.. type.DeclaringSyntaxReferences.Select(r => r.GetSyntax(cancel)).OfType<ClassDeclarationSyntax>()];
        // A class in several files is read once.
        if (declarations.First(d => d.BaseList is not null) != context.Node) return null;
        return new NetworkReader(context.SemanticModel.Compilation, known, type, declarations).Read();
    }

    private Found Read()
    {
        if (_type.IsGenericType || _type.ContainingType is not null || _type.IsFileLocal) return Fail(_declarations[0], Errors.NotOrdinary);
        if (_declarations.FirstOrDefault(d => !d.Modifiers.Any(SyntaxKind.PartialKeyword)) is { } closed) return Fail(closed, Errors.NotPartial);

        var columns = ReadColumns();
        if (!_type.IsAbstract && !HasForward()) Report(_declarations[0].Identifier.GetLocation(), Errors.NoForward, _type.Name);
        var settings = ReadSettings();
        var parts = ReadParts();
        var calls = ReadCalls();

        // A base class has reported its own 'required' members, but this one cannot be created either.
        bool canBeCreated = !_type.IsAbstract && _problems.Count == 0 && !Family(_type).SelectMany(t => t.GetMembers()).Any(m => m is IFieldSymbol { IsRequired: true } or IPropertySymbol { IsRequired: true });
        bool hasBase = !_type.BaseType.Is(_known.Module);
        var network = new Network(_type.ContainingNamespace.IsGlobalNamespace ? null : SymbolText.Of(_type.ContainingNamespace), SymbolText.Escape(_type.Name),
            SymbolText.WhenRunning(_type), canBeCreated, hasBase, hasBase ? _type.Name + "." : "",
            [.. settings], [.. parts], [.. calls], [.. columns]);
        return new(network, [.. _problems]);
    }

    private Found Fail(ClassDeclarationSyntax declaration, DiagnosticDescriptor rule) => new(null, [Problem.At(declaration.Identifier.GetLocation(), rule, _type.Name)]);
    private void Report(Location place, DiagnosticDescriptor rule, params string[] arguments) => _problems.Add(Problem.At(place, rule, arguments));

    private IEnumerable<INamedTypeSymbol> Family(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? t = type; t is not null && !t.Is(_known.Module); t = t.BaseType) yield return t;
    }

    // ---- Forward

    /// <summary>A Forward(Tensor x) without 'override' only hides the one that the library calls.</summary>
    private bool HasForward() => Family(_type).SelectMany(t => t.GetMembers("Forward")).OfType<IMethodSymbol>()
        .Any(m => m.IsOverride || !(m.Parameters.Length == 1 && (_known.IsTensor(m.Parameters[0].Type) || m.Parameters[0].Type.Is(_known.Columns))));

    /// <summary>The columns for Forward(Tensor photo, Tensor facts), unless the network says itself what to do with columns.</summary>
    private string[] ReadColumns()
    {
        IMethodSymbol[] own = [.. _type.GetMembers("Forward").OfType<IMethodSymbol>()];
        if (own.Any(m => m.Parameters.Length == 1 && (m.IsOverride || m.Parameters[0].Type.Is(_known.Columns)))) return [];
        IMethodSymbol[] several = [.. own.Where(m => !m.IsOverride && !m.IsStatic && !m.IsGenericMethod && m.Parameters.Length > 1
            && _known.IsTensor(m.ReturnType) && m.Parameters.All(p => p.RefKind == RefKind.None && _known.IsTensor(p.Type)))];
        return several.Length == 1 ? [.. several[0].Parameters.Select(p => Capitalize(p.Name))] : [];
    }

    // ---- Settings

    private List<Setting> ReadSettings()
    {
        var settings = new List<Setting>();
        var parameters = _type.InstanceConstructors.FirstOrDefault(IsAfterTheName)?.Parameters ?? [];
        foreach (var p in parameters)
        {
            string? reader = p.RefKind != RefKind.None || p.Type.NullableAnnotation == NullableAnnotation.Annotated ? null : Reader(p.Type);
            if (reader is null) Report(p.Locations[0], Errors.BadSetting, _type.Name, p.Name, SymbolText.Short(p.Type));
            settings.Add(new(SymbolText.Escape(p.Name), "__" + p.Name, SymbolText.Of(p.Type), reader));
        }
        // With parameters after the name, C# itself makes every other constructor pass them on.
        if (!_declarations.Any(d => d.ParameterList is not null) && _type.InstanceConstructors.FirstOrDefault(c => c.Parameters.Length > 0) is { } other)
            Report(other.Locations[0], Errors.SettingElsewhere, _type.Name, string.Join(", ", other.Parameters.Select(p => $"{SymbolText.Short(p.Type)} {p.Name}")));
        foreach (var member in _type.GetMembers().Where(IsSetFromOutside))
        {
            var type = member is IFieldSymbol field ? field.Type : ((IPropertySymbol)member).Type;
            string name = member.Name.TrimStart('_');
            Report(member.Locations[0], Errors.SettingElsewhere, _type.Name, $"{SymbolText.Short(type)} {(name.Length == 0 ? "value" : char.ToLowerInvariant(name[0]) + name.Substring(1))}");
        }
        return settings;

        static bool IsAfterTheName(IMethodSymbol constructor) => constructor.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is ClassDeclarationSyntax);
    }

    /// <summary>A number, text or true/false that 'new Net { Size = 3 }' can set. A saved model would not know about it.</summary>
    private static bool IsSetFromOutside(ISymbol member) => !member.IsStatic && member switch
    {
        IFieldSymbol f => f.IsRequired || !f.IsReadOnly && !f.IsConst && IsOpen(f.DeclaredAccessibility) && IsValue(f.Type),
        IPropertySymbol p => p.IsRequired || p.SetMethod is { } set && IsOpen(p.DeclaredAccessibility) && IsOpen(set.DeclaredAccessibility) && IsValue(p.Type) && p.KeepsItsValue(),
        _ => false
    };
    private static bool IsOpen(Accessibility access) => access is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;
    private static bool IsValue(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable) type = nullable.TypeArguments[0];
        return Reader(type) is not null || type.TypeKind == TypeKind.Enum;
    }

    private static string? Reader(ITypeSymbol type) => type.SpecialType switch
    {
        SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_Int16 or SpecialType.System_SByte or SpecialType.System_Byte
            or SpecialType.System_UInt16 or SpecialType.System_UInt32 or SpecialType.System_UInt64 or SpecialType.System_Single
            or SpecialType.System_Double or SpecialType.System_Decimal or SpecialType.System_Boolean or SpecialType.System_String => "Read" + type.Name,
        _ => null
    };

    // ---- Layers and weights

    private List<Part> ReadParts()
    {
        var parts = new List<Part>();
        foreach (var field in _type.GetMembers().OfType<IFieldSymbol>())
        {
            var property = field.AssociatedSymbol as IPropertySymbol;
            if (property is null && !field.CanBeReferencedByName) continue;
            var member = (ISymbol?)property ?? field;
            if (field.IsStatic)
            {
                if (_holders.Contains(field.Type)) Report(member.Locations[0], Errors.Static, member.Name);
                continue;
            }
            if (_holders.Read(field.Type) is not { } holds || IsPlainObject(field)) continue;
            if (holds == Holder.Unclear) { Report(member.Locations[0], Errors.CannotLookInside, member.Name, SymbolText.Short(field.Type)); continue; }
            string name = member.Name, access = "this." + SymbolText.Escape(name);
            if (property?.ExplicitInterfaceImplementations.FirstOrDefault() is { } promised)
                (name, access) = (promised.Name, $"(({SymbolText.Of(promised.ContainingType)})this).{SymbolText.Escape(promised.Name)}");
            parts.Add(new(name, access, holds));
        }
        return parts;
    }

    /// <summary>'readonly object gate = new();' is there to lock on.</summary>
    private static bool IsPlainObject(IFieldSymbol field) => field is { IsReadOnly: true, Type.SpecialType: SpecialType.System_Object }
        && field.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax() is VariableDeclaratorSyntax { Initializer.Value: var value }
        && value is ImplicitObjectCreationExpressionSyntax or ObjectCreationExpressionSyntax { Type: PredefinedTypeSyntax };

    // ---- Hidden(x) for the field 'hidden'

    private List<LayerCall> ReadCalls()
    {
        var calls = new List<LayerCall>();
        // 'hidden' goes before '_hidden', should a class have both.
        foreach (var field in _type.GetMembers().OfType<IFieldSymbol>().Where(f => !f.IsStatic && f.CanBeReferencedByName && f.Type.Inherits(_known.Module)).OrderBy(f => f.Name[0] == '_'))
        {
            string method = Capitalize(field.Name.TrimStart('_'));
            if (method.Length == 0 || !char.IsUpper(method[0]) || method == _type.Name || calls.Any(c => c.Method == method) || IsTaken(method)) continue;
            if (_known.Tensor.GetMembers(method).Any(m => m is IMethodSymbol { IsStatic: true, DeclaredAccessibility: Accessibility.Public }))
            {
                foreach (var use in Uses(method)) Report(use.GetLocation(), Errors.TwoMeanings, method, field.Name);
                continue;
            }
            string access = field.DeclaredAccessibility == Accessibility.Private ? "private" : "private protected";
            foreach (var forward in Forwards((INamedTypeSymbol)field.Type))
                calls.Add(new(access, method, SymbolText.Of(forward.ReturnType), string.Join(", ", forward.Parameters.Select(SymbolText.Of)),
                    "this." + SymbolText.Escape(field.Name), string.Join(", ", forward.Parameters.Select(SymbolText.Argument))));
        }
        return calls;
    }

    private bool IsTaken(string name)
    {
        for (INamedTypeSymbol? t = _type; t is not null; t = t.BaseType)
            if (t.GetMembers(name).Any(m => t.Is(_type) || m.DeclaredAccessibility != Accessibility.Private)) return true;
        return false;
    }

    private IEnumerable<IdentifierNameSyntax> Uses(string method) => _declarations.SelectMany(d => d.DescendantNodes()).OfType<InvocationExpressionSyntax>()
        .Select(i => i.Expression).OfType<IdentifierNameSyntax>().Where(n => n.Identifier.ValueText == method);

    /// <summary>Every Forward of a layer that can be called from here. An override does not count twice.</summary>
    private IEnumerable<IMethodSymbol> Forwards(INamedTypeSymbol layer)
    {
        IMethodSymbol[] found = [.. Family(layer).SelectMany(t => t.GetMembers("Forward")).OfType<IMethodSymbol>()
            .Where(m => !m.IsStatic && !m.IsGenericMethod && !m.ReturnsByRef && !m.ReturnsByRefReadonly && _compilation.IsSymbolAccessibleWithin(m, _type))
            .GroupBy(m => string.Join(",", m.Parameters.Select(p => p.Type.ToDisplayString()))).Select(g => g.First())];
        return found.Length > 0 ? found : _known.Module.GetMembers("Forward").OfType<IMethodSymbol>().Where(m => _known.IsTensor(m.Parameters[0].Type));
    }

    private static string Capitalize(string name) => name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name.Substring(1);
}
