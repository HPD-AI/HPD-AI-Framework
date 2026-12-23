using HPD.Agent.Middleware;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using System.Runtime.CompilerServices;

namespace HPD.Agent;

/// <summary>
/// Adapts canonical thread compaction to the existing iteration and fork lifecycle hooks.
/// Compaction planning, transformation, and commit semantics belong to <see cref="IThreadCompactionEngine"/>.
/// </summary>
public sealed class CompactionMiddleware : IAgentMiddleware
{
    private static readonly ModelFacingTools ModelFacing = new();

    public required CompactionSettings Config { get; init; }
    public IThreadCompactionEngine Engine { get; init; } = new ThreadCompactionEngine();

    public async Task BeforeIterationAsync(
        BeforeIterationContext context,
        CancellationToken cancellationToken)
    {
        var automatic = RunSections.Compaction.Resolve(Config, context.RunConfig).Automatic;
        if (automatic is null || context.Thread is null)
            return;
        if (context.Overflow is { } overflow)
        {
            await RecoverFromOverflowAsync(context, automatic, overflow, cancellationToken).ConfigureAwait(false);
            return;
        }

        // A percentage resolves against the model this iteration is sent to; an unknown model falls back.
        var trigger = automatic.Trigger;
        long? usableBudget = null;
        if (trigger is ContextPercentageCompactionTrigger)
        {
            usableBudget = await ResolveUsableBudgetAsync(context, cancellationToken).ConfigureAwait(false);
            if (usableBudget is not null)
                ForgetUnknownLimits(context.Thread);
            else if (automatic.WhenLimitsUnknown is { } fallback and not ContextPercentageCompactionTrigger)
                trigger = fallback;
            else
            {
                await AnnounceUnknownLimitsAsync(context, automatic, cancellationToken).ConfigureAwait(false);
                return;
            }
        }
        if (usableBudget is null && automatic.Target is ContextPercentageCompactionTarget && trigger is not ContextPercentageCompactionTrigger)
            usableBudget = await ResolveUsableBudgetAsync(context, cancellationToken).ConfigureAwait(false);
        // Token triggers and the target measure the request as the latest anchor plus its tail when an anchor applies
        // (059), and as an estimate otherwise; turn-count triggers need no measurement to decide.
        var anchor = trigger is TurnCountCompactionTrigger
            ? null
            : await context.Base.ResolveLatestAnchorAsync(cancellationToken).ConfigureAwait(false);
        var measure = CreateMeasure(context, anchor);
        var measureAsync = CreateMeasureAsync(context, anchor);
        var triggerMeasurement = measureAsync is null
            ? measure(context.Messages)
            : await measureAsync(context.Messages, cancellationToken).ConfigureAwait(false);
        var triggerTokens = triggerMeasurement.Tokens;
        if (!ShouldCompact(trigger, context.Messages, triggerTokens, usableBudget))
            return;
        if (anchor is null && trigger is TurnCountCompactionTrigger)
        {
            anchor = await context.Base.ResolveLatestAnchorAsync(cancellationToken).ConfigureAwait(false);
            measure = CreateMeasure(context, anchor);
            measureAsync = CreateMeasureAsync(context, anchor);
        }
        var plan = CreatePlan(context, automatic, usableBudget, measure, measureAsync);
        if (await InFailureBackoffAsync(context, trigger, plan, triggerMeasurement, cancellationToken).ConfigureAwait(false))
            return;

        ThreadCompactionExecutionResult result;
        var engineStarted = false;
        try
        {
            await using var chatLease = await ResolveChatClientAsync(
                context,
                automatic.Compaction,
                cancellationToken).ConfigureAwait(false);
            var summarizerOptions = CreateSummarizerOptions(chatLease?.Handle.ResolvedConfig as ChatClientSettings);
            var engineContext = new ThreadCompactionContext(
                context.Thread,
                context.Messages,
                context.Base.ThreadEvents,
                chatLease?.Client,
                summarizerOptions,
                SummarizerIdentity: chatLease?.Handle.ExecutionIdentity)
            {
                SummarizerEvidenceCharacterBudget = await ResolveEvidenceBudgetAsync(
                    context, automatic.Compaction, chatLease, summarizerOptions, cancellationToken).ConfigureAwait(false),
                Automatic = plan,
                // Not after an overflow: what did not fit does not fit with a question added.
                Conversation = CreateConversation(context)
            };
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
            var failures = RecordFailure(
                context.Thread, trigger is TurnCountCompactionTrigger ? null : triggerMeasurement, context.Messages,
                CountTurns(context.Messages));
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
                        Origin: CompactionOrigin.Automatic,
                        Repeated: failures >= ThreadCompactionEngine.RepeatedFailureThreshold),
                    CancellationToken.None).ConfigureAwait(false);
            }
            return;
        }
        ClearFailures(context.Thread);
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

    /// <summary>
    /// The overflow backstop (059): the provider rejected this iteration's request as larger than the model's context
    /// window and the stated limit is already recorded, so the budget resolved here is the corrected one. Compacts
    /// once without evaluating the trigger, with the protected tail reduced to the current turn, and marks the
    /// recovery so the loop retries the call once. Nothing is marked when compaction selects nothing or fails under
    /// <see cref="CompactionFailurePolicy.Continue"/>; the loop then surfaces the provider's original error.
    /// </summary>
    private async Task RecoverFromOverflowAsync(
        BeforeIterationContext context,
        AutomaticCompactionPolicy automatic,
        ContextOverflowRecovery overflow,
        CancellationToken cancellationToken)
    {
        var usableBudget = await ResolveUsableBudgetAsync(context, cancellationToken).ConfigureAwait(false);
        var anchor = await context.Base.ResolveLatestAnchorAsync(cancellationToken).ConfigureAwait(false);
        var measure = CreateMeasure(context, anchor);
        var plan = CreatePlan(context, automatic, usableBudget, measure, CreateMeasureAsync(context, anchor));
        // With a known budget the request must end up inside it, whatever the policy's own target says.
        if (plan.TargetTokens is null && usableBudget is { } budget)
            plan = plan with { TargetTokens = budget / 2 };
        var specification = ReduceProtectedTail(automatic.Compaction);

        ThreadCompactionExecutionResult result;
        try
        {
            await using var chatLease = await ResolveChatClientAsync(
                context, specification, cancellationToken).ConfigureAwait(false);
            var summarizerOptions = CreateSummarizerOptions(chatLease?.Handle.ResolvedConfig as ChatClientSettings);
            var engineContext = new ThreadCompactionContext(
                context.Thread!,
                context.Messages,
                context.Base.ThreadEvents,
                chatLease?.Client,
                summarizerOptions,
                SummarizerIdentity: chatLease?.Handle.ExecutionIdentity)
            {
                SummarizerEvidenceCharacterBudget = await ResolveEvidenceBudgetAsync(
                    context, specification, chatLease, summarizerOptions, cancellationToken).ConfigureAwait(false),
                Automatic = plan
            };
            result = await Engine.ExecuteAsync(
                    engineContext,
                    specification,
                    context.AgentName,
                    context.Iteration,
                    CompactionOrigin.Overflow,
                    // The call has to be retried, so a stop-after-compaction policy does not apply to the backstop.
                    CompactionContinuation.Continue,
                    cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception) when (
            automatic.OnFailure == CompactionFailurePolicy.Continue &&
            !cancellationToken.IsCancellationRequested)
        {
            // The engine publishes Failed itself; the provider's original error surfaces.
            return;
        }
        if (result.Compaction is not { } prepared)
            return;
        context.ReplaceHistory(prepared.ResultingMessages);
        context.Messages.Clear();
        context.Messages.AddRange(prepared.ResultingMessages);
        overflow.MarkRecovered();
    }

    /// <summary>
    /// The backstop protects only the current turn's user group and newest tool-call groups: a policy that keeps
    /// several previous turns keeps one, since those turns are what overflowed the model.
    /// </summary>
    private static CompactionSpecification ReduceProtectedTail(CompactionSpecification specification) =>
        specification.Preservation is PreservePreviousTurns { Count: > 1 } turns
            ? specification with { Preservation = turns with { Count = 1 } }
            : specification;

    /// <summary>
    /// Describes the request an automatic compaction runs for: the model, its budget, the size selection reduces to
    /// (a percentage target of the usable budget; none when the budget is unknown) and how to measure a history.
    /// </summary>
    private static CompactionAutomaticPlan CreatePlan(
        BeforeIterationContext context,
        AutomaticCompactionPolicy automatic,
        long? usableBudget,
        Func<IReadOnlyList<ChatMessage>, CompactionMeasurement> measure,
        Func<IReadOnlyList<ChatMessage>, CancellationToken, ValueTask<CompactionMeasurement>>? measureAsync = null)
    {
        return new CompactionAutomaticPlan
        {
            TargetTokens = automatic.Target is ContextPercentageCompactionTarget target && usableBudget is { } budget
                ? (long)(budget * target.Percentage)
                : null,
            UsableBudgetTokens = usableBudget,
            Model = context.Options.ModelId,
            Measure = measure,
            MeasureAsync = measureAsync
        };
    }

    /// <summary>This iteration's request, as the loop is about to send it.</summary>
    private static CompactionConversation CreateConversation(BeforeIterationContext context) => new(
        ModelFacing.Apply(context.Options, context.AgentConfig, context.RunConfig),
        messages => ModelHistory.Project(
            messages,
            context.MessageTurnId,
            context.AgentConfig?.IncludeReasoningInModelHistory != false,
            ModelHistory.OriginOf(context.Base.EffectiveChatClient?.ExecutionIdentity)));

    // The tools as the request sends them (058, 065): an anchor records those, and a tool's own schema may be many times what is sent.
    private static List<AITool> SentTools(BeforeIterationContext context) =>
        ModelFacing.Apply(context.Options, context.AgentConfig, context.RunConfig).Tools?.ToList() ?? [];

    /// <summary>
    /// Measures a message list as this iteration's whole request: <see cref="ContextMeasurer"/> over the latest anchor,
    /// which applies only while its model, provider, instructions basis and message prefix still match, and the estimator
    /// with confidence Estimated (or Conservative) otherwise.
    /// </summary>
    private static Func<IReadOnlyList<ChatMessage>, CompactionMeasurement> CreateMeasure(
        BeforeIterationContext context, AgentTurnFinishedEvent? anchor)
    {
        // The loop attributes each call to the run's chat client handle; use the same identity so keys match.
        var identity = context.Base.EffectiveChatClient?.ExecutionIdentity
            ?? context.ClientSet?.GetExecutionIdentity(HPD.Agent.Providers.ProviderClientFamily.Chat);
        var providerKey = identity?.ProviderKey;
        var modelId = context.Options.ModelId ?? identity?.ModelName;
        var instructions = context.Options.Instructions ?? "";
        var tools = SentTools(context);
        return messages =>
        {
            var measurement = ContextMeasurer.Measure(
                anchor, new ContextMeasurementRequest(messages, providerKey, modelId, instructions, tools));
            return new CompactionMeasurement(Math.Max(1, measurement.EstimatedNextInputTokens), measurement.Confidence);
        };
    }

    /// <summary>
    /// The same measurement, asking the request chat client's exact counter when it exposes one (059 'Token counter').
    /// Anchored results still win; a counter that cannot count the model falls back to the estimator.
    /// </summary>
    private static Func<IReadOnlyList<ChatMessage>, CancellationToken, ValueTask<CompactionMeasurement>>? CreateMeasureAsync(
        BeforeIterationContext context, AgentTurnFinishedEvent? anchor)
    {
        var counter = context.Base.EffectiveChatClient?.Client.GetRequestTokenCounter();
        if (counter is null)
            return null;
        var identity = context.Base.EffectiveChatClient?.ExecutionIdentity
            ?? context.ClientSet?.GetExecutionIdentity(HPD.Agent.Providers.ProviderClientFamily.Chat);
        var providerKey = identity?.ProviderKey;
        var modelId = context.Options.ModelId ?? identity?.ModelName;
        var instructions = context.Options.Instructions ?? "";
        var tools = SentTools(context);
        return async (messages, ct) =>
        {
            var measurement = await ContextMeasurer.MeasureAsync(
                anchor, new ContextMeasurementRequest(messages, providerKey, modelId, instructions, tools), counter, ct)
                .ConfigureAwait(false);
            return new CompactionMeasurement(Math.Max(1, measurement.EstimatedNextInputTokens), measurement.Confidence);
        };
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
        var summarizerOptions = CreateSummarizerOptions(chatLease?.Handle.ResolvedConfig as ChatClientSettings);
        var engineContext = new ThreadCompactionContext(
            context.TargetThread,
            context.TargetThread.Messages,
            Publisher: null,
            SummarizerClient: chatLease?.Client,
            SummarizerOptions: summarizerOptions,
            SummarizerIdentity: chatLease?.Handle.ExecutionIdentity)
        {
            LifecycleSink = lifecycle,
            SummarizerEvidenceCharacterBudget = await ResolveEvidenceBudgetAsync(
                context, specification, chatLease, summarizerOptions, cancellationToken).ConfigureAwait(false)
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

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Thread, StrongBox<string?>> UnknownLimitAnnouncements = new();

    /// <summary>What a thread's last failed automatic compaction looked like, so the next attempt waits for growth.</summary>
    private sealed class FailureRecord
    {
        public int Consecutive;
        /// <summary>The trigger's own measurement of the request that failed; null for a turn-count trigger.</summary>
        public CompactionMeasurement? AtFailure;
        /// <summary>The request that failed, kept so growth can be re-measured on one basis when the trigger's basis changed.</summary>
        public IReadOnlyList<ChatMessage> MessagesAtFailure = [];
        public int TurnsAtFailure;
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Thread, FailureRecord> Failures = new();

    private static int RecordFailure(Thread thread, CompactionMeasurement? measurement, IReadOnlyList<ChatMessage> messages, int turns)
    {
        var record = Failures.GetOrCreateValue(thread);
        record.Consecutive++;
        record.AtFailure = measurement;
        record.MessagesAtFailure = messages.ToArray();
        record.TurnsAtFailure = turns;
        return record.Consecutive;
    }

    private static void ClearFailures(Thread thread) => Failures.Remove(thread);

    /// <summary>
    /// After a failure under <see cref="CompactionFailurePolicy.Continue"/> compaction is not retried until the request
    /// has grown by the distance between trigger and target (038 'Failure'), so a persistently failing summarizer is
    /// not called, and does not write events, every iteration. A turn-count trigger waits for another turn.
    /// </summary>
    /// <remarks>
    /// Sizes are only ever compared on one basis. When the current trigger measurement has the same confidence as the
    /// one recorded at failure (both anchored, both counted, both estimated) the two trigger numbers are compared
    /// directly. When it differs (an anchor appeared after the failure) the trigger numbers are in different units, so
    /// growth is measured instead with the request's counter or estimator, anchor-free, on the failed request and the
    /// current one.
    /// </remarks>
    private static async ValueTask<bool> InFailureBackoffAsync(
        BeforeIterationContext context,
        CompactionTrigger trigger,
        CompactionAutomaticPlan plan,
        CompactionMeasurement current,
        CancellationToken cancellationToken)
    {
        if (!Failures.TryGetValue(context.Thread, out var failure))
            return false;
        var triggerTokens = trigger switch
        {
            InputTokenCompactionTrigger tokens => tokens.InputTokens,
            ContextPercentageCompactionTrigger percentage when plan.UsableBudgetTokens is { } budget => (long)(budget * percentage.Percentage),
            _ => (long?)null
        };
        if (triggerTokens is null || failure.AtFailure is not { } atFailure)
            return CountTurns(context.Messages) <= failure.TurnsAtFailure;
        var gap = Math.Max(1, triggerTokens.Value - (plan.TargetTokens ?? triggerTokens.Value / 2));
        if (atFailure.Confidence == current.Confidence)
            return current.Tokens < atFailure.Tokens + gap;

        var measureAsync = CreateMeasureAsync(context, anchor: null);
        var measure = measureAsync is null ? CreateMeasure(context, anchor: null) : null;
        var before = await MeasureOnceAsync(failure.MessagesAtFailure).ConfigureAwait(false);
        var now = await MeasureOnceAsync(context.Messages).ConfigureAwait(false);
        return now < before + gap;

        async ValueTask<long> MeasureOnceAsync(IReadOnlyList<ChatMessage> messages) =>
            measureAsync is not null
                ? (await measureAsync(messages, cancellationToken).ConfigureAwait(false)).Tokens
                : measure!(messages).Tokens;
    }

    /// <summary>Describes the iteration's final model through the catalog; any catalog failure reads as unknown.</summary>
    private static async ValueTask<long?> ResolveUsableBudgetAsync(
        BeforeIterationContext context,
        CancellationToken cancellationToken)
    {
        try
        {
            var model = await context.GetModelAsync(
                HPD.Agent.Providers.ProviderClientFamily.Chat,
                context.Options.ModelId,
                cancellationToken).ConfigureAwait(false);
            return CompactionBudget.UsableInputTokens(model?.Limits, context.Options.MaxOutputTokens);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>
    /// Bounds summarizer evidence by the summarizer model's own input budget (038 defect 15). The model is described
    /// through the run's Chat catalog, so a summarizer served by a different provider or backend than the run's chat
    /// client is treated as unknown rather than described with another provider's catalog.
    /// </summary>
    internal static async ValueTask<int?> ResolveEvidenceBudgetAsync(
        HookContext context,
        CompactionSpecification specification,
        AgentChatClientLease? lease,
        ChatOptions summarizerOptions,
        CancellationToken cancellationToken)
    {
        if (specification.Strategy is not SummarizingCompaction summarizing || lease?.Handle.ExecutionIdentity is not { } summarizer)
            return null;
        if (context.ClientSet?.GetExecutionIdentity(HPD.Agent.Providers.ProviderClientFamily.Chat) is { } run &&
            (!string.Equals(run.ProviderKey, summarizer.ProviderKey, StringComparison.OrdinalIgnoreCase) ||
             !string.Equals(run.BackendKey, summarizer.BackendKey, StringComparison.OrdinalIgnoreCase)))
            return null;
        try
        {
            var model = await context.GetModelAsync(
                HPD.Agent.Providers.ProviderClientFamily.Chat,
                summarizerOptions.ModelId ?? summarizer.ModelName,
                cancellationToken).ConfigureAwait(false);
            return CompactionBudget.SummarizerEvidenceCharacters(
                model?.Limits,
                summarizerOptions.MaxOutputTokens,
                string.IsNullOrWhiteSpace(summarizing.Instructions) ? ThreadCompactionEngine.DefaultInstructions : summarizing.Instructions);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    private static void ForgetUnknownLimits(Thread thread)
    {
        if (UnknownLimitAnnouncements.TryGetValue(thread, out var box))
            box.Value = null;
    }

    // Percentage compaction without limits or fallback does nothing; say so once per model, not every iteration.
    private static async ValueTask AnnounceUnknownLimitsAsync(
        BeforeIterationContext context,
        AutomaticCompactionPolicy automatic,
        CancellationToken cancellationToken)
    {
        var thread = context.Thread!;
        var model = context.Options.ModelId ?? "(default model)";
        var box = UnknownLimitAnnouncements.GetOrCreateValue(thread);
        if (string.Equals(box.Value, model, StringComparison.Ordinal) || context.Base.ThreadEvents is not { } publisher)
            return;
        box.Value = model;
        var now = DateTimeOffset.UtcNow;
        await publisher.CommitAndPublishAsync(
            new ThreadKey(thread.SessionId, thread.Id),
            new CompactionEvent(
                context.AgentName, context.Iteration, CompactionStatus.Skipped, now, now,
                OriginalMessageCount: context.Messages.Count,
                CompactedMessageCount: context.Messages.Count,
                MessagesRemoved: 0,
                Reason: $"Automatic compaction is off for model '{model}': its context limits are unknown and the policy sets no WhenLimitsUnknown trigger.",
                Strategy: automatic.Compaction.Strategy is SummarizingCompaction ? "summarizing" : "removal",
                Continuation: automatic.Continuation,
                Origin: CompactionOrigin.Automatic),
            cancellationToken).ConfigureAwait(false);
    }

    // Token triggers measure the whole request for the iteration: messages plus
    // ChatOptions.Instructions plus the tools visible in the final ChatOptions.Tools.
    internal static bool ShouldCompact(
        CompactionTrigger trigger,
        IReadOnlyList<ChatMessage> messages,
        string? instructions = null,
        IEnumerable<AITool>? tools = null,
        long? usableInputBudget = null) =>
        ShouldCompact(
            trigger,
            messages,
            trigger is TurnCountCompactionTrigger ? 0 : EstimateRequestTokens(messages, instructions, tools),
            usableInputBudget);

    /// <summary>Decides the trigger from an already measured request size.</summary>
    internal static bool ShouldCompact(
        CompactionTrigger trigger,
        IReadOnlyList<ChatMessage> messages,
        long measuredTokens,
        long? usableInputBudget) =>
        trigger switch
        {
            TurnCountCompactionTrigger turns => CountTurns(messages) >= turns.Turns,
            InputTokenCompactionTrigger tokens => measuredTokens >= tokens.InputTokens,
            // A percentage cannot fire without a known budget; the caller applies WhenLimitsUnknown instead.
            ContextPercentageCompactionTrigger percentage =>
                usableInputBudget is { } budget && measuredTokens >= budget * percentage.Percentage,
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

    private static ChatOptions CreateSummarizerOptions(ChatClientSettings? config)
    {
        var options = config?.ToMicrosoftChatOptions() ?? new ChatOptions();
        options.Tools = [];
        options.ToolMode = ChatToolMode.None;
        return options;
    }
}
