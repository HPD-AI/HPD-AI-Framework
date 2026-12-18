using Microsoft.CodeAnalysis;
using System.Collections.Generic;

namespace HPD.Agent.SourceGenerator;

/// <summary>
/// Information about a middleware class discovered during source generation.
/// Captures all metadata needed to generate MiddlewareFactory entries.
/// </summary>
public class MiddlewareInfo
{
    /// <summary>
    /// The class name (identifier text).
    /// </summary>
    public string ClassName { get; set; } = "";

    /// <summary>
    /// Custom name from [Middleware(Name = "...")], if provided.
    /// </summary>
    public string? CustomName { get; set; }

    /// <summary>
    /// Effective name for registry lookup.
    /// Uses CustomName if provided, otherwise ClassName.
    /// </summary>
    public string EffectiveName => CustomName ?? ClassName;

    /// <summary>
    /// The namespace containing this middleware class.
    /// </summary>
    public string Namespace { get; set; } = "";

    /// <summary>
    /// Fully qualified type name (Namespace.ClassName).
    /// </summary>
    public string FullTypeName => string.IsNullOrEmpty(Namespace) ? ClassName : $"{Namespace}.{ClassName}";

    /// <summary>
    /// Whether the class has a parameterless constructor.
    /// </summary>
    public bool HasParameterlessConstructor { get; set; }

    /// <summary>
    /// Whether the class is publicly accessible (public and not nested in non-public).
    /// </summary>
    public bool IsPubliclyAccessible { get; set; }

    /// <summary>The configuration type <c>T</c> of the middleware's <c>IConfig&lt;T&gt;</c> parameter, if any.</summary>
    public INamedTypeSymbol? ConfigSymbol { get; set; }

    /// <summary>Whether a public constructor takes only the <c>IConfig&lt;T&gt;</c> handle.</summary>
    public bool HasConfigConstructor { get; set; }
    /// <summary>Whether the constructor takes the settings record directly rather than IConfig&lt;T&gt;.</summary>
    public bool ConfigIsPlain { get; set; }

    /// <summary>
    /// Whether this middleware requires DI (no parameterless or configuration constructor).
    /// </summary>
    public bool RequiresDI => !HasParameterlessConstructor && !HasConfigConstructor;

    /// <summary>
    /// Fully qualified names of the <c>[MiddlewareState]</c> types the middleware's code uses, in ordinal order.
    /// </summary>
    public List<string> StateTypes { get; set; } = new();

    /// <summary>
    /// Diagnostics collected during analysis.
    /// </summary>
    public List<Diagnostic> Diagnostics { get; set; } = new();
}
