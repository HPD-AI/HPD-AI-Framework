// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Runtime.CompilerServices;
using System.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using HPD.Agent.ErrorHandling;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Contexts;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Agent.Evaluations.Storage;

namespace HPD.Agent.Evaluations.Integration;

internal static class EvaluationExecutionHelpers
{
    internal static ChatConfiguration? BuildChatConfiguration(EvaluationJudgeRunConfig? config)
    {
        if (config?.Chat?.Override is { } chatOverride)
            return new ChatConfiguration(new TracingEvalChatClient(chatOverride.Client, config));

        return null;
    }

    internal static ChatConfiguration? BuildChatConfiguration(
        EvaluationJudgeRunConfig? config,
        IChatClient? resolvedClient)
    {
        if (resolvedClient is not null)
            return new ChatConfiguration(new TracingEvalChatClient(resolvedClient, config));
        return BuildChatConfiguration(config);
    }

    internal static ChatConfiguration? WithTracing(ChatConfiguration? chatConfiguration, EvaluationJudgeRunConfig? config = null)
    {
        if (chatConfiguration is null)
            return null;

        if (chatConfiguration.ChatClient is TracingEvalChatClient)
            return chatConfiguration;

        return new ChatConfiguration(new TracingEvalChatClient(chatConfiguration.ChatClient, config));
    }

    /// <summary>What every evaluator is told of the turn, whichever way the turn is evaluated.</summary>
    internal static List<EvaluationContext> ContextOf(TurnEvaluationContext turn, IReadOnlyList<ChatMessage> history)
    {
        List<EvaluationContext> context = [new TurnEvaluationContextWrapper(turn)];
        if (history.Count > 0)
            context.Add(new ConversationHistoryContext(history));
        return context;
    }

    internal static string? WithoutPriorTurns(IEnumerable<EvaluationContext>? context) =>
        context?.OfType<ConversationHistoryContext>().Any(static known => known.History.Any(static message => message.Role == ChatRole.Assistant)) == true
            ? null : "There are no earlier turns to judge it against.";

    internal static string? WithoutDocuments(IEnumerable<EvaluationContext>? context) =>
        context?.OfType<GroundingDocumentContext>().FirstOrDefault()?.Resolve(TurnOf(context)) is { Length: > 0 } ? null : "There are no grounding documents.";

    internal static string? WithoutGroundTruth(IEnumerable<EvaluationContext>? context) =>
        context?.OfType<GroundTruthContext>().Any() == true ? null : "There is no ground truth.";

    internal static string? WithoutReasoning(IEnumerable<EvaluationContext>? context) =>
        string.IsNullOrWhiteSpace(context?.OfType<ReasoningContext>().FirstOrDefault()?.Reasoning ?? TurnOf(context)?.ReasoningText) ? "The agent showed no reasoning." : null;

    private static TurnEvaluationContext? TurnOf(IEnumerable<EvaluationContext>? context) =>
        context?.OfType<TurnEvaluationContextWrapper>().FirstOrDefault()?.Context;

    /// <summary>Whether the evaluator has something to judge in the turn.</summary>
    internal static bool Applies(IEvaluator evaluator, IEnumerable<EvaluationContext> context) =>
        (evaluator as HpdEvaluatorBase)?.NothingToJudge(context) is null;

    internal static bool NeedsJudge(IEvaluator evaluator) => (evaluator as IHpdEvaluator)?.NeedsJudge ?? true;

    /// <summary>The name its scores are kept under.</summary>
    internal static string NameOf(IEvaluator evaluator) =>
        (evaluator as AdjustedEvaluator)?.Name ?? AdjustedEvaluator.Innermost(evaluator).GetType().Name;

    internal static string ResolveEvaluatorVersion(IEvaluator evaluator) =>
        evaluator is IHpdEvaluator hpd ? hpd.Version : "ms-builtin";

    internal static (string? modelId, UsageDetails? usage, TimeSpan? duration) ExtractJudgeMetadata(
        EvaluationResult result)
    {
        foreach (var (_, metric) in result.Metrics)
        {
            string? modelId = TryGetMetadata(metric, "eval-model");
            var duration = TryGetMetadata(metric, "eval-duration-ms") is { } durationText &&
                           double.TryParse(durationText, out var durationMs)
                ? TimeSpan.FromMilliseconds(durationMs)
                : (TimeSpan?)null;

            var input = TryParseLong(TryGetMetadata(metric, "eval-input-tokens"));
            var output = TryParseLong(TryGetMetadata(metric, "eval-output-tokens"));
            var total = TryParseLong(TryGetMetadata(metric, "eval-total-tokens"));

            UsageDetails? usage = input.HasValue || output.HasValue || total.HasValue
                ? new UsageDetails
                {
                    InputTokenCount = input,
                    OutputTokenCount = output,
                    TotalTokenCount = total ?? ((input ?? 0) + (output ?? 0)),
                }
                : null;

            if (modelId is not null || usage is not null || duration is not null)
                return (modelId, usage, duration);
        }

        return (null, null, null);
    }

    private static string? TryGetMetadata(EvaluationMetric metric, string key)
    {
        if (metric.Metadata?.TryGetValue(key, out var value) != true)
            return null;

        return value?.ToString();
    }

    private static long? TryParseLong(string? value) =>
        long.TryParse(value, out var parsed) ? parsed : null;

    internal static bool IsProviderUnavailable(Exception ex)
    {
        var msg = ex.Message.ToLowerInvariant();
        return msg.Contains("429") ||
               msg.Contains("503") ||
               msg.Contains("rate limit") ||
               msg.Contains("too many requests") ||
               msg.Contains("service unavailable");
    }
}

/// <summary>The client of a judge: each call is recorded, ends after a time, and is tried again when the provider could not answer.</summary>
internal sealed class TracingEvalChatClient(IChatClient inner, EvaluationJudgeRunConfig? config = null) : IChatClient
{
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        var messages = chatMessages.ToList();
        var retry = config?.Retry ?? new ModelRetryConfig { MaxRetries = 2 };
        for (var attempt = 0; ; attempt++)
        {
            try { return await CallAsync(messages, options, cancellationToken).ConfigureAwait(false); }
            catch (Exception ex) when (attempt < retry.MaxRetries && !cancellationToken.IsCancellationRequested && MayPass(ex))
            {
                var delay = Math.Min(retry.RetryDelay.TotalMilliseconds * Math.Pow(retry.BackoffMultiplier, attempt), retry.MaxRetryDelay.TotalMilliseconds);
                await Task.Delay(TimeSpan.FromMilliseconds(delay), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    // A call that took too long is not tried again: it would only make a batch wait longer.
    private static bool MayPass(Exception error) => error is not TimeoutException && (
        error is HttpRequestException { StatusCode: null } || EvaluationExecutionHelpers.IsProviderUnavailable(error) ||
        new GenericErrorHandler().ParseError(error)?.Category is ErrorCategory.RateLimitRetryable or ErrorCategory.ServerError or ErrorCategory.Transient);

    private async Task<ChatResponse> AskAsync(List<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken)
    {
        var limit = config?.Timeout ?? new EvaluationJudgeRunConfig().Timeout;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(limit);
        try
        {
            // Not every client gives up when it is told to.
            return await inner.GetResponseAsync(messages, options, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The judge did not answer within {limit.TotalSeconds:0.###} seconds.");
        }
    }

    private async Task<ChatResponse> CallAsync(List<ChatMessage> messages, ChatOptions? options, CancellationToken cancellationToken)
    {
        if (EvalTraceContext.CurrentEvaluatorName is not { } evaluatorName)
            return await AskAsync(messages, options, cancellationToken).ConfigureAwait(false);

        var sw = Stopwatch.StartNew();
        try
        {
            var response = await AskAsync(messages, options, cancellationToken)
                .ConfigureAwait(false);
            sw.Stop();

            EvalTraceContext.AddJudgeCall(new JudgeCallRecord(
                EvaluatorName: evaluatorName,
                Phase: "judge",
                Prompt: messages,
                Response: response,
                ModelId: response.ModelId,
                Usage: response.Usage,
                Duration: sw.Elapsed,
                Succeeded: true,
                ErrorMessage: null));

            return response;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            sw.Stop();

            EvalTraceContext.AddJudgeCall(new JudgeCallRecord(
                EvaluatorName: evaluatorName,
                Phase: "judge",
                Prompt: messages,
                Response: null,
                ModelId: null,
                Usage: null,
                Duration: sw.Elapsed,
                Succeeded: false,
                ErrorMessage: ex.Message));

            throw;
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var response = await GetResponseAsync(chatMessages, options, cancellationToken)
            .ConfigureAwait(false);

        foreach (var message in response.Messages)
            yield return new ChatResponseUpdate { Contents = message.Contents };
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        inner.GetService(serviceType, serviceKey);

    public void Dispose()
    {
        // The wrapped client is caller-owned.
    }
}
