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

    private KnownTypes(INamedTypeSymbol module, INamedTypeSymbol stored, INamedTypeSymbol tensor, INamedTypeSymbol columns, INamedTypeSymbol step)
        => (Module, Stored, Tensor, Columns, Step) = (module, stored, tensor, columns, step);

    /// <summary>Null when the project does not use the library.</summary>
    public static KnownTypes? From(Compilation compilation)
    {
        INamedTypeSymbol? Get(string name) => compilation.GetTypeByMetadataName($"{Library}.{name}");
        return Get("Module") is { } module && Get("Stored") is { } stored && Get("Tensor") is { } tensor
            && Get("Columns") is { } columns && Get("Step") is { } step
            ? new(module, stored, tensor, columns, step) : null;
    }

    /// <summary>A layer, a network, a Weight or a State.</summary>
    public bool IsPart(ITypeSymbol? type) => type.Inherits(Module) || type.Inherits(Stored);
    public bool IsTensor(ITypeSymbol type) => type.Is(Tensor);

    /// <summary>A Compute(Tensor x) or Compute(Columns columns): the ones that Module.Forward already calls.</summary>
    public bool IsOfModule(IMethodSymbol method) => method.Parameters.Length == 1 && (IsTensor(method.Parameters[0].Type) || method.Parameters[0].Type.Is(Columns));

    /// <summary>A Compute with inputs of its own, which gets a Forward written around it. An override has the one of what it overrides.</summary>
    public bool NeedsForward(IMethodSymbol method) => method is { Name: "Compute", MethodKind: MethodKind.Ordinary, IsStatic: false, IsOverride: false } && !IsOfModule(method);

    /// <summary>Code that takes or gives a Tensor describes a computation, and runs again for every new input shape.</summary>
    public bool Computes(ISymbol? code) => code switch
    {
        IMethodSymbol method => IsComputed(method.ReturnType) || method.Parameters.Any(p => IsComputed(p.Type)),
        IPropertySymbol property => IsComputed(property.Type),
        _ => false
    };
    private bool IsComputed(ITypeSymbol type) => IsTensor(type) || type.Is(Columns) || type is IArrayTypeSymbol array && IsComputed(array.ElementType);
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
