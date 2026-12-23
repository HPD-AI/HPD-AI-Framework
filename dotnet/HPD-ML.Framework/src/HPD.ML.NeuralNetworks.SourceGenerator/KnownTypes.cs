using System.Linq;
using Microsoft.CodeAnalysis;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>The types of the library that the build has to recognize.</summary>
internal sealed class KnownTypes
{
    public const string Library = "HPD.ML.NeuralNetworks";
    public INamedTypeSymbol Module { get; }
    public INamedTypeSymbol Stored { get; }
    public INamedTypeSymbol Tensor { get; }
    public INamedTypeSymbol Columns { get; }
    public INamedTypeSymbol Step { get; }
    public INamedTypeSymbol Optimizer { get; }

    private KnownTypes(INamedTypeSymbol module, INamedTypeSymbol stored, INamedTypeSymbol tensor, INamedTypeSymbol columns, INamedTypeSymbol step, INamedTypeSymbol optimizer)
        => (Module, Stored, Tensor, Columns, Step, Optimizer) = (module, stored, tensor, columns, step, optimizer);

    /// <summary>Null when the project does not use the library.</summary>
    public static KnownTypes? From(Compilation compilation)
    {
        INamedTypeSymbol? Get(string name) => compilation.GetTypeByMetadataName($"{Library}.{name}");
        return Get("Module") is { } module && Get("Stored") is { } stored && Get("Tensor") is { } tensor
            && Get("Columns") is { } columns && Get("Step") is { } step && Get("Optimizer") is { } optimizer
            ? new(module, stored, tensor, columns, step, optimizer) : null;
    }

    /// <summary>A layer, a network, a Weight or a State.</summary>
    public bool IsPart(ITypeSymbol? type) => type.Inherits(Module) || type.Inherits(Stored);
    public bool IsTensor(ITypeSymbol type) => type.Is(Tensor);
}

internal static class SymbolExtensions
{
    public static bool Is(this ISymbol? symbol, ISymbol? other) => SymbolEqualityComparer.Default.Equals(symbol, other);

    public static bool Inherits(this ITypeSymbol? type, INamedTypeSymbol ancestor)
    {
        for (; type is not null; type = type.BaseType) if (type.Is(ancestor)) return true;
        return false;
    }

    /// <summary>A property without code of its own, or with the 'field' keyword.</summary>
    public static bool KeepsItsValue(this IPropertySymbol property)
        => property.ContainingType.GetMembers().OfType<IFieldSymbol>().Any(f => f.AssociatedSymbol.Is(property));
}
