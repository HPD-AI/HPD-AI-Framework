using System.ComponentModel;
using HPD.Agent.Middleware;
using HPD.Graph.Abstractions.Config;
using HPD.Graph.Core.Builders;

namespace HPD.Agent.Workflows;

/// <summary>Names a workflow registered with the runtime, for a <c>[Workflow]</c> method to return.</summary>
public sealed record WorkflowRef
{
    private WorkflowRef(string id) => Id = id;

    public string Id { get; }

    public static WorkflowRef FromId(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return new WorkflowRef(id);
    }
}

/// <summary>Runs a tool call of a <c>[Workflow]</c> method. Generated code calls it.</summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class WorkflowTools
{
    public static Task<object?> InvokeAsync(
        FunctionExecutionContext context,
        Type harness,
        string member,
        string input,
        AgentInvocationModePolicy modePolicy,
        Func<Task<GraphBuilder>> define,
        TimeSpan timeout,
        CancellationToken cancellationToken) =>
        RunAsync(context, harness, member, input, modePolicy, timeout, cancellationToken, async (feature, token) =>
            new WorkflowLease(await feature.ForToolAsync(ToolId(harness, member), async () =>
            {
                var builder = await define().ConfigureAwait(false);
                return (builder.Build(), AgentNodes.InlineAgents(builder), NodeRunConfigs.Of(builder));
            }, token).ConfigureAwait(false)));

    public static Task<object?> InvokeAsync(
        FunctionExecutionContext context,
        Type harness,
        string member,
        string input,
        AgentInvocationModePolicy modePolicy,
        Func<Task<GraphConfig>> define,
        TimeSpan timeout,
        CancellationToken cancellationToken) =>
        RunAsync(context, harness, member, input, modePolicy, timeout, cancellationToken, async (feature, token) =>
            new WorkflowLease(await feature.ForToolAsync(ToolId(harness, member), async () =>
            {
                var config = await define().ConfigureAwait(false);
                return (WorkflowFeature.Compile(config), new Dictionary<string, AgentConfig>(),
                    (Dictionary<string, NodeCode>?)null);
            }, token).ConfigureAwait(false)));

    public static Task<object?> InvokeAsync(
        FunctionExecutionContext context,
        Type harness,
        string member,
        string input,
        AgentInvocationModePolicy modePolicy,
        Func<Task<WorkflowRef>> define,
        TimeSpan timeout,
        CancellationToken cancellationToken) =>
        RunAsync(context, harness, member, input, modePolicy, timeout, cancellationToken, async (feature, token) =>
            await feature.AcquireAsync((await define().ConfigureAwait(false)).Id, token).ConfigureAwait(false));

    // A tool's workflow shares the namespace of registered ones, whose ids cannot contain this prefix's separator.
    private static string ToolId(Type harness, string member) =>
        "tool-" + new string($"{harness.FullName}-{member}"
            .Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-')
            .ToArray());

    private static async Task<object?> RunAsync(
        FunctionExecutionContext context,
        Type harness,
        string member,
        string input,
        AgentInvocationModePolicy modePolicy,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Func<WorkflowFeature, CancellationToken, Task<WorkflowLease>> resolve)
    {
        ArgumentNullException.ThrowIfNull(context);
        var runtime = context.GetAgentRuntime()
            ?? throw new InvalidOperationException("A workflow tool needs an agent that runs on a runtime.");
        if (context.SessionId is not { } sessionId || context.ThreadId is not { } threadId)
            throw new InvalidOperationException("A workflow tool needs a turn that runs on a thread.");
        var mode = AgentInvocationModes.Resolve(
            modePolicy,
            context.InvocationMode is { } requested && modePolicy == AgentInvocationModePolicy.ModelChoice
                ? requested.Mode
                : null);
        var feature = await runtime.GetOrAddFeatureAsync(() => new WorkflowFeature(), cancellationToken)
            .ConfigureAwait(false);
        // Taken now: a background run starts after the turn that asked for it may have ended.
        var lineage = feature.LineageOf(new ThreadKey(sessionId, threadId), context.Labels);
        var overrides = context.RunConfig.FeatureRunConfigs;
        // A broken definition fails the call itself, even when the workflow would run in the background.
        var lease = await resolve(feature, cancellationToken).ConfigureAwait(false);
        var workflow = lease.Workflow;
        IReadOnlySet<string> known;
        try
        {
            known = await feature.KnownIdsAsync(workflow.Id, overrides, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        // A registered workflow can be selected by its id, and any by the method that declares the tool.
        var selectors = new List<WorkflowSelector> { WorkflowSelector.Declaration(harness, member) };
        if (!workflow.Id.StartsWith("tool-", StringComparison.Ordinal) || feature.IsRegistered(workflow.Id))
            selectors.Add(WorkflowSelector.Registered(workflow.Id));

        // The workflow is held until the run that uses it has ended.
        async Task<string> ExecuteAsync(CancellationToken token)
        {
            await using var held = lease;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(timeout);
            try
            {
                var run = await feature
                    .Start(workflow, input, sessionId, overrides, selectors, known, lineage, context, deadline.Token)
                    .Completion.ConfigureAwait(false);
                return run.Success
                    ? run.Output!
                    : throw new InvalidOperationException($"The workflow failed: {run.Error}");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                throw new TimeoutException($"The workflow did not finish within {timeout}.");
            }
        }

        if (mode != AgentInvocationMode.Background)
            return await ExecuteAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!context.CanStartOperations)
                throw new InvalidOperationException("A background workflow needs an agent runtime that runs operations.");
            var receipt = await context.StartOperationAsync(
                $"{harness.Name}.{member}",
                new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["invocation.kind"] = "workflow",
                    ["invocation.mode"] = "background",
                    ["workflow.name"] = workflow.Id
                },
                new AgentOperationNotificationPolicy(),
                async (_, operationToken) =>
                    new AgentOperationCompletion(await ExecuteAsync(operationToken).ConfigureAwait(false)),
                cancellationToken,
                sourceKind: AgentOperationSourceKind.Workflow).ConfigureAwait(false);
            return new AgentInvocationResult { Mode = AgentInvocationMode.Background, Operation = receipt }.ToToolResult();
        }
        catch
        {
            await lease.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}
