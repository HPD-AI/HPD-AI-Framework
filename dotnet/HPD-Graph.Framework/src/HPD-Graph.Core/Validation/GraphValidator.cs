using HPD.Graph.Abstractions.Expressions;
using HPD.Graph.Abstractions.Graph;
using HPD.Graph.Abstractions.Validation;
using GraphDefinition = HPD.Graph.Abstractions.Graph.Graph;

namespace HPD.Graph.Core.Validation;

/// <summary>
/// Validates graph structure and configuration.
/// </summary>
public static class GraphValidator
{
    /// <summary>
    /// Validate a graph definition.
    /// </summary>
    public static GraphValidationResult Validate(GraphDefinition graph)
    {
        var errors = new List<GraphValidationError>();
        var warnings = new List<GraphValidationWarning>();

        // Check basic structure
        ValidateBasicStructure(graph, errors);
        ValidateLimits(graph, errors);

        // Check for cycles
        ValidateCycles(graph, errors, warnings);

        // Check for unreachable nodes
        ValidateReachability(graph, errors, warnings);

        // Check for orphaned nodes
        ValidateOrphanedNodes(graph, warnings);

        // Check handler names
        ValidateHandlerNames(graph, warnings);

        // Check default edges
        ValidateDefaultEdges(graph, errors);
        ValidateEdgeRouting(graph, errors);
        ValidateNamedNodes(graph, errors);
        ValidateApprovals(graph, errors);
        ValidateTemplates(graph, errors);

        // Check map nodes
        ValidateMapNodes(graph, errors, warnings);
        ValidateSubGraphRefs(graph, warnings);
        if (Abstractions.Artifacts.ArtifactDependencies.FindCycle(graph) is { } cycle)
        {
            errors.Add(new GraphValidationError
            {
                Code = "ARTIFACT_DEPENDENCY_CYCLE",
                Message = $"A node that requires an artifact runs after its producer, and here that forms a cycle: {string.Join(" -> ", cycle)}.",
                NodeId = cycle[0]
            });
        }

        // Check port-based routing
        ValidatePortRouting(graph, errors, warnings);

        if (errors.Count > 0)
        {
            return GraphValidationResult.Failure(errors, warnings);
        }

        return GraphValidationResult.Success(warnings);
    }

    // A limit is optional, and one that is set has to allow something to happen.
    private static void ValidateLimits(GraphDefinition graph, List<GraphValidationError> errors)
    {
        void Check(bool valid, string message, string? nodeId = null)
        {
            if (!valid)
                errors.Add(new GraphValidationError { Code = "INVALID_LIMIT", Message = message, NodeId = nodeId });
        }

        Check(graph.MaxIterations is null or >= 1, "MaxIterations must be at least 1.");
        Check(graph.MaxParallelExecutions is null or >= 1, "MaxParallelExecutions must be at least 1.");
        Check(graph.ExecutionTimeout is not { } run || run > TimeSpan.Zero, "ExecutionTimeout must be positive.");
        foreach (var node in graph.Nodes)
        {
            Check(node.MaxExecutions is null or >= 1, $"Node '{node.Id}': MaxExecutions must be at least 1.", node.Id);
            Check(node.MaxParallelExecutions is null or >= 1,
                $"Node '{node.Id}': MaxParallelExecutions must be at least 1.", node.Id);
            Check(node.MapItems is null or { ValueKind: System.Text.Json.JsonValueKind.Array },
                $"Node '{node.Id}': MapItems must be a list.", node.Id);
            Check(node.MapItems is null || string.IsNullOrWhiteSpace(node.MapOver),
                $"Node '{node.Id}': a map runs over MapItems or MapOver, not both.", node.Id);
            Check(node.MaxParallelMapTasks is null or >= 0,
                $"Node '{node.Id}': MaxParallelMapTasks cannot be negative.", node.Id);
            Check(node.Timeout is not { } limit || limit > TimeSpan.Zero,
                $"Node '{node.Id}': Timeout must be positive.", node.Id);
        }
    }

    private static void ValidateBasicStructure(GraphDefinition graph, List<GraphValidationError> errors)
    {
        // Check for START node
        var startNode = graph.GetNode(graph.EntryNodeId);
        if (startNode == null)
        {
            errors.Add(new GraphValidationError
            {
                Code = "MISSING_START",
                Message = $"Entry node '{graph.EntryNodeId}' not found in graph"
            });
        }
        else if (startNode.Type != NodeType.Start)
        {
            errors.Add(new GraphValidationError
            {
                Code = "INVALID_START",
                Message = $"Entry node '{graph.EntryNodeId}' is not of type Start",
                NodeId = startNode.Id
            });
        }

        // Check for END node
        var endNode = graph.GetNode(graph.ExitNodeId);
        if (endNode == null)
        {
            errors.Add(new GraphValidationError
            {
                Code = "MISSING_END",
                Message = $"Exit node '{graph.ExitNodeId}' not found in graph"
            });
        }
        else if (endNode.Type != NodeType.End)
        {
            errors.Add(new GraphValidationError
            {
                Code = "INVALID_END",
                Message = $"Exit node '{graph.ExitNodeId}' is not of type End",
                NodeId = endNode.Id
            });
        }

        // Check for duplicate node IDs
        var nodeIds = new HashSet<string>();
        foreach (var node in graph.Nodes)
        {
            if (!nodeIds.Add(node.Id))
            {
                errors.Add(new GraphValidationError
                {
                    Code = "DUPLICATE_NODE_ID",
                    Message = $"Duplicate node ID: {node.Id}",
                    NodeId = node.Id
                });
            }
        }

        // Check edge references
        foreach (var edge in graph.Edges)
        {
            if (graph.GetNode(edge.From) == null)
            {
                errors.Add(new GraphValidationError
                {
                    Code = "INVALID_EDGE_FROM",
                    Message = $"Edge references non-existent source node: {edge.From}"
                });
            }

            if (graph.GetNode(edge.To) == null)
            {
                errors.Add(new GraphValidationError
                {
                    Code = "INVALID_EDGE_TO",
                    Message = $"Edge references non-existent target node: {edge.To}"
                });
            }
        }
    }

    private static void ValidateCycles(GraphDefinition graph, List<GraphValidationError> errors, List<GraphValidationWarning> warnings)
    {
        // Simple cycle detection using DFS
        var visited = new HashSet<string>();
        var recursionStack = new HashSet<string>();

        foreach (var node in graph.Nodes.Where(n => n.Type != NodeType.Start && n.Type != NodeType.End))
        {
            if (HasCycle(graph, node.Id, visited, recursionStack))
            {
                warnings.Add(new GraphValidationWarning
                {
                    Code = "CYCLE_DETECTED",
                    Message = $"Cycle detected involving node: {node.Id}. Without MaxIterations it ends only when its loop condition does.",
                    NodeId = node.Id
                });
            }
        }
    }

    private static bool HasCycle(GraphDefinition graph, string nodeId, HashSet<string> visited, HashSet<string> recursionStack)
    {
        if (!visited.Contains(nodeId))
        {
            visited.Add(nodeId);
            recursionStack.Add(nodeId);

            foreach (var edge in graph.GetOutgoingEdges(nodeId))
            {
                if (!visited.Contains(edge.To))
                {
                    if (HasCycle(graph, edge.To, visited, recursionStack))
                    {
                        return true;
                    }
                }
                else if (recursionStack.Contains(edge.To))
                {
                    return true; // Cycle detected
                }
            }
        }

        recursionStack.Remove(nodeId);
        return false;
    }

    private static void ValidateReachability(GraphDefinition graph, List<GraphValidationError> errors, List<GraphValidationWarning> warnings)
    {
        // BFS from START to find all reachable nodes
        var reachable = new HashSet<string>();
        var queue = new Queue<string>();

        queue.Enqueue(graph.EntryNodeId);
        reachable.Add(graph.EntryNodeId);

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();

            foreach (var edge in graph.GetOutgoingEdges(current))
            {
                if (reachable.Add(edge.To))
                {
                    queue.Enqueue(edge.To);
                }
            }
        }

        // Check if END is reachable
        if (!reachable.Contains(graph.ExitNodeId))
        {
            errors.Add(new GraphValidationError
            {
                Code = "UNREACHABLE_END",
                Message = "End node is not reachable from Start node"
            });
        }

        // Warn about unreachable nodes
        foreach (var node in graph.Nodes.Where(n => n.Type != NodeType.Start && n.Type != NodeType.End))
        {
            if (!reachable.Contains(node.Id))
            {
                warnings.Add(new GraphValidationWarning
                {
                    Code = "UNREACHABLE_NODE",
                    Message = $"Node '{node.Id}' is not reachable from Start",
                    NodeId = node.Id
                });
            }
        }
    }

    private static void ValidateOrphanedNodes(GraphDefinition graph, List<GraphValidationWarning> warnings)
    {
        foreach (var node in graph.Nodes.Where(n => n.Type != NodeType.Start && n.Type != NodeType.End))
        {
            var incomingCount = graph.GetIncomingEdges(node.Id).Count;
            var outgoingCount = graph.GetOutgoingEdges(node.Id).Count;

            if (incomingCount == 0 && outgoingCount == 0)
            {
                warnings.Add(new GraphValidationWarning
                {
                    Code = "ORPHANED_NODE",
                    Message = $"Node '{node.Id}' has no incoming or outgoing edges",
                    NodeId = node.Id
                });
            }
        }
    }

    private static void ValidateHandlerNames(GraphDefinition graph, List<GraphValidationWarning> warnings)
    {
        foreach (var node in graph.Nodes.Where(n => n.Type == NodeType.Handler || n.Type == NodeType.Router))
        {
            if (string.IsNullOrWhiteSpace(node.HandlerName))
            {
                warnings.Add(new GraphValidationWarning
                {
                    Code = "MISSING_HANDLER_NAME",
                    Message = $"Node '{node.Id}' is type {node.Type} but has no handler name",
                    NodeId = node.Id
                });
            }
        }
    }

    // Outputs and $nodes paths name nodes by id, so a mistyped one would otherwise read as nothing.
    private static void ValidateNamedNodes(GraphDefinition graph, List<GraphValidationError> errors)
    {
        var ids = graph.Nodes.Select(node => node.Id).ToHashSet(StringComparer.Ordinal);

        foreach (var output in graph.OutputNodes ?? [])
        {
            if (!ids.Contains(output))
            {
                errors.Add(new GraphValidationError
                {
                    Code = "UNKNOWN_OUTPUT_NODE",
                    Message = $"The output names no node '{output}'.{Suggest(output, ids)}",
                    NodeId = output
                });
            }
        }

        foreach (var node in graph.Nodes.Where(node => node.MapOver?.StartsWith("$nodes", StringComparison.Ordinal) == true))
        {
            var parts = ExpressionPath.TryParse(node.MapOver!, out var parsed, out _) ? parsed!.Segments : [];
            if (parts is not [{ Quoted: false, Name: ExpressionReference.NodesRoot }, ..])
                continue;
            if (parts.Count < 3 || parts[1].Name is not { } target || !ids.Contains(target))
            {
                errors.Add(new GraphValidationError
                {
                    Code = "MAP_UNKNOWN_NODE",
                    Message = $"Map node '{node.Id}': '{node.MapOver}' names no node's field." +
                        (parts.Count > 1 && parts[1].Name is { } named ? Suggest(named, ids) : ""),
                    NodeId = node.Id
                });
            }
        }

        foreach (var edge in graph.Edges)
        {
            var references = new[] { edge.When, edge.RetryPolicy?.Until }
                .Where(expression => expression is not null)
                .SelectMany(expression => ExpressionReference.Collect(expression!))
                .ToList();
            foreach (var reference in references.Where(reference => reference.Kind == ExpressionReferenceKind.Node))
            {
                if (reference.Name is null || reference.Path.Count == 0)
                    Report("CONDITION_BAD_PATH", $"'{((PathExpression)reference.Reference).Path}' is not $nodes.{{node}}.{{field}}.");
                else if (!ids.Contains(reference.Name))
                    Report("CONDITION_UNKNOWN_NODE", $"there is no node '{reference.Name}'.{Suggest(reference.Name, ids)}");
            }

            void Report(string code, string message) => errors.Add(new GraphValidationError
            {
                Code = code,
                Message = $"Edge '{edge.From}' -> '{edge.To}': {message}",
                NodeId = edge.From
            });
        }
    }

    // A template reads nodes that can have run before it.
    private static void ValidateTemplates(GraphDefinition graph, List<GraphValidationError> errors)
    {
        var ids = graph.Nodes.Select(node => node.Id).ToHashSet(StringComparer.Ordinal);
        foreach (var node in graph.Nodes.Where(node => node.InputTemplate is not null))
        {
            if (node.Type is not (NodeType.Handler or NodeType.Router))
                Report("TEMPLATE_NODE_TYPE", "only a handler node takes an input template.");

            var before = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>([node.Id]);
            while (pending.TryPop(out var current))
            {
                foreach (var edge in graph.Edges.Where(edge => edge.To == current))
                {
                    if (before.Add(edge.From))
                        pending.Push(edge.From);
                }
            }

            foreach (var name in Orchestration.NodeTemplate.NodesRead(node.InputTemplate!))
            {
                if (!ids.Contains(name))
                    Report("TEMPLATE_UNKNOWN_NODE", $"the template reads '{name}', which is not a node.{Suggest(name, ids)}");
                else if (!before.Contains(name))
                    Report("TEMPLATE_NODE_NOT_BEFORE", $"the template reads '{name}', which does not run before it.");
            }

            void Report(string code, string message) => errors.Add(new GraphValidationError
            {
                Code = code,
                Message = $"Node '{node.Id}': {message}",
                NodeId = node.Id
            });
        }
    }

    private static void ValidateApprovals(GraphDefinition graph, List<GraphValidationError> errors)
    {
        foreach (var node in graph.Nodes.Where(node => node.Approval is not null))
        {
            var approval = node.Approval!;
            if (node.Type is not (NodeType.Handler or NodeType.Router) || node.Partitions is not null)
                Report("APPROVAL_NODE_TYPE", "only a handler node can need approval.");
            if (node.RecoveryOnly || node.ErrorPolicy?.FallbackNodeId is not null)
                Report("APPROVAL_WITH_FALLBACK", "approval cannot be combined with a fallback node.");
            if (approval.Timeout is { } timeout && timeout <= TimeSpan.Zero)
                Report("APPROVAL_TIMEOUT", "the approval timeout must be positive; leave it out to wait.");
            if (approval.AutoApprove && (approval.Timeout is not null || approval.OnTimeout != Abstractions.Execution.ApprovalTimeoutAction.Fail))
                Report("APPROVAL_AUTO_WITH_TIMEOUT", "an approval that passes by itself asks nobody, so it has no timeout.");
            foreach (var issue in ExpressionIssues(approval.When, graph.ExpressionLimits))
                Report($"EXPRESSION_{issue.CodeName.ToUpperInvariant()}", $"the approval condition: {issue}");

            void Report(string code, string message) => errors.Add(new GraphValidationError
            {
                Code = code,
                Message = $"Node '{node.Id}': {message}",
                NodeId = node.Id
            });
        }
    }

    private static string Suggest(string name, IEnumerable<string> known)
    {
        var best = known
            .Select(candidate => (candidate, distance: Distance(name, candidate)))
            .OrderBy(pair => pair.distance)
            .FirstOrDefault();
        return best.candidate is not null && best.distance <= Math.Max(2, name.Length / 3)
            ? $" Did you mean '{best.candidate}'?"
            : "";
    }

    private static int Distance(string left, string right)
    {
        var row = Enumerable.Range(0, right.Length + 1).ToArray();
        for (var i = 1; i <= left.Length; i++)
        {
            var diagonal = row[0];
            row[0] = i;
            for (var j = 1; j <= right.Length; j++)
            {
                var above = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1),
                    diagonal + (char.ToLowerInvariant(left[i - 1]) == char.ToLowerInvariant(right[j - 1]) ? 0 : 1));
                diagonal = above;
            }
        }
        return row[right.Length];
    }

    private static void ValidateEdgeRouting(GraphDefinition graph, List<GraphValidationError> errors)
    {
        foreach (var edge in graph.Edges)
        {
            void Error(string code, string message) => errors.Add(new GraphValidationError
            {
                Code = code,
                Message = $"Edge '{edge.From}' -> '{edge.To}': {message}",
                NodeId = edge.From
            });

            if (edge.MaxTraversals is <= 0)
                Error("EDGE_MAX_TRAVERSALS", "the traversal limit must be positive.");

            if (edge.IsDefault && (edge.When is not null || edge.Upstream is not null))
                Error("DEFAULT_EDGE_CONDITION", "a default edge has no condition or upstream rule; it is followed when no other edge is.");
            foreach (var issue in ExpressionIssues(edge.When, graph.ExpressionLimits))
                Error($"EXPRESSION_{issue.CodeName.ToUpperInvariant()}", issue.ToString());
            foreach (var issue in ExpressionIssues(edge.RetryPolicy?.Until, graph.ExpressionLimits))
                Error($"EXPRESSION_{issue.CodeName.ToUpperInvariant()}", $"retry condition: {issue}");
        }
    }

    // A graph is checked before its functions are known, so names that are not built-in operators are taken to be
    // functions; the run checks them against its registry.
    private static IReadOnlyList<Expressions.ExpressionIssue> ExpressionIssues(
        Abstractions.Expressions.Expression? expression, Abstractions.Expressions.ExpressionLimits limits) =>
        expression is null
            ? []
            : Expressions.ExpressionRegistry.BuiltIn.Check(expression, limits, unregisteredFunctions: true);

    private static void ValidateDefaultEdges(GraphDefinition graph, List<GraphValidationError> errors)
    {
        // Ensure only one default edge per source port and case group
        var defaultEdgesBySource = graph.Edges
            .Where(e => e.IsDefault)
            .GroupBy(e => (e.From, Port: e.FromPort ?? 0, e.CaseGroup));

        foreach (var group in defaultEdgesBySource)
        {
            if (group.Count() > 1)
            {
                errors.Add(new GraphValidationError
                {
                    Code = "MULTIPLE_DEFAULT_EDGES",
                    Message = $"Node '{group.Key.From}' has {group.Count()} default edges. Only one default edge per source node is allowed for each output port and case group.",
                    NodeId = group.Key.From
                });
            }
        }
    }

    // A sub-graph named by reference is found in the orchestrator's graph registry when the run starts.
    private static void ValidateSubGraphRefs(GraphDefinition graph, List<GraphValidationWarning> warnings)
    {
        foreach (var node in graph.Nodes.Where(n => n.Type == NodeType.SubGraph && n.SubGraphRef != null && n.SubGraph == null))
        {
            warnings.Add(new GraphValidationWarning
            {
                Code = "SUBGRAPH_REF_UNCHECKED",
                Message = $"Sub-graph node '{node.Id}' names its graph '{node.SubGraphRef}' by reference; " +
                          "it is checked against the orchestrator's graph registry when the run starts, not here.",
                NodeId = node.Id
            });
        }
    }

    private static void ValidateMapNodes(GraphDefinition graph, List<GraphValidationError> errors, List<GraphValidationWarning> warnings)
    {
        foreach (var node in graph.Nodes.Where(n => n.Type == NodeType.Map))
        {
            // Rule 1: MapProcessorGraph and MapProcessorGraphs are mutually exclusive
            if (node.MapProcessorGraph != null && node.MapProcessorGraphs != null)
            {
                errors.Add(new GraphValidationError
                {
                    Code = "MAP_CONFLICTING_PROCESSORS",
                    Message = $"Map node '{node.Id}' cannot have both MapProcessorGraph and MapProcessorGraphs. Use MapProcessorGraph for homogeneous or MapProcessorGraphs for heterogeneous mapping.",
                    NodeId = node.Id
                });
            }

            // Rule 2: MapProcessorGraphs requires MapRouterName
            if (node.MapProcessorGraphs != null && string.IsNullOrWhiteSpace(node.MapRouterName))
            {
                errors.Add(new GraphValidationError
                {
                    Code = "MAP_MISSING_ROUTER",
                    Message = $"Map node '{node.Id}' has MapProcessorGraphs but no MapRouterName. MapRouterName is required for heterogeneous mapping.",
                    NodeId = node.Id
                });
            }

            // Rule 3: At least one processor must be specified
            if (node.MapProcessorGraph == null &&
                node.MapProcessorGraphRef == null &&
                node.MapProcessorGraphs == null)
            {
                errors.Add(new GraphValidationError
                {
                    Code = "MAP_NO_PROCESSOR",
                    Message = $"Map node '{node.Id}' must have MapProcessorGraph, MapProcessorGraphRef, or MapProcessorGraphs",
                    NodeId = node.Id
                });
            }

            // A graph named by reference is found in the orchestrator's graph registry when the run starts.
            if (node.MapProcessorGraphRef != null && node.MapProcessorGraph == null)
            {
                warnings.Add(new GraphValidationWarning
                {
                    Code = "MAP_PROCESSOR_REF_UNCHECKED",
                    Message = $"Map node '{node.Id}' names its item graph '{node.MapProcessorGraphRef}' by reference; " +
                              "it is checked against the orchestrator's graph registry when the run starts, not here.",
                    NodeId = node.Id
                });
            }

            // Rule 4: Validate single processor graph if provided
            if (node.MapProcessorGraph != null)
            {
                var processorValidation = Validate(node.MapProcessorGraph);
                if (!processorValidation.IsValid)
                {
                    foreach (var error in processorValidation.Errors)
                    {
                        errors.Add(new GraphValidationError
                        {
                            Code = "MAP_INVALID_PROCESSOR",
                            Message = $"Map node '{node.Id}' has invalid processor graph: {error.Message}",
                            NodeId = node.Id
                        });
                    }
                }
            }

            // Rule 5: Validate all processor graphs in dictionary
            if (node.MapProcessorGraphs != null)
            {
                foreach (var kvp in node.MapProcessorGraphs)
                {
                    var processorValidation = Validate(kvp.Value);
                    if (!processorValidation.IsValid)
                    {
                        foreach (var error in processorValidation.Errors)
                        {
                            errors.Add(new GraphValidationError
                            {
                                Code = "MAP_INVALID_PROCESSOR_GRAPH",
                                Message = $"Map node '{node.Id}' processor graph '{kvp.Key}' is invalid: {error.Message}",
                                NodeId = node.Id
                            });
                        }
                    }
                }

                // Warn if dictionary is empty
                if (node.MapProcessorGraphs.Count == 0)
                {
                    warnings.Add(new GraphValidationWarning
                    {
                        Code = "MAP_EMPTY_PROCESSORS",
                        Message = $"Map node '{node.Id}' has empty MapProcessorGraphs dictionary",
                        NodeId = node.Id
                    });
                }
            }

            // Rule 6: Validate default graph if specified
            if (node.MapDefaultGraph != null)
            {
                var defaultValidation = Validate(node.MapDefaultGraph);
                if (!defaultValidation.IsValid)
                {
                    foreach (var error in defaultValidation.Errors)
                    {
                        errors.Add(new GraphValidationError
                        {
                            Code = "MAP_INVALID_DEFAULT_GRAPH",
                            Message = $"Map node '{node.Id}' default graph is invalid: {error.Message}",
                            NodeId = node.Id
                        });
                    }
                }
            }

            // Rule 7: MaxParallelMapTasks validation
            if (node.MaxParallelMapTasks.HasValue)
            {
                if (node.MaxParallelMapTasks < 0)
                {
                    errors.Add(new GraphValidationError
                    {
                        Code = "MAP_INVALID_CONCURRENCY",
                        Message = $"Map node '{node.Id}' MaxParallelMapTasks cannot be negative (value: {node.MaxParallelMapTasks})",
                        NodeId = node.Id
                    });
                }
                else if (node.MaxParallelMapTasks > 1000)
                {
                    warnings.Add(new GraphValidationWarning
                    {
                        Code = "MAP_HIGH_CONCURRENCY",
                        Message = $"Map node '{node.Id}' has very high MaxParallelMapTasks ({node.MaxParallelMapTasks}). Consider using a lower value to prevent resource exhaustion.",
                        NodeId = node.Id
                    });
                }
            }

            // Warning: MapRouterName without MapProcessorGraphs
            if (!string.IsNullOrWhiteSpace(node.MapRouterName) && node.MapProcessorGraphs == null)
            {
                warnings.Add(new GraphValidationWarning
                {
                    Code = "MAP_ROUTER_IGNORED",
                    Message = $"Map node '{node.Id}' has MapRouterName '{node.MapRouterName}' but no MapProcessorGraphs. MapRouterName is ignored in homogeneous maps.",
                    NodeId = node.Id
                });
            }

            // Warning: MapDefaultGraph without MapProcessorGraphs
            if (node.MapDefaultGraph != null && node.MapProcessorGraphs == null)
            {
                warnings.Add(new GraphValidationWarning
                {
                    Code = "MAP_DEFAULT_IGNORED",
                    Message = $"Map node '{node.Id}' has MapDefaultGraph but no MapProcessorGraphs. MapDefaultGraph is ignored in homogeneous maps.",
                    NodeId = node.Id
                });
            }

            // Warning: Map node with HandlerName (should be null)
            if (!string.IsNullOrEmpty(node.HandlerName))
            {
                warnings.Add(new GraphValidationWarning
                {
                    Code = "MAP_HAS_HANDLER",
                    Message = $"Map node '{node.Id}' has HandlerName '{node.HandlerName}' which will be ignored. Map nodes use MapProcessorGraph/MapProcessorGraphs instead.",
                    NodeId = node.Id
                });
            }
        }
    }

    private static void ValidatePortRouting(GraphDefinition graph, List<GraphValidationError> errors, List<GraphValidationWarning> warnings)
    {
        foreach (var node in graph.Nodes)
        {
            // Rule 1: OutputPortCount must be positive
            if (node.OutputPortCount < 1)
            {
                errors.Add(new GraphValidationError
                {
                    Code = "INVALID_PORT_COUNT",
                    Message = $"Node '{node.Id}' has OutputPortCount={node.OutputPortCount}. Must be at least 1.",
                    NodeId = node.Id
                });
            }

            // Rule 2: OutputPortCount > 100 warning (likely misconfiguration)
            if (node.OutputPortCount > 100)
            {
                warnings.Add(new GraphValidationWarning
                {
                    Code = "HIGH_PORT_COUNT",
                    Message = $"Node '{node.Id}' has OutputPortCount={node.OutputPortCount}. This is unusually high - verify this is intentional.",
                    NodeId = node.Id
                });
            }

            // Rule 3: Validate outgoing edges reference valid ports
            foreach (var edge in graph.GetOutgoingEdges(node.Id))
            {
                var fromPort = edge.FromPort ?? 0; // Default to port 0

                if (fromPort < 0)
                {
                    errors.Add(new GraphValidationError
                    {
                        Code = "NEGATIVE_FROM_PORT",
                        Message = $"Edge from '{edge.From}' to '{edge.To}' has negative FromPort={fromPort}. Port numbers must be non-negative.",
                        NodeId = edge.From,
                        EdgeId = $"{edge.From}->{edge.To}"
                    });
                }
                else if (fromPort >= node.OutputPortCount)
                {
                    errors.Add(new GraphValidationError
                    {
                        Code = "INVALID_FROM_PORT",
                        Message = $"Edge from '{edge.From}' to '{edge.To}' references FromPort={fromPort}, but node only has {node.OutputPortCount} output port(s) (0-{node.OutputPortCount - 1}).",
                        NodeId = edge.From,
                        EdgeId = $"{edge.From}->{edge.To}"
                    });
                }
            }

            // Rule 4: Warn if multi-output node has no edges on some ports
            if (node.OutputPortCount > 1)
            {
                var usedPorts = new HashSet<int>();
                foreach (var edge in graph.GetOutgoingEdges(node.Id))
                {
                    usedPorts.Add(edge.FromPort ?? 0);
                }

                var unusedPorts = Enumerable.Range(0, node.OutputPortCount)
                    .Where(p => !usedPorts.Contains(p))
                    .ToList();

                if (unusedPorts.Any())
                {
                    warnings.Add(new GraphValidationWarning
                    {
                        Code = "UNUSED_OUTPUT_PORTS",
                        Message = $"Node '{node.Id}' has {node.OutputPortCount} output ports but port(s) [{string.Join(", ", unusedPorts)}] have no outgoing edges. Data sent to these ports will be dropped.",
                        NodeId = node.Id
                    });
                }
            }

            // Rule 5: Validate ToPort is non-negative (if specified)
            foreach (var edge in graph.GetIncomingEdges(node.Id))
            {
                if (edge.ToPort.HasValue && edge.ToPort.Value < 0)
                {
                    errors.Add(new GraphValidationError
                    {
                        Code = "NEGATIVE_TO_PORT",
                        Message = $"Edge from '{edge.From}' to '{edge.To}' has negative ToPort={edge.ToPort.Value}. Port numbers must be non-negative.",
                        NodeId = edge.To,
                        EdgeId = $"{edge.From}->{edge.To}"
                    });
                }

                // Note: We don't validate ToPort against a max since multi-input isn't implemented yet.
                // When implemented, we'd check against Node.InputPortCount (future property).
            }

            // Rule 6: Warn about explicit port on single-output nodes (redundant)
            if (node.OutputPortCount == 1)
            {
                var explicitPort0Edges = graph.GetOutgoingEdges(node.Id)
                    .Where(e => e.FromPort.HasValue && e.FromPort.Value == 0)
                    .ToList();

                if (explicitPort0Edges.Any())
                {
                    warnings.Add(new GraphValidationWarning
                    {
                        Code = "REDUNDANT_PORT_0",
                        Message = $"Node '{node.Id}' has OutputPortCount=1 (single output), but {explicitPort0Edges.Count} edge(s) explicitly specify FromPort=0. This is redundant - omit FromPort for single-output nodes.",
                        NodeId = node.Id
                    });
                }
            }
        }

        // Rule 7: Validate Priority is non-negative
        foreach (var edge in graph.Edges)
        {
            if (edge.Priority.HasValue && edge.Priority.Value < 0)
            {
                errors.Add(new GraphValidationError
                {
                    Code = "NEGATIVE_PRIORITY",
                    Message = $"Edge from '{edge.From}' to '{edge.To}' has negative Priority={edge.Priority.Value}. Priority must be non-negative (lower = higher priority).",
                    EdgeId = $"{edge.From}->{edge.To}"
                });
            }
        }
    }
}
