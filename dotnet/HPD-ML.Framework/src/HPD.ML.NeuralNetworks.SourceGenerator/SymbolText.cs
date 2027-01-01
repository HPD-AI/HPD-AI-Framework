using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>Writes symbols as C# that means the same in every file.</summary>
internal static class SymbolText
{
    private static readonly SymbolDisplayFormat Parameter = SymbolDisplayFormat.FullyQualifiedFormat
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName | SymbolDisplayParameterOptions.IncludeParamsRefOut);
    private static readonly SymbolDisplayFormat InNamespace = SymbolDisplayFormat.FullyQualifiedFormat
        .WithGlobalNamespaceStyle(SymbolDisplayGlobalNamespaceStyle.Omitted);

    public static string Escape(string name) => SyntaxFacts.GetKeywordKind(name) == SyntaxKind.None && SyntaxFacts.GetContextualKeywordKind(name) == SyntaxKind.None ? name : "@" + name;
    public static string Of(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    public static string Of(INamespaceSymbol place) => place.ToDisplayString(InNamespace);
    /// <summary>What Type.FullName gives.</summary>
    public static string WhenRunning(INamedTypeSymbol type)
    {
        string name = type.MetadataName;
        for (var place = type.ContainingNamespace; !place.IsGlobalNamespace; place = place.ContainingNamespace) name = place.Name + "." + name;
        return name;
    }
    /// <summary>For people: int? and Dense, not System.Nullable and global::HPD.ML...</summary>
    public static string Short(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);

    public static string Of(IParameterSymbol parameter) => parameter.ToDisplayString(Parameter) + (parameter.HasExplicitDefaultValue ? " = " + Default(parameter) : "");

    private static string Default(IParameterSymbol parameter)
    {
        if (parameter.ExplicitDefaultValue is not { } value) return "default";
        string text = SymbolDisplay.FormatPrimitive(value, quoteStrings: true, useHexadecimalNumbers: false)!;
        return value switch
        {
            float f => float.IsNaN(f) ? "float.NaN" : float.IsInfinity(f) ? $"{(f < 0 ? "-" : "")}float.PositiveInfinity" : text + "f",
            double d => double.IsNaN(d) ? "double.NaN" : double.IsInfinity(d) ? $"{(d < 0 ? "-" : "")}double.PositiveInfinity" : text + "d",
            decimal => text + "m",
            // An enum is given as its number.
            _ => EnumOf(parameter.Type) is { } type ? $"({Of(type)})({text})" : text
        };
    }

    private static ITypeSymbol? EnumOf(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable) type = nullable.TypeArguments[0];
        return type.TypeKind == TypeKind.Enum ? type : null;
    }

    /// <summary>The 'where' of a type parameter, with a space in front, or nothing.</summary>
    public static string Constraints(ITypeParameterSymbol type)
    {
        var all = new System.Collections.Generic.List<string>();
        if (type.HasUnmanagedTypeConstraint) all.Add("unmanaged");
        else if (type.HasValueTypeConstraint) all.Add("struct");
        if (type.HasReferenceTypeConstraint) all.Add("class");
        if (type.HasNotNullConstraint) all.Add("notnull");
        all.AddRange(type.ConstraintTypes.Select(Of));
        if (type.HasConstructorConstraint) all.Add("new()");
        if (type.AllowsRefLikeType) all.Add("allows ref struct");
        return all.Count == 0 ? "" : $" where {Escape(type.Name)} : {string.Join(", ", all)}";
    }

    public static string Argument(IParameterSymbol parameter) => parameter.RefKind switch
    {
        RefKind.Ref => "ref ", RefKind.Out => "out ", RefKind.In or RefKind.RefReadOnlyParameter => "in ", _ => ""
    } + Escape(parameter.Name);
}
