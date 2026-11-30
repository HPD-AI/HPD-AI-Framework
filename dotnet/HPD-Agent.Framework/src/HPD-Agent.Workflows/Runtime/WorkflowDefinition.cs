using System.Text.Json;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Core.Validation;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Agent.Workflows;

/// <summary>A registered workflow, checked and ready to run. It never changes once the runtime is built.</summary>
internal sealed record WorkflowDefinition(
    string Id,
    GraphDefinition Graph,
    IReadOnlyDictionary<string, WorkflowNodePlan> Agents,
    IReadOnlyList<string> OutputNodes);

/// <summary>Where one agent node runs.</summary>
internal sealed record WorkflowNodePlan(string NodeId, string AgentId, string ThreadName, ThreadRetention Retention)
{
    public AgentNodeOutput? Output { get; init; }
}

internal static class WorkflowDefinitions
{
    public static async Task<WorkflowDefinition> CreateAsync(
        string id,
        GraphDefinition graph,
        IReadOnlyDictionary<string, AgentConfig> inline,
        IReadOnlySet<string> handlers,
        AgentRuntimeFeatureContext context,
        CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var validation = GraphValidator.Validate(graph);
        errors.AddRange(validation.Errors.Select(error => error.Message));

        var threads = ReadThreads(graph.Config, errors);
        var agents = new Dictionary<string, WorkflowNodePlan>(StringComparer.Ordinal);
        var inlineNodes = new List<(WorkflowNodePlan Plan, AgentConfig Config)>();
        foreach (var node in graph.Nodes.Where(node => node.Type is not (NodeType.Start or NodeType.End)))
        {
            if (node.Type is NodeType.Map or NodeType.SubGraph)
            {
                errors.Add($"Node '{node.Id}': map and sub-graph nodes are not supported in workflows yet.");
                continue;
            }

            if (node.HandlerName != AgentNodes.HandlerName)
            {
                if (node.HandlerName is null || !handlers.Contains(node.HandlerName))
                    errors.Add($"Node '{node.Id}': no handler named '{node.HandlerName}' is registered.");
                continue;
            }

            if (!AgentNodes.IsName(node.Id))
            {
                errors.Add($"Node id '{node.Id}' may use only letters, digits, '-', and '_'.");
                continue;
            }

            if (!AgentNodeSpec.TryRead(node.Config, out var config, out var problem))
            {
                errors.Add($"Node '{node.Id}': {problem}");
                continue;
            }

            if (threads.ContainsKey(node.Id))
                errors.Add($"'{node.Id}' names both a node and a thread.");

            var threadName = node.Id;
            var retention = config.Retention ?? ThreadRetention.NewEachRun;
            if (config.Thread is { } shared)
            {
                if (threads.TryGetValue(shared, out var declared))
                    (threadName, retention) = (shared, declared);
                else
                    errors.Add($"Node '{node.Id}': thread '{shared}' is not declared.");
            }

            if (config.Inline)
            {
                if (!inline.TryGetValue(node.Id, out var definition))
                {
                    errors.Add($"Node '{node.Id}': its agent was defined in code and is not part of the graph. " +
                        "Register the workflow from the builder that defined it, or name a registered agent.");
                    continue;
                }

                var plan = new WorkflowNodePlan(node.Id, $"wf.{id}.{node.Id}", threadName, retention)
                {
                    Output = config.Output
                };
                if (await context.Runtime.Agents.GetAsync(plan.AgentId, cancellationToken).ConfigureAwait(false) is not null)
                    errors.Add($"Node '{node.Id}': an agent with the id '{plan.AgentId}' already exists.");
                agents[node.Id] = plan;
                inlineNodes.Add((plan, definition));
            }
            else
            {
                if (await context.Runtime.Agents.GetAsync(config.AgentId!, cancellationToken).ConfigureAwait(false) is null)
                    errors.Add($"Node '{node.Id}': there is no agent '{config.AgentId}'.");
                agents[node.Id] = new WorkflowNodePlan(node.Id, config.AgentId!, threadName, retention)
                {
                    Output = config.Output
                };
            }

            CheckHandoff(graph, node, config.Output, errors);
        }

        var outputs = CheckShape(graph, errors);
        if (errors.Count > 0)
        {
            throw new InvalidOperationException(
                $"Workflow '{id}' is not valid:{System.Environment.NewLine}- {string.Join(System.Environment.NewLine + "- ", errors)}");
        }

        foreach (var (plan, definition) in inlineNodes)
        {
            await context.SetAgentAsync(plan.AgentId, definition, cancellationToken: cancellationToken)
                .ConfigureAwait(false);
        }

        return new WorkflowDefinition(id, graph, agents, outputs);
    }

    // A target without an edge would never run, and an edge without a condition would run its target whatever the
    // agent chose.
    private static void CheckHandoff(GraphDefinition graph, Node node, AgentNodeOutput? output, List<string> errors)
    {
        foreach (var target in output?.Handoff?.Keys ?? Enumerable.Empty<string>())
        {
            var edges = graph.Edges.Where(edge => edge.From == node.Id && edge.To == target).ToList();
            if (edges.Count == 0)
                errors.Add($"Node '{node.Id}': it can hand off to '{target}', but no edge leads there.");
            else if (edges.Any(edge => edge.Condition is null or { Type: ConditionType.Always }))
                errors.Add($"Node '{node.Id}': the edge to '{target}' needs a condition, such as handoff_target equals '{target}'.");
        }
    }

    // The rules a workflow adds to any graph: a stated start, no unreachable node, and an unambiguous output.
    private static IReadOnlyList<string> CheckShape(GraphDefinition graph, List<string> errors)
    {
        var next = graph.Edges.ToLookup(edge => edge.From, edge => edge.To, StringComparer.Ordinal);
        if (!next[graph.EntryNodeId].Any())
        {
            errors.Add("Say which node the workflow starts with.");
            return [];
        }

        var reached = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>([graph.EntryNodeId]);
        foreach (var fallback in graph.Nodes.Select(node => node.ErrorPolicy?.FallbackNodeId))
        {
            if (fallback is not null)
                pending.Push(fallback);
        }

        while (pending.TryPop(out var current))
        {
            if (!reached.Add(current))
                continue;
            foreach (var target in next[current])
                pending.Push(target);
        }

        var steps = graph.Nodes
            .Where(node => node.Type is not (NodeType.Start or NodeType.End))
            .ToList();
        foreach (var node in steps.Where(node => !node.RecoveryOnly && !reached.Contains(node.Id)))
            errors.Add($"Node '{node.Id}' cannot be reached from the start.");

        if (graph.OutputNodes is { Count: > 0 } declared)
        {
            foreach (var output in declared.Where(output => steps.All(node => node.Id != output)))
                errors.Add($"Output node '{output}' does not exist.");
            return declared;
        }

        // A node can finish the workflow when nothing is certain to run after it.
        var finishers = steps
            .Where(node => !node.RecoveryOnly)
            .Where(node => graph.Edges
                .Where(edge => edge.From == node.Id && edge.To != graph.ExitNodeId)
                .All(edge => edge.Condition is { Type: not ConditionType.Always }))
            .Select(node => node.Id)
            .ToList();
        if (HasLoop(graph, next) || finishers.Count != 1)
        {
            errors.Add("Say which node's answer is the output: the workflow has a loop or can finish at more than one node.");
            return [];
        }

        return finishers;
    }

    private static bool HasLoop(GraphDefinition graph, ILookup<string, string> next)
    {
        var done = new HashSet<string>(StringComparer.Ordinal);
        var path = new HashSet<string>(StringComparer.Ordinal);
        return graph.Nodes.Any(node => Visit(node.Id));

        bool Visit(string id)
        {
            if (path.Contains(id))
                return true;
            if (!done.Add(id))
                return false;
            path.Add(id);
            var found = next[id].Any(Visit);
            path.Remove(id);
            return found;
        }
    }

    private static Dictionary<string, ThreadRetention> ReadThreads(JsonElement? settings, List<string> errors)
    {
        var threads = new Dictionary<string, ThreadRetention>(StringComparer.Ordinal);
        if (settings is not { } value || value.ValueKind == JsonValueKind.Null)
            return threads;
        if (value.ValueKind != JsonValueKind.Object)
        {
            errors.Add("The graph's settings must be an object.");
            return threads;
        }

        foreach (var setting in value.EnumerateObject())
        {
            if (setting.Name != "threads" || setting.Value.ValueKind != JsonValueKind.Object)
            {
                errors.Add($"'{setting.Name}' is not a workflow setting.");
                continue;
            }

            foreach (var thread in setting.Value.EnumerateObject())
            {
                var retention = ThreadRetention.NewEachRun;
                var valid = AgentNodes.IsName(thread.Name) && thread.Value.ValueKind == JsonValueKind.Object &&
                    thread.Value.EnumerateObject().All(property =>
                        property.Name == "retention" && AgentNodes.TryReadRetention(property.Value, out retention));
                if (valid)
                    threads[thread.Name] = retention;
                else
                    errors.Add($"Thread '{thread.Name}' is not declared correctly.");
            }
        }

        return threads;
    }
}
