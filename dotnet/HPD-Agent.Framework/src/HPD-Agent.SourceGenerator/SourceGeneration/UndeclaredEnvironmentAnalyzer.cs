using System.Collections.Concurrent;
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
    private const string Id = "HPDENV002", Title = "A harness does not say that it uses the environment", Category = "HPD.Agent.Environment", Message =
        "'{0}' uses the agent's environment and has no [UsesEnvironment]. An agent gets no environment for it, so it works only beside another harness that has it. Say what it needs, such as [UsesEnvironment(EnvironmentFeatureIds.Files)], or Optional when it also works without.";

    private static readonly DiagnosticDescriptor Rule = new(Id, Title, Message, Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    /// <summary>For a harness that uses it in an abstract base: both have to be read first.</summary>
    private static readonly DiagnosticDescriptor Inherited =
        new(Id, Title, Message, Category, DiagnosticSeverity.Warning, isEnabledByDefault: true, customTags: WellKnownDiagnosticTags.CompilationEnd);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Rule, Inherited);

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
            var users = new ConcurrentDictionary<INamedTypeSymbol, bool>(SymbolEqualityComparer.Default);
            var made = new ConcurrentBag<INamedTypeSymbol>();
            start.RegisterOperationAction(
                operation => Analyze(operation, uses, execution, functions, users), OperationKind.Invocation, OperationKind.PropertyReference);
            start.RegisterSymbolAction(symbol =>
            {
                if (symbol.Symbol is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, BaseType.IsAbstract: true } type && !WithBases(type).Any(declaration => Has(declaration, uses)))
                    made.Add(type);
            }, SymbolKind.NamedType);
            start.RegisterCompilationEndAction(end =>
            {
                foreach (var type in made)
                    if (WithBases(type).Any(declaration => users.ContainsKey(declaration.OriginalDefinition)))
                        end.ReportDiagnostic(Diagnostic.Create(Inherited, type.Locations.FirstOrDefault(), type.Name));
            });
        });
    }

    private static void Analyze(OperationAnalysisContext context, INamedTypeSymbol uses, INamedTypeSymbol execution, INamedTypeSymbol[] functions,
        ConcurrentDictionary<INamedTypeSymbol, bool> users)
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
            // The attribute of a class inside it says nothing of the harness.
            if (!WithBases(type).Any(declaration => declaration.GetMembers().OfType<IMethodSymbol>().Any(method => functions.Any(function => Has(method, function)))))
                continue;
            if (WithBases(type).Any(declaration => Has(declaration, uses)))
                return;
            // What an abstract one needs, the harness made from it can say.
            if (type.IsAbstract)
                users[type.OriginalDefinition] = true;
            else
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
