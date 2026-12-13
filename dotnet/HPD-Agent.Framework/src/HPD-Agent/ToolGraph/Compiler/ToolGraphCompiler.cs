using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Core.Expressions;
using Microsoft.Extensions.AI;

namespace HPD.Agent.ToolGraph;

/// <summary>
/// Compiles a checked plan into an HPD Graph <see cref="GraphConfig"/> (048 section 5). Compilation is pure and
/// deterministic: the same plan and catalog give the same configuration, so it can be compared with a golden file.
/// </summary>
/// <remarks>
/// <para>
/// <b>Graphs.</b> The plan is one graph. A group, a repeated step and each item of an <c>each</c> step run in graphs of
/// their own (Graph runs a sub-graph and a map's processor in an isolated context), and an <c>onError</c> fallback is a
/// recovery-only node that carries the fallback steps as its sub-graph. A <c>choose</c> step is in the plan's graph: a
/// router, one gate node per branch (the steps of a branch hang off their gate) and a join node.
/// </para>
/// <para>
/// <b>Edges.</b> A dependency (a reference, <c>after</c>, the implicit order of steps that change state) is an edge from
/// the step it waits for to the step that waits. A step inside a group, branch or fallback that depends on a step outside
/// it makes the whole group, choose or step wait: Graph cannot run half of a unit before its input exists.
/// </para>
/// <para>
/// <b>Not Graph's job.</b> Binding references into arguments, reading data and value steps and selecting output belong to
/// the ToolGraph runtime (048 section 5); the nodes carry the plan's own JSON for it. Where Graph's edge semantics differ
/// from the plan's, the compiler records what the runtime must do instead (see the ToolGraph notes, 6.5a).
/// </para>
/// </remarks>
internal sealed partial class ToolGraphCompiler
{
    private readonly IToolGraphCatalog _catalog;
    private readonly ToolGraphCompileOptions _options;
    private readonly ExpressionRegistry _registry;
    private readonly Dictionary<string, Unit> _byId = new(StringComparer.Ordinal);
    private readonly List<Unit> _units = [];
    private readonly Dictionary<string, ToolGraphShow> _show = new(StringComparer.Ordinal);
    private int _effectiveConcurrency;

    private ToolGraphCompiler(IToolGraphCatalog catalog, ToolGraphCompileOptions options)
    {
        _catalog = catalog;
        _options = options;
        _registry = options.Registry ?? ExpressionRegistry.BuiltIn;
    }

    /// <summary>Compiles a bound plan that has passed plan checking.</summary>
    /// <exception cref="InvalidOperationException">The plan is inconsistent (an unknown tool or reference): checking should have caught it.</exception>
    public static ToolGraphCompilation Compile(ToolGraphPlan plan, IToolGraphCatalog catalog, ToolGraphCompileOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(catalog);
        return new ToolGraphCompiler(catalog, options ?? new ToolGraphCompileOptions()).Run(plan);
    }

    /// <summary>Binds a raw plan, then compiles it.</summary>
    public static ToolGraphCompilation Compile(JsonElement rawPlan, IToolGraphCatalog catalog, ToolGraphCompileOptions? options = null)
    {
        var bound = ToolGraphPlan.AIContract.Bind(rawPlan);
        if (bound.Errors.Count != 0 || bound.Value is not ToolGraphPlan plan)
            throw new InvalidOperationException("The plan does not bind: " + string.Join("; ", bound.Errors.Select(static e => e.ErrorMessage)));
        return Compile(plan, catalog, options);
    }

    private ToolGraphCompilation Run(ToolGraphPlan plan)
    {
        var config = _options.Config;
        _effectiveConcurrency = Math.Min(plan.MaxConcurrency ?? config.MaxConcurrency, config.MaxConcurrency);
        var timeout = config.Timeout;
        if (plan.Timeout is { } text)
        {
            if (!ToolGraphDuration.TryParse(text, out var parsed))
                throw new InvalidOperationException($"'{text}' is not a duration.");
            timeout = parsed < timeout ? parsed : timeout;
        }

        var root = new Container(ContainerKind.Plan, null, 0, new Scope(_options.GraphId));
        BuildUnits(root, plan.Steps, "steps");
        foreach (var unit in _units)
            unit.Changes = ChangesState(unit);
        MarkExports();

        foreach (var unit in _units)
            AddDependencies(unit);
        foreach (var container in AllContainers(root))
            AddOrderEdges(container);
        foreach (var unit in _units.Where(static u => u.Step is ChooseStep))
            AddChooseEdges(unit);
        foreach (var container in AllContainers(root))
            AddEntryAndExitEdges(container);
        foreach (var unit in _units)
            AddConditions(unit);

        foreach (var unit in _units.Where(static u => !u.IsChoose && u.Step.Show is { } show && IsShown(show)))
            _show[unit.NodeId] = ShowOf(unit.Step.Show!.Value);

        var graph = BuildGraph(root, outputs: null) with
        {
            ExecutionTimeout = timeout
        };
        var steps = new ToolGraphStepMap(_units.Select(Entry));
        return new ToolGraphCompilation
        {
            Graph = graph,
            Steps = steps,
            Schedule = BuildSchedule(root.Scope, _units.Where(u => u.Container.Scope == root.Scope).ToList()),
            Show = _show
        };
    }

    private static ToolGraphShow ShowOf(JsonElement show) => show.ValueKind == JsonValueKind.True
        ? new ToolGraphShow(true, [])
        : new ToolGraphShow(false, [.. show.EnumerateArray().Select(static e => e.GetString()!)]);

    // ---- the unit tree ----

    private enum ContainerKind
    {
        Plan,
        Group,
        Branch,
        Fallback
    }

    private enum OnErrorMode
    {
        SkipDependents,
        Stop,
        Continue,
        Fallback
    }

    /// <summary>One compiled graph under construction: its edges, in creation order.</summary>
    private sealed class Scope(string graphId)
    {
        public string GraphId { get; } = graphId;
        public List<EdgeSpec> Edges { get; } = [];
    }

    private sealed class EdgeSpec
    {
        public required string From { get; init; }
        public required string To { get; init; }
        public string? CaseGroup { get; init; }
        public int? Priority { get; init; }
        public bool IsDefault { get; init; }
        public Expression? When { get; set; }
        public UpstreamRule? Upstream { get; set; }
        public TimeSpan? Delay { get; init; }
        public int? MaxTraversals { get; init; }
    }

    /// <summary>A list of steps that live together: the plan's, a group's, a branch's or a fallback's.</summary>
    private sealed class Container(ContainerKind kind, Unit? owner, int branch, Scope scope)
    {
        public ContainerKind Kind { get; } = kind;
        public Unit? Owner { get; } = owner;
        public int Branch { get; } = branch;
        public Scope Scope { get; } = scope;
        public Container? Parent => Owner?.Container;
        public List<Unit> Units { get; } = [];
        public bool Parallel { get; init; }
    }

    private sealed class Unit(Step step, string path, Container container, int index)
    {
        public Step Step { get; } = step;
        public string Path { get; } = path;
        public string? Id { get; } = step.Id;
        public string NodeId { get; } = step.Id ?? path;
        public Container Container { get; } = container;
        public int Index { get; } = index;
        public int Order { get; set; }
        public RunStep? Run => Step as RunStep;
        public AIFunction? Tool { get; set; }
        public bool ReadOnly { get; set; }
        public bool Changes { get; set; }
        // Read by a condition from outside the graph the step is in: the graphs around it export its result.
        public bool Exported { get; set; }
        public Container? Body { get; set; }
        public List<Container> Branches { get; } = [];
        public Container? Fallback { get; set; }
        public OnErrorMode OnError { get; set; }
        public string? AsName => Run is { Each: not null } run ? run.As ?? ExpressionJson.ItemName : null;
        public string JoinId => Path + ".join";
        // Graph does not read the condition of an edge from the start of a graph: a step that starts a graph and has a when is reached through this node.
        public string WhenGateId => Path + ".when";
        public bool HasWhenGate { get; set; }
        public string FallbackId => Path + ".onError.fallback";
        public string GateId(int branch) => $"{Path}.choose[{branch}]";
        public bool IsChoose => Step is ChooseStep;
        public string Entry => NodeId;
        public string Exit => IsChoose ? JoinId : NodeId;
    }

    private void BuildUnits(Container container, IReadOnlyList<Step> steps, string basePath)
    {
        for (var index = 0; index < steps.Count; index++)
        {
            var step = steps[index];
            var path = $"{basePath}[{index}]";
            var unit = new Unit(step, path, container, index) { Order = _units.Count };
            container.Units.Add(unit);
            _units.Add(unit);
            if (step.Id is { } id && !_byId.TryAdd(id, unit))
                throw new InvalidOperationException($"Step id '{id}' is used twice.");

            switch (step)
            {
                case ToolStep tool:
                    unit.Tool = _catalog.Find(tool.Call)
                        ?? throw new InvalidOperationException($"'{tool.Call}' ({path}) is not in the catalog.");
                    unit.ReadOnly = FunctionReadOnly.Resolve(unit.Tool);
                    break;
                case GroupStep group:
                    unit.Body = new Container(ContainerKind.Group, unit, 0, new Scope($"{container.Scope.GraphId}/{unit.NodeId}"))
                    {
                        Parallel = group.Parallel == true
                    };
                    BuildUnits(unit.Body, group.Steps, path + ".steps");
                    break;
                case ChooseStep choose:
                    for (var branchIndex = 0; branchIndex < choose.Choose.Count; branchIndex++)
                    {
                        var inner = new Container(ContainerKind.Branch, unit, branchIndex, container.Scope);
                        unit.Branches.Add(inner);
                        BuildUnits(inner, choose.Choose[branchIndex].Steps, $"{path}.choose[{branchIndex}].steps");
                    }
                    break;
            }

            if (step is RunStep { OnError: { } onError })
                ReadOnError(unit, onError);
        }
    }

    private void ReadOnError(Unit unit, JsonElement onError)
    {
        switch (onError.ValueKind)
        {
            case JsonValueKind.Null:
                return;
            case JsonValueKind.String:
                unit.OnError = onError.GetString() switch
                {
                    "skipDependents" => OnErrorMode.SkipDependents,
                    "stop" => OnErrorMode.Stop,
                    "continue" => OnErrorMode.Continue,
                    var other => throw new InvalidOperationException($"{unit.Path}: onError '{other}' is not a mode.")
                };
                return;
            case JsonValueKind.Object when onError.TryGetProperty("fallback", out var fallback):
            {
                using var wrapped = JsonDocument.Parse("{\"steps\":" + fallback.GetRawText() + "}");
                var bound = ToolGraphPlan.AIContract.Bind(wrapped.RootElement);
                if (bound.Errors.Count != 0 || bound.Value is not ToolGraphPlan model)
                    throw new InvalidOperationException($"{unit.Path}: the fallback does not bind.");
                unit.OnError = OnErrorMode.Fallback;
                unit.Fallback = new Container(ContainerKind.Fallback, unit, 0, new Scope($"{unit.Container.Scope.GraphId}/{unit.NodeId}.onError"));
                BuildUnits(unit.Fallback, model.Steps, unit.Path + ".onError.fallback");
                return;
            }
            default:
                throw new InvalidOperationException($"{unit.Path}: onError is not valid.");
        }
    }

    private static IEnumerable<Container> AllContainers(Container root)
    {
        yield return root;
        foreach (var unit in root.Units)
        {
            foreach (var inner in ChildContainers(unit))
                foreach (var nested in AllContainers(inner))
                    yield return nested;
        }
    }

    private static IEnumerable<Container> ChildContainers(Unit unit)
    {
        if (unit.Body is { } body)
            yield return body;
        foreach (var branch in unit.Branches)
            yield return branch;
        if (unit.Fallback is { } fallback)
            yield return fallback;
    }

    // Whether the step, or anything it runs, changes state: a tool not declared read-only, or a unit holding one. Data and value
    // steps are pure.
    private static bool ChangesState(Unit unit)
    {
        if (unit.Step is ToolStep && !unit.ReadOnly)
            return true;
        return ChildContainers(unit).Any(static container => container.Units.Any(static u => u.Changes || ChangesState(u)));
    }

    // ---- the step map ----

    private ToolGraphStepEntry Entry(Unit unit)
    {
        var container = unit.Container;
        var place = container.Kind switch
        {
            ContainerKind.Group => ToolGraphStepPlace.Group,
            ContainerKind.Branch => ToolGraphStepPlace.Branch,
            ContainerKind.Fallback => ToolGraphStepPlace.Fallback,
            _ => ToolGraphStepPlace.Plan
        };
        var kind = unit.Step switch
        {
            ToolStep => ToolGraphStepKind.Tool,
            DataStep => ToolGraphStepKind.Data,
            ValueStep => ToolGraphStepKind.Value,
            GroupStep => ToolGraphStepKind.Group,
            _ => ToolGraphStepKind.Choose
        };
        var result = unit.IsChoose ? null : unit.NodeId;
        return new ToolGraphStepEntry(
            unit.Path, unit.Id, unit.NodeId, kind, place, container.Owner?.Path,
            container.Kind == ContainerKind.Branch ? container.Branch : null,
            container.Kind == ContainerKind.Plan ? unit.Index : null,
            container.Scope.GraphId)
        {
            Tool = (unit.Step as ToolStep)?.Call,
            Each = unit.Run?.Each is not null,
            Repeat = unit.Run?.Repeat is not null,
            ResultNodeId = result,
            ResultKey = result is null ? null : string.Join('.', ResultKeys(unit)),
            FallbackNodeId = unit.Fallback is null ? null : unit.FallbackId,
            BranchNodeIds = unit.IsChoose ? [.. Enumerable.Range(0, unit.Branches.Count).Select(unit.GateId)] : null,
            JoinNodeId = unit.IsChoose ? unit.JoinId : null
        };
    }

    // ---- dependencies ----

    private IEnumerable<ToolGraphPath> References(Unit unit)
    {
        var paths = new List<ToolGraphPath>();
        Collect(unit.Step.When, paths);
        switch (unit.Step)
        {
            case ToolStep tool:
                Collect(tool.Args, paths);
                break;
            case DataStep data:
                foreach (var value in new[] { data.From, data.Filter, data.Distinct, data.Sort, data.Pick, data.Flatten, data.Sum, data.Avg, data.Min, data.Max })
                    Collect(value, paths);
                break;
            case ValueStep value:
                Collect(value.Value, paths);
                break;
            case ChooseStep choose:
                foreach (var branch in choose.Choose)
                    Collect(branch.When, paths);
                break;
        }
        if (unit.Run is { } run)
        {
            if (run.Each is { } each)
                CollectString(each, paths);
            if (run.Repeat is { } repeat)
                Collect(repeat.Until, paths);
        }
        return paths;
    }

    private static void Collect(JsonElement? value, List<ToolGraphPath> into)
    {
        if (value is not { } element)
            return;
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                CollectString(element.GetString()!, into);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    Collect(item, into);
                break;
            case JsonValueKind.Object:
                // {"literal": ...} is data: nothing in it is a reference.
                if (element.EnumerateObject().Count() == 1 && element.TryGetProperty(ExpressionJson.LiteralKey, out _))
                    break;
                foreach (var property in element.EnumerateObject())
                    Collect(property.Value, into);
                break;
        }
    }

    private static void CollectString(string text, List<ToolGraphPath> into)
    {
        if (ToolGraphString.TryParse(text, out var parsed, out _))
            into.AddRange(parsed!.Paths);
    }

    // Names a reference in a unit's own expressions may start with without being a step: item, and the as names of the eaches around it.
    private static bool IsBoundName(Unit unit, string name)
    {
        if (name == ExpressionJson.ItemName)
            return true;
        for (var current = unit; current is not null; current = current.Container.Owner)
            if (current.AsName == name)
                return true;
        return false;
    }

    private static Unit? BinderOf(Unit unit, string name)
    {
        for (var current = unit; current is not null; current = current.Container.Owner)
            if (current.AsName == name)
                return current;
        return null;
    }

    private IEnumerable<Unit> Dependencies(Unit unit)
    {
        var seen = new HashSet<Unit>();
        foreach (var path in References(unit))
        {
            if (IsBoundName(unit, path.Scope) || path.Scope == unit.Id)
                continue;
            var target = _byId.GetValueOrDefault(path.Scope)
                ?? throw new InvalidOperationException($"{unit.Path}: '{path.Text}' starts with '{path.Scope}', which is not a step id.");
            if (seen.Add(target))
                yield return target;
        }
        foreach (var after in unit.Step.After ?? [])
        {
            var target = _byId.GetValueOrDefault(after)
                ?? throw new InvalidOperationException($"{unit.Path}: after '{after}' is not a step id.");
            if (seen.Add(target))
                yield return target;
        }
    }

    private void AddDependencies(Unit dependent)
    {
        foreach (var target in Dependencies(dependent))
            AddDependency(dependent, target);
    }

    // The nearest container holding both.
    private static Container CommonContainer(Container a, Container b)
    {
        var above = new HashSet<Container>();
        for (var current = a; current is not null; current = current.Parent)
            above.Add(current);
        for (var current = b; current is not null; current = current.Parent)
            if (above.Contains(current))
                return current;
        throw new InvalidOperationException("Steps of different plans.");
    }

    private static Container? ChildBelow(Container from, Container ancestor)
    {
        Container? child = null;
        for (var current = from; current is not null && current != ancestor; current = current.Parent)
            child = current;
        return child;
    }

    // target -> dependent, lifted to the container that holds both. The dependent side lifts to the owner of every container it
    // leaves (the whole group, choose or step waits). The target side lifts through groups and fallbacks (their owner finishes
    // when they do) but not through branches: a step in a branch is a node of the same graph, and an edge from it is what skips a
    // reader when the branch did not run. Null when there is no edge: the other branch of the same choose.
    private static (Unit From, Unit To, Container Common)? Lift(Unit dependent, Unit target)
    {
        var common = CommonContainer(dependent.Container, target.Container);
        var sideBelow = ChildBelow(dependent.Container, common);
        var targetBelow = ChildBelow(target.Container, common);
        if (sideBelow is { Kind: ContainerKind.Branch } && targetBelow is { Kind: ContainerKind.Branch } &&
            sideBelow.Owner == targetBelow.Owner && sideBelow != targetBelow)
            return null; // another branch of the same choose: only one of them ever runs

        var from = target;
        for (var current = target.Container; current != common; current = current.Parent!)
            if (current.Kind != ContainerKind.Branch)
                from = current.Owner!;
        var to = dependent;
        for (var current = dependent.Container; current != common; current = current.Parent!)
            to = current.Owner!;
        if (from.Container.Scope != common.Scope || to.Container.Scope != common.Scope)
            throw new InvalidOperationException($"{dependent.Path}: the dependency on {target.Path} crosses graphs.");
        return (from, to, common);
    }

    private static void AddDependency(Unit dependent, Unit target)
    {
        if (Lift(dependent, target) is not { } lifted || lifted.From == lifted.To)
            return;
        AddEdge(lifted.Common.Scope, lifted.From.Exit, lifted.To.Entry);
    }

    private static void AddEdge(Scope scope, string from, string to)
    {
        if (!scope.Edges.Exists(edge => edge.From == from && edge.To == to && edge.CaseGroup is null))
            scope.Edges.Add(new EdgeSpec { From = from, To = to });
    }

    // Steps that change state run in list order: each waits for the one before it that changes state. A parallel group lifts this
    // among its own steps. Steps that only read are not ordered by it.
    private static void AddOrderEdges(Container container)
    {
        if (container.Parallel)
            return;
        Unit? previous = null;
        foreach (var unit in container.Units.Where(static u => u.Changes))
        {
            if (previous is not null)
                AddEdge(container.Scope, previous.Exit, unit.Entry);
            previous = unit;
        }
    }

    // A choose routes to one gate per branch (the first branch whose condition holds, else the otherwise branch), and every gate
    // reaches the join, so the join settles whichever branch was taken, or none.
    private void AddChooseEdges(Unit unit)
    {
        var choose = (ChooseStep)unit.Step;
        var scope = unit.Container.Scope;
        var hasOtherwise = false;
        for (var index = 0; index < choose.Choose.Count; index++)
        {
            var branch = choose.Choose[index];
            var gate = unit.GateId(index);
            if (branch.Otherwise == true)
            {
                hasOtherwise = true;
                scope.Edges.Add(new EdgeSpec { From = unit.NodeId, To = gate, CaseGroup = ToolGraphKinds.ChooseCaseGroup, IsDefault = true });
            }
            else
            {
                var (when, upstream) = ReadWhen(branch.When, unit, scope);
                scope.Edges.Add(new EdgeSpec
                {
                    From = unit.NodeId, To = gate, CaseGroup = ToolGraphKinds.ChooseCaseGroup, Priority = index, When = when, Upstream = upstream
                });
            }
            scope.Edges.Add(new EdgeSpec { From = gate, To = unit.JoinId });
        }
        if (!hasOtherwise)
            scope.Edges.Add(new EdgeSpec { From = unit.NodeId, To = unit.JoinId, CaseGroup = ToolGraphKinds.ChooseCaseGroup, IsDefault = true });
    }

    // A step nothing precedes starts the graph (or its branch); a step nothing follows ends it (or its branch, at the join).
    private static void AddEntryAndExitEdges(Container container)
    {
        var scope = container.Scope;
        foreach (var unit in container.Units)
        {
            if (!scope.Edges.Exists(edge => edge.To == unit.Entry))
            {
                var from = container.Kind == ContainerKind.Branch ? container.Owner!.GateId(container.Branch) : ToolGraphKinds.EntryNodeId;
                if (from == ToolGraphKinds.EntryNodeId && HasCondition(unit.Step.When))
                {
                    unit.HasWhenGate = true;
                    scope.Edges.Add(new EdgeSpec { From = from, To = unit.WhenGateId });
                    from = unit.WhenGateId;
                }
                scope.Edges.Add(new EdgeSpec { From = from, To = unit.Entry });
            }
        }

        var members = container.Units.Select(static u => u.Entry).ToHashSet(StringComparer.Ordinal);
        foreach (var unit in container.Units)
        {
            if (container.Kind == ContainerKind.Branch)
            {
                if (!scope.Edges.Exists(edge => edge.From == unit.Exit && members.Contains(edge.To)))
                    scope.Edges.Add(new EdgeSpec { From = unit.Exit, To = container.Owner!.JoinId });
            }
            else if (!scope.Edges.Exists(edge => edge.From == unit.Exit))
            {
                scope.Edges.Add(new EdgeSpec { From = unit.Exit, To = ToolGraphKinds.ExitNodeId });
            }
        }
    }

    // A step's when is on every edge into it: Graph runs a node when any edge into it holds, so the condition has to hold on each.
    private void AddConditions(Unit unit)
    {
        if (!HasCondition(unit.Step.When))
            return;
        var scope = unit.Container.Scope;
        var (when, upstream) = ReadWhen(unit.Step.When, unit, scope);
        foreach (var edge in scope.Edges.Where(edge => edge.To == unit.Entry))
        {
            edge.When = when;
            edge.Upstream = upstream;
        }
    }

    private static bool HasCondition(JsonElement? when) => when is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) };

    // ---- schedule ----

    private ToolGraphSchedule BuildSchedule(Scope scope, List<Unit> units)
    {
        var visible = units.ToDictionary(static u => u.Entry, StringComparer.Ordinal);
        var incoming = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var edge in scope.Edges.Where(static e => e.From != e.To && e.From != ToolGraphKinds.EntryNodeId && e.To != ToolGraphKinds.ExitNodeId))
        {
            if (!incoming.TryGetValue(edge.To, out var list))
                incoming[edge.To] = list = [];
            list.Add(edge.From);
        }

        // A choose's exit is its join; the join stands for the choose when something waits for it.
        var standsFor = units.Where(static u => u.IsChoose).ToDictionary(static u => u.JoinId, static u => u, StringComparer.Ordinal);
        var starts = new Dictionary<string, int>(StringComparer.Ordinal);

        int Start(string node)
        {
            if (starts.TryGetValue(node, out var known))
                return known;
            starts[node] = 0;
            var start = 0;
            foreach (var from in incoming.GetValueOrDefault(node) ?? [])
                start = Math.Max(start, Start(from) + (visible.ContainsKey(from) || standsFor.ContainsKey(from) ? 1 : 0));
            return starts[node] = start;
        }

        List<string> Waits(string node)
        {
            var waits = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(incoming.GetValueOrDefault(node) ?? []);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (pending.TryPop(out var from))
            {
                if (!seen.Add(from))
                    continue;
                if (visible.TryGetValue(from, out var unit) && !unit.IsChoose)
                    waits.Add(unit.NodeId);
                else if (standsFor.TryGetValue(from, out var choose))
                    waits.Add(choose.NodeId);
                else
                    foreach (var before in incoming.GetValueOrDefault(from) ?? [])
                        pending.Push(before);
            }
            return [.. units.Where(unit => waits.Contains(unit.NodeId)).Select(static unit => unit.NodeId)];
        }

        var placed = units.Select(unit => (Unit: unit, Start: Start(unit.Entry))).ToList();
        var waves = new List<ToolGraphWave>();
        var index = 0;
        foreach (var group in placed.GroupBy(static p => p.Start).OrderBy(static g => g.Key))
        {
            var steps = group.OrderBy(static p => p.Unit.Order)
                .Select(p => new ToolGraphScheduledStep(p.Unit.NodeId, Waits(p.Unit.Entry)))
                .ToList();
            waves.Add(new ToolGraphWave(index++, steps));
        }

        var nested = new Dictionary<string, ToolGraphSchedule>(StringComparer.Ordinal);
        foreach (var unit in units.Where(static u => u.Body is not null))
            nested[unit.NodeId] = BuildSchedule(unit.Body!.Scope, _units.Where(u => u.Container.Scope == unit.Body.Scope).ToList());
        return new ToolGraphSchedule(waves, nested);
    }
}
