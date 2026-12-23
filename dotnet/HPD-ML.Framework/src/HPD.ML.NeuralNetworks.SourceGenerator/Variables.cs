using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>Reading and changing ordinary variables: locals, parameters, and the fields and simple properties of 'this'.</summary>
internal static class Variables
{
    public static IOperation Root(this IOperation operation)
    {
        while (operation.Parent is { } parent) operation = parent;
        return operation;
    }

    /// <summary>The variable that this expression names. Null for constants, and for things that belong to another object.</summary>
    private static ISymbol? Named(IOperation? operation) => operation switch
    {
        ILocalReferenceOperation { Local.IsConst: false } l => l.Local,
        IParameterReferenceOperation p => p.Parameter,
        IFieldReferenceOperation { Field: { IsConst: false, IsReadOnly: false } } f when f.Instance is null or IInstanceReferenceOperation => f.Field,
        IPropertyReferenceOperation { Property: { SetMethod.IsInitOnly: false } property } p when p.Instance is null or IInstanceReferenceOperation && property.KeepsItsValue() => property,
        _ => null
    };

    public static ISymbol? ReadBy(IOperation operation)
    {
        if (Named(operation) is not { } variable) return null;
        for (var o = operation; o.Parent is { } parent; o = parent)
        {
            if (parent is INameOfOperation || parent is IAssignmentOperation a && a.Target == o || parent is IIncrementOrDecrementOperation) return null;
            if (parent is not ITupleOperation) break;
        }
        return variable;
    }

    /// <summary>The variable that this operation gives a new value. The first value in a declaration is not a change.</summary>
    public static (ISymbol Variable, IOperation Operation)? ChangedBy(IOperation operation) => operation switch
    {
        IIncrementOrDecrementOperation i => With(i.Target),
        IAssignmentOperation a and not IDeconstructionAssignmentOperation => With(a.Target),
        IArgumentOperation { Parameter.RefKind: RefKind.Ref or RefKind.Out } a => With(a.Value),
        // (rate, count) = (rate * 0.9f, count + 1): each name inside the tuple on the left.
        ILocalReferenceOperation or IParameterReferenceOperation or IFieldReferenceOperation or IPropertyReferenceOperation when IsInTupleTarget(operation) => With(operation),
        _ => null
    };

    private static (ISymbol, IOperation)? With(IOperation target) => Named(target) is { } variable && target is not ILocalReferenceOperation { IsDeclaration: true } ? (variable, target) : null;

    private static bool IsInTupleTarget(IOperation operation)
    {
        while (operation.Parent is ITupleOperation tuple) operation = tuple;
        return operation is ITupleOperation && operation.Parent is IDeconstructionAssignmentOperation d && d.Target == operation;
    }

    /// <summary>rate *= 0.9f, count++ or rate = rate * 0.9f, in contrast to rate = 0.1f.</summary>
    public static bool BuildsOnOldValue(IOperation change, ISymbol variable) => change is not ISimpleAssignmentOperation assignment
        || assignment.Value.DescendantsAndSelf().Any(o => ReadBy(o).Is(variable));

    /// <summary>Whether it lives as long as the object: a field, a simple property, or a parameter after the class name.</summary>
    public static bool IsField(ISymbol variable, ISymbol member) => variable.ContainingType.Is(member.ContainingType)
        && (variable is IFieldSymbol or IPropertySymbol || variable is IParameterSymbol { ContainingSymbol: IMethodSymbol { MethodKind: MethodKind.Constructor } constructor } && !constructor.Is(member));

    public static ITypeSymbol? TypeOf(ISymbol variable) => variable switch
    {
        IFieldSymbol f => f.Type, IPropertySymbol p => p.Type, IParameterSymbol p => p.Type, ILocalSymbol l => l.Type, _ => null
    };

    public static bool IsDeclaredIn(ISymbol variable, IOperation body)
        => variable is ILocalSymbol or IParameterSymbol && variable.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == body.Syntax.SyntaxTree && body.Syntax.Span.Contains(r.Span));

    public static ILocalFunctionOperation? LocalFunction(IMethodSymbol symbol, IOperation root)
        => root.DescendantsAndSelf().OfType<ILocalFunctionOperation>().FirstOrDefault(f => f.Symbol.Is(symbol));
}
