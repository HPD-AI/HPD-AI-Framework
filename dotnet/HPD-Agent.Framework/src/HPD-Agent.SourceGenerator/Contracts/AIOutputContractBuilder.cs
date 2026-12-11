using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;

namespace HPD.Agent.SourceGenerator.Contracts;

/// <summary>
/// Builds the declared output schema of a source-generated AI function from its return type.
/// </summary>
internal static class AIOutputContractBuilder
{
    private static readonly string[] OpaqueResultTypes =
    [
        "Microsoft.Extensions.AI.AIContent",
        "HPD.Agent.ToolResultPayload",
        "HPD.Agent.ClientTools.IToolResultContent",
        "System.Exception"
    ];

    /// <summary>
    /// Returns the canonical output schema, or <see langword="null"/> when the function returns no value
    /// or its result shape cannot be declared. The latter reports an info diagnostic.
    /// </summary>
    /// <param name="returnType">The declared return type.</param>
    /// <param name="functionName">The model-facing function name.</param>
    /// <param name="location">The location for diagnostics.</param>
    /// <param name="diagnostics">Receives the info diagnostic when no shape can be declared.</param>
    public static string? Build(ITypeSymbol returnType, string functionName, Location location, List<Diagnostic> diagnostics)
    {
        if (!TryUnwrapResult(returnType, out var resultType))
            return null;

        string? reason = null;
        if (resultType.SpecialType is SpecialType.System_Object || resultType.TypeKind is TypeKind.Dynamic)
            reason = $"it returns '{Display(resultType)}', whose shape is known only when it runs";
        else if (IsOpaqueResult(resultType))
            reason = $"it returns '{Display(resultType)}', which is published as content rather than a JSON value";

        AIContractNode? contract = null;
        if (reason is null)
        {
            var analysis = AIContractAnalyzer.AnalyzeOutput(resultType, functionName, location);
            contract = analysis.Contract;
            if (contract is null)
                reason = analysis.Diagnostics.FirstOrDefault()?.GetMessage() ?? $"'{Display(resultType)}' cannot be described";
            else if (contract is JsonValueContractNode)
                reason = $"it returns '{Display(resultType)}', whose shape is known only when it runs";
        }

        if (reason is not null)
        {
            diagnostics.Add(Diagnostic.Create(
                AIContractDiagnosticDescriptors.OutputContractUnavailable,
                location,
                functionName,
                reason));
            return null;
        }

        return AICanonicalSchemaEmitter.EmitRoot(contract!);
    }

    /// <summary>Unwraps Task&lt;T&gt; and ValueTask&lt;T&gt;; returns false for void, Task and ValueTask.</summary>
    public static bool TryUnwrapResult(ITypeSymbol returnType, out ITypeSymbol resultType)
    {
        resultType = returnType;
        if (returnType.SpecialType is SpecialType.System_Void)
            return false;
        if (returnType is INamedTypeSymbol named &&
            named.ContainingNamespace?.ToDisplayString() == "System.Threading.Tasks" &&
            named.Name is "Task" or "ValueTask")
        {
            if (named.TypeArguments.Length != 1)
                return false;
            resultType = named.TypeArguments[0];
        }

        return true;
    }

    private static bool IsOpaqueResult(ITypeSymbol type)
    {
        if (Matches(type))
            return true;
        return type is INamedTypeSymbol named && new[] { named }.Concat(named.AllInterfaces).Any(candidate =>
            candidate.TypeArguments.Length == 1 &&
            candidate.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.IEnumerable<T>" &&
            Matches(candidate.TypeArguments[0]));

        static bool Matches(ITypeSymbol candidate)
        {
            for (var current = candidate; current is not null; current = current.BaseType)
            {
                if (OpaqueResultTypes.Contains(Display(current)))
                    return true;
            }
            return candidate.AllInterfaces.Any(static item => OpaqueResultTypes.Contains(Display(item)));
        }
    }

    private static string Display(ITypeSymbol type) =>
        type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
}
