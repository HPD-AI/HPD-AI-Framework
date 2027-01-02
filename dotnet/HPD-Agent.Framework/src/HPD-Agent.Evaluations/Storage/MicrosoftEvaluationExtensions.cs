// Copyright 2026 Einstein Essibu
// SPDX-License-Identifier: FSL-1.1-ALv2

using System.Globalization;
using System.Runtime.CompilerServices;
using HPD.Agent.Evaluations.Batch;
using HPD.Agent.Evaluations.Tracing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.AI.Evaluation;
using Microsoft.Extensions.AI.Evaluation.Reporting;

namespace HPD.Agent.Evaluations.Storage;

/// <summary>Shows HPD's runs to the reports and tools of Microsoft.Extensions.AI.Evaluation: an execution is an experiment, a scenario a case, an iteration a repeat.</summary>
public static class MicrosoftEvaluationExtensions
{
    /// <summary>The metric that says why a run was not judged, as Microsoft's results have no place for it.</summary>
    public const string OutcomeMetricName = "outcome";

    /// <summary>The store as Microsoft's tools want it.</summary>
    public static IEvaluationResultStore AsResultStore(this IEvaluationStore store) => new ResultStore(store ?? throw new ArgumentNullException(nameof(store)));

    /// <summary>The runs of a report as Microsoft's report writers want them.</summary>
    public static IReadOnlyList<ScenarioRunResult> ToScenarioRunResults(this EvaluationReport report)
    {
        ArgumentNullException.ThrowIfNull(report);
        var now = DateTimeOffset.UtcNow;
        return [.. report.Runs.Select(run => ToScenario(new EvaluationRunRecord { Experiment = report.Experiment, Run = run, CreatedAt = now }))];
    }

    private static ScenarioRunResult ToScenario(EvaluationRunRecord record)
    {
        var (run, turn) = (record.Run, record.Run.Turn);
        // A new one for each: what is added here must not get into the run.
        var result = new EvaluationResult(run.Checks.Select(static check => check.Metric).OfType<EvaluationMetric>());
        if (run.Problem is { } problem)
        {
            var outcome = new BooleanMetric(OutcomeMetricName, false, $"{run.Outcome}: {problem.Code}")
            {
                Interpretation = new EvaluationMetricInterpretation(EvaluationRating.Unacceptable, failed: true, problem.Message),
            };
            outcome.AddDiagnostics(EvaluationDiagnostic.Error($"{problem.Code}: {problem.Message}"));
            result.Metrics[OutcomeMetricName] = outcome;
        }

        List<string> tags = [];
        if (record.DatasetId is { } dataset) tags.Add($"dataset:{dataset}");
        if (record.DatasetVersion is { } datasetVersion) tags.Add($"dataset-version:{datasetVersion}");
        if (record.CaseVersion is { } caseVersion) tags.Add($"case-version:{caseVersion}");
        if (run.AgentId is { } agent) tags.Add($"agent:{agent}");
        return new ScenarioRunResult(
            run.CaseId,
            run.Repeat.ToString(CultureInfo.InvariantCulture),
            record.Experiment,
            record.CreatedAt.UtcDateTime,
            turn is null ? [new ChatMessage(ChatRole.User, record.Input)] : [.. turn.ConversationHistory, new ChatMessage(ChatRole.User, turn.UserInput)],
            turn?.FinalResponse ?? new ChatResponse(),
            result,
            chatDetails: null,
            tags: tags);
    }

    private static EvaluationRunRecord FromScenario(ScenarioRunResult result)
    {
        if (!int.TryParse(result.IterationName, NumberStyles.None, CultureInfo.InvariantCulture, out var repeat))
            throw new ArgumentException($"The iteration '{result.IterationName}' of '{result.ScenarioName}' is not a number, and a repeat is.", nameof(result));
        var messages = result.Messages.ToList();
        var input = messages.LastOrDefault(static message => message.Role == ChatRole.User)?.Text ?? string.Empty;
        return new EvaluationRunRecord
        {
            Experiment = result.ExecutionName,
            Input = input,
            CreatedAt = new DateTimeOffset(DateTime.SpecifyKind(result.CreationTime, DateTimeKind.Utc)),
            Run = new CaseRun
            {
                CaseId = result.ScenarioName,
                Repeat = repeat,
                Attempts = 1,
                Outcome = RunOutcome.Judged,
                Checks = [.. result.EvaluationResult.Metrics.Select(static metric =>
                    new CheckResult(metric.Key, "ms-builtin", EvalPolicy.TrackTrend, metric.Value.GetStatus(), metric.Value, []))],
                Turn = new TurnEvaluationContext
                {
                    UserInput = input,
                    ConversationHistory = messages.Count == 0 ? [] : messages[..^1],
                    OutputText = result.ModelResponse.Text,
                    FinalResponse = result.ModelResponse,
                    ModelId = result.ModelResponse.ModelId,
                    ResponseModelId = result.ModelResponse.ModelId,
                    Trace = new TurnTrace(),
                    Experiment = result.ExecutionName,
                    CaseId = result.ScenarioName,
                    Repeat = repeat,
                },
            },
        };
    }

    private sealed class ResultStore(IEvaluationStore store) : IEvaluationResultStore
    {
        public async ValueTask WriteResultsAsync(IEnumerable<ScenarioRunResult> results, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(results);
            foreach (var record in results.Select(FromScenario))
            {
                await store.WriteChecksAsync(EvaluationCheckRecord.Of(record), cancellationToken).ConfigureAwait(false);
                await store.WriteRunAsync(record, cancellationToken).ConfigureAwait(false);
            }
        }

        public async IAsyncEnumerable<ScenarioRunResult> ReadResultsAsync(
            string? executionName = null, string? scenarioName = null, string? iterationName = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            if (QueryOf(executionName, scenarioName, iterationName) is not { } query) yield break;
            await foreach (var run in store.GetRunsAsync(query, cancellationToken).ConfigureAwait(false))
                yield return ToScenario(run);
        }

        public async ValueTask DeleteResultsAsync(
            string? executionName = null, string? scenarioName = null, string? iterationName = null, CancellationToken cancellationToken = default)
        {
            if (QueryOf(executionName, scenarioName, iterationName) is not { } query) return;
            await store.DeleteRunsAsync(query, cancellationToken).ConfigureAwait(false);
        }

        public async IAsyncEnumerable<string> GetLatestExecutionNamesAsync(int? count = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            foreach (var experiment in await store.GetExperimentsAsync(count, cancellationToken).ConfigureAwait(false))
                yield return experiment;
        }

        public IAsyncEnumerable<string> GetScenarioNamesAsync(string executionName, CancellationToken cancellationToken = default) =>
            NamesAsync(new() { Experiment = executionName }, static run => run.Run.CaseId, cancellationToken);

        public IAsyncEnumerable<string> GetIterationNamesAsync(string executionName, string scenarioName, CancellationToken cancellationToken = default) =>
            NamesAsync(new() { Experiment = executionName, CaseId = scenarioName }, static run => run.Run.Repeat.ToString(CultureInfo.InvariantCulture), cancellationToken);

        private async IAsyncEnumerable<string> NamesAsync(RunQuery query, Func<EvaluationRunRecord, string> name, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var names = new SortedSet<string>(StringComparer.Ordinal);
            await foreach (var run in store.GetRunsAsync(query, cancellationToken).ConfigureAwait(false))
                names.Add(name(run));
            foreach (var found in names)
                yield return found;
        }

        /// <summary>Null when nothing can match: no repeat is called what the iteration is.</summary>
        private static RunQuery? QueryOf(string? executionName, string? scenarioName, string? iterationName) =>
            iterationName is null ? new() { Experiment = executionName, CaseId = scenarioName }
            : int.TryParse(iterationName, NumberStyles.None, CultureInfo.InvariantCulture, out var repeat)
                ? new() { Experiment = executionName, CaseId = scenarioName, Repeat = repeat }
                : null;
    }
}
