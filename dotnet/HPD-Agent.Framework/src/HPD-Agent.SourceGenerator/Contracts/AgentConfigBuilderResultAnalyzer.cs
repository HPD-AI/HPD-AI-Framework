using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace HPD.Agent.SourceGenerator;

/// <summary>
/// Reports a call whose <c>AgentConfig</c> result is discarded. An agent definition is immutable and its builders
/// (<c>WithOpenAI</c>, <c>WithCompaction</c>, <c>AddCapabilitySource</c>, ...) return a new definition, so a statement
/// such as <c>config.WithOpenAI("gpt-5");</c> changes nothing.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class AgentConfigBuilderResultAnalyzer : DiagnosticAnalyzer
{
    internal const string DiagnosticId = "HPDCFG008";

    private static readonly DiagnosticDescriptor Rule = new(
        DiagnosticId,
        "Agent definition builder result is discarded",
        "The result of '{0}' is a new agent definition and is discarded, so the call changes nothing; assign or return the result",
        "HPD.Configuration",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "AgentConfig is immutable. Its builder methods return a new definition and leave the one they were called on unchanged.");

    internal const string ImmutableCollectionDiagnosticId = "HPDCFG009";

    private static readonly DiagnosticDescriptor ImmutableCollectionRule = new(
        ImmutableCollectionDiagnosticId,
        "Immutable collection result is discarded",
        "The result of '{0}' is a new immutable collection and is discarded, so the call changes nothing; assign the result",
        "HPD.Configuration",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true,
        description: "Immutable collections are not changed by Add, Remove, SetItem and similar methods; they return a new collection.");

    /// <inheritdoc />
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => ImmutableArray.Create(Rule, ImmutableCollectionRule);

    /// <inheritdoc />
    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var agentConfig = start.Compilation.GetTypeByMetadataName("HPD.Agent.AgentConfig");
            if (agentConfig is null)
                return;
            start.RegisterOperationAction(operation =>
            {
                var statement = (IExpressionStatementOperation)operation.Operation;
                if (statement.Operation is not IInvocationOperation invocation)
                    return;
                var method = invocation.TargetMethod;
                if (SymbolEqualityComparer.Default.Equals(method.ReturnType, agentConfig))
                {
                    operation.ReportDiagnostic(Diagnostic.Create(Rule, invocation.Syntax.GetLocation(), method.Name));
                }
                else if (!method.IsStatic &&
                    method.ContainingType.ContainingNamespace.ToDisplayString() == "System.Collections.Immutable" &&
                    SymbolEqualityComparer.Default.Equals(method.ReturnType, method.ContainingType))
                {
                    operation.ReportDiagnostic(Diagnostic.Create(ImmutableCollectionRule, invocation.Syntax.GetLocation(), method.Name));
                }
            }, OperationKind.ExpressionStatement);
        });
    }
}
