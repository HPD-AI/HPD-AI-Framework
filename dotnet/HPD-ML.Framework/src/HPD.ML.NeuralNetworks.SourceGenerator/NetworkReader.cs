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
    private readonly CancellationToken _cancel;
    private readonly INamedTypeSymbol[] _family;
    private readonly List<Problem> _problems = [];

    private NetworkReader(Compilation compilation, KnownTypes known, INamedTypeSymbol type, ClassDeclarationSyntax[] declarations, CancellationToken cancel)
    {
        (_compilation, _known, _holders, _type, _declarations, _cancel) = (compilation, known, new(known), type, declarations, cancel);
        _family = [.. Family(type)];
    }

    public static Found? Read(GeneratorSyntaxContext context, CancellationToken cancel)
    {
        if (KnownTypes.From(context.SemanticModel.Compilation) is not { } known
            || context.SemanticModel.GetDeclaredSymbol(context.Node, cancel) is not INamedTypeSymbol type || !type.BaseType.Inherits(known.Module)) return null;
        ClassDeclarationSyntax[] declarations = [.. type.DeclaringSyntaxReferences.Select(r => r.GetSyntax(cancel)).OfType<ClassDeclarationSyntax>()];
        // A class in several files is read once.
        if (declarations.First(d => d.BaseList is not null) != context.Node) return null;
        return new NetworkReader(context.SemanticModel.Compilation, known, type, declarations, cancel).Read();
    }

    private Found Read()
    {
        if (_type.IsGenericType || _type.ContainingType is not null || _type.IsFileLocal) return Fail(_declarations[0], Errors.NotOrdinary);
        if (_declarations.FirstOrDefault(d => !d.Modifiers.Any(SyntaxKind.PartialKeyword)) is { } closed) return Fail(closed, Errors.NotPartial);

        var columns = ReadColumns();
        if (!_type.IsAbstract && !HasForward()) Report(_declarations[0].Identifier.GetLocation(), Errors.NoForward, _type.Name);
        var settings = ReadSettings();
        CheckChangingMembers();
        var parts = ReadParts();
        var calls = ReadCalls();
        var doors = ReadDoors();

        // A base class has reported its own 'required' members, but this one cannot be created either.
        bool canBeCreated = !_type.IsAbstract && _problems.Count == 0 && !_family.SelectMany(t => t.GetMembers()).Any(m => m is IFieldSymbol { IsRequired: true } or IPropertySymbol { IsRequired: true });
        bool hasBase = !_type.BaseType.Is(_known.Module);
        // The full name only where the short one would not tell two classes apart. A '/' is in no other name.
        string own = _family.Count(t => t.Name == _type.Name) == 1 ? _type.Name : (_type.ContainingNamespace.IsGlobalNamespace ? "global::" : "") + SymbolText.WhenRunning(_type);
        var network = new Network(_type.ContainingNamespace.IsGlobalNamespace ? null : SymbolText.Of(_type.ContainingNamespace), SymbolText.Escape(_type.Name),
            SymbolText.WhenRunning(_type), canBeCreated, hasBase, hasBase ? own + "/" : "",
            string.Join(", ", Parameters.Select(p => $"{SymbolText.Short(p.Type)} {p.Name}")),
            [.. settings], [.. parts], [.. calls], [.. columns], [.. doors]);
        return new(network, [.. _problems]);
    }

    private Found Fail(ClassDeclarationSyntax declaration, DiagnosticDescriptor rule) => new(null, [Problem.At(declaration.Identifier.GetLocation(), rule, _type.Name)]);
    private void Report(Location place, DiagnosticDescriptor rule, params string[] arguments) => _problems.Add(Problem.At(place, rule, arguments));

    private IEnumerable<INamedTypeSymbol> Family(INamedTypeSymbol type)
    {
        for (INamedTypeSymbol? t = type; t is not null && !t.Is(_known.Module); t = t.BaseType) yield return t;
    }

    // ---- Forward

    /// <summary>
    /// A Compute(Tensor x) without 'override' only hides the one that the library calls. A Forward of the class's own
    /// is reported for what it is.
    /// </summary>
    private bool HasForward() => _family.SelectMany(t => t.GetMembers("Compute")).OfType<IMethodSymbol>().Any(m => m.IsOverride || !_known.IsOfModule(m))
        || _family.Any(t => t.GetMembers("Forward").Length > 0);

    /// <summary>The columns for Compute(Tensor photo, Tensor facts), unless the network says itself what to do with columns.</summary>
    private string[] ReadColumns()
    {
        IMethodSymbol[] own = [.. _type.GetMembers("Compute").OfType<IMethodSymbol>()];
        if (own.Any(m => m.Parameters.Length == 1 && (m.IsOverride || m.Parameters[0].Type.Is(_known.Columns)))) return [];
        IMethodSymbol[] several = [.. own.Where(m => !m.IsOverride && !m.IsStatic && !m.IsGenericMethod && m.Parameters.Length > 1
            && _known.IsTensor(m.ReturnType) && m.Parameters.All(p => p.RefKind == RefKind.None && _known.IsTensor(p.Type)))];
        return several.Length == 1 ? [.. several[0].Parameters.Select(p => Capitalize(p.Name))] : [];
    }

    // ---- The Forward around a Compute with other inputs

    private List<Door> ReadDoors() => [.. _type.GetMembers("Compute").OfType<IMethodSymbol>().Where(_known.NeedsForward).Select(Door)];

    private Door Door(IMethodSymbol compute)
    {
        string returns = compute.ReturnsVoid ? "void" : SymbolText.Of(compute.ReturnType);
        if (compute.ReturnsByRef) returns = "ref " + returns;
        else if (compute.ReturnsByRefReadonly) returns = "ref readonly " + returns;
        string generic = compute.IsGenericMethod ? $"<{string.Join(", ", compute.TypeParameters.Select(t => SymbolText.Escape(t.Name)))}>" : "";
        return new(AccessOf(compute), returns, generic, string.Join(", ", compute.Parameters.Select(SymbolText.Of)),
            string.Concat(compute.TypeParameters.Select(SymbolText.Constraints)), string.Join(", ", compute.Parameters.Select(SymbolText.Argument)));
    }

    /// <summary>Public, unless what it takes or gives is visible to fewer: C# does not let a method show what its caller cannot see.</summary>
    private static string AccessOf(IMethodSymbol compute)
    {
        var seen = compute.Parameters.Select(p => p.Type).Append(compute.ReturnType).Select(Visibility).Min();
        if (seen == Accessibility.Private) return "private";
        return seen == Accessibility.Internal && Visibility(compute.ContainingType) == Accessibility.Public ? "internal" : "public";
    }

    /// <summary>Public, Internal or, for everything that fewer can see, Private.</summary>
    private static Accessibility Visibility(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array) return Visibility(array.ElementType);
        if (type is not INamedTypeSymbol named) return Accessibility.Public;
        var seen = named.DeclaredAccessibility switch
        {
            Accessibility.Public or Accessibility.NotApplicable => Accessibility.Public,
            Accessibility.Internal or Accessibility.ProtectedOrInternal => Accessibility.Internal,
            _ => Accessibility.Private
        };
        var others = named.TypeArguments.Concat(named.ContainingType is { } outer ? [outer] : []).Select(Visibility);
        return others.Append(seen).Min();
    }

    // ---- Settings

    private List<Setting> ReadSettings()
    {
        var settings = new List<Setting>();
        foreach (var p in Parameters)
        {
            string? reader = ReaderOf(p);
            if (reader is null) ReportBadSetting(p);
            // Nothing else in the class may have this name.
            string savedAs = "__" + p.Name;
            while (_type.GetMembers(savedAs).Length > 0 || settings.Any(s => s.SavedAs == savedAs)) savedAs = "_" + savedAs;
            settings.Add(new(SymbolText.Escape(p.Name), savedAs, SymbolText.Of(p.Type), reader));
        }
        // With parameters after the name, C# itself makes every other constructor pass them on.
        if (!_declarations.Any(d => d.ParameterList is not null) && _type.InstanceConstructors.FirstOrDefault(c => c.Parameters.Length > 0) is { } other)
        {
            if (other.Parameters.All(p => ReaderOf(p) is not null))
                Report(other.Locations[0], Errors.SettingElsewhere, _type.Name, string.Join(", ", other.Parameters.Select(p => $"{SymbolText.Short(p.Type)} {p.Name}")));
            else foreach (var bad in other.Parameters.Where(p => ReaderOf(p) is null)) ReportBadSetting(bad);
        }
        foreach (var member in _type.GetMembers().Where(IsSettingOutside))
        {
            string name = member.Name.TrimStart('_');
            Report(member.Locations[0], Errors.SettingElsewhere, _type.Name, $"{SymbolText.Short(TypeOf(member))} {(name.Length == 0 ? "value" : char.ToLowerInvariant(name[0]) + name.Substring(1))}");
        }
        return settings;

        void ReportBadSetting(IParameterSymbol p) => Report(p.Locations[0], Errors.BadSetting, _type.Name, p.Name, SymbolText.Short(p.Type));
    }

    /// <summary>The parameters after the class name.</summary>
    private IEnumerable<IParameterSymbol> Parameters => _type.InstanceConstructors.FirstOrDefault(c => c.DeclaringSyntaxReferences.Any(r => r.GetSyntax() is ClassDeclarationSyntax))?.Parameters ?? [];

    /// <summary>Finds what gets a value after the network is created and then takes part in its answers. A saved model does not have that value.</summary>
    private void CheckChangingMembers()
    {
        ISymbol[] candidates = [.. _family.SelectMany(t => t.GetMembers()).Where(m => !IsSettingOutside(m)
            && m is IFieldSymbol { IsReadOnly: false, IsConst: false, CanBeReferencedByName: true } or IPropertySymbol { SetMethod: not null, IsIndexer: false }
            // The numbers of a Weight are saved, and a Tensor means nothing outside its recording.
            && !_known.IsTensor(TypeOf(m)) && !TypeOf(m).Inherits(_known.Stored))];
        if (candidates.Length == 0) return;
        var code = new ComputingCode(_compilation, _known, _family, _cancel);
        foreach (var member in candidates)
        {
            bool own = member.ContainingType.Is(_type), required = own && member is IFieldSymbol { IsRequired: true } or IPropertySymbol { IsRequired: true };
            if (required || code.ReadOf(member) is not null && (code.IsSetByAMethod(member) || IsSetFromOutside(member)))
                Report(own ? member.Locations[0] : code.ReadOf(member)!, Errors.NotKept, member.Name, _type.Name);
        }
    }

    /// <summary>A number, text or true/false that 'new Net { Size = 3 }' can set.</summary>
    private static bool IsSettingOutside(ISymbol member) => IsSetFromOutside(member) && !member.IsStatic && Reader(TypeOf(member)) is not null && !IsNullable(TypeOf(member));
    internal static bool IsSetFromOutside(ISymbol member) => member switch
    {
        IFieldSymbol f => f.IsRequired || !f.IsReadOnly && !f.IsConst && IsOpen(f.DeclaredAccessibility),
        // What a property of another project does is not visible.
        IPropertySymbol p => p.IsRequired || p.SetMethod is { } set && IsOpen(p.DeclaredAccessibility) && IsOpen(set.DeclaredAccessibility) && (!p.Locations.Any(l => l.IsInSource) || p.KeepsItsValue()),
        _ => false
    };
    internal static ITypeSymbol TypeOf(ISymbol member) => member switch { IFieldSymbol f => f.Type, IPropertySymbol p => p.Type, _ => throw new System.InvalidOperationException() };
    private static bool IsOpen(Accessibility access) => access is Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal;
    private static bool IsNullable(ITypeSymbol type) => type.NullableAnnotation == NullableAnnotation.Annotated;
    private static string? ReaderOf(IParameterSymbol p) => p.RefKind != RefKind.None || IsNullable(p.Type) ? null : Reader(p.Type);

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
            if (_holders.Read(field.Type) is not { } holds) continue;
            if (holds == Holder.Unclear) { Report(member.Locations[0], Errors.CannotLookInside, member.Name, SymbolText.Short(field.Type)); continue; }
            string name = member.Name, access = "this." + SymbolText.Escape(name);
            if (property?.ExplicitInterfaceImplementations.FirstOrDefault() is { } promised)
                (name, access) = ($"({SymbolText.Of(promised.ContainingType).Replace("global::", "")}).{promised.Name}", $"(({SymbolText.Of(promised.ContainingType)})this).{SymbolText.Escape(promised.Name)}");
            parts.Add(new(name, access, holds));
        }
        return parts;
    }

    // ---- Hidden(x) for the field 'hidden'

    private List<LayerCall> ReadCalls()
    {
        var calls = new List<LayerCall>();
        // Also the layers that base classes share. 'hidden' goes before '_hidden', should a class have both.
        foreach (var field in _family.SelectMany(t => t.GetMembers()).OfType<IFieldSymbol>().OrderBy(f => f.Name[0] == '_')
            .Where(f => !f.IsStatic && f.CanBeReferencedByName && f.Type.Inherits(_known.Module) && (f.ContainingType.Is(_type) || _compilation.IsSymbolAccessibleWithin(f, _type))))
        {
            string method = Capitalize(field.Name.TrimStart('_'));
            if (method.Length == 0 || !char.IsUpper(method[0]) || method == _type.Name || calls.Any(c => c.Method == method) || IsTaken(method) || IsOwnerOfSomething(method)) continue;
            if (_known.Tensor.GetMembers(method).Any(m => m is IMethodSymbol { IsStatic: true, DeclaredAccessibility: Accessibility.Public }))
            {
                foreach (var use in Uses(method)) Report(use.GetLocation(), Errors.TwoMeanings, method, field.Name);
                continue;
            }
            foreach (var forward in Forwards((INamedTypeSymbol)field.Type))
                calls.Add(new(method, SymbolText.Of(forward.ReturnType), string.Join(", ", forward.Parameters.Select(SymbolText.Of)),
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

    /// <summary>With a method Math in the class, 'Math.Sqrt' would no longer mean the type.</summary>
    private bool IsOwnerOfSomething(string name) => _declarations.SelectMany(d => d.DescendantNodes()).OfType<IdentifierNameSyntax>().Any(n => n.Identifier.ValueText == name
        && (n.Parent is MemberAccessExpressionSyntax access && access.Expression == n || n.Parent is QualifiedNameSyntax qualified && qualified.Left == n));

    private IEnumerable<IdentifierNameSyntax> Uses(string method) => _declarations.SelectMany(d => d.DescendantNodes()).OfType<InvocationExpressionSyntax>()
        .Select(i => i.Expression).OfType<IdentifierNameSyntax>().Where(n => n.Identifier.ValueText == method);

    /// <summary>
    /// Every Forward of a layer that can be called from here, told by the Compute behind it where the build writes it
    /// now. An override does not count twice.
    /// </summary>
    private IEnumerable<IMethodSymbol> Forwards(INamedTypeSymbol layer)
    {
        IMethodSymbol[] found = [.. Family(layer).SelectMany(t => t.GetMembers("Forward").Concat(t.GetMembers("Compute"))).OfType<IMethodSymbol>()
            .Where(m => !m.IsStatic && !m.IsGenericMethod && !m.ReturnsByRef && !m.ReturnsByRefReadonly && (m.Name == "Forward"
                ? _compilation.IsSymbolAccessibleWithin(m, _type)
                // What the compiled layer of another project offers is already its Forward.
                : m.IsOverride ? _known.IsOfModule(m) : _known.NeedsForward(m) && m.Locations.Any(l => l.IsInSource) && (AccessOf(m) != "private" || m.ContainingType.Is(_type))))
            .GroupBy(m => string.Join(",", m.Parameters.Select(p => p.Type.ToDisplayString()))).Select(g => g.First())];
        return found.Length > 0 ? found : _known.Module.GetMembers("Forward").OfType<IMethodSymbol>().Where(m => _known.IsTensor(m.Parameters[0].Type));
    }

    private static string Capitalize(string name) => name.Length == 0 ? name : char.ToUpperInvariant(name[0]) + name.Substring(1);
}
