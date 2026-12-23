using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>
/// Warns when recorded code reads an ordinary variable that changes later, such as a learning rate that a loop lowers.
/// It would rather miss a case than warn about correct code. In one method it follows the order in which the code runs.
/// Across methods it only counts changes that build on the old value (rate *= 0.9f), because a plain assignment is often a first value.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ChangedVariableAnalyzer : DiagnosticAnalyzer
{
    private static readonly string[] Recorded = ["Forward", "Loss", "TrainStep", "Next"];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics { get; }
        = ImmutableArray.Create(Errors.ChangedInStep, Errors.ChangedInNetwork, Errors.ChangedInOptimizer);

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(start =>
        {
            if (KnownTypes.From(start.Compilation) is { } known) start.RegisterSymbolStartAction(c => Start(c, known), SymbolKind.NamedType);
        });
    }

    /// <summary>A place in recorded code that reads a field, and the message for it should the field change.</summary>
    private sealed record Read(ISymbol Variable, Location Place, ISymbol Method, DiagnosticDescriptor Rule, bool AlsoChangedHere);

    private static void Start(SymbolStartAnalysisContext context, KnownTypes known)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        var reads = new ConcurrentBag<Read>();
        var changes = new ConcurrentBag<(ISymbol Variable, ISymbol Method)>();

        context.RegisterOperationAction(c =>
        {
            if (c.ContainingSymbol is not IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } && c.ContainingSymbol.ContainingType.Is(type)
                && Variables.ChangedBy(c.Operation) is { } target && Variables.BuildsOnOldValue(c.Operation, target.Variable) && Variables.IsField(target.Variable, c.ContainingSymbol))
                changes.Add((target.Variable, c.ContainingSymbol));
        }, OperationKind.Increment, OperationKind.Decrement, OperationKind.CompoundAssignment, OperationKind.SimpleAssignment);

        bool isNetwork = type.Inherits(known.Module);
        if (isNetwork || type.Inherits(known.Optimizer))
            context.RegisterOperationAction(c =>
            {
                if (c.ContainingSymbol is IMethodSymbol { IsOverride: true } method && method.ContainingType.Is(type) && Recorded.Contains(method.Name)
                    && Variables.ReadBy(c.Operation) is { } variable && Variables.IsField(variable, method) && Variables.TypeOf(variable) is { IsValueType: true })
                    reads.Add(new(variable, c.Operation.Syntax.GetLocation(), method, isNetwork ? Errors.ChangedInNetwork : Errors.ChangedInOptimizer, true));
            }, OperationKind.FieldReference, OperationKind.PropertyReference, OperationKind.ParameterReference);

        context.RegisterOperationAction(c =>
        {
            var creation = (IObjectCreationOperation)c.Operation;
            if (!creation.Type.Is(known.Step) || !c.ContainingSymbol.ContainingType.Is(type)) return;
            var root = creation.Root();
            if (creation.Arguments.FirstOrDefault(a => a.Parameter?.Ordinal == 0)?.Value is not { } given || FindBody(given, root) is not { } body) return;

            ILookup<ISymbol, IOperation> all = ReadIn(body, root).ToLookup(r => r.Variable, r => r.Place, SymbolEqualityComparer.Default);
            var order = new Lazy(() => new StepOrder(creation, root, body, c.GetControlFlowGraph()));
            foreach (var variable in all)
            {
                var place = variable.OrderBy(o => o.Syntax.SpanStart).First().Syntax.GetLocation();
                if (order.Value.ChangesInUse(variable.Key)) c.ReportDiagnostic(Diagnostic.Create(Errors.ChangedInStep, place, variable.Key.Name));
                else if (Variables.IsField(variable.Key, c.ContainingSymbol)) reads.Add(new(variable.Key, place, c.ContainingSymbol, Errors.ChangedInStep, false));
            }
        }, OperationKind.ObjectCreation);

        context.RegisterSymbolEndAction(end =>
        {
            foreach (var read in reads.GroupBy(r => (r.Variable.Name, r.Method.Name, r.Rule)).Select(g => g.OrderBy(r => r.Place.SourceSpan.Start).First()))
                if (changes.Any(c => c.Variable.Is(read.Variable) && (read.AlsoChangedHere || !c.Method.Is(read.Method))))
                    end.ReportDiagnostic(Diagnostic.Create(read.Rule, read.Place, read.Variable.Name, read.Method.Name));
        });
    }

    private sealed class Lazy(System.Func<StepOrder> create)
    {
        private StepOrder? _value;
        public StepOrder Value => _value ??= create();
    }

    /// <summary>The code of a step: written in place, kept in a variable first, or a local function.</summary>
    private static IOperation? FindBody(IOperation given, IOperation root)
    {
        while (given is IConversionOperation or IDelegateCreationOperation) given = given is IConversionOperation c ? c.Operand : ((IDelegateCreationOperation)given).Target;
        switch (given)
        {
            case IAnonymousFunctionOperation lambda: return lambda;
            case IMethodReferenceOperation { Method: { MethodKind: MethodKind.LocalFunction } local }: return Variables.LocalFunction(local, root);
            case ILocalReferenceOperation { Local: var variable }:
                IOperation[] values = [.. root.DescendantsAndSelf().Select(o => o switch
                {
                    IVariableDeclaratorOperation d when d.Symbol.Is(variable) => d.GetVariableInitializer()?.Value,
                    ISimpleAssignmentOperation { Target: ILocalReferenceOperation t } a when t.Local.Is(variable) => a.Value,
                    _ => null
                }).OfType<IOperation>()];
                return values.Length == 1 && values[0] is not ILocalReferenceOperation ? FindBody(values[0], root) : null;
            default: return null;
        }
    }

    /// <summary>What the body reads from outside, also through the local functions it calls.</summary>
    private static IEnumerable<(ISymbol Variable, IOperation Place)> ReadIn(IOperation body, IOperation root)
    {
        var bodies = new List<IOperation> { body };
        for (int i = 0; i < bodies.Count; i++)
            foreach (var o in bodies[i].Descendants())
            {
                if (o is IInvocationOperation { TargetMethod: { MethodKind: MethodKind.LocalFunction } called } && Variables.LocalFunction(called, root) is { } function
                    && !bodies.Any(b => b.Syntax.Span.Contains(function.Syntax.Span))) bodies.Add(function);
                if (Variables.ReadBy(o) is { } variable && !bodies.Any(b => Variables.IsDeclaredIn(variable, b))) yield return (variable, o);
            }
    }
}
