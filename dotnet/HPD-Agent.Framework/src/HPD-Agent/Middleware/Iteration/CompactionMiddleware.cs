using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;

namespace HPD.Agent;

/// <summary>
/// Adapts canonical thread compaction to the existing iteration and fork lifecycle hooks.
/// Compaction planning, transformation, and commit semantics belong to <see cref="IThreadCompactionEngine"/>.
/// </summary>
public sealed class CompactionMiddleware : IAgentMiddleware
{
    public required CompactionConfig Config { get; init; }
    public IThreadCompactionEngine Engine { get; init; } = new ThreadCompactionEngine();

    public async Task BeforeIterationAsync(
        BeforeIterationContext context,
        CancellationToken cancellationToken)
    {
        var automatic = context.RunConfig.Compaction is { } runPolicy ? runPolicy.Automatic : Config.Automatic;
        if (automatic is null || context.Thread is null || !ShouldCompact(automatic.Trigger, context.Messages, context.Options.Instructions, context.Options.Tools))
            return;

        ThreadCompactionExecutionResult result;
        var engineStarted = false;
        try
        {
            await using var chatLease = await ResolveChatClientAsync(
                context,
                automatic.Compaction,
                cancellationToken).ConfigureAwait(false);
            var engineContext = new ThreadCompactionContext(
                context.Thread,
                context.Messages,
                context.Base.ThreadEvents,
                chatLease?.Client,
                CreateSummarizerOptions(chatLease?.Handle.ResolvedConfig as ChatClientConfig),
                SummarizerIdentity: chatLease?.Handle.ExecutionIdentity);
            engineStarted = true;
            result = await Engine.ExecuteAsync(
                    engineContext,
                    automatic.Compaction,
                    context.AgentName,
                    context.Iteration,
                    CompactionOrigin.Automatic,
                    automatic.Continuation,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception error) when (
            automatic.OnFailure == CompactionFailurePolicy.Continue &&
            !cancellationToken.IsCancellationRequested)
        {
            // The engine publishes Failed itself and commits nothing; the run proceeds uncompacted.
            // A failure before the engine ran (client resolution) still has to be visible.
            if (!engineStarted && context.Base.ThreadEvents is { } publisher)
            {
                var now = DateTimeOffset.UtcNow;
                await publisher.CommitAndPublishAsync(
                    new ThreadKey(context.Thread.SessionId, context.Thread.Id),
                    new CompactionEvent(
                        context.AgentName, context.Iteration, CompactionStatus.Failed, now, now,
                        OriginalMessageCount: context.Messages.Count,
                        Reason: error.Message,
                        Strategy: automatic.Compaction.Strategy is SummarizingCompaction ? "summarizing" : "removal",
                        Continuation: automatic.Continuation,
                        Origin: CompactionOrigin.Automatic),
                    CancellationToken.None).ConfigureAwait(false);
            }
            return;
        }
        if (result.Compaction is not { } prepared)
            return;
        // The compacted history is both this iteration's request and the history later iterations continue from.
        context.ReplaceHistory(prepared.ResultingMessages);
        context.Messages.Clear();
        context.Messages.AddRange(prepared.ResultingMessages);

        if (automatic.Continuation == CompactionContinuation.StopAfterCompaction)
        {
            context.UpdateState(state => state with
            {
                IsTerminated = true,
                TerminationReason = "Automatic compaction completed before model invocation."
            });
        }
    }

    public async Task BeforeThreadForkCommitAsync(
        BeforeThreadForkCommitContext context,
        CancellationToken cancellationToken)
    {
        var specification = context.ForkOptions.Compaction switch
        {
            DisableThreadForkCompaction => null,
            ApplyThreadForkCompaction enabled => enabled.Compaction,
            InheritThreadForkCompaction => Config.ForkCompaction,
            _ => throw new ArgumentOutOfRangeException(nameof(context), "Unknown fork compaction mode.")
        };
        if (specification is null || context.TargetThread.Messages.Count == 0)
            return;

        await using var chatLease = await ResolveChatClientAsync(
            context,
            specification,
            cancellationToken).ConfigureAwait(false);
        var lifecycle = new List<AgentEvent>();
        var engineContext = new ThreadCompactionContext(
            context.TargetThread,
            context.TargetThread.Messages,
            Publisher: null,
            SummarizerClient: chatLease?.Client,
            SummarizerOptions: CreateSummarizerOptions(chatLease?.Handle.ResolvedConfig as ChatClientConfig),
            SummarizerIdentity: chatLease?.Handle.ExecutionIdentity)
        {
            LifecycleSink = lifecycle
        };
        // Fork compaction always fails the fork on error: the engine's exception propagates.
        var result = await Engine.ExecuteAsync(
                engineContext,
                specification,
                context.AgentName,
                iteration: 0,
                CompactionOrigin.Fork,
                CompactionContinuation.Continue,
                cancellationToken)
            .ConfigureAwait(false);
        if (result.Compaction is not { } prepared)
            return;

        context.TargetThread.Messages.Clear();
        context.TargetThread.Messages.AddRange(prepared.ResultingMessages);
        context.HistoricalEvents = ThreadJournalEncoder.Encode(
            context.TargetThread,
            prepared.ResultingMessages,
            [prepared.Checkpoint, .. lifecycle])
            .Where(static evt => evt is not ThreadCreatedEvent and not ThreadUpdatedEvent and
                not ThreadMiddlewareStateCommittedEvent)
            .ToArray();
    }

    // Token triggers measure the whole request for the iteration: messages plus
    // ChatOptions.Instructions plus the tools visible in the final ChatOptions.Tools.
    internal static bool ShouldCompact(
        CompactionTrigger trigger,
        IReadOnlyList<ChatMessage> messages,
        string? instructions = null,
        IEnumerable<AITool>? tools = null) =>
        trigger switch
        {
            TurnCountCompactionTrigger turns => CountTurns(messages) >= turns.Turns,
            InputTokenCompactionTrigger tokens => EstimateRequestTokens(messages, instructions, tools) >= tokens.InputTokens,
            ContextPercentageCompactionTrigger percentage =>
                percentage.TotalInputTokens > 0 &&
                EstimateRequestTokens(messages, instructions, tools) >= percentage.TotalInputTokens * percentage.Percentage,
            _ => throw new ArgumentOutOfRangeException(nameof(trigger), "Unknown compaction trigger.")
        };

    private static int CountTurns(IEnumerable<ChatMessage> messages)
    {
        var turnIds = new HashSet<string>(StringComparer.Ordinal);
        var anonymous = 0;
        foreach (var message in messages)
        {
            // A turn is user-delimited real input: injected context and carried copies do not start one.
            if (message.Role != ChatRole.User ||
                message.GetSource() != AgentMessageSource.UserInput ||
                message.AdditionalProperties?.ContainsKey(ThreadCompactionEngine.CarriedUserMessageKey) == true)
                continue;
            if (message.AdditionalProperties?.TryGetValue<string>("hpd.messageTurnId", out var turnId) == true &&
                !string.IsNullOrWhiteSpace(turnId))
                turnIds.Add(turnId);
            else
                anonymous++;
        }
        return turnIds.Count + anonymous;
    }

    private static long EstimateRequestTokens(
        IReadOnlyList<ChatMessage> messages,
        string? instructions,
        IEnumerable<AITool>? tools) =>
        Math.Max(1, ChatRequestTokenEstimator.EstimateRequest(messages, instructions, tools).TotalTokens);

    private static async ValueTask<AgentChatClientLease?> ResolveChatClientAsync(
        HookContext context,
        CompactionSpecification specification,
        CancellationToken cancellationToken)
    {
        if (specification.Strategy is not SummarizingCompaction summarizing)
            return null;

        var resolver = context.Base.ChatClientResolver
            ?? throw new InvalidOperationException("Summarizing compaction requires invocation client resolution.");
        return await resolver.ResolveAsync(
            new AgentChatClientResolutionRequest
            {
                AgentConfig = context.AgentConfig
                    ?? throw new InvalidOperationException("Agent configuration is not available."),
                RunConfig = context switch
                {
                    BeforeIterationContext iteration => iteration.RunConfig,
                    _ => null
                },
                BuilderDefault = context.Base.EffectiveChatClient,
                SpecializedChat = summarizing.Summarizer
            },
            cancellationToken).ConfigureAwait(false);
    }

    private static ChatOptions CreateSummarizerOptions(ChatClientConfig? config)
    {
        var options = config?.ToMicrosoftChatOptions() ?? new ChatOptions();
        options.Tools = [];
        options.ToolMode = ChatToolMode.None;
        return options;
    }
}
