using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>
/// Warns about one mistake: a step is created before a loop and run in it, and the loop changes something that the step reads, such as a
/// learning rate. It looks at one method only, because what other methods do, and when, cannot be known here.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ChangedVariableAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; } = ImmutableArray.Create(Errors.ChangedInLoop);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start =>
        {
            if (KnownTypes.From(start.Compilation) is { } known)
                start.RegisterOperationAction(c => { if (c.Operation.Type.Is(known.Step)) Check(c, c.Operation); }, OperationKind.ObjectCreation);
        });
    }

    private static void Check(OperationAnalysisContext context, IOperation creation)
    {
        var root = creation;
        while (root.Parent is { } parent) root = parent;
        if (KeptIn(creation) is not { } step || BodyOf((IObjectCreationOperation)creation, root) is not { } body) return;

        var setInBody = SetIn(body);
        var changed = root.Descendants().OfType<ILoopOperation>()
            .Where(loop => !loop.Syntax.Span.Contains(creation.Syntax.Span) && Runs(loop, step))
            .Select(SetIn).Where(set => !set.Contains(step)).SelectMany(set => set).Where(path => !setInBody.Contains(path)).ToArray();
        foreach (var reads in body.Descendants().Where(o => o.Parent is not INameOfOperation).Select(o => (Path: Path.Of(o), o.Syntax)).Where(r => changed.Contains(r.Path)).GroupBy(r => r.Path))
        {
            var first = reads.OrderBy(r => r.Syntax.SpanStart).First().Syntax;
            context.ReportDiagnostic(Diagnostic.Create(Errors.ChangedInLoop, first.GetLocation(), first.ToString()));
        }
    }

    private static Path? KeptIn(IOperation creation) => creation.Parent switch
    {
        IVariableInitializerOperation { Parent: IVariableDeclaratorOperation d } => new([d.Symbol]),
        IAssignmentOperation a => Path.Of(a.Target),
        _ => null
    };

    /// <summary>The lambda of a step, written in place or kept in a variable first.</summary>
    private static IOperation? BodyOf(IObjectCreationOperation creation, IOperation root)
    {
        var given = creation.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 0)?.Value;
        if (given is ILocalReferenceOperation { Local: var local })
            given = root.Descendants().OfType<IVariableDeclaratorOperation>().FirstOrDefault(d => d.Symbol.Is(local))?.GetVariableInitializer()?.Value;
        return (given as IDelegateCreationOperation)?.Target as IAnonymousFunctionOperation;
    }

    private static bool Runs(IOperation loop, Path step)
        => loop.Descendants().OfType<IInvocationOperation>().Any(i => i.TargetMethod.Name == "Run" && step.Equals(Path.Of(i.Instance)));

    private static HashSet<Path?> SetIn(IOperation code) => [.. code.Descendants().SelectMany(o => o switch
    {
        IIncrementOrDecrementOperation i => [i.Target],
        IDeconstructionAssignmentOperation { Target: ITupleOperation tuple } => tuple.Elements,
        IAssignmentOperation a => [a.Target],
        _ => ImmutableArray<IOperation>.Empty
    }).Select(Path.Of).Where(p => p is not null)];

    /// <summary>A variable, or something reached from one: rate, options.Rate, rates[0]. The last one stands for every place in 'rates'.</summary>
    private sealed record Path(Many<ISymbol?> Names)
    {
        public static Path? Of(IOperation? operation) => operation switch
        {
            ILocalReferenceOperation l => new([l.Local]),
            IParameterReferenceOperation p => new([p.Parameter]),
            IMemberReferenceOperation { Member: IFieldSymbol or IPropertySymbol { IsIndexer: false } } m => m.Instance is null or IInstanceReferenceOperation
                ? new([m.Member]) : Of(m.Instance) is { } owner ? new([.. owner.Names, m.Member]) : null,
            IArrayElementReferenceOperation { ArrayReference: var array } => Of(array) is { } all ? new([.. all.Names, null]) : null,
            _ => null
        };
    }
}
