using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>
/// Finds the ways around Module.Forward, which opens the call of a module around its Compute: calling a Compute
/// directly, and a Forward of one's own.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ScopeAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Errors.ComputeCalled, Errors.OwnForward);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start =>
        {
            if (KnownTypes.From(start.Compilation) is not { } known) return;

            start.RegisterOperationAction(c =>
            {
                var (method, instance) = c.Operation switch
                {
                    IInvocationOperation call => (call.TargetMethod, call.Instance),
                    IMethodReferenceOperation reference => (reference.Method, reference.Instance),
                    _ => (null, null)
                };
                if (method is not { Name: "Compute", IsStatic: false } || !method.ContainingType.Inherits(known.Module)) return;
                if (IsItself(instance) && MayCallItsOwn(c.ContainingSymbol, known)) return;
                c.ReportDiagnostic(Diagnostic.Create(Errors.ComputeCalled, c.Operation.Syntax.GetLocation(), SymbolText.Short(instance?.Type ?? method.ContainingType)));
            }, OperationKind.Invocation, OperationKind.MethodReference);

            start.RegisterSymbolAction(c =>
            {
                var method = (IMethodSymbol)c.Symbol;
                bool promised = method.ExplicitInterfaceImplementations.Any(i => i.Name == "Forward");
                if (method.IsStatic || !promised && (method.Name != "Forward" || method.DeclaredAccessibility == Accessibility.Private)) return;
                if (method.ContainingType.Is(known.Module) || !method.ContainingType.Inherits(known.Module)) return;
                c.ReportDiagnostic(Diagnostic.Create(Errors.OwnForward, method.Locations[0], method.ContainingType.Name));
            }, SymbolKind.Method);
        });
    }

    /// <summary>this or base, and not another module of the same class.</summary>
    private static bool IsItself(IOperation? instance)
    {
        while (instance is IConversionOperation conversion) instance = conversion.Operand;
        return instance is IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance };
    }

    /// <summary>
    /// Whether this code runs inside the call of its module: a Compute, and the methods of the class that it can use as
    /// helpers. Not a training step, a loss or what others can call.
    /// </summary>
    private static bool MayCallItsOwn(ISymbol member, KnownTypes known)
    {
        // A Forward of one's own is reported itself.
        if (member.Name is "Compute" or "Forward") return true;
        if (member is IMethodSymbol { IsOverride: true, Name: "TrainStep" or "Loss" }) return false;
        return member.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal;
    }
}
