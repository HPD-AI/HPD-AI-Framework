using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>
/// What decides the answers of a network: everything that its code with Tensors reads, also through its other methods. If such a member
/// can be given another value after the network is created, a loaded model would not have that value.
/// </summary>
internal sealed class ComputingCode
{
    private readonly Compilation _compilation;
    private readonly CancellationToken _cancel;
    private readonly HashSet<ISymbol> _family;
    private readonly HashSet<SyntaxNode> _code = [];
    private readonly Dictionary<ISymbol, Location> _reads = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ISymbol> _set = new(SymbolEqualityComparer.Default);

    /// <param name="family">The network and its base classes, without Module.</param>
    public ComputingCode(Compilation compilation, KnownTypes known, INamedTypeSymbol[] family, CancellationToken cancel)
    {
        (_compilation, _cancel, _family) = (compilation, cancel, new(family, SymbolEqualityComparer.Default));
        var next = new Queue<SyntaxNode>(family[0].DeclaringSyntaxReferences.SelectMany(r => r.GetSyntax(cancel).DescendantNodes())
            .Where(n => n is BaseMethodDeclarationSyntax or BasePropertyDeclarationSyntax or AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax
                && known.Computes(Symbol(n, declared: n is not AnonymousFunctionExpressionSyntax))));
        while (next.Count > 0)
        {
            var code = next.Dequeue();
            if (!_code.Add(code)) continue;
            foreach (var name in code.DescendantNodes().OfType<IdentifierNameSyntax>())
            {
                if (Symbol(name) is not { ContainingType: { } owner } member || !_family.Contains(owner.OriginalDefinition)) continue;
                if (member is IFieldSymbol or IPropertySymbol && !IsOnlySet(name) && !_reads.ContainsKey(member))
                    _reads.Add(member, name.GetLocation());
                if (member is IMethodSymbol { MethodKind: MethodKind.Ordinary } or IPropertySymbol)
                    foreach (var declaration in member.DeclaringSyntaxReferences) next.Enqueue(declaration.GetSyntax(cancel));
            }
        }
        foreach (var member in family.SelectMany(t => t.DeclaringSyntaxReferences).Select(r => r.GetSyntax(cancel))
            .OfType<ClassDeclarationSyntax>().SelectMany(d => d.Members))
            if (member is MethodDeclarationSyntax or BasePropertyDeclarationSyntax && !_code.Contains(member)
                && Symbol(member, declared: true) is { DeclaredAccessibility: not Accessibility.Private } reachable && !known.Computes(reachable))
                _set.UnionWith(member.DescendantNodes().OfType<IdentifierNameSyntax>().Where(IsSet).Select(n => Symbol(n)).OfType<ISymbol>());
    }

    /// <summary>Where the network reads this member. Null when it has no influence on the answers.</summary>
    public Location? ReadOf(ISymbol member) => _reads.TryGetValue(member, out var place) ? place : null;

    /// <summary>Whether a method that others can call gives it a new value.</summary>
    public bool IsSetByAMethod(ISymbol member) => _set.Contains(member);

    private ISymbol? Symbol(SyntaxNode node, bool declared = false)
    {
        _cancel.ThrowIfCancellationRequested();
        var model = _compilation.GetSemanticModel(node.SyntaxTree);
        return (declared ? model.GetDeclaredSymbol(node, _cancel) : model.GetSymbolInfo(node, _cancel).Symbol)?.OriginalDefinition;
    }

    private static bool IsSet(IdentifierNameSyntax name) => Whole(name) is var whole && whole.Parent switch
    {
        AssignmentExpressionSyntax assignment => assignment.Left == whole,
        PrefixUnaryExpressionSyntax or PostfixUnaryExpressionSyntax => whole.Parent.Kind() is SyntaxKind.PreIncrementExpression
            or SyntaxKind.PreDecrementExpression or SyntaxKind.PostIncrementExpression or SyntaxKind.PostDecrementExpression,
        ArgumentSyntax argument => !argument.RefKindKeyword.IsKind(SyntaxKind.None)
            || argument.Parent is TupleExpressionSyntax { Parent: AssignmentExpressionSyntax tuple } && tuple.Left == argument.Parent,
        _ => false
    };

    private static bool IsOnlySet(IdentifierNameSyntax name)
        => Whole(name) is { Parent: AssignmentExpressionSyntax { RawKind: (int)SyntaxKind.SimpleAssignmentExpression } assignment } whole && assignment.Left == whole;

    /// <summary>'this.rate' for the 'rate' in it.</summary>
    private static SyntaxNode Whole(IdentifierNameSyntax name) => name.Parent is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } access ? access : name;
}
