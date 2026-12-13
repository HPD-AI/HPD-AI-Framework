using System.Text.Json;
using System.Text.Json.Nodes;
using HPD.Agent.ErrorHandling;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;

namespace HPD.Agent.ToolGraph;

// Nodes, policies and the graphs around them (048 section 5).
internal sealed partial class ToolGraphCompiler
{
    private static readonly NodeOutputContract OutputContract = new()
    {
        Values =
        [
            new OutputValueContract
            {
                Port = 0,
                Key = ToolGraphKinds.OutputKey,
                Required = false,
                Nullable = true,
                TypeName = "System.Object"
            }
        ],
        AllowAdditionalOutputs = true
    };

    private GraphConfig BuildGraph(Container container, IReadOnlyList<string>? outputs)
    {
        var nodes = new Dictionary<string, NodeConfig>(StringComparer.Ordinal);
        AddContainerNodes(container, nodes);
        if (container.Kind == ContainerKind.Plan)
            outputs = [.. container.Units.Concat(_units.Where(u => u.Container.Kind == ContainerKind.Branch && u.Container.Scope == container.Scope))
                .Where(static u => !u.IsChoose && u.Step.Show is { } show && IsShown(show)).OrderBy(static u => u.Order).Select(static u => u.NodeId)];
        return Graph(container.Scope, nodes, outputs is { Count: > 0 } ? outputs : null, GraphConcurrency(container));
    }

    private int GraphConcurrency(Container container) =>
        container is { Kind: ContainerKind.Group, Parallel: true, Owner.Run.MaxConcurrency: { } own }
            ? Math.Min(own, _effectiveConcurrency)
            : _effectiveConcurrency;

    private static GraphConfig Graph(Scope scope, Dictionary<string, NodeConfig> nodes, IReadOnlyList<string>? outputs, int? concurrency)
    {
        var order = nodes.Keys.Select(static (id, index) => (id, index)).ToDictionary(static p => p.id, static p => p.index, StringComparer.Ordinal);
        order[ToolGraphKinds.EntryNodeId] = -1;
        order[ToolGraphKinds.ExitNodeId] = int.MaxValue;
        var edges = scope.Edges
            .Select(static (edge, index) => (edge, index))
            .OrderBy(p => order.GetValueOrDefault(p.edge.From, int.MaxValue - 1))
            .ThenBy(p => order.GetValueOrDefault(p.edge.To, int.MaxValue - 1))
            .ThenBy(static p => p.index)
            .Select(static p => p.edge)
            .ToList();
        return new GraphConfig
        {
            GraphId = scope.GraphId,
            Name = scope.GraphId,
            EntryNodeId = ToolGraphKinds.EntryNodeId,
            ExitNodeId = ToolGraphKinds.ExitNodeId,
            MaxParallelExecutions = concurrency,
            OutputNodes = outputs,
            Nodes = nodes,
            Edges = [.. edges.Select(ToConfig)]
        };
    }

    private static EdgeConfig ToConfig(EdgeSpec edge) => new()
    {
        From = edge.From,
        To = edge.To,
        CaseGroup = edge.CaseGroup,
        Priority = edge.Priority,
        IsDefault = edge.IsDefault,
        When = edge.When,
        Upstream = edge.Upstream,
        Delay = edge.Delay,
        MaxTraversals = edge.MaxTraversals
    };

    private void AddContainerNodes(Container container, Dictionary<string, NodeConfig> nodes)
    {
        foreach (var unit in container.Units)
        {
            if (unit.Step is ChooseStep choose)
                AddChooseNodes(unit, choose, nodes);
            else
                AddRunNodes(unit, nodes);
        }
    }

    private void AddChooseNodes(Unit unit, ChooseStep choose, Dictionary<string, NodeConfig> nodes)
    {
        var scope = unit.Container.Scope;
        var branches = new JsonArray();
        for (var index = 0; index < choose.Choose.Count; index++)
        {
            var branch = new JsonObject { ["node"] = unit.GateId(index) };
            if (choose.Choose[index].Otherwise == true)
                branch["otherwise"] = true;
            else if (unit.DeferredBranches.Contains(index))
                branch["when"] = JsonNode.Parse(choose.Choose[index].When!.Value.GetRawText());
            branches.Add(branch);
        }
        var config = Common(unit);
        config["branches"] = branches;
        config["joinNode"] = unit.JoinId;
        Join(config, unit, scope);
        nodes.Add(unit.NodeId, Structural(unit.NodeId, "choose", NodeKindConfig.Router, ToolGraphKinds.Choose, config, Policy(unit, scope, scope)));

        for (var index = 0; index < choose.Choose.Count; index++)
        {
            var gate = new JsonObject { ["path"] = $"{unit.Path}.choose[{index}]", ["branch"] = index };
            if (choose.Choose[index].Otherwise == true)
                gate["otherwise"] = true;
            nodes.Add(unit.GateId(index), Structural(unit.GateId(index), $"branch {index}", NodeKindConfig.Handler, ToolGraphKinds.Branch, gate, SkipDependents(null)));
            AddContainerNodes(unit.Branches[index], nodes);
        }
        nodes.Add(unit.JoinId, Structural(unit.JoinId, "end of choose", NodeKindConfig.Handler, ToolGraphKinds.Join,
            new JsonObject { ["path"] = unit.Path + ".join" }, SkipDependents(null)));
    }

    private static NodeConfig Structural(string id, string name, NodeKindConfig type, string handler, JsonObject config, ErrorPropagationPolicyConfig policy) => new()
    {
        Id = id,
        Name = name,
        Type = type,
        HandlerName = handler,
        Config = Element(config),
        ErrorPolicy = policy,
        Replay = NodeReplayPolicy.Idempotent
    };

    // The step's node, wrapped in the graphs `each` and `repeat` need: a map over the items, a sub-graph that loops, or both
    // (the loop inside each item).
    private void AddRunNodes(Unit unit, Dictionary<string, NodeConfig> nodes)
    {
        var run = unit.Run;
        var each = run?.Each;
        var repeat = run?.Repeat;
        var wrapped = each is not null || repeat is not null;
        var scope = unit.Container.Scope;

        var body = Body(unit, wrapped, scope);
        if (repeat is { Max: > 1 } limit)
            body = body with { MaxExecutions = limit.Max };

        if (!wrapped)
        {
            nodes.Add(unit.NodeId, body);
            if (unit.Fallback is not null)
                nodes.Add(unit.FallbackId, Recovery(unit));
            return;
        }

        var inner = new Scope($"{scope.GraphId}/{unit.NodeId}.{(each is not null ? "each" : "repeat")}");
        inner.Edges.Add(new EdgeSpec { From = ToolGraphKinds.EntryNodeId, To = unit.NodeId });
        inner.Edges.Add(new EdgeSpec { From = unit.NodeId, To = ToolGraphKinds.ExitNodeId });
        if (repeat is { Max: > 1 } loop)
        {
            var (until, _, _) = ReadWhen(loop.Until, unit, inner, self: unit);
            inner.Edges.Add(new EdgeSpec
            {
                From = unit.NodeId,
                To = unit.NodeId,
                When = until is null ? null : Expression.Operator("not", until),
                MaxTraversals = loop.Max - 1,
                Delay = loop.Delay is { } delay ? Duration(delay) : null
            });
        }
        var innerNodes = new Dictionary<string, NodeConfig> { [unit.NodeId] = body };
        if (unit.Fallback is not null)
            innerNodes.Add(unit.FallbackId, Recovery(unit));
        var innerGraph = Graph(inner, innerNodes, [unit.NodeId], null);

        var replay = ReplayOf(unit);
        var policy = Policy(unit, scope, scope);
        if (each is null)
        {
            nodes.Add(unit.NodeId, new NodeConfig
            {
                Id = unit.NodeId,
                Name = "repeat",
                Type = NodeKindConfig.SubGraph,
                SubGraph = innerGraph,
                Config = Element(Common(unit, includeOptions: false)),
                ErrorPolicy = policy,
                Replay = replay
            });
            return;
        }

        var mapOver = MapOver(unit, each);
        var cap = _effectiveConcurrency;
        var tasks = unit.Changes && run!.MaxConcurrency is null ? 1 : Math.Min(run!.MaxConcurrency ?? cap, cap);
        var config = Common(unit, includeOptions: false);
        config["each"] = each;
        config["as"] = unit.AsName;
        if (run.MaxConcurrency is { } stepMax)
            config["maxConcurrency"] = stepMax;
        Join(config, unit, scope);
        nodes.Add(unit.NodeId, new NodeConfig
        {
            Id = unit.NodeId,
            Name = "each",
            Type = NodeKindConfig.Map,
            MapOver = mapOver,
            MapInputChannel = mapOver is null ? $"toolgraph.each.{unit.NodeId}" : null,
            MapProcessorGraph = innerGraph,
            MaxParallelMapTasks = tasks,
            MapErrorMode = unit.OnError == OnErrorMode.Stop ? MapErrorModeConfig.FailFast : MapErrorModeConfig.ContinueWithNulls,
            Config = Element(config),
            ErrorPolicy = policy,
            Replay = replay
        });
    }

    // Where the map reads its list; null when the list is in another graph, and the runtime puts it in the map's input channel.
    private string? MapOver(Unit unit, string each)
    {
        if (!ToolGraphString.TryParse(each, out var parsed, out _) || parsed is not ToolGraphString.WholeReference whole)
            throw new InvalidOperationException($"{unit.Path}: each is not a reference.");
        var scope = unit.Container.Scope;
        _deferred = false;
        var path = Reference(whole.Path, unit, scope, self: null, wrap: false);
        if (_deferred)
        {
            _deferred = false;
            return null;
        }
        return path switch
        {
            PathExpression p => p.Path,
            _ => throw new InvalidOperationException($"{unit.Path}: each cannot read '{each}'.")
        };
    }

    // The node that does the step's work: a handler, or the group's sub-graph.
    private NodeConfig Body(Unit unit, bool wrapped, Scope scope)
    {
        TimeSpan? timeout = unit.Run?.Timeout is { } text ? Duration(text) : null;
        var config = Common(unit);
        switch (unit.Step)
        {
            case ToolStep tool:
                config["tool"] = tool.Call;
                if (tool.Args is { ValueKind: not (JsonValueKind.Null or JsonValueKind.Undefined) } args)
                    config["args"] = JsonNode.Parse(args.GetRawText());
                config["readOnly"] = unit.ReadOnly;
                break;
            case DataStep data:
                foreach (var (key, field) in DataKeys(data))
                    config[key] = JsonNode.Parse(field.GetRawText());
                break;
            case ValueStep value:
                config["value"] = JsonNode.Parse(value.Value.GetRawText());
                break;
            case GroupStep group:
                if (group.Parallel == true)
                    config["parallel"] = true;
                break;
        }
        Join(config, unit, scope);

        var policy = Policy(unit, wrapped ? null : scope, scope, body: true);
        var replay = ReplayOf(unit);
        var contract = unit.OnError == OnErrorMode.Fallback ? OutputContract : null;

        if (unit.Step is GroupStep)
        {
            var last = LastResult(unit.Body!);
            return new NodeConfig
            {
                Id = unit.NodeId,
                Name = "group",
                Type = NodeKindConfig.SubGraph,
                SubGraph = BuildGraph(unit.Body!, last is null ? null : [last.Exit]),
                Config = Element(config),
                Timeout = timeout,
                ErrorPolicy = policy,
                Replay = replay,
                OutputContract = contract
            };
        }

        var (name, handler) = unit.Step switch
        {
            ToolStep tool => (tool.Call, ToolGraphKinds.Call),
            DataStep => ("data", ToolGraphKinds.Data),
            _ => ("value", ToolGraphKinds.Value)
        };
        return new NodeConfig
        {
            Id = unit.NodeId,
            Name = name,
            Type = NodeKindConfig.Handler,
            HandlerName = handler,
            Config = Element(config),
            Timeout = timeout,
            ErrorPolicy = policy,
            Replay = replay,
            OutputContract = contract
        };
    }

    private static IEnumerable<(string Name, JsonElement Value)> DataKeys(DataStep data)
    {
        yield return ("from", data.From);
        if (data.Filter is { } filter) yield return ("filter", filter);
        if (data.Distinct is { } distinct) yield return ("distinct", distinct);
        if (data.Sort is { } sort) yield return ("sort", sort);
        if (data.Skip is { } skip) yield return ("skip", Number(skip));
        if (data.Take is { } take) yield return ("take", Number(take));
        if (data.Pick is { } pick) yield return ("pick", pick);
        if (data.Flatten is { } flatten) yield return ("flatten", flatten);
        if (data.Group is { } group) yield return ("group", Text(group));
        if (data.Count is { } count) yield return ("count", count);
        if (data.Sum is { } sum) yield return ("sum", sum);
        if (data.Avg is { } avg) yield return ("avg", avg);
        if (data.Min is { } min) yield return ("min", min);
        if (data.Max is { } max) yield return ("max", max);
    }

    private static JsonElement Number(int value) => Element(JsonValue.Create(value)!);

    private static JsonElement Text(string value) => Element(JsonValue.Create(value)!);

    // What the runtime needs of a step node: where it is in the plan, and its settings it reads itself.
    private static JsonObject Common(Unit unit, bool includeOptions = true)
    {
        var config = new JsonObject { ["path"] = unit.Path };
        if (unit.Id is { } id)
            config["id"] = id;
        if (unit.WhenDeferred)
            config["when"] = JsonNode.Parse(unit.Step.When!.Value.GetRawText());
        if (!includeOptions)
            return config;
        if (unit.Run is { } run)
        {
            if (run.Each is not null)
                config["as"] = unit.AsName;
            config["onError"] = unit.OnError switch
            {
                OnErrorMode.Stop => "stop",
                OnErrorMode.Continue => "continue",
                OnErrorMode.Fallback => "fallback",
                _ => "skipDependents"
            };
            if (run.Repeat is { } repeat)
            {
                var node = new JsonObject
                {
                    ["until"] = JsonNode.Parse(repeat.Until.GetRawText()),
                    ["max"] = repeat.Max
                };
                if (repeat.Delay is { } delay)
                    node["delay"] = delay;
                config["repeat"] = node;
            }
        }
        return config;
    }

    // A step whose when uses upstream joins by it; any other step joins when everything it waits for succeeded. Graph's own rule
    // is that a node runs when any edge into it holds, so the runtime has to enforce "all" (see the notes).
    private static void Join(JsonObject config, Unit unit, Scope scope)
    {
        var rule = scope.Edges.Where(edge => edge.To == unit.Entry).Select(static edge => edge.Upstream).FirstOrDefault(static rule => rule is not null);
        if (rule is { } found)
            config["join"] = found switch
            {
                UpstreamRule.OneSuccess => "oneSuccess",
                UpstreamRule.AllDone => "allDone",
                _ => "allDoneOneSuccess"
            };
    }

    private NodeConfig Recovery(Unit unit)
    {
        var last = LastResult(unit.Fallback!);
        var config = new JsonObject { ["path"] = unit.Path + ".onError.fallback", ["step"] = unit.NodeId };
        if (last is not null)
            config["result"] = last.Exit;
        return new NodeConfig
        {
            Id = unit.FallbackId,
            Name = "fallback",
            Type = NodeKindConfig.Handler,
            HandlerName = ToolGraphKinds.Fallback,
            RecoveryOnly = true,
            Config = Element(config),
            SubGraph = BuildGraph(unit.Fallback!, last is null ? null : [last.Exit]),
            OutputContract = OutputContract,
            Replay = FallbackReplay(unit)
        };
    }

    private static NodeReplayPolicy FallbackReplay(Unit unit) =>
        unit.Fallback!.Units.Any(static u => ReplayOf(u) == NodeReplayPolicy.Never) ? NodeReplayPolicy.Never : NodeReplayPolicy.Idempotent;

    // A node never inherits Graph's default of stopping the graph; every node says what a failure does. The tool's replay policy
    // decides the node's (a node holding other nodes is idempotent only if all of them are).
    private static NodeReplayPolicy ReplayOf(Unit unit)
    {
        if (unit.Step is ToolStep && FunctionReplayPolicy.Resolve(unit.Tool!, null) != ReplayPolicy.Idempotent)
            return NodeReplayPolicy.Never;
        foreach (var container in ChildContainers(unit))
            if (container.Units.Any(static u => ReplayOf(u) == NodeReplayPolicy.Never))
                return NodeReplayPolicy.Never;
        return NodeReplayPolicy.Idempotent;
    }

    private ErrorPropagationPolicyConfig Policy(Unit unit, Scope? affectedIn, Scope scope, bool body = false)
    {
        _ = scope;
        if (body && unit.OnError == OnErrorMode.Fallback)
        {
            return new ErrorPropagationPolicyConfig
            {
                Mode = PropagationModeConfig.ExecuteFallback,
                ExhaustionMode = PropagationModeConfig.SkipDependents,
                FallbackNodeId = unit.FallbackId,
                AffectedNodes = affectedIn is null ? null : Affected(unit, affectedIn)
            };
        }
        return unit.OnError switch
        {
            OnErrorMode.Stop => new ErrorPropagationPolicyConfig { Mode = PropagationModeConfig.StopGraph },
            OnErrorMode.Continue => new ErrorPropagationPolicyConfig { Mode = PropagationModeConfig.Isolate },
            _ => SkipDependents(affectedIn is null ? null : Affected(unit, affectedIn))
        };
    }

    private static ErrorPropagationPolicyConfig SkipDependents(IReadOnlyList<string>? affected) =>
        new() { Mode = PropagationModeConfig.SkipDependents, AffectedNodes = affected };

    // Graph skips every descendant of a node that failed under SkipDependents, whatever the edge between them says. A step that
    // joins by upstream has to run after a failed source, so such a step (and what only it leads to) is left off the list.
    private IReadOnlyList<string>? Affected(Unit unit, Scope scope)
    {
        var joining = scope.Edges.Where(static e => e.Upstream is not null).Select(static e => e.To).ToHashSet(StringComparer.Ordinal);
        if (joining.Count == 0)
            return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>();
        var left = false;
        pending.Push(unit.NodeId);
        while (pending.TryPop(out var from))
        {
            foreach (var edge in scope.Edges.Where(e => e.From == from && e.To != e.From && e.To != ToolGraphKinds.ExitNodeId))
            {
                if (joining.Contains(edge.To))
                    left = true;
                else if (seen.Add(edge.To))
                    pending.Push(edge.To);
            }
        }
        // Nothing is left out unless a joining step is downstream: then the default (every descendant) is right.
        return left ? [.. seen.OrderBy(id => NodeIndex(scope, id))] : null;
    }

    private int NodeIndex(Scope scope, string id)
    {
        _ = scope;
        var unit = _units.FirstOrDefault(u => u.NodeId == id || u.JoinId == id || u.FallbackId == id || Enumerable.Range(0, u.Branches.Count).Any(i => u.GateId(i) == id));
        return unit?.Order ?? int.MaxValue;
    }

    private static Unit? LastResult(Container container) => container.Units.LastOrDefault(static u => !u.IsChoose);

    // Where a reference to a step reads it: the key of the node's outputs. A step with each has a list of per-item results.
    private static string BodyKeyOf(Unit unit) =>
        unit.Step is GroupStep && LastResult(unit.Body!) is { } last ? ResultKeyOf(last) : ToolGraphKinds.OutputKey;

    private static string ResultKeyOf(Unit unit) =>
        unit.Run?.Each is not null ? ToolGraphKinds.ResultsKey : BodyKeyOf(unit);

    private TimeSpan Duration(string text)
    {
        if (!ToolGraphDuration.TryParse(text, out var value))
            throw new InvalidOperationException($"'{text}' is not a duration.");
        return value > _options.Config.Timeout ? _options.Config.Timeout : value;
    }

    private static bool IsShown(JsonElement show) => show.ValueKind is JsonValueKind.True or JsonValueKind.Array;

    internal static JsonElement Element(JsonNode node)
    {
        using var document = JsonDocument.Parse(node.ToJsonString());
        return document.RootElement.Clone();
    }
}
