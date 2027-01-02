using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

/// <summary>Finds harnesses that work past the agent's environment, and those that use it and do not say so.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class HarnessEnvironmentAnalyzer : DiagnosticAnalyzer
{
    /// <summary>
    /// A warning in a harness that uses the environment, and a hint in the editor in another: that one may mean the application's computer, as
    /// one that reads the application's own data does.
    /// </summary>
    private static readonly DiagnosticDescriptor Host = new(
        "HPDENV001",
        "A harness works on the application's computer",
        "'{0}' works on the application's computer, which need not be where the agent works, and keeps to none of the agent's limits. Use context.Environment, such as {1}.",
        "HPD.Environment",
        DiagnosticSeverity.Warning,
        true);

    private static readonly DiagnosticDescriptor Undeclared = new(
        "HPDENV002",
        "A harness does not say that it uses the environment",
        "'{0}' uses the agent's environment, but has no [UsesEnvironment]. An agent gets no environment for it, and it works only beside another harness that has it. Say what it needs: [UsesEnvironment(EnvironmentFeatureIds.Files)], or Optional when it also works without.",
        "HPD.Environment",
        DiagnosticSeverity.Warning,
        true);

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = [Host, Undeclared];

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(static start =>
        {
            if (start.Compilation.GetTypeByMetadataName("HPD.Agent.UsesEnvironmentAttribute") is not { } uses ||
                start.Compilation.GetTypeByMetadataName("HPD.Agent.Middleware.FunctionExecutionContext") is not { } execution)
                return;
            var names = new Names(
                uses,
                execution,
                start.Compilation.GetTypeByMetadataName("AIFunctionAttribute"),
                start.Compilation.GetTypeByMetadataName("AIFunctionAttribute`1"));
            start.RegisterOperationAction(operation => Look(operation, names),
                OperationKind.Invocation, OperationKind.MethodReference, OperationKind.ObjectCreation, OperationKind.PropertyReference);
        });
    }

    private sealed class Names(INamedTypeSymbol uses, INamedTypeSymbol execution, params INamedTypeSymbol?[] functions)
    {
        internal INamedTypeSymbol Execution => execution;

        internal bool Declares(INamedTypeSymbol type) => WithBases(type).Any(declaration => declaration.GetAttributes()
            .Any(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, uses)));

        private bool HasFunctions(INamedTypeSymbol type) => WithBases(type).Any(declaration => declaration.GetMembers().OfType<IMethodSymbol>()
            .Any(method => method.GetAttributes().Any(attribute => functions.Any(function =>
                function is not null && SymbolEqualityComparer.Default.Equals(attribute.AttributeClass?.OriginalDefinition, function)))));

        /// <summary>The harness the code belongs to, which may be in a class inside it; null when it belongs to none.</summary>
        internal INamedTypeSymbol? HarnessOf(ISymbol symbol)
        {
            for (var type = symbol as INamedTypeSymbol ?? symbol.ContainingType; type is not null; type = type.ContainingType)
                if (Declares(type) || HasFunctions(type))
                    return type;
            return null;
        }

        private static IEnumerable<INamedTypeSymbol> WithBases(INamedTypeSymbol type)
        {
            for (var declaration = type; declaration is not null; declaration = declaration.BaseType)
                yield return declaration;
        }
    }

    private static void Look(OperationAnalysisContext context, Names names)
    {
        var (member, instead) = context.Operation switch
        {
            IInvocationOperation call => OnHost(call.TargetMethod),
            IMethodReferenceOperation method => OnHost(method.Method),
            IObjectCreationOperation { Constructor: { } constructor } => OpensFile(constructor),
            _ => default,
        };
        if (member is not null)
        {
            if (names.HarnessOf(context.ContainingSymbol) is { } harness)
                context.ReportDiagnostic(Diagnostic.Create(Host, context.Operation.Syntax.GetLocation(),
                    names.Declares(harness) ? DiagnosticSeverity.Warning : DiagnosticSeverity.Info, null, null, member, instead));
            return;
        }

        var used = context.Operation switch
        {
            IInvocationOperation { TargetMethod: { Name: "TryGetEnvironment" } method } => method.ContainingType,
            IPropertyReferenceOperation { Property: { Name: "Environment" } property } => property.ContainingType,
            _ => null,
        };
        // What an abstract one needs, the harness made from it can say.
        if (SymbolEqualityComparer.Default.Equals(used, names.Execution) &&
            names.HarnessOf(context.ContainingSymbol) is { IsAbstract: false } user && !names.Declares(user))
            context.ReportDiagnostic(Diagnostic.Create(Undeclared, context.Operation.Syntax.GetLocation(), user.Name));
    }

    private static (string? Member, string Instead) OnHost(IMethodSymbol method) => method.ContainingType?.ToDisplayString() switch
    {
        "System.IO.File" => ($"File.{method.Name}", "ReadTextAsync, WriteTextAsync or EditTextAsync"),
        "System.IO.Directory" => ($"Directory.{method.Name}", "ListAsync or SearchAsync"),
        "System.Diagnostics.Process" when method.Name == "Start" => ("Process.Start", "RunAsync or StartAsync"),
        _ => default,
    };

    private static (string? Member, string Instead) OpensFile(IMethodSymbol constructor) => constructor.ContainingType.ToDisplayString() switch
    {
        "System.IO.FileStream" or "System.IO.FileInfo" or "System.IO.DirectoryInfo" => ($"new {constructor.ContainingType.Name}", "ReadTextAsync, WriteTextAsync or ListAsync"),
        "System.IO.StreamReader" or "System.IO.StreamWriter" when constructor.Parameters.FirstOrDefault()?.Type.SpecialType == SpecialType.System_String =>
            ($"new {constructor.ContainingType.Name}", "ReadTextAsync or WriteTextAsync"),
        _ => default,
    };
}
