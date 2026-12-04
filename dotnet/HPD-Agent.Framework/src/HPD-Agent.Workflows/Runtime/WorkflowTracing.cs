using System.Collections.Concurrent;
using System.Diagnostics;

namespace HPD.Agent.Workflows;

/// <summary>
/// Traces workflow runs: a span for each run, with a span for each of its nodes beneath it. Subscribe it to a runtime
/// with <c>runtime.Subscribe&lt;AgentEvent&gt;(tracing.Observe)</c> and listen to <see cref="SourceName"/>.
/// </summary>
public sealed class WorkflowTracing : IDisposable
{
    public const string SourceName = "HPD.Agent.Workflows";

    private readonly ActivitySource _source = new(SourceName);
    private readonly ConcurrentDictionary<string, Activity> _runs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string Run, string Node), Activity> _nodes = new();

    public void Observe(AgentEvent evt)
    {
        ArgumentNullException.ThrowIfNull(evt);
        if (evt.Labels is null || !evt.Labels.TryGetValue("workflow.run", out var run))
            return;
        // A node's items and attempts each have a span of their own.
        var node = $"{evt.Labels.GetValueOrDefault("workflow.node")}#{evt.Labels.GetValueOrDefault("workflow.item")}" +
                   $"#{evt.Labels.GetValueOrDefault("workflow.attempt")}";
        switch (evt)
        {
            case WorkflowStartedEvent started:
                if (Start($"workflow {started.WorkflowName}", parent: default) is { } workflow)
                {
                    workflow.SetTag("workflow.id", started.WorkflowName).SetTag("workflow.run", run);
                    _runs[run] = workflow;
                }

                break;
            case WorkflowAgentStartedEvent started:
                if (Start($"node {started.AgentId}", _runs.TryGetValue(run, out var root) ? root.Context : default)
                    is { } step)
                {
                    step.SetTag("workflow.run", run).SetTag("workflow.node", started.AgentId)
                        .SetTag("agent.id", started.AgentName);
                    _nodes[(run, node)] = step;
                }

                break;
            case WorkflowAgentCompletedEvent completed:
                if (_nodes.TryRemove((run, node), out var ended))
                    Stop(ended, completed.Success, completed.ErrorMessage);
                break;
            case WorkflowCompletedEvent completed:
                foreach (var key in _nodes.Keys.Where(key => key.Run == run).ToList())
                {
                    if (_nodes.TryRemove(key, out var open))
                        Stop(open, success: false, "The run ended first.");
                }

                if (_runs.TryRemove(run, out var finished))
                {
                    finished.SetTag("workflow.outcome", completed.Outcome.ToString());
                    Stop(finished, completed.Outcome == WorkflowOutcome.Succeeded, completed.ErrorMessage);
                }

                break;
        }
    }

    // Spans do not follow the thread that delivers events, so none becomes the ambient one.
    private Activity? Start(string name, ActivityContext parent)
    {
        var previous = Activity.Current;
        Activity.Current = null;
        var activity = _source.StartActivity(name, ActivityKind.Internal, parent);
        Activity.Current = previous;
        return activity;
    }

    private static void Stop(Activity activity, bool success, string? error)
    {
        activity.SetStatus(success ? ActivityStatusCode.Ok : ActivityStatusCode.Error, success ? null : error);
        activity.Dispose();
    }

    public void Dispose() => _source.Dispose();
}
