// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Evaluators;
using HPD.Agent.Evaluations.Storage;

namespace HPD.Agent.Evaluations.Integration;

/// <summary>Options for RetroactiveScorer.</summary>
public sealed class RetroactiveScorerOptions
{
    /// <summary>
    /// When false (default), skips turns already scored by the same evaluator+version
    /// combination. Set to true to force rescoring all turns regardless.
    /// </summary>
    public bool ForceRescore { get; init; } = false;

}

/// <summary>
/// Scores saved threads without re-running the agent. Reconstructs TurnEvaluationContext
/// from Thread.Messages (typed, lossless — no OTel reconstruction required) and runs
/// evaluators against the persisted conversation history.
///
/// Token usage will be null in retroactive contexts (not persisted to Thread).
/// This is documented behavior — retroactive scoring is for content/quality evaluation.
/// </summary>
public static class RetroactiveScorer
{
    /// <summary>
    /// Score every turn in a single thread. Returns an EvaluationReport with one
    /// run per turn.
    /// </summary>
    public static async Task<EvaluationReport> ScoreThreadAsync(
        ISessionStore sessionStore,
        string sessionId,
        string threadId,
        IReadOnlyList<IEvaluator> evaluators,
        ChatConfiguration? chatConfiguration = null,
        EvaluationJudgeRunConfig? judgeConfig = null,
        RetroactiveScorerOptions? options = null,
        IEvaluationStore? store = null,
        CancellationToken ct = default)
    {
        options ??= new();
        chatConfiguration = chatConfiguration is not null
            ? EvaluationExecutionHelpers.WithTracing(chatConfiguration, judgeConfig)
            : EvaluationExecutionHelpers.BuildChatConfiguration(judgeConfig);

        var thread = await sessionStore.ProjectThreadAsync(sessionId, threadId, ThreadProjectionPurpose.Evaluation, ct).ConfigureAwait(false)
            ?? throw new ArgumentException($"Thread '{threadId}' in session '{sessionId}' not found.", nameof(threadId));

        var runs = await ScoreThreadInternalAsync(
            sessionStore, sessionId, thread, evaluators, chatConfiguration, options, store, ct)
            .ConfigureAwait(false);

        return new EvaluationReport($"retroactive:{sessionId}/{threadId}", runs);
    }

    /// <summary>
    /// Score two threads and return a comparison report.
    /// </summary>
    public static async Task<ThreadComparisonReport> CompareThreadsAsync(
        ISessionStore sessionStore,
        string sessionId,
        string threadId1,
        string threadId2,
        IReadOnlyList<IEvaluator> evaluators,
        ChatConfiguration? chatConfiguration = null,
        RetroactiveScorerOptions? options = null,
        CancellationToken ct = default)
    {
        options ??= new();
        chatConfiguration = EvaluationExecutionHelpers.WithTracing(chatConfiguration);

        var thread1Task = sessionStore.ProjectThreadAsync(sessionId, threadId1, ThreadProjectionPurpose.Evaluation, ct);
        var thread2Task = sessionStore.ProjectThreadAsync(sessionId, threadId2, ThreadProjectionPurpose.Evaluation, ct);

        var thread1 = await thread1Task.ConfigureAwait(false)
            ?? throw new ArgumentException($"Thread '{threadId1}' not found.");
        var thread2 = await thread2Task.ConfigureAwait(false)
            ?? throw new ArgumentException($"Thread '{threadId2}' not found.");

        var reports = await Task.WhenAll(
            ScoreThreadInternalAsync(sessionStore, sessionId, thread1, evaluators, chatConfiguration, options, null, ct),
            ScoreThreadInternalAsync(sessionStore, sessionId, thread2, evaluators, chatConfiguration, options, null, ct)
        ).ConfigureAwait(false);

        return new ThreadComparisonReport(
            new EvaluationReport($"thread:{threadId1}", reports[0]),
            new EvaluationReport($"thread:{threadId2}", reports[1]));
    }

    /// <summary>
    /// Tournament: rank N threads by a single evaluator's score.
    /// Returns threads sorted descending by average score.
    /// </summary>
    public static async Task<TournamentResult> TournamentAsync(
        ISessionStore sessionStore,
        string sessionId,
        IReadOnlyList<string> threadIds,
        IEvaluator evaluator,
        ChatConfiguration? chatConfiguration = null,
        CancellationToken ct = default)
    {
        chatConfiguration = EvaluationExecutionHelpers.WithTracing(chatConfiguration);
        var options = new RetroactiveScorerOptions();
        var scoreTasks = threadIds.Select(async threadId =>
        {
            var thread = await sessionStore.ProjectThreadAsync(sessionId, threadId, ThreadProjectionPurpose.Evaluation, ct).ConfigureAwait(false);
            if (thread is null) return (threadId, 0.0, 0);

            var runs = await ScoreThreadInternalAsync(
                sessionStore, sessionId, thread, [evaluator], chatConfiguration, options, null, ct)
                .ConfigureAwait(false);

            var report = new EvaluationReport($"thread:{threadId}", runs);
            var metricName = evaluator.EvaluationMetricNames.FirstOrDefault() ?? string.Empty;
            return (threadId, report.AverageScore(metricName), runs.Count);
        });

        var results = await Task.WhenAll(scoreTasks).ConfigureAwait(false);
        var ranked = results.OrderByDescending(r => r.Item2).ToList();

        return new TournamentResult(ranked.Select((r, rank) =>
            new TournamentEntry(r.Item1, rank + 1, r.Item2, r.Item3)).ToList());
    }

    // ── Private ───────────────────────────────────────────────────────────────

    private static async Task<List<CaseRun>> ScoreThreadInternalAsync(
        ISessionStore sessionStore,
        string sessionId,
        Thread thread,
        IReadOnlyList<IEvaluator> evaluators,
        ChatConfiguration? chatConfiguration,
        RetroactiveScorerOptions options,
        IEvaluationStore? store,
        CancellationToken ct)
    {
        // A turn says itself who answered it.
        var agents = new Dictionary<string, (string Id, string Name)>(StringComparer.Ordinal);
        foreach (var started in (await sessionStore.CollectThreadEventsAsync(sessionId, thread.Id, ct).ConfigureAwait(false) ?? []).OfType<MessageTurnStartedEvent>())
            agents[started.MessageTurnId] = (started.AgentId, started.AgentName);

        var turnContexts = TurnEvaluationContextBuilder.FromThread(thread, agents);
        var runs = new List<CaseRun>();

        foreach (var turnCtx in turnContexts)
        {
            if (turnCtx.AgentId.Length == 0)
            {
                // Its scores would be nobody's.
                runs.Add(new CaseRun
                {
                    CaseId = turnCtx.MessageTurnId is { Length: > 0 } turn ? turn : $"turn-{runs.Count}",
                    Repeat = 1,
                    Attempts = 0,
                    Outcome = RunOutcome.ConfigurationError,
                    Problem = new(RunProblemCodes.AgentUnknown, "The thread does not say which agent answered this turn, so it was not scored."),
                    Checks = [.. evaluators.SelectMany(static evaluator =>
                        CheckResult.NotRun(new CheckSource(evaluator, evaluator, EvaluatorCatalog.GetDefaultPolicy(evaluator))))],
                    Turn = turnCtx,
                });
                continue;
            }

            var additionalContext = EvaluationExecutionHelpers.ContextOf(turnCtx, turnCtx.ConversationHistory);

            var messages = turnCtx.ConversationHistory
                .Append(new ChatMessage(ChatRole.User, turnCtx.UserInput))
                .ToList();

            var checks = new List<CheckResult>();

            foreach (var evaluator in evaluators.Where(evaluator => EvaluationExecutionHelpers.Applies(evaluator, additionalContext)))
            {
                var source = new CheckSource(evaluator, evaluator, EvaluatorCatalog.GetDefaultPolicy(evaluator));
                var evaluatorName = EvaluationExecutionHelpers.NameOf(evaluator);
                var version = EvaluationExecutionHelpers.ResolveEvaluatorVersion(evaluator);

                // A turn this version has judged already is not judged again. One that it gave no answer for is.
                if (!options.ForceRescore && store is not null && source.Main is { } main)
                {
                    var known = false;
                    await foreach (var existing in store.GetChecksAsync(new()
                                   {
                                       CheckId = main, Version = version, SessionId = turnCtx.SessionId, ThreadId = turnCtx.ThreadId, MessageTurnId = turnCtx.MessageTurnId,
                                   }, ct).ConfigureAwait(false))
                        known |= existing.Source != EvaluationSource.Human && existing.Check.Status != CheckStatus.Error;
                    if (known)
                        continue;
                }

                try
                {
                    var started = DateTimeOffset.UtcNow;
                    using var traceScope = EvalTraceContext.Activate(evaluatorName);
                    var evalResult = await evaluator.EvaluateAsync(
                        messages, turnCtx.FinalResponse, chatConfiguration,
                        additionalContext, ct).ConfigureAwait(false);
                    var judgeCalls = traceScope.Snapshot();

                    var said = CheckResult.Of(source, evalResult, judgeCalls);
                    if (store is not null)
                        await store.WriteChecksAsync(EvaluationCheckRecord.Of(turnCtx, said, EvaluationSource.Retroactive, duration: DateTimeOffset.UtcNow - started), ct).ConfigureAwait(false);
                    checks.AddRange(said);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    checks.AddRange(CheckResult.Of(source, ex));
                }
            }

            runs.Add(new CaseRun
            {
                CaseId = turnCtx.MessageTurnId,
                Repeat = 1,
                Attempts = 1,
                AgentId = turnCtx.AgentId,
                AgentName = turnCtx.AgentName,
                Outcome = RunOutcome.Judged,
                Checks = checks,
                Turn = turnCtx,
            });
        }

        return runs;
    }
}

/// <summary>Comparison of two thread evaluation reports.</summary>
public sealed record ThreadComparisonReport(
    EvaluationReport Thread1Report,
    EvaluationReport Thread2Report);

/// <summary>Ranked results from a tournament evaluation.</summary>
public sealed record TournamentResult(IReadOnlyList<TournamentEntry> Rankings);

public sealed record TournamentEntry(
    string ThreadId,
    int Rank,
    double AverageScore,
    int TurnCount);
