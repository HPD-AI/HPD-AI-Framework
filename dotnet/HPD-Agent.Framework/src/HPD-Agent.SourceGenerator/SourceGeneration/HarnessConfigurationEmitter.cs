using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;

/// <summary>Finds a component's settings record and emits its contract holder; the record's own generated settings code does the reading, layering and schema.</summary>
internal static class HarnessConfigurationEmitter
{
    internal static INamedTypeSymbol? ConfigType(INamedTypeSymbol? owner)
    {
        var constructors = owner?.InstanceConstructors.Where(ctor => ctor.DeclaredAccessibility == Accessibility.Public).ToArray();
        if (constructors is not { Length: 1 }) return null;
        var types = constructors[0].Parameters.Select(ParameterConfig).OfType<INamedTypeSymbol>()
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default).ToArray();
        return types.SingleOrDefault(candidate => types.All(required => Assignable(candidate, required)));
    }
    /// <summary>Whether a middleware's settings record is the one of the harness that declares it, or a base of it: it then reads the harness's settings and has none of its own.</summary>
    internal static bool IsHarnessConfig(INamedTypeSymbol? harness, INamedTypeSymbol config) => ConfigType(harness) is { } own && Assignable(own, config);
    private static bool Assignable(INamedTypeSymbol candidate, INamedTypeSymbol required)
    {
        for (var type = candidate; type is not null; type = type.BaseType)
            if (SymbolEqualityComparer.Default.Equals(type, required)) return true;
        return false;
    }
    internal static string Name(INamedTypeSymbol type) => "global::HPD.Agent.Generated.HarnessSettings_" +
        new string(type.ToDisplayString().Select(character => char.IsLetterOrDigit(character) ? character : '_').ToArray());
    private static string TypeName(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
    private static List<IPropertySymbol> Properties(INamedTypeSymbol type)
    {
        var result = new List<IPropertySymbol>(); var names = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
            foreach (var property in current.GetMembers().OfType<IPropertySymbol>())
                if (!property.IsStatic && !property.IsIndexer && property.DeclaredAccessibility == Accessibility.Public && names.Add(property.Name)) result.Add(property);
        return result;
    }
    private static bool Nullable(ITypeSymbol type) => type is INamedTypeSymbol named && named.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
    private static ITypeSymbol Underlying(ITypeSymbol type) => Nullable(type) ? ((INamedTypeSymbol)type).TypeArguments[0] : type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);

    private const string AgentConfigAttribute = "HPD.Agent.AgentConfigAttribute";
    private static bool Has(ISymbol symbol, string attribute) => symbol.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() == attribute);

    /// <summary>The settings record a constructor parameter carries: <c>T</c> of <c>IConfig&lt;T&gt;</c>, or a plain [AgentConfig] record.</summary>
    internal static INamedTypeSymbol? ParameterConfig(IParameterSymbol parameter)
    {
        if (parameter.Type is INamedTypeSymbol { IsGenericType: true } generic && generic.OriginalDefinition.ToDisplayString() == "HPD.Agent.IConfig<T>")
            return generic.TypeArguments[0] as INamedTypeSymbol;
        return parameter.Type is INamedTypeSymbol named && Has(named, AgentConfigAttribute) ? named : null;
    }

    /// <summary>Whether the parameter takes the settings record directly (tier one) rather than <c>IConfig&lt;T&gt;</c>.</summary>
    internal static bool IsPlain(IParameterSymbol parameter) => ParameterConfig(parameter) is not null && !IsHandle(parameter);
    internal static bool IsHandle(IParameterSymbol parameter) =>
        parameter.Type is INamedTypeSymbol { IsGenericType: true } generic && generic.OriginalDefinition.ToDisplayString() == "HPD.Agent.IConfig<T>";

    /// <summary>Whether the record, or a nested group of it, has a member a run may change.</summary>
    internal static bool HasRunMembers(INamedTypeSymbol type) => HasRunMembers(type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));
    private static bool HasRunMembers(INamedTypeSymbol type, HashSet<ITypeSymbol> seen)
    {
        if (!seen.Add(type)) return false;
        foreach (var property in Properties(type))
        {
            if (Has(property, "HPD.Agent.RunConfigAttribute")) return true;
            if (Underlying(property.Type) is INamedTypeSymbol nested && Has(nested, AgentConfigAttribute) && HasRunMembers(nested, seen)) return true;
        }
        return false;
    }

    /// <summary>The diagnostic message when a component takes a settings record with run members plainly.</summary>
    internal static string PlainWithRunMembers(INamedTypeSymbol component, INamedTypeSymbol config) =>
        $"'{component.Name}' takes '{config.Name}' directly, but '{config.Name}' has [RunConfig] members that a run can change. " +
        $"Take IConfig<{config.Name}> and read config.For(context) at the point of use; AgentDefaults is for constructors, start and stop.";

    internal static string? Validate(INamedTypeSymbol root, IAssemblySymbol assembly)
    {
        if (!Has(root, AgentConfigAttribute) || !root.IsRecord || root.IsAbstract || root.IsValueType)
            return $"'{root}' must be a record marked [AgentConfig]";
        var visiting = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        string? Check(INamedTypeSymbol record)
        {
            if (!visiting.Add(record)) return null;
            foreach (var property in Properties(record))
            {
                if (Has(property, "HPD.Agent.ProcessLocalAttribute"))
                    return $"'{record.Name}.{property.Name}' is [ProcessLocal]; component configuration travels as JSON, so it cannot hold process-local members";
                if (Underlying(property.Type) is INamedTypeSymbol nested && Has(nested, AgentConfigAttribute) && Check(nested) is { } failure) return failure;
            }
            return null;
        }
        var error = Check(root);
        if (error is not null) return error;
        if (!root.InstanceConstructors.Any(ctor => ctor.DeclaredAccessibility == Accessibility.Public && ctor.Parameters.Length == 0) || Properties(root).Any(property => property.IsRequired))
            return $"'{root}' must supply a parameterless constructor without required members";
        return null;
    }

    /// <summary>Emits one contract holder per settings record. Reading, layering, resets, schema and presence all come from the record's own generated settings code.</summary>
    internal static string Generate(IEnumerable<INamedTypeSymbol> roots, IAssemblySymbol assembly)
    {
        var sb = new StringBuilder("// <auto-generated/>\n#nullable enable\n#pragma warning disable\nnamespace HPD.Agent.Generated {\n");
        foreach (var type in roots.Where(root => SymbolEqualityComparer.Default.Equals(root.ContainingAssembly, assembly)))
        {
            var fqn = TypeName(type); var holder = Name(type).Replace("global::HPD.Agent.Generated.", "");
            var validator = type.AllInterfaces.Any(value => value.ToDisplayString() == "HPD.Agent.IConfigValidator")
                ? "value => ((global::HPD.Agent.IConfigValidator)value).Validate()" : "";
            sb.AppendLine($"public static class {holder} {{ public static readonly global::HPD.Agent.ConfigContract<{fqn}> Contract = new({validator}); }}");
        }
        return sb.Append("}\n").ToString();
    }
    internal static string MiddlewareDefinitionName(string middlewareTypeName) =>
        // Encode the complete type name so distinct middleware cannot collide.
        "MiddlewareConfig_" + string.Concat(middlewareTypeName.Select(character => ((int)character).ToString("x4")));
}
