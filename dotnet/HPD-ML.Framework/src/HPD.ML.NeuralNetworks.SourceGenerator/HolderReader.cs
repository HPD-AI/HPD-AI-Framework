using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>Decides how the layers and weights inside a type can be found.</summary>
internal sealed class HolderReader(KnownTypes known)
{
    /// <summary>Null when the type has nothing to do with layers.</summary>
    public Holder? Read(ITypeSymbol type)
    {
        if (known.IsPart(type)) return Holder.One;
        if (type is IArrayTypeSymbol array) return Wrap(HolderKind.List, Read(array.ElementType));
        if (type.TypeKind == TypeKind.Dynamic || type.SpecialType == SpecialType.System_Object) return Holder.Perhaps;
        if (type is not INamedTypeSymbol named) return null;
        if (named.IsTupleType) return ReadTuple(named);
        // A class of the project can hold more than the list it inherits from.
        if (!named.Locations.Any(l => l.IsInSource))
        {
            if (Implements(named, "System.Collections.Generic.IDictionary<TKey, TValue>", "System.Collections.Generic.IReadOnlyDictionary<TKey, TValue>") is { } dictionary)
                return !HasPlainName(dictionary.TypeArguments[0]) ? Contains(dictionary) ? Holder.Unclear : null
                    : Wrap(HolderKind.Dictionary, Read(dictionary.TypeArguments[1]));
            // Only collections with an order that stays the same: a set could mix up the weights when a model is loaded.
            if (Implements(named, "System.Collections.Generic.IList<T>", "System.Collections.Generic.IReadOnlyList<T>") is { } list)
                return Wrap(HolderKind.List, Read(list.TypeArguments[0]));
            // ArrayList, Array, IEnumerable<object>: only the program itself can see what is in there.
            var elements = Implements(named, "System.Collections.Generic.IEnumerable<T>");
            if (elements is null ? Implements(named, "System.Collections.IEnumerable") is not null : elements.TypeArguments[0].SpecialType == SpecialType.System_Object)
                return Holder.Perhaps;
        }
        if (Contains(named)) return Holder.Unclear;
        string place = named.ContainingNamespace?.ToDisplayString() ?? "";
        return named.TypeKind == TypeKind.Interface && place != "System" && !place.StartsWith("System.") ? Holder.Perhaps : null;
    }

    private Holder? ReadTuple(INamedTypeSymbol tuple)
    {
        var parts = new List<Part>();
        foreach (var element in tuple.TupleElements)
        {
            var inside = Read(element.Type);
            if (inside == Holder.Unclear) return inside;
            if (inside is not null) parts.Add(new(element.Name, SymbolText.Escape(element.Name), inside));
        }
        return parts.Count == 0 ? null : new(HolderKind.Tuple, [.. parts]);
    }

    private static Holder? Wrap(HolderKind kind, Holder? inside)
        => inside is null || inside == Holder.Unclear ? inside : new(kind, [new("", "", inside)]);

    private static bool HasPlainName(ITypeSymbol key) => key.SpecialType != SpecialType.None && key.SpecialType != SpecialType.System_Object || key.TypeKind == TypeKind.Enum;

    private static INamedTypeSymbol? Implements(INamedTypeSymbol type, params string[] interfaces)
        => type.AllInterfaces.Prepend(type).FirstOrDefault(i => interfaces.Contains(i.OriginalDefinition.ToDisplayString()));

    /// <summary>Whether a value of this type surely has a place for layers or weights.</summary>
    public bool Contains(ITypeSymbol type) => Contains(type, new(SymbolEqualityComparer.Default));

    private bool Contains(ITypeSymbol type, HashSet<ISymbol> seen)
    {
        if (known.IsPart(type)) return true;
        if (type is IArrayTypeSymbol array) return Contains(array.ElementType, seen);
        if (type is not INamedTypeSymbol named || !seen.Add(named)) return false;
        if (named.DelegateInvokeMethod is { } method) return Contains(method.ReturnType, seen);
        if (named.TypeArguments.Any(t => Contains(t, seen))) return true;
        if (named.BaseType is { } ancestor && Contains(ancestor, seen)) return true;
        // Private fields of other projects are not visible here, but their public properties are.
        return IsOwn(named) && named.TypeKind is TypeKind.Class or TypeKind.Struct && named.GetMembers().Any(m => !m.IsStatic && m switch
        {
            IFieldSymbol field => Contains(field.Type, seen),
            IPropertySymbol property => !m.Locations.Any(l => l.IsInSource) && Contains(property.Type, seen),
            _ => false
        });
    }

    /// <summary>Written in this project, or in another one that uses the library.</summary>
    private bool IsOwn(INamedTypeSymbol type) => type.Locations.Any(l => l.IsInSource)
        || type.ContainingModule is { } module && module.ReferencedAssemblies.Any(a => a.Name == known.Module.ContainingAssembly.Name);
}
