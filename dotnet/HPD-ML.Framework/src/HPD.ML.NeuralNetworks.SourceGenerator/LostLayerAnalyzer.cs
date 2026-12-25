using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>Finds layers and weights that are created where no network can keep them.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class LostLayerAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Errors.CreatedWhileComputing);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start =>
        {
            if (KnownTypes.From(start.Compilation) is not { } known) return;
            start.RegisterOperationAction(c =>
            {
                if (known.IsPart(c.Operation.Type) && (IsUsedAtOnce(c.Operation, c.ContainingSymbol, known) || Computes(c.Operation, c.ContainingSymbol, known)))
                    c.ReportDiagnostic(Diagnostic.Create(Errors.CreatedWhileComputing, c.Operation.Syntax.GetLocation(), SymbolText.Short(c.Operation.Type!)));
            }, OperationKind.ObjectCreation);
        });
    }

    private static bool Computes(IOperation creation, ISymbol member, KnownTypes known)
    {
        for (var o = creation.Parent; o is not null; o = o.Parent)
            if (o is IAnonymousFunctionOperation { Symbol: var lambda } && known.Computes(lambda) || o is ILocalFunctionOperation { Symbol: var local } && known.Computes(local)) return true;
        return member switch
        {
            // A property without a value of its own runs its code at every use.
            IMethodSymbol { AssociatedSymbol: IPropertySymbol property } => !property.IsStatic && property.ContainingType.Inherits(known.Module) && !property.KeepsItsValue(),
            IMethodSymbol method => known.Computes(method),
            _ => false
        };
    }

    /// <summary>'Func&lt;Tensor, Tensor&gt; f = new Dense(3).Forward;' as a field keeps the function, and nothing shows that there is a layer behind it.</summary>
    private static bool IsUsedAtOnce(IOperation creation, ISymbol member, KnownTypes known) => member is IFieldSymbol or IPropertySymbol
        && member.ContainingType.Inherits(known.Module)
        && creation.Parent is IMethodReferenceOperation { Instance: var instance } && instance == creation;
}
