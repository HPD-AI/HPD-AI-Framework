using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

/// <summary>
/// Warns when a harness uses the agent's environment and has no <c>[UsesEnvironment]</c>. It looks at a class with functions for a model, its own
/// or a base class's, and at the types inside it. What is handed the context elsewhere is not followed.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UndeclaredEnvironmentAnalyzer : DiagnosticAnalyzer
{
    private static readonly DiagnosticDescriptor Rule = new(
        "HPDENV002",
        "A harness does not say that it uses the environment",
        "'{0}' uses the agent's environment and has no [UsesEnvironment]. An agent gets no environment for it, so it works only beside another harness that has it. Say what it needs, such as [UsesEnvironment(EnvironmentFeatureIds.Files)], or Optional when it also works without.",
        "HPD.Agent.Environment",
        DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Rule);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(static start =>
        {
            if (start.Compilation.GetTypeByMetadataName("HPD.Agent.UsesEnvironmentAttribute") is not { } uses ||
                start.Compilation.GetTypeByMetadataName("HPD.Agent.Middleware.FunctionExecutionContext") is not { } execution)
                return;
            // These two have no namespace.
            var functions = new[] { "AIFunctionAttribute", "AIFunctionAttribute`1" }.Select(start.Compilation.GetTypeByMetadataName).OfType<INamedTypeSymbol>().ToArray();
            start.RegisterOperationAction(operation => Analyze(operation, uses, execution, functions), OperationKind.Invocation, OperationKind.PropertyReference);
        });
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol uses, INamedTypeSymbol execution, INamedTypeSymbol[] functions)
    {
        var used = context.Operation switch
        {
            IInvocationOperation { TargetMethod: { Name: "TryGetEnvironment" } method } => method.ContainingType,
            IPropertyReferenceOperation { Property: { Name: "Environment" } property } => property.ContainingType,
            _ => null
        };
        if (!SymbolEqualityComparer.Default.Equals(used, execution))
            return;

        for (var type = context.ContainingSymbol.ContainingType; type is not null; type = type.ContainingType)
        {
            if (WithBases(type).Any(declaration => Has(declaration, uses)))
                return;
            if (!WithBases(type).Any(declaration => declaration.GetMembers().OfType<IMethodSymbol>().Any(method => functions.Any(function => Has(method, function)))))
                continue;
            // What an abstract one needs, the harness made from it can say.
            if (!type.IsAbstract)
                context.ReportDiagnostic(Diagnostic.Create(Rule, context.Operation.Syntax.GetLocation(), type.Name));
            return;
        }
    }

    private static bool Has(ISymbol symbol, INamedTypeSymbol attribute) =>
        symbol.GetAttributes().Any(data => SymbolEqualityComparer.Default.Equals(data.AttributeClass?.OriginalDefinition, attribute));

    private static IEnumerable<INamedTypeSymbol> WithBases(INamedTypeSymbol type)
    {
        for (var declaration = type; declaration is not null; declaration = declaration.BaseType)
            yield return declaration;
    }
}
