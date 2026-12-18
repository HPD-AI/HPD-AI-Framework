using System.Text.Json;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Core.Validation;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Agent.Workflows;

/// <summary>A registered workflow, checked and ready to run. It never changes once the runtime is built.</summary>
internal sealed record CompiledWorkflow(
    string Id,
    GraphDefinition Graph,
    IReadOnlyDictionary<string, WorkflowNodePlan> Agents,
    IReadOnlyList<string> OutputNodes)
{
    /// <summary>For a stored workflow, the revision and its graph, which a run saves to be resumed with.</summary>
    public (string Revision, string Config)? Stored { get; init; }

    /// <summary>The workflow's run settings for every agent node.</summary>
    public AgentRunConfig? Run { get; init; }

    public IReadOnlyList<SubAgentRunConfig>? SubAgentRuns { get; init; }

    /// <summary>The agents nodes name, which must exist each time the workflow runs.</summary>
    public IReadOnlyList<(string NodeId, string AgentId)> Referenced { get; init; } = [];

    /// <summary>The agents the workflow itself defines, registered while the workflow can run.</summary>
    public IReadOnlyList<(string AgentId, AgentConfig Config, string? Directory)> Owned { get; init; } = [];
}

/// <summary>Where one agent node runs.</summary>
internal sealed record WorkflowNodePlan(string NodeId, string AgentId, string ThreadName, ThreadRetention Retention)
{
    public AgentNodeOutput? Output { get; init; }

    public AgentRunConfig? Run { get; init; }

    public IReadOnlyList<SubAgentRunConfig>? SubAgentRuns { get; init; }

    public bool IncludeRequest { get; init; } = true;

    /// <summary>What the node receives, when it says.</summary>
    public string? Input { get; init; }
}

internal static class WorkflowCompiler
{
    /// <summary>Checks a workflow and registers the agents it defines.</summary>
    public static async Task<CompiledWorkflow> CreateAsync(
        string id,
        GraphDefinition graph,
        IReadOnlyDictionary<string, AgentConfig> inline,
        IReadOnlyDictionary<string, string>? directories,
        IReadOnlySet<string> handlers,
        AgentRuntimeFeatureContext context,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, NodeCode>? runs = null)
    {
        var workflow = await CheckAsync(
                id, graph, inline, directories, revision: null, handlers, context, cancellationToken, runs)
            .ConfigureAwait(false);
        await RegisterAsync(workflow, context, cancellationToken).ConfigureAwait(false);
        return workflow;
    }

    public static async Task RegisterAsync(
        CompiledWorkflow workflow,
        AgentRuntimeFeatureContext context,
        CancellationToken cancellationToken)
    {
        foreach (var (agentId, definition, source) in workflow.Owned)
            await context.SetAgentAsync(agentId, definition, source, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Checks a workflow without registering anything.</summary>
    /// <param name="revision">
    /// The revision of a stored workflow, which is part of the ids of the agents it defines, so that a run keeps its
    /// agents while a newer revision runs beside it.
    /// </param>
    /// <exception cref="WorkflowInvalidException">The workflow cannot run.</exception>
    public static async Task<CompiledWorkflow> CheckAsync(
        string id,
        GraphDefinition graph,
        IReadOnlyDictionary<string, AgentConfig> inline,
        IReadOnlyDictionary<string, string>? directories,
        string? revision,
        IReadOnlySet<string> handlers,
        AgentRuntimeFeatureContext context,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<string, NodeCode>? runs = null)
    {
        var errors = new List<string>();
        var validation = GraphValidator.Validate(graph);
        errors.AddRange(validation.Errors.Select(error => error.Message));

        var (threads, written, writtenSubAgents) = ReadSettings(graph.Config, errors);
        var run = runs?.GetValueOrDefault(string.Empty)?.Run ??
            (written is { } shared ? NodeRunConfigs.Read("Workflow", shared, context, errors) : null);
        if (run is not null)
        {
            try
            {
                NodeRunConfigs.RefuseSecurity(run, "Workflow run");
            }
            catch (AgentRunConfigurationException refused)
            {
                errors.Add($"{refused.Code}: {refused.Message}");
            }
        }

        var subAgentRuns = runs?.GetValueOrDefault(string.Empty)?.SubAgents ??
            (writtenSubAgents is { } list ? NodeRunConfigs.ReadSubAgents("Workflow", list, context, errors) : null);
        var agents = new Dictionary<string, WorkflowNodePlan>(StringComparer.Ordinal);
        var owned = new List<(string AgentId, AgentConfig Config, string? Directory)>();
        var referenced = new List<(string NodeId, string AgentId)>();
        var prefixOfAgents = revision is null ? $"wf.{id}." : $"wf.{id}.{revision}.";
        await CheckNodesAsync(graph, prefix: string.Empty, inMap: false).ConfigureAwait(false);

        var outputs = CheckShape(graph, errors);
        if (errors.Count > 0)
            throw new WorkflowInvalidException(id, errors);

        return new CompiledWorkflow(id, NeverReplayAgents(graph), agents, outputs) { Run = run, SubAgentRuns = subAgentRuns, Referenced = referenced, Owned = owned };

        // Nodes inside maps and sub-graphs are named by their path, such as "review/item".
        async Task CheckNodesAsync(GraphDefinition current, string prefix, bool inMap)
        {
            foreach (var node in current.Nodes.Where(node => node.Type is not (NodeType.Start or NodeType.End)))
            {
                var path = prefix + node.Id;
                if (node.Type is NodeType.Map or NodeType.SubGraph)
                {
                    await CheckInnerAsync(node, path, inMap).ConfigureAwait(false);
                    continue;
                }

                if (node.HandlerName != AgentNodes.HandlerName)
                {
                    if (node.HandlerName is null || !handlers.Contains(node.HandlerName))
                        errors.Add($"Node '{path}': no handler named '{node.HandlerName}' is registered.");
                    continue;
                }

                if (!AgentNodes.IsName(node.Id))
                {
                    errors.Add($"Node id '{path}' may use only letters, digits, '-', and '_'.");
                    continue;
                }

                if (!AgentNodeSpec.TryRead(node.Config, out var config, out var problem))
                {
                    errors.Add($"Node '{path}': {problem}");
                    continue;
                }

                if (prefix.Length == 0 && threads.ContainsKey(node.Id))
                    errors.Add($"'{node.Id}' names both a node and a thread.");

                var threadName = path.Replace('/', '.');
                var retention = config.Retention ?? ThreadRetention.NewEachRun;
                if (config.Thread is { } shared)
                {
                    if (inMap)
                        errors.Add($"Node '{path}': each item of a map has its own threads, so none can be shared.");
                    else if (threads.TryGetValue(shared, out var declared))
                        (threadName, retention) = (shared, declared);
                    else
                        errors.Add($"Node '{path}': thread '{shared}' is not declared.");
                }

                if (inMap && retention == ThreadRetention.Reuse)
                    errors.Add($"Node '{path}': a thread inside a map cannot be reused between runs.");

                AgentConfig? own = null;
                var source = directories?.GetValueOrDefault(node.Id) ?? directories?.GetValueOrDefault(string.Empty);
                if (config.Inline)
                {
                    if (!inline.TryGetValue(path, out own))
                    {
                        errors.Add($"Node '{path}': its agent was defined in code and is not part of the graph. " +
                            (prefix.Length == 0
                                ? "Register the workflow from the builder that defined it, or name a registered agent."
                                : "Inside a map or sub-graph, name a registered agent."));
                        continue;
                    }
                }
                else if (config.Definition is { } written)
                {
                    try
                    {
                        own = context.ParseAgentConfig(written.GetRawText());
                    }
                    catch (Exception exception) when (exception is not OperationCanceledException)
                    {
                        errors.Add($"Node '{path}': its agent is not valid. {exception.Message}");
                        continue;
                    }
                }
                else if (config.File is not null)
                {
                    errors.Add($"Node '{path}': 'agentFile' is read when a workflow is loaded with AgentWorkflow.FromFile.");
                    continue;
                }

                var agentId = own is null ? config.AgentId! : prefixOfAgents + path.Replace('/', '.');
                var plan = new WorkflowNodePlan(path, agentId, threadName, retention)
                {
                    Output = config.Output,
                    // A run config built in code is the object itself; one written as data is read here.
                    SubAgentRuns = (prefix.Length == 0 ? runs?.GetValueOrDefault(node.Id)?.SubAgents : null) ??
                        (config.SubAgentRuns is { } nodeSubAgents
                            ? NodeRunConfigs.ReadSubAgents($"Node '{path}'", nodeSubAgents, context, errors)
                            : null),
                    Run = (prefix.Length == 0 ? runs?.GetValueOrDefault(node.Id)?.Run : null) ??
                        (config.Run is { } nodeRun ? NodeRunConfigs.Read($"Node '{path}'", nodeRun, context, errors) : null),
                    IncludeRequest = config.IncludeRequest,
                    Input = node.InputTemplate
                };
                var exists = await context.Runtime.Agents.GetAsync(agentId, cancellationToken).ConfigureAwait(false) is not null;
                if (own is null)
                {
                    referenced.Add((path, agentId));
                    if (!exists)
                        errors.Add($"Node '{path}': there is no agent '{agentId}'.");
                }
                else
                {
                    if (exists)
                        errors.Add($"Node '{path}': an agent with the id '{agentId}' already exists.");
                    // An agent written as data is checked as a stored one would be, before any run needs it.
                    if (!config.Inline)
                        errors.AddRange(context.Runtime.Agents.Validate(own)
                            .Select(error => $"Node '{path}': {error}"));
                    owned.Add((agentId, own, source));
                }

                agents[path] = plan;

                CheckHandoff(current, node, config.Output, errors);
            }
        }

        async Task CheckInnerAsync(Node node, string path, bool inMap)
        {
            // Inner paths name threads and agents, so two paths must never read the same.
            if (!AgentNodes.IsName(node.Id))
            {
                errors.Add($"Node id '{path}' may use only letters, digits, '-', and '_'.");
                return;
            }

            if (node.SubGraphRef is not null || node.MapProcessorGraphRef is not null)
            {
                errors.Add($"Node '{path}': a graph named by reference is not supported in workflows yet.");
                return;
            }

            var inner = new[] { node.SubGraph, node.MapProcessorGraph, node.MapDefaultGraph }
                .Concat(node.MapProcessorGraphs?.Values ?? Enumerable.Empty<GraphDefinition>())
                .Where(graph => graph is not null)
                .ToList();
            if (inner.Count == 0)
            {
                errors.Add($"Node '{path}': it has no graph to run.");
                return;
            }

            // A map that routes items to several graphs would give their nodes the same paths.
            if (inner.Count > 1)
            {
                errors.Add($"Node '{path}': a map in a workflow runs one graph.");
                return;
            }

            var graph = inner[0]!;
            errors.AddRange(GraphValidator.Validate(graph).Errors.Select(error => $"Node '{path}': {error.Message}"));
            if (graph.Config is { ValueKind: not JsonValueKind.Null })
                errors.Add($"Node '{path}': threads and run settings are set on the workflow, not on a graph inside it.");
            var reached = new List<string>();
            CheckReach(graph, reached);
            errors.AddRange(reached.Select(error => $"Node '{path}': {error}"));
            await CheckNodesAsync(graph, path + "/", inMap || node.Type == NodeType.Map).ConfigureAwait(false);
        }
    }

    // A target without an edge would never run, and an edge without a condition would run its target whatever the
    // agent chose.
    // An agent turn has effects of its own, such as messages and tool calls, so one cut off by a crash or a stop is not
    // run again on resume: it settles failed as effect unknown, and the node's error policy applies.
    private static GraphDefinition NeverReplayAgents(GraphDefinition graph) => graph with
    {
        Nodes = graph.Nodes.Select(node => node.HandlerName == AgentNodes.HandlerName
            ? node with { Replay = NodeReplayPolicy.Never }
            : node with
            {
                SubGraph = node.SubGraph is { } sub ? NeverReplayAgents(sub) : null,
                MapProcessorGraph = node.MapProcessorGraph is { } processor ? NeverReplayAgents(processor) : null,
                MapDefaultGraph = node.MapDefaultGraph is { } fallback ? NeverReplayAgents(fallback) : null,
                MapProcessorGraphs = node.MapProcessorGraphs?.ToDictionary(pair => pair.Key, pair => NeverReplayAgents(pair.Value))
            }).ToList()
    };

    private static void CheckHandoff(GraphDefinition graph, Node node, AgentNodeOutput? output, List<string> errors)
    {
        foreach (var target in output?.Handoff?.Keys ?? Enumerable.Empty<string>())
        {
            var edges = graph.Edges.Where(edge => edge.From == node.Id && edge.To == target).ToList();
            if (edges.Count == 0)
                errors.Add($"Node '{node.Id}': it can hand off to '{target}', but no edge leads there.");
            else if (edges.Any(edge => edge.When is null && edge.Upstream is null && !edge.IsDefault))
                errors.Add($"Node '{node.Id}': the edge to '{target}' needs a condition, such as handoff_target equals '{target}'.");
        }
    }

    // The rules a workflow adds to any graph: a stated start, no unreachable node, and an unambiguous output.
    private static bool CheckReach(GraphDefinition graph, List<string> errors)
    {
        var next = graph.Edges.ToLookup(edge => edge.From, edge => edge.To, StringComparer.Ordinal);
        if (!next[graph.EntryNodeId].Any())
        {
            errors.Add("Say which node the workflow starts with.");
            return false;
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
        return true;
    }

    private static IReadOnlyList<string> CheckShape(GraphDefinition graph, List<string> errors)
    {
        if (!CheckReach(graph, errors))
            return [];
        var next = graph.Edges.ToLookup(edge => edge.From, edge => edge.To, StringComparer.Ordinal);
        var steps = graph.Nodes
            .Where(node => node.Type is not (NodeType.Start or NodeType.End))
            .ToList();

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
                .All(edge => edge.When is not null || edge.Upstream is not null || edge.IsDefault))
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

    private static (Dictionary<string, ThreadRetention> Threads, JsonElement? Run, JsonElement? SubAgentRuns) ReadSettings(
        JsonElement? settings,
        List<string> errors)
    {
        var threads = new Dictionary<string, ThreadRetention>(StringComparer.Ordinal);
        JsonElement? run = null;
        JsonElement? subAgentRuns = null;
        if (settings is not { } value || value.ValueKind == JsonValueKind.Null)
            return (threads, run, subAgentRuns);
        if (value.ValueKind != JsonValueKind.Object)
        {
            errors.Add("The graph's settings must be an object.");
            return (threads, run, subAgentRuns);
        }

        foreach (var setting in value.EnumerateObject())
        {
            if (setting.Name == "subAgentRuns")
            {
                if (NodeRunConfigs.IsSubAgentData(setting.Value))
                    subAgentRuns = setting.Value.Clone();
                else
                    errors.Add("Workflow: its subagent run configs must be a list.");
                continue;
            }

            if (setting.Name == "run")
            {
                if (NodeRunConfigs.IsData(setting.Value))
                    run = setting.Value.Clone();
                else
                    errors.Add("Workflow: its run config must be an object.");
                continue;
            }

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

        return (threads, run, subAgentRuns);
    }
}
