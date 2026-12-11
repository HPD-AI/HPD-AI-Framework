using HPD.Agent.Channels;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Workflows;

/// <summary>
/// A workflow answers a channel's inputs. Set it as <see cref="ChannelOptions.Binding"/>, or return it from
/// <see cref="ChannelOptions.Route"/>.
/// </summary>
/// <remarks>
/// <para>
/// Each input is one turn of the conversation thread <paramref name="ThreadId"/>: the input is written there as a user
/// message, the workflow runs with the input's text, and its <see cref="WorkflowRunResult.Output"/> is written as the
/// reply, with no model call. A channel's reader sees <c>TurnStarted</c>, the reply's text and <c>TurnFinished</c>, as for
/// an agent, and an agent that answers a later input on the thread sees the exchange in its history. The turn runs as
/// the runtime's default agent, whose input hooks see it.
/// </para>
/// <para>
/// The run's root thread goes beneath the conversation thread, so the nodes' turns arrive as <c>Other</c>, and the run
/// ends with the turn: it is not kept to resume. A run that fails ends the turn with <c>TurnFailed</c> whose
/// <c>SafeCode</c> is <see cref="WorkflowRunFailedException"/>; cancelling the turn cancels the run. Approvals the run
/// asks for arrive as <c>Request</c> with Approve and Reject choices.
/// </para>
/// <para>
/// The workflow is one registered with <c>AddWorkflow</c> or saved in the workflow store. The runtime needs the
/// workflow feature before the channel sends: register a workflow or a workflow store on the builder.
/// </para>
/// </remarks>
/// <param name="WorkflowId">The workflow that answers.</param>
/// <param name="ThreadId">The conversation thread of the channel's session the turns run on. Session scope only.</param>
public sealed record WorkflowBinding(string WorkflowId, string ThreadId = "main") : ChannelBinding;

/// <summary>
/// A run of a workflow that answers a channel's turn ended without an answer: it failed, or it was cancelled while the
/// turn was not. Its type name is the turn's <c>TurnFailed.SafeCode</c>.
/// </summary>
public sealed class WorkflowRunFailedException : InvalidOperationException
{
    /// <summary>Creates the exception for a run of <paramref name="workflowId"/> that ended with <paramref name="outcome"/>.</summary>
    public WorkflowRunFailedException(string workflowId, string? runId, WorkflowOutcome outcome, string? error)
        : base(outcome == WorkflowOutcome.Cancelled
            ? $"The run of workflow '{workflowId}' was cancelled."
            : $"The run of workflow '{workflowId}' failed: {error ?? "no reason was given"}.")
    {
        WorkflowId = workflowId;
        RunId = runId;
        Outcome = outcome;
        Error = error;
    }

    /// <summary>The workflow.</summary>
    public string WorkflowId { get; }

    /// <summary>The run; null when it ended before it started.</summary>
    public string? RunId { get; }

    /// <summary>How the run ended: <see cref="WorkflowOutcome.Failed"/> or <see cref="WorkflowOutcome.Cancelled"/>.</summary>
    public WorkflowOutcome Outcome { get; }

    /// <summary>The run's <see cref="WorkflowRunResult.Error"/>, when it reported one.</summary>
    public string? Error { get; }
}

internal static class WorkflowChannels
{
    /// <summary>The channel labels among <paramref name="labels"/>, or null when there are none.</summary>
    public static IReadOnlyDictionary<string, string>? LabelsOf(IReadOnlyDictionary<string, string>? labels)
    {
        if (labels is null)
            return null;
        var channel = labels
            .Where(static label => label.Key is ChannelLabels.Kind or ChannelLabels.Key)
            .ToDictionary(static label => label.Key, static label => label.Value, StringComparer.Ordinal);
        return channel.Count == 0 ? null : channel;
    }
}

/// <summary>Runs a channel input for a <see cref="WorkflowBinding"/> as a <see cref="WorkflowReplyInputEvent"/>.</summary>
internal sealed class WorkflowBindingHandler : IChannelBindingHandler
{
    public bool CanHandle(ChannelBinding binding) => binding is WorkflowBinding;

    public string GetThreadId(ChannelBinding binding)
    {
        var workflow = (WorkflowBinding)binding;
        return string.IsNullOrWhiteSpace(workflow.ThreadId)
            ? throw new InvalidOperationException(
                $"The binding of workflow '{workflow.WorkflowId}' names no thread. Leave ThreadId out to answer on 'main'.")
            : workflow.ThreadId;
    }

    public ValueTask<AgentAdmission> SendAsync(
        ChannelBinding binding,
        ChannelSendContext context,
        CancellationToken cancellationToken)
    {
        var workflow = (WorkflowBinding)binding;
        if (string.IsNullOrWhiteSpace(workflow.WorkflowId))
            throw new InvalidOperationException(
                "A workflow binding names no workflow. Set WorkflowBinding's WorkflowId to a workflow registered with " +
                "AddWorkflow or saved in the workflow store.");
        return context.RunAsync(
            new WorkflowReplyInputEvent
            {
                WorkflowId = workflow.WorkflowId,
                Message = context.Input.ToUserMessage(),
                SessionId = context.SessionId,
                ThreadId = GetThreadId(workflow),
                ClientInputId = context.Input.ClientInputId
            },
            cancellationToken);
    }
}

/// <summary>A channel input a workflow answers on its conversation thread. Only a <see cref="WorkflowBinding"/> sends it.</summary>
internal sealed record WorkflowReplyInputEvent : AgentInputEvent
{
    public required string WorkflowId { get; init; }

    /// <summary>The input as the user message written to the thread.</summary>
    public required ChatMessage Message { get; init; }

    protected internal override IReadOnlyList<ChatMessage> UserMessages => [Message];
}

/// <summary>
/// Writes the input, runs the workflow beneath the conversation thread, and writes its output as the reply: one
/// execution, under the thread's lease.
/// </summary>
internal sealed class WorkflowReplyHandler(WorkflowFeature feature) : IAgentInputHandler<WorkflowReplyInputEvent>
{
    public async ValueTask<AgentInputResult> HandleAsync(
        WorkflowReplyInputEvent input,
        AgentInputContext context,
        CancellationToken cancellationToken)
    {
        await context.CommitMessagesAsync([input.Message], cancellationToken).ConfigureAwait(false);

        var thread = new ThreadKey(input.SessionId!, input.ThreadId!);
        var run = feature.Run(
            input.WorkflowId,
            input.Message.Text,
            thread.SessionId,
            runConfigs: null,
            cancellationToken,
            new TurnLineage(thread, Depth: 0, ByTool: false, WorkflowChannels.LabelsOf(context.Labels)));
        WorkflowRunResult result;
        try
        {
            result = await run.Completion.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || feature.IsStopping)
        {
            // The turn was cancelled, or the runtime stops: the turn ends cancelled.
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new WorkflowRunFailedException(
                input.WorkflowId,
                run.Started.IsCompletedSuccessfully ? run.Started.Result.RunId : null,
                WorkflowOutcome.Cancelled,
                error: null);
        }

        if (!result.Success)
            throw new WorkflowRunFailedException(input.WorkflowId, result.RunId, result.Outcome, result.Error);
        if (!string.IsNullOrEmpty(result.Output))
        {
            await context.CommitMessagesAsync([new ChatMessage(ChatRole.Assistant, result.Output)], cancellationToken)
                .ConfigureAwait(false);
        }
        return new AgentInputResult.Completed(AgentTurnResult.Empty, input.ThreadExecutionId);
    }
}

/// <summary>Tells channels what to show for a workflow's approval, and answers it with Approve or Reject.</summary>
internal sealed class WorkflowRequestPrompter : IChannelRequestPrompter
{
    private const string ApproveChoice = "approve";
    private const string RejectChoice = "reject";

    private static readonly ChannelRequestChoice[] Choices =
    [
        new(ApproveChoice, "Approve", ChannelRequestChoiceKind.Approve),
        new(RejectChoice, "Reject", ChannelRequestChoiceKind.Deny)
    ];

    public ChannelRequestPrompt? CreatePrompt(IAgentRequestEvent request) =>
        request is WorkflowApprovalRequestedEvent approval ? Approval(approval) : null;

    private static ChannelRequestPrompt Approval(WorkflowApprovalRequestedEvent request)
    {
        List<string> text = [$"Workflow '{request.WorkflowName}', step '{request.AgentId}'."];
        if (!string.IsNullOrWhiteSpace(request.Description))
            text.Add(request.Description);
        if (!string.IsNullOrWhiteSpace(request.Output))
            text.Add(request.Output);
        return new ChannelRequestPrompt(request.Message, string.Join("\n\n", text), Choices, [], Answerable: true)
        {
            CreateChoiceResponse = choiceId => choiceId switch
            {
                ApproveChoice => request.Approve().Response,
                RejectChoice => request.Reject().Response,
                _ => throw new ArgumentException(
                    $"'{choiceId}' is not a choice of this request. Pass the Id of one of the prompt's Choices: " +
                    $"{ApproveChoice}, {RejectChoice}.",
                    nameof(choiceId))
            }
        };
    }
}
