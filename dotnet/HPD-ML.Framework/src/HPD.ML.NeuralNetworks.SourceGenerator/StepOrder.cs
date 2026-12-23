using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace HPD.ML.NeuralNetworks.SourceGenerator;

/// <summary>
/// Knows in which order a method creates a step, uses it and changes variables. Only this order is a mistake: the step is used,
/// which records it, then the variable changes, and then the same step is used again.
/// </summary>
internal sealed class StepOrder
{
    private readonly IOperation _root, _home, _body;
    private readonly ControlFlowGraph? _graph;
    /// <summary>Where a piece of code runs: the block, and the place in the block.</summary>
    private readonly Dictionary<SyntaxNode, (int Block, int Index)> _places = [];
    private readonly (int Block, int Index)? _created;
    private readonly HashSet<(int, int)> _used = [];
    private readonly bool _usedLater;

    public StepOrder(IObjectCreationOperation creation, IOperation root, IOperation body, ControlFlowGraph? graph)
    {
        (_root, _body) = (root, body);
        _home = Around(creation) ?? root;
        _graph = graph is null ? null : GraphOf(_home, graph);
        if (_graph is null) return;
        foreach (var block in _graph.Blocks)
        {
            int index = 0;
            foreach (var operation in block.BranchValue is { } last ? block.Operations.Add(last) : block.Operations)
            {
                foreach (var part in operation.DescendantsAndSelf()) _places[part.Syntax] = (block.Ordinal, index);
                index++;
            }
        }
        if (_places.TryGetValue(creation.Syntax, out var created)) _created = created;
        if (KeptIn(creation) is not { } step) return;
        // A field can be used by other methods, after this one.
        _usedLater = step is not ILocalSymbol;
        foreach (var o in root.DescendantsAndSelf()) if (Variables.ReadBy(o).Is(step)) _used.UnionWith(RunsAt(o, []));
    }

    /// <summary>The variable that holds the step. A step that is run where it is created is never used twice.</summary>
    private static ISymbol? KeptIn(IOperation creation)
    {
        var o = creation.Parent;
        while (o is IConversionOperation or IDelegateCreationOperation or ICoalesceOperation or IConditionalOperation or IVariableInitializerOperation) o = o.Parent;
        return o switch
        {
            IVariableDeclaratorOperation d => d.Symbol,
            IAssignmentOperation { Target: ILocalReferenceOperation l } => l.Local,
            IAssignmentOperation { Target: IFieldReferenceOperation f } => f.Field,
            IAssignmentOperation { Target: IPropertyReferenceOperation p } => p.Property,
            _ => null
        };
    }

    public bool ChangesInUse(ISymbol variable)
    {
        if (_graph is null || _created is not { } created || _used.Count == 0) return false;
        var changed = new HashSet<(int, int)>();
        foreach (var o in _root.DescendantsAndSelf())
            if (Variables.ChangedBy(o) is { } change && change.Variable.Is(variable) && !_body.Syntax.Span.Contains(o.Syntax.Span)) changed.UnionWith(RunsAt(o, []));
        if (changed.Count == 0) return false;

        var seen = new HashSet<(int, int, Phase)>();
        var next = new Stack<(int Block, int Index, Phase Phase)>();
        next.Push((created.Block, created.Index + 1, Phase.Created));
        while (next.Count > 0)
        {
            var (number, index, phase) = next.Pop();
            if (!seen.Add((number, index, phase))) continue;
            var block = _graph.Blocks[number];
            if (block.Kind == BasicBlockKind.Exit && _usedLater && phase == Phase.Changed) return true;
            int count = block.Operations.Length + (block.BranchValue is null ? 0 : 1);
            bool replaced = false; // by a new step, which sees the new values
            for (; index < count && !replaced; index++)
            {
                var place = (number, index);
                replaced = place == created;
                if (replaced) continue;
                if (phase == Phase.Used && changed.Contains(place)) phase = Phase.Changed;
                if (!_used.Contains(place)) continue;
                if (phase == Phase.Changed) return true;
                phase = Phase.Used;
            }
            if (replaced) continue;
            foreach (var branch in new[] { block.FallThroughSuccessor, block.ConditionalSuccessor })
                if (branch?.Destination is { } destination) next.Push((destination.Ordinal, 0, phase));
        }
        return false;
    }

    private enum Phase { Created, Used, Changed }

    /// <summary>The places in the method of the step where this code runs. Code in another function runs wherever that function is named.</summary>
    private IEnumerable<(int, int)> RunsAt(IOperation operation, HashSet<IOperation> asked)
    {
        if (!asked.Add(operation)) return [];
        var around = Around(operation);
        if ((around ?? _root) == _home)
        {
            for (var o = operation; o is not null && o != _home; o = o.Parent) if (_places.TryGetValue(o.Syntax, out var place)) return [place];
            return [];
        }
        return around switch
        {
            ILocalFunctionOperation f => Mentions(f.Symbol),
            IAnonymousFunctionOperation f when KeptIn(f) is { } name => Mentions(name),
            IAnonymousFunctionOperation f => RunsAt(f, asked),
            _ => []
        };

        IEnumerable<(int, int)> Mentions(ISymbol name) => _root.DescendantsAndSelf().Where(o => o switch
        {
            IInvocationOperation i => i.TargetMethod.Is(name),
            IMethodReferenceOperation r => r.Method.Is(name),
            _ => Variables.ReadBy(o).Is(name)
        }).SelectMany(o => RunsAt(o, asked)).ToArray();
    }

    /// <summary>The lambda or local function that directly holds this code, or null for the method itself.</summary>
    private static IOperation? Around(IOperation operation)
    {
        var o = operation.Parent;
        while (o is not null and not IAnonymousFunctionOperation and not ILocalFunctionOperation) o = o.Parent;
        return o;
    }

    private static ControlFlowGraph? GraphOf(IOperation home, ControlFlowGraph method)
    {
        if (home is not (IAnonymousFunctionOperation or ILocalFunctionOperation)) return method;
        if ((Around(home) is { } outer ? GraphOf(outer, method) : method) is not { } graph) return null;
        if (home is ILocalFunctionOperation { Symbol: var symbol })
            return graph.LocalFunctions.FirstOrDefault(f => f.Is(symbol)) is { } local ? graph.GetLocalFunctionControlFlowGraph(local) : null;
        var lambda = graph.Blocks.SelectMany(b => b.BranchValue is { } last ? b.Operations.Add(last) : b.Operations)
            .SelectMany(o => o.DescendantsAndSelf()).OfType<IFlowAnonymousFunctionOperation>().FirstOrDefault(f => f.Syntax == home.Syntax);
        return lambda is null ? null : graph.GetAnonymousFunctionControlFlowGraph(lambda);
    }
}
